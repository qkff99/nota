// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.
//
// MCP tools — the AI models on audio clips: Separate Stems (htdemucs) and audio → MIDI with
// basic-pitch. The models run on this computer and are installed by the user in Settings →
// Downloads → AI Models; an AI can see what is installed but not download anything.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Engine;
using Nota.Application;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class AiTools(
    TrackCollection tracks, Transport transport, EditHistory history, IEngineDispatch dispatch, IArrangementRefresh refresh, IModelStore models, IClipAi ai)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    private const string NotInstalled = " isn't installed. Ask the user to install it in Nota: Settings → Downloads → AI Models.";

    public sealed record AiModelInfo(
        string Id, string Name,
        [property: Description("The Nota feature it powers")] string Feature,
        bool Installed,
        [property: Description("What installing it would download now, in MB (the AI runtime included the first time)")] double DownloadMb);

    [McpServerTool(Name = "list_ai_models"), ToolSafety(Safety.Read), Description(
        "List the AI models Nota can run on this computer (htdemucs → separate_stems, muscriptor / basic-pitch → convert_audio_to_midi) "
        + "and whether each is installed.")]
    public AiModelInfo[] ListAiModels()
    {
        var list = models.Models.Select(m => new AiModelInfo(m.Id, m.Name, m.Feature, models.IsInstalled(m.Id),
               Math.Round(models.DownloadSize(m.Id) / 1048576.0, 1))).ToList();
        foreach (var size in ai.InstalledMuscriptorModels)
            list.Add(new AiModelInfo($"muscriptor-{size}", $"MuScriptor {size} (Vulkan)", "Convert to MIDI", true, 0));
        return list.ToArray();
    }

    public sealed record StemsResult(
        [property: Description("The new group track holding the stems")] int GroupTrackId,
        [property: Description("Stem track ids in order: drums, bass, other, vocals")] int[] StemTrackIds);

    [McpServerTool(Name = "separate_stems"), ToolSafety(Safety.Change), Description(
        "Split an audio clip into drums, bass, other and vocals with the htdemucs model: a group of four audio tracks "
        + "appears under the clip's track, each with a clip lined up with the original, and the original clip is switched "
        + "off (one undo step). Takes about a third of the clip's length on a recent computer; clips up to 10 minutes.")]
    public async Task<StemsResult> SeparateStems(
        [Description("Track id of the audio clip")] int trackId,
        [Description("Clip index on that track")] int clipIndex)
    {
        if (!ai.CanSeparate) throw new InvalidOperationException("The htdemucs model" + NotInstalled);
        var job = await Read(() => ai.ReadStemSource(trackId, clipIndex));
        var ct = AssistantToken;
        using var stems = await Task.Run(() => ai.Separate(job, ct: ct), ct);
        int group = await Mutate(() => ai.ApplyStems(job, stems));
        var kids = await Read(() => Enumerable.Range(0, tracks.Count)
            .Select(i => tracks.TryGetSnapshot(i, out var ti) ? ti : default)
            .Where(ti => ti.GroupId == group).Select(ti => ti.Id).ToArray());
        return new StemsResult(group, kids);
    }

    public sealed record ConvertResult(
        int TrackId,
        int ClipIndex,
        int Notes,
        string Engine = "",
        string Model = "",
        string Device = "",
        Dictionary<string, int>? Groups = null,
        int[]? TrackIds = null,
        int? GroupTrackId = null);

    [McpServerTool(Name = "convert_audio_to_midi"), ToolSafety(Safety.Change), Description(
        "Transcribe an audio clip into MIDI track(s) lined up with it. "
        + "Uses MuScriptor (Vulkan, from %APPDATA%\\NeuralNote\\models) when available, else basic-pitch. "
        + "'harmony' keeps every note (chords, polyphony); 'melody' keeps one line, the strongest note wherever notes overlap. "
        + "When splitByInstrument is true and MuScriptor detects multiple instrument groups in harmony mode, creates one named MIDI track per group inside a folder. "
        + "Optional engine ('auto'|'muscriptor'|'basic-pitch'), model ('auto'|'large'|'medium'|'small'), and instruments (comma-separated MuScriptor group names, e.g. 'electric_bass,synth_lead').")]
    public async Task<ConvertResult> ConvertAudioToMidi(
        [Description("Track id of the audio clip")] int trackId,
        [Description("Clip index on that track")] int clipIndex,
        [Description("melody | harmony")] string mode = "harmony",
        [Description("auto | muscriptor | basic-pitch")] string engine = "auto",
        [Description("auto | large | medium | small (MuScriptor only)")] string model = "auto",
        [Description("Optional comma-separated MuScriptor instrument groups (empty = all)")] string? instruments = null,
        [Description("Create one MIDI track per detected MuScriptor instrument group in harmony mode")] bool splitByInstrument = true)
    {
        bool melody = mode.Equals("melody", StringComparison.OrdinalIgnoreCase);
        if (!melody && !mode.Equals("harmony", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("mode must be 'melody' or 'harmony'.");
        if (!ai.CanTranscribe) throw new InvalidOperationException("No transcription model installed (MuScriptor or basic-pitch)" + NotInstalled);

        var (mono, sr, startBeat, clipBeats, generation) = await Read(() =>
        {
            var clips = tracks.FindById(trackId)?.Clips ?? throw new InvalidOperationException("That clip has no audio to convert.");
            int n = clips.ReadAudioMono(clipIndex, null, out var rate);
            if (n <= 0 || rate <= 0) throw new InvalidOperationException("That clip has no audio to convert.");
            var buf = new float[n];
            clips.ReadAudioMono(clipIndex, buf, out rate);
            double start = 0, beats = 0;
            if (clips.TryGetSnapshot(clipIndex, out var ci)) { start = ci.StartBeat; beats = ci.LengthBeats; }
            if (beats <= 0) beats = n / rate * transport.Bpm / 60.0;
            return (buf, rate, start, beats, tracks.ProjectGeneration);
        });
        var ct = AssistantToken;
        var run = await Task.Run(() => ai.TranscribeWithOptions(mono, sr, engine, model, instruments, ct: ct), ct);
        double audioSec = mono.Length / sr;
        double lenBeats = Math.Max(0.25, clipBeats);
        var hasGroups = run.Groups is { Count: > 0 } && run.Groups.Count == run.Notes.Count;
        var groupCounts = hasGroups
            ? run.Groups!.GroupBy(g => g).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count())
            : null;

        if (!melody && splitByInstrument && hasGroups && groupCounts!.Count > 1)
        {
            var grouped = run.Notes.Select((n, i) => (Note: n, Group: run.Groups![i]))
                .GroupBy(x => x.Group)
                .OrderByDescending(g => g.Count())
                .Select(g => (Group: g.Key, Notes: Transcription.ToClipNotes(g.Select(x => x.Note).ToList(), audioSec, clipBeats)))
                .Where(g => g.Notes.Length > 0)
                .ToList();
            if (grouped.Count == 0) throw new InvalidOperationException("No notes found in that clip.");
            return await Mutate(() =>
            {
                if (tracks.ProjectGeneration != generation) throw new InvalidOperationException("The project changed while transcribing the clip.");
                var ids = new List<int>(grouped.Count);
                int total = 0, firstClip = 0;
                for (int i = 0; i < grouped.Count; i++)
                {
                    var tr = tracks.AddInstrument(InstrumentKind.VoltSynth);
                    tr.Name = grouped[i].Group;
                    int c = tr.Clips.AddMidi(startBeat, lenBeats);
                    tr.Clips.SetNotes(c, grouped[i].Notes);
                    ids.Add(tr.Id);
                    total += grouped[i].Notes.Length;
                    if (i == 0) firstClip = c;
                }
                var folder = ids.Count > 1 ? tracks.Group(ids.ToArray()) : null;
                if (folder is not null) folder.Name = $"MIDI ({run.Model.Replace(".gguf", "")})";
                return new ConvertResult(ids[0], firstClip, total, run.Engine, run.Model, run.Device, groupCounts, ids.ToArray(), folder?.Id);
            });
        }

        IReadOnlyList<TranscribedNote> heard = melody ? Transcription.Monophonic(run.Notes) : run.Notes;
        var notes = Transcription.ToClipNotes(heard, audioSec, clipBeats);
        if (notes.Length == 0) throw new InvalidOperationException($"No {(melody ? "melody" : "notes")} found in that clip.");
        return await Mutate(() =>
        {
            if (tracks.ProjectGeneration != generation) throw new InvalidOperationException("The project changed while transcribing the clip.");
            var track = tracks.AddInstrument(InstrumentKind.VoltSynth);
            if (hasGroups && groupCounts!.Count == 1) track.Name = groupCounts.Keys.First();
            int clip = track.Clips.AddMidi(startBeat, lenBeats);
            track.Clips.SetNotes(clip, notes);
            return new ConvertResult(track.Id, clip, notes.Length, run.Engine, run.Model, run.Device, groupCounts, [track.Id]);
        });
    }
}
