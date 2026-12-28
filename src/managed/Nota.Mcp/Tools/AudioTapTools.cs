// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Nota.Application;
using Nota.Engine;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class AudioTapTools(AudioIo audio, TrackCollection tracks, EngineDiagnostics diagnostics, EditHistory history,
    IEngineDispatch dispatch, IArrangementRefresh refresh)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    private static readonly string[] Stages = ["pre_fx", "post_fx", "post_fader", "before_insert", "after_insert", "sidechain"];
    public sealed record Tap(int TrackId, string Stage = "post_fader", int DeviceIndex = -1);
    public sealed record Status(bool Enabled, bool Recording, double SampleRate, int CapacityFrames, long FramesWritten,
        double AvailableSeconds, bool RateChanged, bool Profile, Tap[] Taps);
    public sealed record Clip(string Path, int SampleRate, int Frames, long FirstFrame, double FirstBeat, double LastBeat, Tap Source);
    public sealed record Insert(int Index, string Name, bool Bypassed, int? LatencySamples);
    public sealed record TrackDelay(int TrackId, string Name, double MidiOffsetMs, CompensationInfo? Pdc, Insert[] Inserts);
    public sealed record DelayMap(double SampleRate, string Backend, int InputFrames, int OutputFrames, int BufferFrames, TrackDelay[] Tracks);
    public sealed record DeviceLoad(int Index, string Name, BlockCost? Cost);
    public sealed record ChainLoad(int TrackId, string Name, BlockCost? Dsp, DeviceLoad[] Devices);
    public sealed record LoadReport(float DspLoad, int Xruns, RenderProfile? Profile, ChainLoad[] Tracks,
        PlaybackReport? Playback);

    private IEnumerable<Track> AllTracks()
    {
        for (int i = 0; i < tracks.Count; ++i)
            if (tracks.At(i) is { } t) yield return t;
        yield return tracks.Master;
    }

    private static Tap Describe(AudioProbeSource t) => new(t.TrackId, Stages[(int)t.Stage], t.DeviceIndex);

    private AudioProbeSource Source(Tap tap)
    {
        int stage = Array.IndexOf(Stages, tap.Stage);
        if (stage < 0) throw new ArgumentException("Choose pre_fx, post_fx, post_fader, before_insert or after_insert.");
        var t = tap.TrackId == tracks.Master.Id ? tracks.Master : tracks.FindById(tap.TrackId);
        if (t is null || (stage < 3 ? tap.DeviceIndex != -1 : tap.DeviceIndex < 0 || tap.DeviceIndex >= t.Devices.AudioEffectCount))
            throw new ArgumentException("Check track and insert index.");
        return new(t.Id, (AudioProbeStage)stage, tap.DeviceIndex);
    }

    private Status DescribeState()
    {
        var s = audio.ProbeState();
        return new(s != null, s is { CapacityFrames: > 0, RateChanged: false } && audio.IsRunning,
            s?.SampleRate ?? audio.SampleRate, s?.CapacityFrames ?? 0, s?.FramesWritten ?? 0,
            s == null ? 0 : Math.Min(s.FramesWritten, s.CapacityFrames) / s.SampleRate,
            s?.RateChanged ?? false, s?.Profile ?? false, s?.Sources.Select(Describe).ToArray() ?? []);
    }

    [McpServerTool(Name = "configure_audio_tap"), ToolSafety(Safety.Change), Description(
        "Opt into RAM-only monitoring of Nota device output, including stopped transport, never offline bounces. "
        + "Replaces prior buffer. Up to 4 taps, 1..120 seconds, 256 MiB budget. Omit taps for Master post_fader. "
        + "Tap fields: trackId, stage (pre_fx/post_fx/post_fader/before_insert/after_insert/sidechain), deviceIndex for inserts only. "
        + "profile=true measures DSP per device. Use taps=[] for profiling without audio. Set enabled=false to release. "
        + "Reconfigure after routing, insert or sample rate changes. Tracks on taps run live, not via hybrid lookahead.")]
    public Task<Status> ConfigureAudioTap(bool enabled, Tap[]? taps = null, double seconds = 30, bool profile = false)
        => Read(() =>
        {
            AudioProbeSource[] sources = !enabled ? [] : (taps ?? [new Tap(tracks.Master.Id)]).Select(Source).ToArray();
            if (enabled && sources.Length == 0 && !profile) throw new ArgumentException("Select taps or enable profile.");
            audio.ConfigureProbe(sources, seconds, enabled && profile);
            return DescribeState();
        });

    [McpServerTool(Name = "get_audio_tap"), ToolSafety(Safety.Read), Description(
        "Audio buffer configuration, captured frames since enabling and available seconds. Tap indices start at zero.")]
    public Task<Status> GetAudioTap() => Read(DescribeState);

    [McpServerTool(Name = "capture_audio_tap"), ToolSafety(Safety.Change), Description(
        "Write the most recent seconds of one enabled tap to a new float32 stereo WAV (default temporary folder). "
        + "First/last beats follow the processing playhead, which can stop, seek and loop. No transport edits.")]
    public async Task<Clip> CaptureAudioTap(int tapIndex = 0, double seconds = 10, string? path = null)
    {
        string file = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(Path.GetTempPath(), "nota_listen", $"tap-{Guid.NewGuid():N}.wav")
            : Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(file), ".wav", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Specify a new WAV file.");
        var capture = await Read(() => audio.CaptureProbe(tapIndex, seconds)).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return WriteCapture(file, capture);
    }

    internal static Clip WriteCapture(string file, AudioProbeCapture capture)
    {
        // No file work on the audio thread or the dispatcher. Preserve pre-limiter peaks.
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        int bytes = checked(capture.Stereo.Length * sizeof(float));
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)3);
        writer.Write((short)2);
        writer.Write(capture.SampleRate);
        writer.Write(capture.SampleRate * 8);
        writer.Write((short)8);
        writer.Write((short)32);
        writer.Write("data"u8);
        writer.Write(bytes);
        if (BitConverter.IsLittleEndian) writer.Write(MemoryMarshal.AsBytes(capture.Stereo.AsSpan()));
        else foreach (float f in capture.Stereo) writer.Write(f);
        return new(file, capture.SampleRate, capture.Stereo.Length / 2, capture.FirstFrame,
            capture.FirstBeat, capture.LastBeat, Describe(capture.Source));
    }

    private static IEnumerable<int> Devices(Track t)
    {
        if (t.Devices.HasInstrument) yield return -1;
        for (int i = 0; i < t.Devices.AudioEffectCount; ++i) yield return i;
    }

    [McpServerTool(Name = "get_latency_map"), ToolSafety(Safety.Read), Description(
        "Prepared delay compensation in samples. PlanState: 0 flat, 1 main routing DAG, -1 invalid. "
        + "AppliedSamples aligns the source at the node, Routes lists additional delays per outgoing edge. "
        + "OutputSamples is cumulative to the node, including incoming paths. Device index -1 is the instrument. "
        + "Hardware input/output latency and intentional MIDI offsets are separate.")]
    public Task<DelayMap> GetLatencyMap() => Read(() => new DelayMap(audio.SampleRate, audio.ActiveBackend.ToString(),
        audio.InputLatencyFrames, audio.OutputLatencyFrames, audio.NegotiatedBufferFrames,
        AllTracks().Select(t => new TrackDelay(t.Id, t.Name, t.GetMidiOffsetMs(), audio.Compensation(t.Id),
            Devices(t).Select(i => new Insert(i, t.Devices.GetAudioEffectName(i),
                t.Devices.IsAudioEffectBypassed(i), audio.DeviceLatencySamples(t.Id, i))).ToArray())).ToArray()));

    [McpServerTool(Name = "get_render_profile"), ToolSafety(Safety.Read), Description(
        "Live callback DSP load, xrun count and, after configure_audio_tap(profile=true), peak/last/cumulative "
        + "wall times in microseconds per block. Chain cost sums source (-1) and top-level inserts. Racks include "
        + "their children. Excludes lookahead worker, mixing and routing. Last 32 xrun count changes at callback boundaries. "
        + "Playback reports device block deadlines, actual pool workers excluding the caller, mode switches "
        + "and the last 16 late blocks even without a probe. Counters accumulate since engine creation.")]
    public Task<LoadReport> GetRenderProfile() => Read(() => new LoadReport(diagnostics.CpuLoad, diagnostics.XrunCount,
        audio.Profile(), AllTracks().Select(t => new ChainLoad(t.Id, t.Name, audio.MeasuredCost(t.Id, -2),
            Devices(t).Select(i => new DeviceLoad(i, t.Devices.GetAudioEffectName(i),
                audio.MeasuredCost(t.Id, i))).ToArray())).ToArray(), audio.PlaybackStatistics()));
}
