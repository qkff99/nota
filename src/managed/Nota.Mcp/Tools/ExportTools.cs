// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.
//
// MCP tools — offline export of the project to WAV / FLAC / MP3: the whole master
// bus, or one stem per track. The bounce is rendered offline at the project
// tempo/sample rate; playback is stopped first and the transport toggles restored
// afterwards. bitDepth = pcm16 | pcm24 | float32 (wav/flac), format = wav | flac | mp3,
// bitrateKbps = 128 | 192 | 256 | 320 (mp3).

using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Linq;
using ModelContextProtocol.Server;
using Nota.Application;
using Nota.Engine;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed partial class ExportTools(AudioIo audio, Transport transport, TrackCollection tracks, EditHistory history,
    IEngineDispatch dispatch, IArrangementRefresh refresh, IAudioExporter exporter,
    ITimelineSelectionAccess? timelineSelection = null)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    public sealed record TimelineSelectionState(
        bool HasTimeSelection, double TimeStartBeat, double TimeEndBeat, int[] TimeTrackIds,
        int SelectedTrackId, int SelectedClipIndex, SelectedClipInfo[] SelectedClips,
        bool LoopEnabled, double LoopStartBeat, double LoopEndBeat, double PlayheadBeat, double Bpm);

    public sealed record ListenResult(
        string Path, double StartBeat, double LengthBeats, double Seconds, int SampleRate,
        double? RmsDb, double? PeakDb, int[] TrackIds, string Source, string Note);

    private TimelineSelectionInfo CurrentSelection()
        => timelineSelection?.CaptureSelection()
           ?? new TimelineSelectionInfo(false, 0, 0, Array.Empty<int>(), -1, -1, Array.Empty<SelectedClipInfo>());

    private static (double? RmsDb, double? PeakDb) MeasureWav(string path)
    {
        if (!File.Exists(path)) return (null, null);
        using var fs = File.OpenRead(path);
        Span<byte> hdr = stackalloc byte[12];
        if (fs.Read(hdr) < 12) return (null, null);
        if (!hdr[..4].SequenceEqual("RIFF"u8) || !hdr[8..12].SequenceEqual("WAVE"u8)) return (null, null);

        ushort format = 0, channels = 0, bits = 0;
        long dataOffset = -1, dataSize = 0;
        Span<byte> ch = stackalloc byte[8];
        while (fs.Read(ch) == 8)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(ch[4..8]);
            long next = fs.Position + size + (size & 1);
            if (ch[..4].SequenceEqual("fmt "u8) && size >= 16)
            {
                byte[] fmt = new byte[Math.Min(size, 40)];
                if (fs.Read(fmt) < 16) return (null, null);
                format = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(0, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2, 2));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14, 2));
                if (format == 0xFFFE && fmt.Length >= 26)
                    format = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(24, 2));
            }
            else if (ch[..4].SequenceEqual("data"u8))
            {
                dataOffset = fs.Position;
                dataSize = size;
                break;
            }
            if (next > fs.Length) break;
            fs.Position = next;
        }
        if (dataOffset < 0 || channels == 0 || (bits != 16 && bits != 24 && bits != 32)) return (null, null);
        int bps = bits / 8;
        long totalSamples = dataSize / bps;
        if (totalSamples <= 0) return (null, null);

        fs.Position = dataOffset;
        byte[] buf = new byte[Math.Min(65536, (int)Math.Min(dataSize, 65536))];
        buf = new byte[(buf.Length / bps) * bps];
        if (buf.Length == 0) return (null, null);

        double sumSq = 0, peak = 0;
        long count = 0;
        long rem = totalSamples * bps;
        while (rem > 0)
        {
            int toRead = (int)Math.Min(rem, buf.Length);
            int got = fs.Read(buf, 0, toRead);
            if (got < bps) break;
            int samples = got / bps;
            for (int i = 0; i < samples; i++)
            {
                int o = i * bps;
                double s = (format, bits) switch
                {
                    (1, 16) => BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(o, 2)) / 32768.0,
                    (1, 24) => ((buf[o] | (buf[o + 1] << 8) | ((sbyte)buf[o + 2] << 16))) / 8388608.0,
                    (1, 32) => BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(o, 4)) / 2147483648.0,
                    (3, 32) => BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(o, 4)),
                    _ => 0.0,
                };
                double a = Math.Abs(s);
                if (a > peak) peak = a;
                sumSq += s * s;
            }
            count += samples;
            rem -= samples * bps;
        }
        if (count == 0) return (null, null);
        double rms = Math.Sqrt(sumSq / count);
        static double? ToDb(double v) => v > 1e-9 ? Math.Round(20.0 * Math.Log10(v), 2) : null;
        return (ToDb(rms), ToDb(peak));
    }

    [McpServerTool(Name = "get_timeline_selection"), ToolSafety(Safety.Read), Description(
        "Read the current Arrangement selection: time-range selection (beats + track ids), selected clip(s), "
        + "loop region, playhead beat, and BPM.")]
    public Task<TimelineSelectionState> GetTimelineSelection() => Read(() =>
    {
        var sel = CurrentSelection();
        return new TimelineSelectionState(
            sel.HasTimeSelection, sel.TimeStartBeat, sel.TimeEndBeat, sel.TimeTrackIds,
            sel.SelectedTrackId, sel.SelectedClipIndex, sel.SelectedClips,
            transport.LoopEnabled, transport.LoopStart, transport.LoopEnd,
            transport.PositionBeats, transport.Bpm);
    });

    [McpServerTool(Name = "focus_range"), ToolSafety(Safety.Read), Description(
        "Scroll and zoom the Arrangement viewport to frame [startBeat, endBeat], optionally selecting trackId, "
        + "moving the playhead to startBeat, and setting the loop region.")]
    public Task<object> FocusRange(double startBeat, double endBeat, int? trackId = null,
        bool seekPlayhead = true, bool setLoop = false) => Read<object>(() =>
    {
        double s = Math.Max(0, startBeat);
        double e = Math.Max(s + 0.25, endBeat);
        if (seekPlayhead) transport.Seek(s);
        if (setLoop) transport.SetLoop(true, s, e);
        timelineSelection?.FocusRange(s, e, trackId);
        return new { startBeat = s, endBeat = e, trackId, seekPlayhead, setLoop };
    });

    [McpServerTool(Name = "listen_range"), ToolSafety(Safety.Read), Description(
        "Offline-render a range (and optionally specific tracks) to an audio file and return its path, duration, "
        + "RMS/peak dBFS, and resolved range/source. If startBeat/lengthBeats are omitted, falls back in order: "
        + "Arrangement time selection → selected clips span → enabled loop region → 4 bars (16 beats) from playhead. "
        + "Does not create undo steps and restores all mute/solo states afterwards. "
        + "path omitted → temp WAV under %TEMP%\\nota_listen. bitDepth = pcm16 | pcm24 | float32, format = wav | flac | mp3.")]
    public async Task<ListenResult> ListenRange(
        double? startBeat = null, double? lengthBeats = null, int[]? trackIds = null,
        bool useSelection = true, bool useSelectedTracks = false, string? path = null,
        string bitDepth = "pcm24", string format = "wav")
    {
        int loading = await WaitForPluginLoadsAsync(() => tracks.WaitForPluginLoads());
        return await Read(() =>
        {
            var sel = CurrentSelection();
            double start, len;
            string source;
            if (startBeat.HasValue || lengthBeats.HasValue)
            {
                source = "explicit";
                double fallbackStart = useSelection && sel.HasTimeSelection ? sel.TimeStartBeat
                    : useSelection && sel.SelectedClips.Length > 0 ? sel.SelectedClips.Min(c => c.StartBeat)
                    : transport.LoopEnabled && transport.LoopEnd > transport.LoopStart ? transport.LoopStart
                    : transport.PositionBeats;
                double fallbackLen = useSelection && sel.HasTimeSelection ? sel.TimeEndBeat - sel.TimeStartBeat
                    : useSelection && sel.SelectedClips.Length > 0 ? sel.SelectedClips.Max(c => c.StartBeat + c.LengthBeats) - fallbackStart
                    : transport.LoopEnabled && transport.LoopEnd > transport.LoopStart ? transport.LoopEnd - transport.LoopStart
                    : 16.0;
                start = Math.Max(0, startBeat ?? fallbackStart);
                len = Math.Max(0.25, lengthBeats ?? fallbackLen);
            }
            else if (useSelection && sel.HasTimeSelection)
            {
                source = "time_selection";
                start = Math.Max(0, sel.TimeStartBeat);
                len = Math.Max(0.25, sel.TimeEndBeat - sel.TimeStartBeat);
            }
            else if (useSelection && sel.SelectedClips.Length > 0)
            {
                source = "selected_clips";
                start = Math.Max(0, sel.SelectedClips.Min(c => c.StartBeat));
                len = Math.Max(0.25, sel.SelectedClips.Max(c => c.StartBeat + c.LengthBeats) - start);
            }
            else if (transport.LoopEnabled && transport.LoopEnd > transport.LoopStart)
            {
                source = "loop";
                start = Math.Max(0, transport.LoopStart);
                len = Math.Max(0.25, transport.LoopEnd - transport.LoopStart);
            }
            else
            {
                source = "playhead";
                start = Math.Max(0, transport.PositionBeats);
                len = 16.0;
            }

            int[] isolated = Array.Empty<int>();
            if (trackIds is { Length: > 0 })
                isolated = trackIds.Where(id => id > 0).Distinct().ToArray();
            else if (useSelectedTracks)
            {
                if (sel.HasTimeSelection && sel.TimeTrackIds.Length > 0)
                    isolated = sel.TimeTrackIds;
                else if (sel.SelectedClips.Length > 0)
                    isolated = sel.SelectedClips.Select(c => c.TrackId).Distinct().ToArray();
                else if (sel.SelectedTrackId > 0)
                    isolated = new[] { sel.SelectedTrackId };
            }

            var fmt = ParseFormat(format);
            string ext = fmt switch { ExportFormat.Flac => ".flac", ExportFormat.Mp3 => ".mp3", _ => ".wav" };
            string outPath = string.IsNullOrWhiteSpace(path)
                ? Path.Combine(Path.GetTempPath(), "nota_listen", $"listen_{DateTime.Now:yyyyMMdd_HHmmss_fff}{ext}")
                : path;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);

            // Snapshot mute/solo for every non-return track when isolating specific tracks.
            var saved = new List<(Track Track, TrackMuteSolo Mix)>();
            if (isolated.Length > 0)
            {
                var all = new List<(Track Track, TrackSnapshot Info)>();
                var byId = new Dictionary<int, TrackSnapshot>();
                for (int i = 0; i < tracks.Count; i++)
                {
                    if (tracks.TryGetSnapshot(i, out var snap) && snap.Kind != TrackKind.Return &&
                        tracks.FindById(snap.Id) is { } tr)
                    {
                        all.Add((tr, snap));
                        byId[snap.Id] = snap;
                    }
                }
                var direct = new HashSet<int>(isolated);
                var keep = new HashSet<int>(direct);
                // If isolating a group track, keep its children unmuted.
                foreach (var (_, info) in all)
                {
                    int g = info.GroupId;
                    while (g > 0 && byId.TryGetValue(g, out var gi))
                    {
                        if (direct.Contains(g)) { keep.Add(info.Id); break; }
                        g = gi.GroupId;
                    }
                }
                // Keep parent groups of any kept track unmuted so group audio reaches master.
                foreach (int id in keep.ToArray())
                {
                    if (!byId.TryGetValue(id, out var info)) continue;
                    int g = info.GroupId;
                    while (g > 0 && byId.TryGetValue(g, out var gi))
                    {
                        keep.Add(g);
                        g = gi.GroupId;
                    }
                }
                foreach (var (tr, info) in all)
                {
                    saved.Add((tr, tr.CaptureMuteSolo()));
                    tr.SetSolo(false);
                    tr.SetMute(!keep.Contains(info.Id));
                }
            }

            var req = BuildRequest(outPath, len, bitDepth, format, 320, start);
            try
            {
                transport.Stop();
                exporter.ExportMaster(req);
            }
            finally
            {
                foreach (var (tr, mix) in saved) tr.ApplyMuteSolo(mix);
            }

            var (rmsDb, peakDb) = req.Format == ExportFormat.Wav ? MeasureWav(outPath) : (null, null);
            double seconds = Math.Round(req.TotalBeats * 60.0 / req.Bpm, 3);
            string note = loading > 0
                ? $"{loading} plug-in(s) were still loading: rendered unprocessed, instruments silent"
                : "";
            return new ListenResult(outPath, req.StartBeats, req.TotalBeats, seconds, req.SampleRate,
                rmsDb, peakDb, isolated, source, note);
        });
    }

    public sealed record WarpMarkerInfo(double SourceFrame, double Beat);
    public sealed record AudioWarpState(
        double StartBeat, bool WarpEnabled, string WarpMode, double WarpBeats,
        double WarpPlayStart, double WarpPlayEnd, double SourceSampleRate,
        WarpMarkerInfo[] Markers);

    private static WarpMode ParseWarpMode(string s) => s.Trim().ToLowerInvariant() switch
    {
        "beats" => WarpMode.Beats,
        "tones" => WarpMode.Tones,
        "texture" => WarpMode.Texture,
        "complexpro" or "complex_pro" or "complex-pro" => WarpMode.ComplexPro,
        "repitch" or "re_pitch" or "re-pitch" => WarpMode.RePitch,
        _ => WarpMode.Complex,
    };

    [McpServerTool(Name = "get_audio_clip_warp"), ToolSafety(Safety.Read), Description(
        "Read an audio clip's warp state, mode, playStart/playEnd trim window, source sample rate, and warp markers.")]
    public Task<AudioWarpState> GetAudioClipWarp(int trackId, int clipIndex) => Read(() =>
    {
        var clips = tracks.FindById(trackId)?.Clips ?? throw new ArgumentException($"No track {trackId}.");
        if (!clips.TryGetAudioClipInfo(clipIndex, out var info))
            throw new ArgumentException($"No audio clip {clipIndex} on track {trackId}.");
        clips.ReadAudioMono(clipIndex, null, out double sr);
        var (src, beats) = clips.GetWarpMarkers(clipIndex);
        var markers = new WarpMarkerInfo[src.Length];
        for (int i = 0; i < src.Length; i++) markers[i] = new WarpMarkerInfo(src[i], beats[i]);
        return new AudioWarpState(info.StartBeat, info.WarpEnabled, info.WarpMode.ToString(),
            info.WarpBeats, info.WarpPlayStart, info.WarpPlayEnd, sr, markers);
    });

    [McpServerTool(Name = "set_audio_clip_warp"), ToolSafety(Safety.Change), Description(
        "Enable/configure warp and replace warp markers on an audio clip (one undo step). "
        + "mode = beats | tones | texture | complex | complex_pro | repitch. "
        + "sourceFrames and beats must have equal length >= 2. playStartBeat / playEndBeat optionally trim the warped window.")]
    public Task<AudioWarpState> SetAudioClipWarp(
        int trackId, int clipIndex, double[]? sourceFrames = null, double[]? beats = null,
        bool enabled = true, string mode = "complex",
        double? playStartBeat = null, double? playEndBeat = null) => Mutate(() =>
    {
        var clips = tracks.FindById(trackId)?.Clips ?? throw new ArgumentException($"No track {trackId}.");
        if (!clips.TryGetAudioClipInfo(clipIndex, out _))
            throw new ArgumentException($"No audio clip {clipIndex} on track {trackId}.");
        history.BeginGroup();
        try
        {
            clips.SetWarp(clipIndex, enabled, ParseWarpMode(mode));
            if (sourceFrames is not null || beats is not null)
            {
                if (sourceFrames is null || beats is null || sourceFrames.Length != beats.Length || sourceFrames.Length < 2)
                    throw new ArgumentException("sourceFrames and beats must both be provided with equal length >= 2.");
                clips.SetWarpMarkers(clipIndex, sourceFrames, beats);
            }
            if (playStartBeat.HasValue || playEndBeat.HasValue)
            {
                clips.TryGetAudioClipInfo(clipIndex, out var cur);
                double ps = playStartBeat ?? cur.WarpPlayStart;
                double pe = playEndBeat ?? (cur.WarpPlayEnd > ps ? cur.WarpPlayEnd : cur.WarpBeats);
                clips.SetWarpTrim(clipIndex, ps, pe);
            }
        }
        finally { history.EndGroup(); }
        clips.TryGetAudioClipInfo(clipIndex, out var info);
        clips.ReadAudioMono(clipIndex, null, out double sr);
        var (src, bts) = clips.GetWarpMarkers(clipIndex);
        var markers = new WarpMarkerInfo[src.Length];
        for (int i = 0; i < src.Length; i++) markers[i] = new WarpMarkerInfo(src[i], bts[i]);
        return new AudioWarpState(info.StartBeat, info.WarpEnabled, info.WarpMode.ToString(),
            info.WarpBeats, info.WarpPlayStart, info.WarpPlayEnd, sr, markers);
    });

    [McpServerTool(Name = "add_audio_file"), ToolSafety(Safety.Change), Description(
        "Import an audio file (WAV/FLAC/MP3) onto an audio track at startBeat (default 0). "
        + "Returns the new clip index (or -1 on failure).")]
    public Task<int> AddAudioFile(int trackId, string path, double startBeat = 0, float gain = 1f) => Mutate(() =>
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Audio file not found: {path}", path);
        var clips = tracks.FindById(trackId)?.Clips ?? throw new ArgumentException($"No track {trackId}.");
        return clips.AddAudio(path, Math.Max(0, startBeat), 0, 0, Math.Clamp(gain, 0f, 4f));
    });
    private static WavBitDepth ParseDepth(string s) => s.ToLowerInvariant() switch
    {
        "pcm16" or "16" => WavBitDepth.Pcm16,
        "pcm24" or "24" => WavBitDepth.Pcm24,
        _ => WavBitDepth.Float32,
    };

    private static ExportFormat ParseFormat(string s) => s.ToLowerInvariant() switch
    {
        "flac" => ExportFormat.Flac,
        "mp3" => ExportFormat.Mp3,
        _ => ExportFormat.Wav,
    };

    private static readonly int[] ValidBitrates = { 128, 192, 256, 320 };

    private ExportRequest BuildRequest(string path, double totalBeats, string bitDepth,
                                       string format, int bitrateKbps, double startBeat)
    {
        int sr = (int)Math.Round(audio.SampleRate);
        if (sr <= 0) sr = 48000;   // engine hasn't negotiated a device rate yet — pick a sane default
        var fmt = ParseFormat(format);

        // MP3 carries 44.1/48 kHz only (MPEG-1); clamp an unusual device rate (the
        // tool result says so) rather than silently writing a wrong-rate file.
        if (fmt == ExportFormat.Mp3 && sr != 44100 && sr != 48000) sr = 48000;

        // float32 has no FLAC target; float requests fall back to pcm24, matching
        // the dialog's FLAC depth list.
        var depth = ParseDepth(bitDepth);
        if (fmt == ExportFormat.Flac && depth == WavBitDepth.Float32) depth = WavBitDepth.Pcm24;

        int kbps = ValidBitrates.Contains(bitrateKbps) ? bitrateKbps : 320;
        double bpm = transport.Bpm;
        return new ExportRequest(path, Math.Max(0.25, totalBeats), bpm > 0 ? bpm : 120, sr, depth,
            RestoreLoop: transport.LoopEnabled, RestoreMetronome: false,
            Format: fmt, Mp3BitrateKbps: kbps, StartBeats: Math.Max(0, startBeat));
    }

    [McpServerTool(Name = "export_master"), ToolSafety(Safety.Destroy), Description(
        "Render the master bus offline to an audio file. path = output file, totalBeats = how many beats to render, "
        + "startBeat = where the render starts (default 0), "
        + "bitDepth = pcm16 | pcm24 | float32 (wav/flac), format = wav | flac | mp3 (default wav), "
        + "bitrateKbps = 128 | 192 | 256 | 320 (mp3 only, default 320). Stops playback first. Returns the output path.")]
    public async Task<string> ExportMaster(string path, double totalBeats, string bitDepth = "float32",
                                           string format = "wav", int bitrateKbps = 320, double startBeat = 0)
    {
        // The render holds the UI thread, where plug-ins attach: let those still loading land first.
        int loading = await WaitForPluginLoadsAsync(() => tracks.WaitForPluginLoads());
        return await Mutate(() =>
        {
            transport.Stop();
            var req = BuildRequest(path, totalBeats, bitDepth, format, bitrateKbps, startBeat);
            exporter.ExportMaster(req);
            string note = req.Format == ExportFormat.Wav ? "" : $" ({format.ToLowerInvariant()})";
            if (req.Format == ExportFormat.Mp3 && (int)Math.Round(audio.SampleRate) > 48000)
                note += " [rate capped at 48 kHz]";
            if (loading > 0)
                note += $" [{loading} plug-in(s) were still loading: rendered unprocessed, instruments silent]";
            return path + note;
        });
    }

    [McpServerTool(Name = "export_stems"), ToolSafety(Safety.Destroy), Description(
        "Render one file per non-return track (stems) into the given folder. folder = output directory, "
        + "totalBeats = how many beats to render, startBeat = where the render starts (default 0), bitDepth = pcm16 | pcm24 | float32 (wav/flac), "
        + "format = wav | flac | mp3 (default wav), bitrateKbps = 128 | 192 | 256 | 320 (mp3 only, default 320). "
        + "Returns the number of stems written.")]
    public async Task<int> ExportStems(string folder, double totalBeats, string bitDepth = "float32",
                                       string format = "wav", int bitrateKbps = 320, double startBeat = 0)
    {
        await WaitForPluginLoadsAsync(() => tracks.WaitForPluginLoads());   // as export_master: plug-ins can't attach during the render
        return await Mutate(() =>
        {
            transport.Stop();
            return exporter.ExportStems(BuildRequest(folder, totalBeats, bitDepth, format, bitrateKbps, startBeat));
        });
    }
}
