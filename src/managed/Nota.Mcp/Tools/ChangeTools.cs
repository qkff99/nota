// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ModelContextProtocol.Server;
using Nota.Engine;
using Nota.Mcp.Devices;

namespace Nota.Mcp.Tools;

// Keep a small number of in-memory observations per engine. No plugin state blobs, paths or audio.
[McpServerToolType]
public sealed class ChangeTools(TrackCollection tracks, Transport transport, Mixer mixer, EditHistory history,
    IEngineDispatch dispatch, IArrangementRefresh refresh)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    public sealed record Checkpoint(string Token, long Generation, ulong EditCount, double Beat, int Entries);
    public sealed record Delta(string Field, string? Before, string? After);
    public sealed record Changes(Checkpoint Next, int Total, Delta[] Differences, string[] McpCalls, bool CallsTruncated);
    private sealed record Observation(Checkpoint Point, int[]? Filter, bool Parameters,
        Dictionary<string, string> Fields, long CallNumber);
    private sealed class Journal
    {
        public readonly Queue<Observation> Observations = new();
        public readonly Queue<(long Number, string Name)> Calls = new();
        public long Serial;
    }

    private static readonly ConditionalWeakTable<TrackCollection, Journal> Journals = new();

    // Called on the HTTP thread. Do not query the engine or guess authorship of individual values here.
    internal static void Record(TrackCollection engineTracks, string name)
    {
        if (!Journals.TryGetValue(engineTracks, out var journal)) return;
        lock (journal.Calls)
        {
            journal.Calls.Enqueue((++journal.Serial, name));
            if (journal.Calls.Count > 256) journal.Calls.Dequeue();
        }
    }

    private Observation Capture(Journal journal, int[]? filter, bool parameters)
    {
        var fields = new Dictionary<string, string>();
        void Field(string key, object? value) => fields[key] = JsonSerializer.Serialize(value);
        Field("bpm", transport.Bpm);
        Field("sections", transport.GetSections());
        Field("master.gain", mixer.MasterVolume);
        Field("master.pan", mixer.MasterPan);
        var all = RoutingGraphTools.All(tracks).ToArray();
        var buses = all.Where(t => t.TryGetSnapshot(out var s) && s.Kind == TrackKind.Return)
            .Select(t => tracks.GetReturnIndex(t.Id)).Where(i => i >= 0).ToArray();
        foreach (var t in all.Append(tracks.Master))
        {
            if (filter != null && !filter.Contains(t.Id)) continue;
            string prefix = $"track[{t.Id}]";
            var d = t.Devices;
            void Write(string k, object? value) => Field(prefix + "." + k, value);
            if (!t.IsMaster && t.TryGetSnapshot(out var info))
            {
                Write("name", t.Name);
                Write("mixer", info);
                Write("midiFrom", t.GetMidiSources());
                Write("mainOutput", t.GetMainOutput());
                Write("midiOffsetMs", t.GetMidiOffsetMs());
                foreach (int bus in buses) { Write($"send[{bus}]", t.GetSend(bus)); Write($"preFader[{bus}]", t.GetSendPre(bus)); }
                for (int i = 0; i < info.ClipCount; i++)
                {
                    if (!t.Clips.TryGetSnapshot(i, out var clip)) continue;
                    string path = $"clips[{i}]";
                    Write(path, new { clip, name = t.Clips.GetName(i), source = t.Clips.GetSourceId(i) });
                    if (clip.Kind == ClipKind.Midi)
                    {
                        var notes = t.Clips.GetNotes(i);
                        Write(path + ".count", notes.Length);
                        for (int n = 0; n < notes.Length; n++) Write($"{path}.notes[{n}]", notes[n]);
                    }
                    else if (t.Clips.TryGetAudioClipInfo(i, out var audio))
                    {
                        Write(path + ".audio", audio);
                        Write(path + ".envelope", t.Clips.GetAdsr(i));
                        if (audio.WarpEnabled)
                        {
                            var (frames, beats) = t.Clips.GetWarpMarkers(i);
                            Write(path + ".warp", new { frames, beats });
                        }
                    }
                }
            }
            var lanes = t.Automation;
            for (int i = 0; i < lanes.Count; i++)
            {
                if (!lanes.TryGetInfo(i, out var lane)) continue;
                Write($"automation[{i}]", new { lane, overridden = lanes.IsOverridden(i) });
                var pts = lanes.GetPoints(i);
                for (int p = 0; p < pts.Length; p++) Write($"automation[{i}].points[{p}]", pts[p]);
            }
            Write("inserts", RoutingGraphTools.Chain(t));
            if (!t.IsMaster && d.HasInstrument)
                Write("instrument", new { d.InstrumentKind, d.InstrumentPluginId, key = d.GetInstrumentSidechainKey() });
            if (!parameters) continue;
            void Values(string family, int index)
            {
                var pars = DeviceParameters.For(tracks, new DeviceRef(t.Id, family, index));
                if (pars == null) return;
                var values = pars.Snapshot();
                for (int i = 0; i < values.Length; i++)
                    if (float.IsFinite(values[i]))
                        Write($"{family}[{index}].{pars.Name(i)}[{i}]", values[i]);
            }
            for (int i = 0; i < d.AudioEffectCount; i++) Values("audio", i);
            if (!t.IsMaster && d.HasInstrument) Values("instrument", -1);
            for (int i = 0; i < d.MidiEffectCount; i++) Values("midi", i);
        }
        var point = new Checkpoint(Guid.NewGuid().ToString("N"), tracks.ProjectGeneration, history.EditCount,
            transport.PositionBeats, fields.Count);
        long number;
        lock (journal.Calls) number = journal.Serial;
        var snapshot = new Observation(point, filter, parameters, fields, number);
        journal.Observations.Enqueue(snapshot);
        if (journal.Observations.Count > 6) journal.Observations.Dequeue();
        return snapshot;
    }

    [McpServerTool(Name = "change_checkpoint"), ToolSafety(Safety.Read), Description(
        "Bookmark the current project in memory for get_changes_since. Six recent snapshots. For parameter values scope trackIds to the current work. No project save.")]
    public Task<Checkpoint> ChangeCheckpoint(int[]? trackIds = null, bool parameters = true) => Read(() =>
    {
        if (trackIds != null && trackIds.Any(i => tracks.FindById(i) == null))
            throw new ArgumentException("Refresh track IDs before bookmarking.");
        return Capture(Journals.GetValue(tracks, _ => new()), trackIds, parameters).Point;
    });

    [McpServerTool(Name = "get_changes_since"), ToolSafety(Safety.Read), Description(
        "Compare a change_checkpoint with now. Before/after are JSON strings. Returns another token, edits and the names of recent HTTP MCP mutations. Values may include automation. Indices can shift. Calls do not establish authorship.")]
    public Task<Changes> GetChangesSince(string token, int offset = 0, int limit = 150, string? untilToken = null) => Read(() =>
    {
        if (!Journals.TryGetValue(tracks, out var journal)) throw new InvalidOperationException("Run change_checkpoint first.");
        Observation Find(string id) => journal.Observations.FirstOrDefault(x => x.Point.Token == id &&
            x.Point.Generation == tracks.ProjectGeneration) ?? throw new ArgumentException("Snapshot expired or project changed.");
        var past = Find(token);
        var now = untilToken != null ? Find(untilToken) : Capture(journal, past.Filter, past.Parameters);
        var diff = past.Fields.Keys.Union(now.Fields.Keys)
            .Select(k => new Delta(k, past.Fields.GetValueOrDefault(k), now.Fields.GetValueOrDefault(k)))
            .Where(d => d.Before != d.After).ToArray();
        lock (journal.Calls)
        {
            var names = journal.Calls.Where(c => c.Number > past.CallNumber && c.Number <= now.CallNumber)
                .Select(c => c.Name).ToArray();
            return new Changes(now.Point, diff.Length, diff.Skip(Math.Max(offset, 0)).Take(Math.Clamp(limit, 1, 2000)).ToArray(),
                names, now.CallNumber - past.CallNumber > names.Length);
        }
    });
}
