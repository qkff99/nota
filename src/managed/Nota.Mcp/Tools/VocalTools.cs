// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Engine;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class VocalTools(TrackCollection tracks, Transport transport, Recorder recorder, AudioIo audio,
    EditHistory history, IEngineDispatch dispatch, IArrangementRefresh refresh, IStudioAccess desktop)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    private readonly IEngineDispatch _ui = dispatch;

    public sealed record VocalClip(int ClipIndex, int TakeId, long SampleId, bool Active, double StartBeat,
        double LengthBeats, float Gain, ClipAdsrSettings Adsr);
    public sealed record TakeList(int TrackId, ulong EditCount, TakeInfo[] Takes, VocalClip[] Comp);
    public sealed record TakeFile(string Path, int TrackId, int TakeId, double StartBeat, double EndBeat,
        int Channels, int SampleRate, int Frames);
    public sealed record RecordingState(bool Recording, bool Playing, int[] ArmedTrackIds, int[] RecordingTrackIds,
        double PlayheadBeat, double CountInRemaining, bool LoopEnabled, double LoopStart, double LoopEnd,
        string LastStartStatus);

    private Track AudioTrack(int trackId)
    {
        if (tracks.FindById(trackId) is not { } track || !track.TryGetSnapshot(out var t) || t.Kind != TrackKind.Audio)
            throw new ArgumentException($"No audio track {trackId}.");
        return track;
    }

    private static TakeInfo[] Takes(Track track)
    {
        var takes = new TakeInfo[track.TakeCount];
        for (int i = 0; i < takes.Length; i++)
            if (!track.TryGetTakeInfo(i, out takes[i])) throw new InvalidOperationException("Take unavailable.");
        return takes;
    }

    private static VocalClip Clip(Track track, int index)
    {
        var clips = track.Clips;
        if (index < 0 || !clips.TryGetSnapshot(index, out var c) || !clips.TryGetAudioClipInfo(index, out var a))
            throw new ArgumentException($"No Arrangement audio clip {index}.");
        return new(index, track.GetClipTakeId(index), a.SampleId, c.IsActive, c.StartBeat, c.LengthBeats, a.Gain,
            clips.GetAdsr(index));
    }

    private TakeList Snapshot(Track track)
    {
        if (!track.TryGetSnapshot(out var t)) throw new InvalidOperationException("Track unavailable.");
        return new(track.Id, history.EditCount, Takes(track),
            Enumerable.Range(0, t.ClipCount).Select(i => Clip(track, i)).ToArray());
    }

    [McpServerTool(Name = "list_vocal_takes"), ToolSafety(Safety.Read), Description(
        "Recorded passes and the Arrangement clips playing their comp. Take ids are not take numbers. "
        + "Read editCount before changing a comp. Clip gain is linear. Beat positions are absolute.")]
    public Task<TakeList> ListVocalTakes(int trackId) => Read(() => Snapshot(AudioTrack(trackId)));

    private static (TakeInfo Take, double Start, double End) Range(Track track, int takeId, double? start, double? end)
    {
        var take = Takes(track).FirstOrDefault(t => t.Id == takeId);
        if (take.LengthFrames <= 0) throw new ArgumentException($"Missing or empty take {takeId}.");
        double lo = take.StartBeat, hi = lo + take.LengthBeats;
        double a = start ?? lo, b = end ?? hi;
        if (!double.IsFinite(a) || !double.IsFinite(b) || a < lo - .0001 || b > hi + .0001 || b <= a)
            throw new ArgumentException($"Choose a non-empty region inside {lo}..{hi} beats.");
        return (take, Math.Max(lo, a), Math.Min(hi, b));
    }

    [McpServerTool(Name = "listen_take_range"), ToolSafety(Safety.Read), Description(
        "Export an existing take or phrase as a dry temporary float WAV, without changing comp, transport or mute. "
        + "Absolute beat bounds default to the whole pass. No playback or microphone access.")]
    public async Task<TakeFile> ListenTakeRange(int trackId, int takeId, double? startBeat = null, double? endBeat = null)
    {
        var result = await Read(() =>
        {
            if (recorder.IsRecording) throw new InvalidOperationException("Finish recording before exporting.");
            var (t, a, b) = Range(AudioTrack(trackId), takeId, startBeat, endBeat);
            if (!audio.TryGetSampleInfo(t.SampleId, out var si) || si.Channels <= 0 || si.SampleRate <= 0)
                throw new InvalidOperationException("Take sample unavailable.");
            long Frame(double beat) => (long)Math.Round(t.SourceOffsetFrames +
                (transport.BeatToSeconds(beat) - transport.BeatToSeconds(t.StartBeat)) * si.SampleRate);
            long start = Frame(a), stop = Math.Min(si.Frames, Frame(b));
            if (start < 0 || stop <= start || stop > t.SourceOffsetFrames + t.LengthFrames + 1)
                throw new ArgumentException("Empty region or inconsistent take timing.");
            var data = audio.ReadSample(t.SampleId);
            if (data.LongLength < stop * si.Channels) throw new InvalidOperationException("Take sample truncated.");
            var frames = data.AsSpan(checked((int)(start * si.Channels)), checked((int)((stop - start) * si.Channels))).ToArray();
            return (frames, si.Channels, rate: (int)Math.Round(si.SampleRate), a, b);
        });
        string path = await Task.Run(() => desktop.WriteTake(result.frames, result.rate, result.Channels), AssistantToken);
        return new(path, trackId, takeId, result.a, result.b, result.Channels, result.rate, result.frames.Length / result.Channels);
    }

    private Track ForEdit(int trackId, ulong expectedEditCount)
    {
        if (history.EditCount != expectedEditCount) throw new InvalidOperationException("Project edited. Read list_vocal_takes again.");
        if (recorder.IsRecording || transport.IsPlaying || transport.CountInBeats > 0)
            throw new InvalidOperationException("Stop playback and recording before editing a take.");
        return AudioTrack(trackId);
    }

    [McpServerTool(Name = "comp_take_range"), ToolSafety(Safety.Destroy), Description(
        "Replace the played comp over this absolute beat range with one recorded take. Retains the take lanes. "
        + "Requires editCount from list_vocal_takes. Omit bounds to use the whole take.")]
    public Task<TakeList> CompTakeRange(int trackId, int takeId, ulong expectedEditCount,
        double? startBeat = null, double? endBeat = null) => Mutate(() =>
    {
        var track = ForEdit(trackId, expectedEditCount);
        var (_, a, b) = Range(track, takeId, startBeat, endBeat);
        if (!track.CompTake(takeId, a, b)) throw new InvalidOperationException("Comp rejected.");
        desktop.RefreshAudioEditor(trackId, true);
        return Snapshot(track);
    });

    [McpServerTool(Name = "set_vocal_envelope"), ToolSafety(Safety.Change), Description(
        "Set absolute clip gain in dB (0 = unity) and/or fades in beats, preserving unspecified envelope controls. "
        + "Use editCount from list_vocal_takes.")]
    public Task<VocalClip> SetVocalEnvelope(int trackId, int clipIndex, ulong expectedEditCount,
        double? gainDb = null, double? fadeInBeats = null, double? fadeOutBeats = null) => Mutate(() =>
    {
        var track = ForEdit(trackId, expectedEditCount);
        var c = Clip(track, clipIndex);
        double a = fadeInBeats ?? c.Adsr.AttackBeats, r = fadeOutBeats ?? c.Adsr.ReleaseBeats;
        if (!double.IsFinite(a + r) || a < 0 || r < 0 || (fadeInBeats.HasValue || fadeOutBeats.HasValue)
            && a + c.Adsr.DecayBeats + r > c.LengthBeats + 1e-8)
            throw new ArgumentException("The fades must fit the clip and its decay stage.");
        if (gainDb is { } db)
        {
            if (!double.IsFinite(db) || db < -120 || db > 12.04) throw new ArgumentOutOfRangeException(nameof(gainDb));
            track.Clips.SetGain(clipIndex, (float)Math.Pow(10, db / 20));
        }
        if (fadeInBeats.HasValue || fadeOutBeats.HasValue)
            track.Clips.SetAdsr(clipIndex, c.Adsr with { AttackBeats = a, ReleaseBeats = r });
        desktop.RefreshAudioEditor(trackId, false);
        return Clip(track, clipIndex);
    });

    [McpServerTool(Name = "crossfade_vocal_clips"), ToolSafety(Safety.Change), Description(
        "Crossfade two active clips on a track across their actual shared overlap. For touching clips supply "
        + "extendBeats to extend the outgoing tail from available dry source audio, leaving both starts fixed. "
        + "Requires editCount from list_vocal_takes. Linear by default, positive curve up to 1 bows outward.")]
    public Task<VocalClip[]> CrossfadeVocalClips(int trackId, int leftClipIndex, int rightClipIndex, ulong expectedEditCount,
        double extendBeats = 0, float curve = 0) => Mutate<VocalClip[]>(() =>
    {
        var track = ForEdit(trackId, expectedEditCount);
        var l = Clip(track, leftClipIndex);
        var r = Clip(track, rightClipIndex);
        double span = l.StartBeat + l.LengthBeats - r.StartBeat;
        if (!l.Active || !r.Active || l.StartBeat >= r.StartBeat || !float.IsFinite(curve) || curve is < 0 or > 1
            || !double.IsFinite(extendBeats) || extendBeats < 0)
            throw new ArgumentException("Check clip order, active state, extension and curve.");
        if (extendBeats > 0)
        {
            if (Math.Abs(span) > .0001 || !track.Clips.TryGetAudioClipInfo(leftClipIndex, out var source)
                || source.WarpEnabled || source.Reversed || source.PitchSemitones != 0
                || track.Clips.GetArrangementLoop(leftClipIndex) is not null
                || !audio.TryGetSampleInfo(source.SampleId, out var si) || si.SampleRate <= 0)
                throw new ArgumentException("Extension requires touching clips and an unwarped forward left source.");
            double seconds = transport.BeatToSeconds(r.StartBeat + extendBeats) - transport.BeatToSeconds(l.StartBeat);
            long frames = (long)Math.Round(seconds * si.SampleRate);
            if (frames <= source.LengthFrames || source.LengthFrames <= 0 || source.SourceOffsetFrames + frames > si.Frames)
                throw new ArgumentException("Insufficient tail in the outgoing source.");
            span = transport.SecondsToBeat(transport.BeatToSeconds(l.StartBeat) + frames / si.SampleRate) - r.StartBeat;
        }
        if (span <= 0 || r.LengthBeats <= span || l.Adsr.AttackBeats + l.Adsr.DecayBeats > r.StartBeat - l.StartBeat
            || span + r.Adsr.DecayBeats + r.Adsr.ReleaseBeats > r.LengthBeats)
            throw new ArgumentException("Choose a partial overlap that fits both envelopes.");
        if (extendBeats > 0)
            track.Clips.Trim(leftClipIndex, l.StartBeat, r.StartBeat + span - l.StartBeat);
        track.Clips.SetAdsr(leftClipIndex, l.Adsr with { ReleaseBeats = span, ReleaseCurve = -curve });
        track.Clips.SetAdsr(rightClipIndex, r.Adsr with { AttackBeats = span, AttackCurve = curve });
        desktop.RefreshAudioEditor(trackId, false);
        return [Clip(track, leftClipIndex), Clip(track, rightClipIndex)];
    });

    private RecordingState Recording()
    {
        var armed = new List<int>();
        for (int i = 0; i < tracks.Count; i++)
            if (tracks.TryGetSnapshot(i, out var t) && t.IsArmed) armed.Add(t.Id);
        return new(recorder.IsRecording, transport.IsPlaying, armed.ToArray(), recorder.GetRecordingTrackIds(),
            transport.PositionBeats, transport.CountInBeats, transport.LoopEnabled, transport.LoopStart,
            transport.LoopEnd, recorder.StartStatus.ToString());
    }

    [McpServerTool(Name = "get_recording_state"), ToolSafety(Safety.Read), Description(
        "Read recording / count-in, armed and recording tracks and loop bounds without starting anything.")]
    public Task<RecordingState> GetRecordingState() => Read(Recording);

    [McpServerTool(Name = "start_vocal_take"), ToolSafety(Safety.Destroy), Description(
        "Only on an explicit record request with confirmRecording=true. Start recording to the single, already "
        + "armed audio track using its current input. From stop supply punchInBeat and punchOutBeat together for "
        + "native loop punch (repeats passes until stopped). Without bounds uses the current transport and loop.")]
    public async Task<RecordingState> StartVocalTake(int trackId, bool confirmRecording = false,
        double? punchInBeat = null, double? punchOutBeat = null)
    {
        if (!confirmRecording) throw new InvalidOperationException("Explicit recording authorization required.");
        RecordingState Ready()
        {
            AudioTrack(trackId);
            var state = Recording();
            if (state.Recording || state.CountInRemaining > 0 || state.ArmedTrackIds.Length != 1
                || state.ArmedTrackIds[0] != trackId)
                throw new InvalidOperationException("Arm just the requested audio track and finish any current take first.");
            if (!audio.IsRunning) throw new InvalidOperationException("Start the audio backend first.");
            return state;
        }
        RecordingState Start()
        {
            desktop.Record(true);
            if (!recorder.IsRecording) throw new InvalidOperationException($"Recording failed: {recorder.StartStatus}.");
            return Recording();
        }
        if (punchInBeat is null && punchOutBeat is null)
            return await Read(() => { Ready(); return Start(); });
        if (punchInBeat is not { } a || punchOutBeat is not { } b || a < 0 || !double.IsFinite(a + b) || b <= a)
            throw new ArgumentException("Loop punch needs two increasing nonnegative beat positions.");

        var (generation, before) = await Read(() =>
        {
            var previous = Ready();
            double frames = (transport.BeatToSeconds(b) - transport.BeatToSeconds(a)) * audio.SampleRate;
            if (previous.Playing || !double.IsFinite(frames) || frames < 1 || frames > int.MaxValue / 2)
                throw new ArgumentException("Stop playback and choose a valid loop punch range.");
            transport.SetLoop(true, a, b);
            transport.Seek(a);
            return (tracks.ProjectGeneration, previous);
        });

        // Seek reaches the transport at an audio block boundary. Starting in the
        // same dispatch would let the recorder read the old playhead.
        bool StillCued() => tracks.ProjectGeneration == generation && !recorder.IsRecording && !transport.IsPlaying
            && transport.CountInBeats <= 0 && transport.LoopEnabled && transport.LoopStart == a && transport.LoopEnd == b;
        try
        {
            long until = Environment.TickCount64 + 1500;
            do
            {
                var result = await Read<RecordingState?>(() =>
                {
                    if (!StillCued()) throw new InvalidOperationException("Project or transport changed while cueing.");
                    if (Math.Abs(transport.PositionBeats - a) > .0001) return null;
                    Ready();
                    return Start();
                });
                if (result is not null) return result;
                await Task.Delay(12, AssistantToken);
            } while (Environment.TickCount64 < until);
            throw new InvalidOperationException("Punch position did not reach the engine. Recording not started.");
        }
        catch
        {
            await _ui.InvokeAsync(() =>
            {
                if (!StillCued()) return;
                transport.SetLoop(before.LoopEnabled, before.LoopStart, before.LoopEnd);
                if (Math.Abs(transport.PositionBeats - a) <= .0001) transport.Seek(before.PlayheadBeat);
            });
            throw;
        }
    }

    [McpServerTool(Name = "stop_vocal_take"), ToolSafety(Safety.Change), Description(
        "Finish an active single-track audio take and commit it. The loop stays as configured. "
        + "Set stopTransport=true to stop playback too.")]
    public Task<RecordingState> StopVocalTake(int trackId, bool stopTransport = false) => Read(() =>
    {
        AudioTrack(trackId);
        var before = Recording();
        if (!before.Recording || before.RecordingTrackIds.Length != 1 || before.RecordingTrackIds[0] != trackId)
            throw new InvalidOperationException("No matching single-track audio take is running.");
        desktop.Record(false);
        if (stopTransport && transport.IsPlaying) transport.Stop();
        return Recording();
    });
}
