// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using Nota.Engine.Interop;

namespace Nota.Engine;

public enum AudioProbeStage { PreFx, PostFx, PostFader, BeforeInsert, AfterInsert, KeyInput }
public sealed record AudioProbeSource(int TrackId, AudioProbeStage Stage, int DeviceIndex = -1);
public sealed record AudioProbeState(int CapacityFrames, double SampleRate, long FramesWritten,
    bool RateChanged, bool Profile, AudioProbeSource[] Sources);
public sealed record AudioProbeCapture(AudioProbeSource Source, long FirstFrame, double FirstBeat, double LastBeat,
    int SampleRate, float[] Stereo);
public sealed record BlockCost(double LastUs, double PeakUs, double TotalUs, long Blocks);
public sealed record DetectedDrop(int XrunCount, double Beat, long Frame);
public sealed record RenderProfile(BlockCost Callback, double LastBudgetUs, DetectedDrop[] RecentXruns);
public sealed record PlaybackBlock(long Block, double EndBeat, double ElapsedUs, double BudgetUs,
    int WorkersUsed, int WorkersAvailable, bool Parallel, bool PersistentActive);
public sealed record PlaybackReport(bool PersistentEnabled, long Blocks, long ModeSwitches, long OverBudget,
    double PeakUs, PlaybackBlock Last, PlaybackBlock[] RecentOverBudget);
public sealed record CompensationRoute(int TargetTrackId, int SendBus, int DelaySamples);
public sealed record CompensationInfo(int SourceSamples, int ChainSamples, int AlignedInputSamples,
    int OutputSamples, int AppliedSamples, int MasterInputSamples, int PlanState, CompensationRoute[] Routes);

public sealed partial class AudioIo
{
    /// <summary>Start a new rolling recorder. No sources and no profile releases the recorder.</summary>
    public unsafe void ConfigureProbe(AudioProbeSource[] sources, double seconds, bool profile, bool offline = false)
    {
        if (sources.Length > (offline ? 16 : 4)) throw new ArgumentOutOfRangeException(nameof(sources));
        Span<int> triples = stackalloc int[48];
        for (int i = 0; i < sources.Length; ++i)
        {
            triples[3*i] = sources[i].TrackId;
            triples[3*i+1] = (int)sources[i].Stage;
            triples[3*i+2] = sources[i].DeviceIndex;
        }
        fixed (int* p = triples)
            if (NativeMethods.ProbeConfigure(_engine.Handle, p, sources.Length, seconds, (profile ? 1 : 0) | (offline ? 2 : 0)) == 0)
                throw new InvalidOperationException("Check tap tracks, device indices, 1..120 seconds, and 256 MiB budget.");
    }

    private unsafe double[]? Row(int kind, int track = -1, int index = -1)
    {
        double[] row = new double[8];
        fixed (double* p = row)
            return NativeMethods.ProbeRow(_engine.Handle, kind, track, index, p) != 0 ? row : null;
    }

    // Device lifetime counters are independent of ASIO's xrun notifications and the optional recorder.
    public PlaybackReport? PlaybackStatistics()
    {
        static PlaybackBlock Block(double[] r) => new((long)r[0], r[1], r[2], r[3],
            (int)r[4], (int)r[5], r[6] != 0, r[7] != 0);
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            if (Row(9) is not { } totals || Row(8) is not { } last || totals[0] != last[0]) continue;
            List<PlaybackBlock> late = [];
            for (int i = 0; i < Math.Min(16, totals[2]); ++i)
                if (Row(10, index: i) is { } r && r[0] <= last[0]) late.Add(Block(r));
            late.Sort((a, b) => b.Block.CompareTo(a.Block));
            return new(totals[4] != 0, (long)totals[0], (long)totals[1], (long)totals[2],
                totals[3], Block(last), late.ToArray());
        }
        return null;
    }

    public AudioProbeState? ProbeState()
    {
        if (Row(0) is not { } status) return null;
        var taps = new AudioProbeSource[(int)status[0]];
        for (int i = 0; i < taps.Length; i++)
        {
            var r = Row(1, index:i) ?? throw new InvalidOperationException("Tap changed.");
            taps[i] = new((int)r[0], (AudioProbeStage)(int)r[1], (int)r[2]);
        }
        return new((int)status[1], status[2], (long)status[3], status[4]!=0, status[5]!=0, taps);
    }

    public unsafe AudioProbeCapture CaptureProbe(int tapIndex, double seconds)
    {
        var state = ProbeState() ?? throw new InvalidOperationException("Audio capture is off.");
        if (state.RateChanged) throw new InvalidOperationException("Sample rate changed, reconfigure capture.");
        if (tapIndex < 0 || tapIndex >= state.Sources.Length || !double.IsFinite(seconds) || seconds <= 0 ||
            seconds > 120 || seconds * state.SampleRate > state.CapacityFrames + .5)
            throw new ArgumentException("Choose a configured tap index and a duration within the buffer.");
        int n = (int)Math.Round(seconds * state.SampleRate);
        if (n <= 0 || n > state.FramesWritten)
            throw new InvalidOperationException("Not enough device frames captured yet.");
        var samples = new float[2*n];
        double* stamps = stackalloc double[4];
        fixed (float* data = samples)
            if (NativeMethods.ProbeRead(_engine.Handle, tapIndex, data, n, stamps) != n)
                throw new InvalidOperationException("Buffer overrun or rate change. Try a shorter capture.");
        return new(state.Sources[tapIndex], (long)stamps[2], stamps[0], stamps[1], (int)stamps[3], samples);
    }

    private static BlockCost Cost(double[] row) => new(row[0], row[1], row[2], (long)row[3]);

    /// <summary>Use -2 for combined source and insert costs, -1 for source, otherwise the insert index.</summary>
    public BlockCost? MeasuredCost(int trackId, int index) => Row(3, trackId, index) is { } row ? Cost(row) : null;

    public RenderProfile? Profile()
    {
        if (Row(2) is not { } stats) return null;
        var history = new List<DetectedDrop>();
        for (int i = 0; i < 32 && Row(4, index:i) is { } r; ++i)
            history.Add(new((int)r[0], r[1], (long)r[2]));
        return new(Cost(stats), stats[4], history.ToArray());
    }

    public int? DeviceLatencySamples(int trackId, int deviceIndex) =>
        Row(7, trackId, deviceIndex) is { } r ? (int)r[0] : null;

    /// <summary>Authoring graph PDC accounting. PlanState is 0 for flat, 1 for DAG, -1 for invalid.</summary>
    public CompensationInfo? Compensation(int trackId)
    {
        if (Row(5, trackId) is not { } n) return null;
        var routes = new CompensationRoute[(int)n[7]];
        for (int i = 0; i < routes.Length; ++i)
        {
            var r = Row(6,trackId,i) ?? throw new InvalidOperationException("Routing changed.");
            routes[i] = new((int)r[0], (int)r[1], (int)r[2]);
        }
        return new((int)n[0], (int)n[1], (int)n[2], (int)n[3], (int)n[4], (int)n[5], (int)n[6], routes);
    }
}
