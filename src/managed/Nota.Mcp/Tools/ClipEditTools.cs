// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Engine;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class ClipEditTools(TrackCollection tracks, MidiIo midi, EditHistory history,
    IEngineDispatch dispatch, IArrangementRefresh refresh)
    : ArrangementEdits(history, dispatch, refresh)
{
    public sealed record ClipAddress(int TrackId, int ClipIndex);
    public sealed record Loop(double Begin, double End, double Offset);
    public sealed record Details(int TrackId, int ClipIndex, string Name, bool Active, double StartBeat,
        double LengthBeats, string Kind, string SourceId, ClipAddress[] Linked, Loop? Loop,
        AudioClipInfo? Audio, ClipAdsrSettings? Adsr, AutomationPoint[] VolumeEnvelope, AutomationPoint[] PanEnvelope,
        MidiTools.Note[] Notes, string Revision);

    private Track Target(int id) => tracks.FindById(id) ?? throw new ArgumentException($"No track {id}.");

    private Details Inspect(int trackId, int clipIndex, string? expectedRevision = null)
    {
        var c = Target(trackId).Clips;
        if (clipIndex < 0 || !c.TryGetSnapshot(clipIndex, out var s)) throw new ArgumentException("Missing arrangement clip.");
        var source = c.GetSourceId(clipIndex);
        var links = new List<ClipAddress>();
        if (source != 0)
            for (int i = 0; i < tracks.Count; i++)
            {
                if (tracks.At(i) is not { } t || !t.TryGetSnapshot(out var info)) continue;
                for (int j = 0; j < info.ClipCount; j++)
                    if ((t.Id != trackId || j != clipIndex) && t.Clips.GetSourceId(j) == source)
                        links.Add(new(t.Id, j));
            }
        var loop = c.GetArrangementLoop(clipIndex);
        bool audio = s.Kind == ClipKind.Audio;
        var data = new Details(trackId, clipIndex, c.GetName(clipIndex), s.IsActive, s.StartBeat, s.LengthBeats,
            audio ? "audio" : "midi", source.ToString(), links.ToArray(),
            loop is { } l ? new Loop(l.Begin, l.End, l.Offset) : null,
            audio && c.TryGetAudioClipInfo(clipIndex, out var infoAudio) ? infoAudio : null,
            audio ? c.GetAdsr(clipIndex) : null,
            audio ? c.GetVolumeEnvelope(clipIndex) : c.GetMidiEnvelope(clipIndex, MidiEnvelopeKind.Volume),
            audio ? c.GetPanEnvelope(clipIndex) : [],
            audio ? [] : Array.ConvertAll(c.GetNotes(clipIndex), n => MidiTools.FromEngine(midi, n)), "");
        var revision = Revision(tracks, data);
        Require(expectedRevision is null || expectedRevision == revision, "Clip changed. Read get_clip_details again.");
        return data with { Revision = revision };
    }

    private Task<T> Edit<T>(Func<T> action) => Read(() => Commit(action));

    [McpServerTool(Name = "get_clip_details"), ToolSafety(Safety.Read), Description(
        "Read one arrangement clip: revision, name, active flag, dimensions, linked siblings, loop and audio settings or MIDI notes. "
        + "Notes use array indices from 0, scoped to this revision. A sourceId of '0' means independent.")]
    public Task<Details> GetClipDetails(int trackId, int clipIndex) => Read(() => Inspect(trackId, clipIndex));

    [McpServerTool(Name = "edit_clip"), ToolSafety(Safety.Change), Description(
        "Change only supplied fields of an arrangement clip. Gain linear 0..4, pitch in semitones, ADSR times in beats. "
        + "Envelope arrays replace a curve (times relative to clip), [] clears it. Volume 0..1, pan -1..1. "
        + "Set both source fields in frames on unwarped audio. Stretch changes the duration, not a trim.")]
    public Task<Details> EditClip(int trackId, int clipIndex, string expectedRevision, string? name = null,
        bool? active = null, float? gain = null, float? pitchSemitones = null, bool? reversed = null,
        double? stretchBeats = null, ClipAdsrSettings? adsr = null,
        AutomationPoint[]? volumeEnvelope = null, AutomationPoint[]? panEnvelope = null,
        double? sourceOffsetFrames = null, long? lengthFrames = null) => Edit(() =>
    {
        var old = Inspect(trackId, clipIndex, expectedRevision);
        var tr = Target(trackId);
        var c = tr.Clips;
        if (gain != null || pitchSemitones != null || reversed != null || adsr != null || panEnvelope != null ||
            sourceOffsetFrames != null || lengthFrames != null)
            Require(old.Audio != null, "These parameters require audio.");
        if (volumeEnvelope != null) CheckPoints(volumeEnvelope, 0, 1);
        if (panEnvelope != null) CheckPoints(panEnvelope, -1, 1);
        if (adsr is { } env)
            Require(double.IsFinite(env.AttackBeats + env.DecayBeats + env.ReleaseBeats) &&
                env.AttackBeats >= 0 && env.DecayBeats >= 0 && env.ReleaseBeats >= 0 &&
                env.Sustain is >= 0 and <= 1 && env.AttackCurve is >= -1 and <= 1 &&
                env.DecayCurve is >= -1 and <= 1 && env.ReleaseCurve is >= -1 and <= 1, "Invalid ADSR.");
        if (sourceOffsetFrames != null || lengthFrames != null)
        {
            Require(old.Audio is { WarpEnabled: false } && old.Loop == null && sourceOffsetFrames is >= 0 &&
                    double.IsFinite(sourceOffsetFrames.Value) && lengthFrames > 0 && stretchBeats == null,
                    "Need offset and length in frames, no warp, loop or stretch.");
            c.SetSourceRegion(clipIndex, sourceOffsetFrames!.Value, lengthFrames!.Value);
        }
        if (gain is { } g)
        {
            Require(g is >= 0 and <= 4, "Gain outside 0..4.");
            c.SetGain(clipIndex, g);
        }
        if (pitchSemitones is { } pitch)
        {
            Require(pitch is >= -96 and <= 96, "Pitch outside ±96 semitones.");
            c.SetPitch(clipIndex, pitch);
        }
        if (reversed is { } reverse) c.SetReverse(clipIndex, reverse);
        if (active is { } on) c.SetActive(clipIndex, on);
        if (name != null) c.SetName(clipIndex, name);
        if (adsr is { } a) c.SetAdsr(clipIndex, a);
        if (volumeEnvelope != null)
        {
            if (old.Audio != null) c.SetVolumeEnvelope(clipIndex, volumeEnvelope);
            else c.SetMidiEnvelope(clipIndex, MidiEnvelopeKind.Volume, volumeEnvelope);
        }
        if (panEnvelope != null) c.SetPanEnvelope(clipIndex, panEnvelope);
        if (stretchBeats is { } length)
        {
            CheckSpace(tr, old.StartBeat, length, clipIndex);
            Require(old.Audio != null ? c.TryStretchAudio(clipIndex, old.StartBeat, length)
                : c.TryStretchMidi(clipIndex, old.StartBeat, length), "Stretch failed. Check links/loop and duration.");
        }
        var result = Inspect(trackId, clipIndex);
        if (result.LengthBeats != old.LengthBeats) CheckSpace(tr, result.StartBeat, result.LengthBeats, clipIndex);
        return result;
    });

    [McpServerTool(Name = "split_clip"), ToolSafety(Safety.Change), Description(
        "Split one arrangement clip at an absolute beat. Returns the right-hand index. Refresh clip indices afterwards.")]
    public Task<int> SplitClip(int trackId, int clipIndex, double beat, string expectedRevision) => Edit(() =>
    {
        var old = Inspect(trackId, clipIndex, expectedRevision);
        Require(beat > old.StartBeat && beat < old.StartBeat + old.LengthBeats, "Cut must be inside clip.");
        int right = Target(trackId).Clips.Split(clipIndex, beat);
        Require(right >= 0, "Split rejected.");
        return right;
    });

    [McpServerTool(Name = "delete_clip"), ToolSafety(Safety.Destroy), Description(
        "Remove one arrangement clip, addressed by its track, index and get_clip_details revision. Refresh indices afterwards.")]
    public Task<bool> DeleteClip(int trackId, int clipIndex, string expectedRevision) => Edit(() =>
    {
        Inspect(trackId, clipIndex, expectedRevision);
        Target(trackId).Clips.Delete(clipIndex);
        return true;
    });

    [McpServerTool(Name = "make_clip_unique"), ToolSafety(Safety.Change), Description(
        "Detach this clip from its linked source. An absolute beat instead detaches one occurrence of an arrangement loop.")]
    public Task<Details> MakeClipUnique(int trackId, int clipIndex, string expectedRevision, double? beat = null) => Edit(() =>
    {
        var old = Inspect(trackId, clipIndex, expectedRevision);
        var c = Target(trackId).Clips;
        if (beat is { } at)
        {
            Require(at >= old.StartBeat && at < old.StartBeat + old.LengthBeats && old.Loop != null,
                "Beat must fall inside an arrangement loop.");
            clipIndex = c.MakeLoopOccurrenceUnique(clipIndex, at);
            Require(clipIndex >= 0, "Could not detach the loop occurrence.");
        }
        else if (old.SourceId != "0") Require(c.MakeUnique(clipIndex), "Could not detach the clip.");
        return Inspect(trackId, clipIndex);
    });

    [McpServerTool(Name = "duplicate_clip"), ToolSafety(Safety.Change), Description(
        "Copy to unoccupied space on the same or another compatible track, after the source by default. linked=true shares the source.")]
    public Task<Details> DuplicateClip(int trackId, int clipIndex, string expectedRevision, double? startBeat = null,
        int? targetTrackId = null, bool linked = false) =>
        Place(trackId, clipIndex, expectedRevision, startBeat, targetTrackId ?? trackId, true, linked);

    [McpServerTool(Name = "move_clip_to_track"), ToolSafety(Safety.Change), Description(
        "Move an arrangement clip to unoccupied space. Keeps its start by default. Uses the current track automation-lock setting.")]
    public Task<Details> MoveClipToTrack(int trackId, int clipIndex, int targetTrackId, string expectedRevision,
        double? startBeat = null) => Place(trackId, clipIndex, expectedRevision, startBeat, targetTrackId, false, false);

    private Task<Details> Place(int trackId, int clipIndex, string expected, double? start, int dest, bool copy, bool link) => Edit(() =>
    {
        var old = Inspect(trackId, clipIndex, expected);
        double beat = start ?? (copy ? old.StartBeat + old.LengthBeats : old.StartBeat);
        CheckSpace(Target(dest), beat, old.LengthBeats, !copy && dest == trackId ? clipIndex : -1);
        ClipPlacementMove[] moves = [new(trackId, clipIndex, dest, beat)];
        bool ok = link ? tracks.LinkClipBlockAt(moves) : copy ? tracks.CopyClipBlockAt(moves) : tracks.MoveClipBlock(moves);
        Require(ok, "Placement rejected. Check track types, loop and links.");
        var placed = tracks.GetLastPlacedClips().Single();
        return Inspect(placed.TrackId, placed.Index);
    });

    public sealed record NotePatch(int NoteIndex, int? Pitch = null, double? Start = null, double? Length = null,
        float? Velocity = null, int? Articulation = null, bool? Muted = null, ExpressionPoint[]? Expression = null,
        bool Delete = false);

    [McpServerTool(Name = "patch_clip_notes"), ToolSafety(Safety.Destroy), Description(
        "Edit or delete individual notes by zero-based noteIndex from get_clip_details. Omitted fields survive. "
        + "Expression points replace only supplied dimensions, [] clears all. Dimension 0 bend semitones, 1 pressure or 2 slide 0..1. "
        + "Rejects linked sources unless editLinked=true, in which case every copy changes.")]
    public Task<Details> PatchClipNotes(int trackId, int clipIndex, string expectedRevision, NotePatch[] changes,
        bool editLinked = false) => Edit(() =>
    {
        var old = Inspect(trackId, clipIndex, expectedRevision);
        Require(old.Audio == null && (old.SourceId == "0" || editLinked), "Need MIDI. For links make unique or editLinked.");
        var c = Target(trackId).Clips;
        var notes = c.GetNotes(clipIndex);
        var removed = new HashSet<int>();
        Require(changes.Length != 0 && changes.Select(n => n.NoteIndex).Distinct().Count() == changes.Length, "Use distinct note indices.");
        foreach (var p in changes)
        {
            int i = p.NoteIndex;
            Require((uint)i < old.Notes.Length, "Invalid note index.");
            if (p.Delete) { removed.Add(i); continue; }
            var n = old.Notes[i];
            var expr = n.Expression!;
            if (p.Expression is { } patch)
            {
                var dims = patch.Select(x => x.Dimension).ToHashSet();
                expr = patch.Length == 0 ? [] : [.. expr.Where(x => !dims.Contains(x.Dimension)), .. patch];
            }
            var changed = n with { Pitch = p.Pitch ?? n.Pitch, Start = p.Start ?? n.Start, Length = p.Length ?? n.Length,
                Velocity = p.Velocity ?? n.Velocity, Articulation = p.Articulation ?? n.Articulation,
                Muted = p.Muted ?? n.Muted, Expression = expr };
            if (p.Start.HasValue || p.Length.HasValue)
                Require(changed.Start >= 0 && changed.Start + changed.Length <= old.LengthBeats + 1e-8, "Edited note exceeds clip.");
            MidiTools.Validate(changed);
            if (p.Expression != null) notes[i] = MidiTools.ToEngine(midi, changed);
            else notes[i] = new(changed.Pitch, changed.Start, changed.Length, changed.Velocity,
                notes[i].ExpressionId, changed.Articulation, changed.Muted ?? false);
        }
        c.SetNotes(clipIndex, notes.Where((_, i) => !removed.Contains(i)).ToArray());
        return Inspect(trackId, clipIndex);
    });

    [McpServerTool(Name = "move_notes"), ToolSafety(Safety.Destroy), Description(
        "Move or copy selected note indices between independent MIDI clips. startBeat is the first moved onset relative to destination. "
        + "Keep both get_clip_details revisions. Per-note expression, mute and articulation travel with the notes.")]
    public Task<Details> MoveNotes(int trackId, int clipIndex, string expectedRevision, int[] noteIndices,
        int targetTrackId, int targetClipIndex, string targetRevision, double startBeat, bool copy = false) => Edit(() =>
    {
        var a = Inspect(trackId, clipIndex, expectedRevision);
        var b = Inspect(targetTrackId, targetClipIndex, targetRevision);
        Require(a.Kind == "midi" && b.Kind == "midi" && a.SourceId == "0" && b.SourceId == "0" &&
                (trackId != targetTrackId || clipIndex != targetClipIndex), "Need two distinct independent MIDI clips.");
        var set = noteIndices.ToHashSet();
        Require(set.Count > 0 && set.Count == noteIndices.Length && set.All(i => (uint)i < a.Notes.Length), "Invalid note indices.");
        var src = Target(trackId).Clips;
        var dst = Target(targetTrackId).Clips;
        var notes = src.GetNotes(clipIndex);
        double delta = startBeat - set.Min(i => notes[i].StartBeat);
        var moved = notes.Where((_, i) => set.Contains(i)).Select(n => n with { StartBeat = n.StartBeat + delta }).ToArray();
        Require(moved.All(n => n.StartBeat >= -1e-8 && n.StartBeat + n.LengthBeats <= b.LengthBeats + 1e-8), "Notes exceed destination.");
        dst.SetNotes(targetClipIndex, [.. dst.GetNotes(targetClipIndex), .. moved]);
        if (!copy) src.SetNotes(clipIndex, notes.Where((_, i) => !set.Contains(i)).ToArray());
        return Inspect(targetTrackId, targetClipIndex);
    });
}
