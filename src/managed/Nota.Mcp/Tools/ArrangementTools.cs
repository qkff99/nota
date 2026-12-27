// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Application.Editing;
using Nota.Engine;

namespace Nota.Mcp.Tools;

// A single UI-thread dispatch removes the project-switch window between Python checks and
// edits. Only operations covered by engine undo belong here (no sends, saves or file IO).
[McpServerToolType]
public sealed class ArrangementTools(TrackCollection tracks, MidiIo midi, Mixer mixer, Transport transport,
    EditHistory history, IEngineDispatch dispatch, IArrangementRefresh refresh, IProjectVersionsAccess project)
    : ArrangementEdits(history, dispatch, refresh)
{
    public sealed record Clip(string Track, string Name, double StartBeat, double LengthBeats, MidiTools.Note[] Notes);
    public sealed record Lane(string Track, string Target, AutomationPoint[] Points, int DeviceIndex = -1, int ParamIndex = -1);
    public sealed record Instrument(string Track, int Kind);
    public sealed record Level(string Track, float? Volume = null, float? Pan = null);
    public sealed record Key(string Track, int DeviceIndex, string SourceTrack, bool? TapPre = null, float? GainDb = null);
    public sealed record Result(string Revision, bool Applied, int Clips, int Notes, int Lanes, string[] Changes, ClipRef[] Created);

    [McpServerTool(Name = "apply_arrangement"), ToolSafety(Safety.Change), Description(
        "Preview a batch in the stopped project, then resubmit the same plan with dryRun=false and expectedRevision from preview for one Undo. "
        + "Track references are exact unique names. Creates optional built-in instruments, independent named MIDI clips in free space, "
        + "extends automation (volume/pan or existing device_param, plugin_param, midi_param), sets unautomated faders/pan and sidechain keys. "
        + "Absolute clip/automation beats, relative note starts, linear volume and velocity 0..1. No save. Specify projectPath to bind to a saved project.")]
    public Task<Result> ApplyArrangement(Clip[]? clips = null, Lane[]? automation = null, double? bpm = null,
        bool dryRun = true, string? expectedRevision = null, string? projectPath = null,
        Instrument[]? instruments = null, Level[]? levels = null, Key[]? sidechains = null) => Read(() =>
    {
        clips ??= [];
        automation ??= [];
        instruments ??= [];
        levels ??= [];
        sidechains ??= [];
        Require(!transport.IsPlaying && !transport.IsTempoAutomated, "Use a stopped, constant-tempo project.");
        Require(bpm is null || bpm == transport.Bpm, "Project tempo differs from plan.");
        if (projectPath != null)
            Require(project.ProjectPath != null && string.Equals(Path.GetFullPath(projectPath), Path.GetFullPath(project.ProjectPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "Project path changed.");
        var changes = new List<string>();
        var context = new List<object>();
        var actions = new List<Action>();
        var placed = new List<ClipRef>();
        var all = Enumerable.Range(0, tracks.Count).Select(i => tracks.At(i)!).ToArray();
        var resolved = new Dictionary<string, Track?>();
        foreach (var spec in instruments)
        {
            Require(!string.IsNullOrWhiteSpace(spec.Track) && !all.Any(t => t.Name == spec.Track)
                && resolved.TryAdd(spec.Track, null), "Duplicate or empty new instrument name.");
            Require(spec.Kind is >= 1 and <= 18 and not 7, "Use a supported built-in instrument kind.");
            changes.Add($"Add instrument {spec.Kind} · {spec.Track}");
            actions.Add(() =>
            {
                var t = tracks.AddInstrument((InstrumentKind)spec.Kind);
                t.Name = spec.Track;
                Require(t.Name == spec.Track, "Instrument name readback failed.");
                resolved[spec.Track] = t;
            });
        }

        Track? Resolve(string name)
        {
            if (resolved.TryGetValue(name, out var slot)) return slot;
            var found = all.Where(t => t.Name == name).ToArray();
            Require(!string.IsNullOrWhiteSpace(name) && found.Length == 1, $"Missing or ambiguous track '{name}'.");
            var t = found[0];
            resolved.Add(name, t);
            Require(t.TryGetSnapshot(out var info), "Track missing.");
            context.Add(new { t.Id, t.Name, info });
            return t;
        }

        foreach (var group in clips.GroupBy(c => c.Track))
        {
            var target = Resolve(group.Key);
            Require(target == null || (target.TryGetSnapshot(out var info) && info.Kind == TrackKind.Instrument),
                $"Not an instrument: {group.Key}.");
            double end = 0;
            foreach (var c in group.OrderBy(c => c.StartBeat))
            {
                Require(!string.IsNullOrWhiteSpace(c.Name) && c.Notes is { Length: > 0 } &&
                    c.StartBeat >= 0 && c.StartBeat >= end - 1e-8 && c.LengthBeats >= .25 &&
                    double.IsFinite(c.StartBeat + c.LengthBeats), $"Invalid, empty or overlapping clip on {c.Track}.");
                end = c.StartBeat + c.LengthBeats;
                if (target != null) CheckSpace(target, c.StartBeat, c.LengthBeats);
                foreach (var n in c.Notes)
                {
                    MidiTools.Validate(n);
                    Require(n.Start >= 0 && n.Start + n.Length <= c.LengthBeats + 1e-7 && n.Velocity > 0,
                        $"Silent or out-of-bounds note in {c.Name}.");
                }
                changes.Add($"{c.Track} + {c.Name} [{c.StartBeat}, {end}) · {c.Notes.Length} notes");
                actions.Add(() =>
                {
                    var t = resolved[c.Track]!;
                    var cc = t.Clips;
                    var notes = Array.ConvertAll(c.Notes, n => MidiTools.ToEngine(midi, n));
                    int index = cc.AddMidi(c.StartBeat, c.LengthBeats);
                    cc.SetName(index, c.Name);
                    cc.SetNotes(index, notes);
                    Require(cc.TryGetSnapshot(index, out var ci) && ci.StartBeat == c.StartBeat && ci.LengthBeats == c.LengthBeats
                        && cc.GetName(index) == c.Name && cc.GetNotes(index).SequenceEqual(notes), "MIDI readback failed.");
                    placed.Add(new(t.Id, index));
                });
            }
        }

        var edited = new HashSet<(string, AutomationTarget, int, int)>();
        foreach (var spec in automation)
        {
            var t = Resolve(spec.Track);
            var target = spec.Target switch
            {
                "volume" => AutomationTarget.Volume,
                "pan" => AutomationTarget.Pan,
                "device_param" => AutomationTarget.DeviceParameter,
                "plugin_param" => AutomationTarget.PluginParameter,
                "midi_param" => AutomationTarget.MidiEffectParameter,
                _ => throw new ArgumentException($"Unsupported automation {spec.Target}.")
            };
            bool fader = target is AutomationTarget.Volume or AutomationTarget.Pan;
            Require(fader ? spec.DeviceIndex == -1 && spec.ParamIndex == -1 : spec.DeviceIndex >= -1 && spec.ParamIndex >= 0,
                "Check parameter and device indices. Volume and pan take neither.");
            Require(edited.Add((spec.Track, target, spec.DeviceIndex, spec.ParamIndex)), "Duplicate lane.");
            int idx = FindLane(t, target, spec.DeviceIndex, spec.ParamIndex);
            Require(idx >= 0 || fader, "Create the intended parameter lane first.");
            var old = idx >= 0 ? t!.Automation.GetPoints(idx) : [];
            context.Add(new { idx, old });
            float initial = 0;
            if (fader)
            {
                Require(t != null && t.TryGetSnapshot(out _), "Use levels on new tracks, then automate after creation.");
                t!.TryGetSnapshot(out var snap);
                initial = target == AutomationTarget.Volume ? snap.Volume : snap.Pan;
            }
            var points = Extend(spec, target, old, initial);
            changes.Add($"{spec.Track} · {spec.Target} {old.Length} → {points.Length} points");
            actions.Add(() =>
            {
                var a = t!.Automation;
                int index = idx < 0 ? a.Add(target) : idx;
                Require(index >= 0 && a.GetPoints(index).SequenceEqual(old), "Lane changed before writing.");
                a.SetPoints(index, points);
                Require(a.GetPoints(index).SequenceEqual(points) && !a.IsOverridden(index), "Automation readback failed.");
            });
        }

        foreach (var l in levels)
        {
            var t = Resolve(l.Track);
            Require(l.Volume != null || l.Pan != null, "Supply volume and/or pan.");
            foreach (var (value, target) in new[] { (l.Volume, AutomationTarget.Volume), (l.Pan, AutomationTarget.Pan) })
            {
                if (value is not { } v) continue;
                bool volume = target == AutomationTarget.Volume;
                Require(v >= (volume ? 0 : -1) && v <= 1 && edited.Add((l.Track, target, -1, -1)), "Duplicate or invalid mixer level.");
                Require(FindLane(t, target, -1, -1) < 0, "Fader is automated.");
                changes.Add($"{l.Track} · {target} → {v}");
                actions.Add(() =>
                {
                    var dest = resolved[l.Track]!;
                    if (volume) MixEdit.Step(mixer, () => dest.SetVolume(v), MixGestureTarget.Volume(dest.Id));
                    else MixEdit.Step(mixer, () => dest.SetPan(v), MixGestureTarget.Pan(dest.Id));
                    Require(dest.TryGetSnapshot(out var state) && (volume ? state.Volume : state.Pan) == v,
                        "Fader readback failed.");
                });
            }
        }

        var keys = new HashSet<(string, int)>();
        foreach (var key in sidechains)
        {
            var t = Resolve(key.Track) ?? throw new ArgumentException("Sidechain target needs an existing device.");
            Resolve(key.SourceTrack);
            int i = key.DeviceIndex;
            Require(key.SourceTrack != key.Track && i >= 0 && i < t.Devices.AudioEffectCount &&
                    keys.Add((key.Track, i)) && t.Devices.DoesAudioEffectAcceptSidechain(i), "Invalid or duplicate sidechain.");
            Require(t.TryGetRoutingSidechain(-1, -1, 1, i, out var before), "Missing sidechain target.");
            Require(key.GainDb is null or >= -120 and <= 60, "Sidechain gain out of range.");
            context.Add(before);
            changes.Add($"{key.Track} FX {i} ← {key.SourceTrack}");
            actions.Add(() =>
            {
                var settings = before with { Source = resolved[key.SourceTrack]!.Id, Part = -1,
                    TapPre = key.TapPre ?? before.TapPre, GainDb = key.GainDb ?? before.GainDb };
                Require(t.SetRoutingSidechain(-1, -1, 1, i, settings) == 0 &&
                        t.TryGetRoutingSidechain(-1, -1, 1, i, out var after) && after == settings,
                        "Sidechain rejected or no routing slot available.");
            });
        }

        Require(actions.Count > 0, "Empty plan.");
        var revision = Revision(tracks, new { project.ProjectPath, transport.Bpm, clips, automation, instruments, levels, sidechains, context });
        if (!dryRun)
        {
            Require(expectedRevision == revision, "Project or plan changed. Preview this batch again.");
            Commit(() =>
            {
                foreach (var step in actions)
                {
                    AssistantToken.ThrowIfCancellationRequested();
                    step();
                }
                return true;
            });
        }
        return new Result(revision, !dryRun, clips.Length, clips.Sum(c => c.Notes.Length), automation.Length,
            changes.ToArray(), placed.ToArray());
    });

    private static int FindLane(Track? track, AutomationTarget target, int device, int param)
    {
        if (track == null) return -1;
        var a = track.Automation;
        int idx = -1;
        for (int i = 0; i < a.Count; i++)
        {
            if (!a.TryGetInfo(i, out var lane) || lane.Target != target) continue;
            if (target is not (AutomationTarget.Volume or AutomationTarget.Pan)
                && (lane.DeviceIndex != device || lane.ParameterIndex != param)) continue;
            Require(idx < 0 && !a.IsOverridden(i), "Lane ambiguous or manually overridden.");
            idx = i;
        }
        return idx;
    }

    private static AutomationPoint[] Extend(Lane spec, AutomationTarget target, AutomationPoint[] old, float initial)
    {
        var next = spec.Points;
        Require(next is { Length: > 0 }, "Empty automation.");
        CheckPoints(next, target == AutomationTarget.Pan ? -1 : target is AutomationTarget.Volume or AutomationTarget.PluginParameter
            ? 0 : float.MinValue, target is AutomationTarget.Pan or AutomationTarget.Volume or AutomationTarget.PluginParameter ? 1 : float.MaxValue);
        Require((old.Length == 0 || old[^1].Beat < next[0].Beat)
            && next.Zip(next.Skip(1), (a, b) => a.Beat < b.Beat).All(x => x), "Points must append in increasing order.");
        var points = new List<AutomationPoint>(old);
        if (next[0].Beat > 0)
        {
            if (points.Count == 0)
            {
                Require(target is AutomationTarget.Volume or AutomationTarget.Pan, "Empty parameter lane needs a beat-zero anchor.");
                points.Add(new(0, initial));
            }
            double anchor = next[0].Beat - .001;
            if (anchor > points[^1].Beat && points[^1].Value != next[0].Value)
                points.Add(new(anchor, points[^1].Value));
        }
        return [.. points, .. next];
    }
}
