// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Nota.Application;
using Nota.Engine;
using Nota.Infrastructure;

namespace Nota.App;

// Isolated, file-only render of a trusted local project. No editor, device or live-project switch.
partial class Program
{
    private static int StudioRender(string[] args)
    {
        try
        {
            if (args.Length != 6) throw new ArgumentException("Expected manifest directory, bundle, output, start and beats.");
            string bundle = Path.GetFullPath(args[2]);
            string output = Path.GetFullPath(args[3]);
            double first = double.Parse(args[4], CultureInfo.InvariantCulture);
            double beats = double.Parse(args[5], CultureInfo.InvariantCulture);
            if (!double.IsFinite(first+beats) || first<0 || beats<=0 || !Directory.Exists(bundle) ||
                !output.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || File.Exists(output))
                throw new ArgumentException("Check bundle, beat range and new WAV destination.");
            var doc = ProjectService.Load(args[1]);
            using var e = App.CreateStudioEngine();
            var target = new ProjectTarget(e.Reset, e.Tracks, e.Transport, e.Mixer, e.Midi, e.Session,
                e.Audio, new(e.Tracks));
            var warnings = ProjectService.Apply(doc, target, bundle);
            e.Mixer.SetMasterVolume((float)doc.Transport.MasterVolume);
            if (warnings.Count > 0) throw new InvalidDataException(string.Join(Environment.NewLine, warnings));
            if (e.WaitForPluginLoads(90000) != 0) throw new TimeoutException("Plug-in load incomplete.");
            for (int n=0; n<=e.Tracks.Count; n++)
            {
                var t = n==e.Tracks.Count ? e.Tracks.Master : e.Tracks.At(n)!;
                for (int j=-1;j<t.Devices.AudioEffectCount;j++)
                {
                    if (j<0 ? string.IsNullOrEmpty(t.Devices.InstrumentPluginId) :
                        string.IsNullOrEmpty(t.Devices.GetAudioEffectPluginId(j))) continue;
                    var state = t.Devices.GetPluginLoadStatus(j);
                    if (state.State != PluginLoadState.Loaded)
                        throw new InvalidOperationException($"{t.Name} insert {j}: {state.State} {state.ReasonArgument}");
                }
            }
            var exporter = new AudioExporter(e);
            exporter.ExportMaster(new ExportRequest(output,beats,e.Transport.Bpm,48000,WavBitDepth.Float32,
                RestoreLoop:false, RestoreMetronome:false, StartBeats:first));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }
}
