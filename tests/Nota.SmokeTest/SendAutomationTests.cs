// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.
using Nota.Engine;
using Nota.Application;
using Nota.Application.Editing;
using Nota.Infrastructure;

namespace Nota.SmokeTest;

internal static class SendAutomationTests
{
    public static IEnumerable<(bool ok, string label)> Run()
    {
        foreach (var r in Gestures()) yield return r;
        foreach (var r in StudioMix()) yield return r;
        foreach (var r in Persistence()) yield return r;
        foreach (var r in GraphTaps()) yield return r;
    }

    private static float Volume(Nota.Engine.Track track) =>
        track.TryGetSnapshot(out var info) ? info.Volume : 0;

    // ---- live set and undo ----------------------------------------------------------------

    private static IEnumerable<(bool, string)> Gestures()
    {
        using var eng = new Nota.Engine.Engine();
        var track = eng.Tracks.AddInstrument();
        int t = track.Id;
        var firstReturn = eng.Tracks.AddReturn()!;
        var secondReturn = eng.Tracks.AddReturn()!;
        eng.History.Clear();

        track.SetSend(1, 0.4f);
        yield return (Math.Abs(track.GetSend(1) - 0.4f) < 1e-6f && !eng.History.CanUndo,
            "sends: SetTrackSend changes the level and adds no undo step");

        // A volume step, then a send, then undo: the volume returns and the send stays.
        float vol0 = Volume(track);
        MixEdit.Step(eng.Mixer, () => track.SetVolume(0.5f), Nota.Engine.MixGestureTarget.Volume(t));
        track.SetSend(1, 0.7f);
        bool undone = eng.History.CanUndo && eng.History.Undo()
                      && Math.Abs(Volume(track) - vol0) < 1e-4f
                      && Math.Abs(track.GetSend(1) - 0.7f) < 1e-6f
                      && !eng.History.CanUndo;
        yield return (undone, "sends: undo after a send restores the volume and leaves the send");

        eng.History.Clear();
        var g = new MixGesture(eng.Mixer, Nota.Engine.MixGestureTarget.Send(t, 0));
        g.Begin();
        g.Change(0.55f, v => track.SetSend(0, v));
        g.End();
        yield return (Math.Abs(track.GetSend(0) - 0.55f) < 1e-6f && eng.History.CanUndo && !g.IsOpen && eng.History.Undo() && track.GetSend(0) == 0,
            "sends: a send gesture undoes");

        MixEdit.Step(eng.Mixer, () => track.SetSend(0, 0.2f), Nota.Engine.MixGestureTarget.Send(t, 0));
        yield return (Math.Abs(track.GetSend(0) - 0.2f) < 1e-6f && eng.History.Undo() && track.GetSend(0) == 0,
            "sends: MixEdit.Step on a send undoes");

        var tools = new Nota.Mcp.Tools.TrackTools(eng.Tracks, eng.Mixer, eng.History, new SyncDispatch(), new NoRefresh());
        tools.SetSend(t, 0, 0.75f).GetAwaiter().GetResult();
        yield return (Math.Abs(track.GetSend(0) - 0.75f) < 1e-6f && eng.History.Undo() && track.GetSend(0) == 0,
            "sends: an MCP set_send call undoes");

        // A rename snapshots the track, sends included. Undoing it must not put the send back.
        eng.History.Clear();
        track.Name = "Bass";
        track.SetSend(0, 0.42f);
        bool undoneName = eng.History.Undo() && track.Name != "Bass"
                          && Math.Abs(track.GetSend(0) - 0.42f) < 1e-6f;
        track.SetSend(0, 0.2f);
        bool redoneName = eng.History.Redo() && track.Name == "Bass"
                          && Math.Abs(track.GetSend(0) - 0.2f) < 1e-6f;
        yield return (undoneName && redoneName,
            "sends: undo and redo of a rename leave the send");

        // Deleting the first return slides the survivor down a bus. Undoing that puts
        // each level back on its own return, not on the bus the survivor just left.
        eng.History.Clear();
        track.SetSend(0, 0.25f);
        track.SetSend(1, 0.8f);
        bool deleted = eng.Tracks.Remove(firstReturn) && eng.Tracks.GetReturnIndex(secondReturn.Id) == 0
                       && Math.Abs(track.GetSend(0) - 0.8f) < 1e-6f;
        track.SetSend(0, 0.15f);
        bool restored = deleted && eng.History.Undo()
                        && eng.Tracks.GetReturnIndex(firstReturn.Id) == 0 && eng.Tracks.GetReturnIndex(secondReturn.Id) == 1
                        && Math.Abs(track.GetSend(0) - 0.25f) < 1e-6f
                        && Math.Abs(track.GetSend(1) - 0.8f) < 1e-6f;
        yield return (restored, "sends: undo of a deleted return puts each send back on its return");
    }

    private static IEnumerable<(bool, string)> StudioMix()
    {
        using var e = new Nota.Engine.Engine();
        var t = e.Tracks.AddInstrument(InstrumentKind.Synth);
        var returns = Enumerable.Range(0, 16).Select(_ => e.Tracks.AddReturn()!).ToArray();
        yield return (e.Tracks.ReturnCount == 16 && returns[15].IsAvailable, "A through P");
        var tools = new Nota.Mcp.Tools.AutomationTools(e.Tracks, e.History, new SyncDispatch(), new NoRefresh());
        int laneId = tools.AddAutomationLane(t.Id, "send", 15).GetAwaiter().GetResult();
        int lane = t.Automation.IndexOf(laneId);
        yield return (lane == 0 && tools.AddAutomationLane(t.Id, "send", 16).Result < 0, "send lane validates bus");
        if (lane < 0) yield break;
        t.SetSendPre(15, true);
        t.SetVolume(0);
        int clip = t.Clips.AddMidi(0, 6);
        t.Clips.SetNotes(clip, [new MidiNote(60,0,5,.75f)]);
        t.Automation.SetPoints(lane, [new(0,0), new(.21f,0), new(.31f,.8f), new(6,.8f)]);
        e.History.Clear();
        e.Tracks.Remove(returns[5]);
        yield return (t.GetSendPre(14) && t.Automation.TryGetInfo(0,out var info) && info.DeviceIndex == 14 &&
            e.History.Undo() && t.GetSendPre(15), "pre flag and automation follow bus deletion and undo");
        e.RenderOffline(new float[1024], 512, 48000);
        var export = new Nota.Mcp.Tools.ExportTools(e.Audio, e.Transport, e.Tracks, e.History, new SyncDispatch(),
            new NoRefresh(), new AudioExporter(e));
        var dir = Path.Combine(Path.GetTempPath(), "nota-studio-" + Guid.NewGuid().ToString("N"));
        try
        {
            var out1 = export.ListenMultitrack(0, 2, [new(t.Id, "post_fx"), new(t.Id), new(returns[15].Id,"pre_fx")], dir).GetAwaiter().GetResult();
            float[] Read(int ix) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(
                File.ReadAllBytes(out1.Files[ix].Path).AsSpan(44)).ToArray();
            float[] dry = Read(1), post = Read(2), ret = Read(3);
            yield return (dry.Length == out1.Frames*2 && dry.Any(x => Math.Abs(x)>.0001f) && post.All(x => x == 0),
                "one pass captures pre and post fader without waking live recording");
            yield return (ret.Take(5000).All(x=>x==0) && ret.Skip(24000).Any(x=>Math.Abs(x)>.0001f)
                && e.Audio.ProbeState()==null, "automated pre-fader return audible with source fader down");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }

        e.RenderOffline(new float[128], 64, 48000);
        var scene = export.AnalyzeStereoScene([t.Id, returns[15].Id],0,1.5).GetAwaiter().GetResult();
        yield return (scene.Length == 3 && scene[1].Bands["Σ"].Silent && !scene[2].Bands["Σ"].Silent, "scene captures muted fader and active return separately");
        e.RenderOffline(new float[128], 64, 48000);
        var tx = new Nota.Mcp.Tools.MixPlanTools(e.Tracks, e.Mixer, e.Transport, e.History, new SyncDispatch(),
            new NoRefresh(), new FakeProjectVersions(null, new ProjectHistory("test")), new EmptyPluginCatalog());
        e.History.Clear();
        Nota.Mcp.Tools.MixPlanTools.Edit[] plan = [new(t.Id,"volume",.4f), new(t.Id,"send",.29f,2,Pre:true),
            new(t.Id,"insert",Kind:4),new(t.Id,"device_param",-3,0,0),new(t.Id,"pan",Points:[new(0,.1f),new(2,.3f)])];
        var preview = tx.ApplyMix(plan).GetAwaiter().GetResult();
        yield return (!preview.Applied && t.Devices.AudioEffectCount==0 && !e.History.CanUndo, "preview leaves project untouched");
        tx.ApplyMix(plan,false,preview.Revision).GetAwaiter().GetResult();
        yield return (t.Devices.AudioEffectCount==1 && t.GetSendPre(2) && Math.Abs(t.GetSend(2)-.29)<1e-5 &&
            Volume(t)==.4f && t.Automation.Count==2,"apply_mix writes inserts, levels, sends and lanes");
        yield return (e.History.Undo() && !e.History.CanUndo && Volume(t)==0 && t.GetSend(2)==0 &&
            !t.GetSendPre(2) && t.Automation.Count==1 && t.Devices.AudioEffectCount==0,"one Undo for entire mix");
        yield return (e.History.Redo() && t.Devices.AudioEffectCount==1 && t.GetSendPre(2) &&
            Math.Abs(t.GetSend(2)-.29)<1e-5 && Math.Abs(t.Devices.GetAudioEffectParameter(0,0)+3)<1e-5 &&
            e.History.Undo(),"redo restores batch parameter and send");
        bool stale = false, invalid = false;
        try { tx.ApplyMix(plan,false,"old").GetAwaiter().GetResult(); } catch (ArgumentException) { stale = true; }
        plan[3] = new(t.Id,"device_param",999,0,0);
        var bad = tx.ApplyMix(plan).Result;
        try { tx.ApplyMix(plan,false,bad.Revision).GetAwaiter().GetResult(); } catch (ArgumentException) { invalid = true; }
        yield return (stale && invalid && t.Devices.AudioEffectCount==0 && Volume(t)==0 && t.GetSend(2)==0 &&
            !t.GetSendPre(2), "stale preview rejected and late error rolls back all edits");
    }

    private static IEnumerable<(bool,string)> Persistence()
    {
        string dir=Path.Combine(Path.GetTempPath(), "nota-send-save-"+Guid.NewGuid().ToString("N")+".nota");
        try
        {
            using var e = new Nota.Engine.Engine();
            var t = e.Tracks.AddInstrument();
            for(int i=0;i<16;i++) e.Tracks.AddReturn();
            t.SetSendPre(15,true);
            t.SetSend(15,.69f);
            int lane=t.Automation.Add(AutomationTarget.Send,15);
            t.Automation.SetPoints(lane,[new(0,.1f),new(2,.7f)]);
            var transport = new TransportState(120,1,false,false);
            var store=e.ProjectStore();
            var history=new ProjectHistory("tests");
            string old=store.Fingerprint(transport);
            void Save() => ProjectService.Save(ProjectService.Capture(e.Project(),transport,[]),dir,e.Audio);
            Save();
            history.Commit(dir);
            t.SetSend(15,.31f);
            yield return (store.Fingerprint(transport)==old,"send lane playback excluded from fingerprint");
            Save();
            var update = history.Commit(dir);
            yield return (update?.Changes?.Mix.Count==0,"history ignores playback readout when automation is unchanged");
            t.Automation.SetPoints(lane,[new(0,.2f),new(2,.7f)]);
            yield return (store.Fingerprint(transport)!=old,"envelope edits still affect fingerprint");
            using var copy = new Nota.Engine.Engine();
            var warnings=ProjectService.Apply(ProjectService.Load(dir),copy.Project(),dir);
            var restored=copy.Tracks.At(0)!;
            yield return (warnings.Count==0 && copy.Tracks.ReturnCount==16 && restored.GetSendPre(15)
                && restored.Automation.Count==1 && restored.Automation.GetPoints(0)[0].Value==.1f &&
                Math.Abs(restored.GetSend(15)-.31f)<.00001,"sixteen buses, pre mode, level and lane round trip");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }

    private static IEnumerable<(bool,string)> GraphTaps()
    {
        using var e = new Nota.Engine.Engine();
        var group=e.Tracks.AddGroup();
        var t=e.Tracks.AddInstrument(InstrumentKind.Synth);
        e.Tracks.SetGroup(t,group);
        var ret=e.Tracks.AddReturn()!;
        var key=e.Tracks.AddInstrument(InstrumentKind.Synth);
        foreach (var source in new[]{t,key})
        {
            int k=source.Clips.AddMidi(0,5);
            source.Clips.SetNotes(k,[new MidiNote(60,0,4,.65f)]);
        }
        group.SetVolume(0);
        group.SetSendPre(0,true);
        int lane=group.Automation.Add(AutomationTarget.Send,0);
        group.Automation.SetPoints(lane,[new(0,0),new(.25f,.6f)]);
        yield return (ret.Automation.Add(AutomationTarget.Send,0)<0,"self-send rejected before graph publication");
        var d=t.Devices;
        int fx=d.AddAudioEffectIndex(1);
        d.SetAudioEffectSidechainSource(fx,key.Id);
        e.RenderOffline(new float[1024],512,48000);
        var export=new Nota.Mcp.Tools.ExportTools(e.Audio,e.Transport,e.Tracks,e.History,new SyncDispatch(),
            new NoRefresh(),new AudioExporter(e));
        var dir=Path.Combine(Path.GetTempPath(),"nota-buses-"+Guid.NewGuid().ToString("N"));
        try
        {
            var bounce=export.ListenMultitrack(.5,1.5,[new(group.Id,"post_fx"),new(group.Id),
                new(ret.Id,"pre_fx"),new(t.Id,"before_insert",fx),new(t.Id,"after_insert",fx),
                new(t.Id,"sidechain",fx),new(key.Id)],dir).GetAwaiter().GetResult();
            float[] Read(int ix)=>System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(
                File.ReadAllBytes(bounce.Files[ix].Path).AsSpan(44)).ToArray();
            var active=Enumerable.Range(0,8).Select(i=>Read(i).Max(Math.Abs)>.00001f).ToArray();
            yield return (active.SequenceEqual([true,true,false,true,true,true,true,true]),
                $"group send opens from zero, inserts and audio key in one pass ({string.Join(',',active)})");
            yield return (bounce.Files.All(f=>new FileInfo(f.Path).Length==44+bounce.Frames*8) &&
                bounce.PreRollBeats==.5, "offline taps share frame zero after preroll");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }
}
