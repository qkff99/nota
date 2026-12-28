// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Engine;
using Nota.Application;

namespace Nota.Mcp.Tools;

public sealed partial class ExportTools
{
    public sealed record Stem(string Path, int TrackId, string Stage, int DeviceIndex, int DelaySamples);
    public sealed record Bounce(int SampleRate, int Frames, double StartBeat, double LengthBeats, double PreRollBeats, Stem[] Files);

    [McpServerTool(Name = "listen_multitrack"), ToolSafety(Safety.Read), Description(
        "Stopped offline pass, Master + 1..15 aligned WAVs. Audio tap stages plus sidechain (raw detector input). New directory.")]
    public async Task<Bounce> ListenMultitrack(double startBeat, double lengthBeats, AudioTapTools.Tap[] taps,
        string? folder = null, double preRollBeats = 2, bool align = true)
    {
        if (taps.Length is < 1 or > 15 || !double.IsFinite(startBeat + lengthBeats + preRollBeats) ||
            startBeat < 0 || preRollBeats < 0 || lengthBeats < .25)
            throw new ArgumentException("Supply 1..15 taps, start >= 0, length >= 0.25, preroll >= 0.");
        var generation = await Read(() => tracks.ProjectGeneration);
        if (await WaitForPluginLoadsAsync(() => tracks.WaitForPluginLoads()) != 0)
            throw new InvalidOperationException("Wait for plug-ins to load.");
        string dest = Path.GetFullPath(folder ?? Path.Combine(Path.GetTempPath(), "nota_listen", Guid.NewGuid().ToString("N")));
        if (Directory.Exists(dest) || File.Exists(dest)) throw new IOException("Specify a new output directory.");
        return await Read(() =>
        {
            if (generation != tracks.ProjectGeneration || transport.IsPlaying || audio.ProbeState() != null)
                throw new InvalidOperationException("Check project, stopped playback and live capture.");
            var master = tracks.Master;
            var specs = new[] { new AudioTapTools.Tap(master.Id) }.Concat(taps).ToArray();
            int masterDelay = audio.Compensation(master.Id)?.OutputSamples ?? 0;
            int[] shifts = new int[specs.Length];
            var sources = new AudioProbeSource[specs.Length];
            string[] stages = ["pre_fx", "post_fx", "post_fader", "before_insert", "after_insert", "sidechain"];
            for (int i = 0; i < specs.Length; i++)
            {
                var t = specs[i];
                int stage = Array.IndexOf(stages, t.Stage);
                var track = t.TrackId == master.Id ? master : tracks.FindById(t.TrackId);
                if (track is null || stage < 0 || (stage < 3 ? t.DeviceIndex != -1 :
                    t.DeviceIndex < 0 || t.DeviceIndex >= track.Devices.AudioEffectCount))
                    throw new ArgumentException($"Bad tap {i}.");
                if (stage == 5 && (track.Id == master.Id || !track.Devices.DoesAudioEffectAcceptSidechain(t.DeviceIndex)
                    || track.Devices.GetAudioEffectSidechainSource(t.DeviceIndex) < 0))
                    throw new ArgumentException("Select a keyed track insert.");
                sources[i] = new(track.Id, (AudioProbeStage)stage, t.DeviceIndex);
                if (!align || i == 0 || stage == 5) continue;
                if (audio.Compensation(t.TrackId) is not { } pdc || pdc.PlanState < 0)
                    throw new InvalidOperationException("Invalid latency plan.");
                int position = pdc.OutputSamples;
                int first = stage switch { 0 => 0, 3 => t.DeviceIndex, 4 => t.DeviceIndex+1, _ => track.Devices.AudioEffectCount };
                for (int j = first; j < track.Devices.AudioEffectCount; j++)
                    if (!track.Devices.IsAudioEffectBypassed(j)) position -= audio.DeviceLatencySamples(t.TrackId, j) ?? 0;
                shifts[i] = Math.Max(0, Math.Max(masterDelay, pdc.MasterInputSamples) - position);
            }
            double begin = Math.Max(0, startBeat - preRollBeats);
            string tmp = Path.Combine(Path.GetTempPath(), $"nota-pass-{Guid.NewGuid():N}.wav");
            var req = BuildRequest(tmp, startBeat + lengthBeats - begin, "float32", "wav", 320, begin);
            int sr = req.SampleRate;
            double seconds = transport.BeatToSeconds(startBeat + lengthBeats) - transport.BeatToSeconds(begin);
            if (!(seconds > 0 && seconds <= 119.9)) throw new ArgumentOutOfRangeException(nameof(lengthBeats));
            int frames = (int)Math.Ceiling((transport.BeatToSeconds(startBeat + lengthBeats) - transport.BeatToSeconds(startBeat)) * sr);
            double beat = transport.PositionBeats;
            audio.ConfigureProbe(sources, Math.Max(1, seconds + .05), false, offline: true);
            try
            {
                exporter.ExportMaster(req);
                if (audio.ProbeState() is not { } state || state.FramesWritten < frames || state.RateChanged)
                    throw new InvalidOperationException("Incomplete tap buffer.");
                Directory.CreateDirectory(dest);
                var files = new List<Stem>();
                for (int i = 0; i < sources.Length; i++)
                {
                    var t = specs[i];
                    int pad = shifts[i];
                    if (pad >= frames) throw new InvalidOperationException("Range shorter than PDC.");
                    int available = (int)Math.Min(state.FramesWritten, frames + pad);
                    var data = audio.CaptureProbe(i, (double)available / sr);
                    int left = frames + pad - available;
                    var output = new float[frames*2];
                    Array.Copy(data.Stereo, 0, output, left*2, (frames-left)*2);
                    var file = Path.Combine(dest, i == 0 ? "master.wav" : $"{i:00}-{t.TrackId}-{t.Stage}.wav");
                    AudioTapTools.WriteCapture(file, data with { Stereo = output });
                    files.Add(new(file, t.TrackId, t.Stage, t.DeviceIndex, pad));
                }
                return new Bounce(sr, frames, startBeat, lengthBeats, startBeat-begin, files.ToArray());
            }
            finally
            {
                audio.ConfigureProbe([],1,false);
                transport.Seek(beat);
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        });
    }
}
