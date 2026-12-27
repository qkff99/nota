// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using ModelContextProtocol.Server;
using Nota.Application;
using Nota.Engine;

namespace Nota.Mcp.Tools;

public sealed record ComparisonState(bool Active, string[] Labels, int Selected, bool Blind, bool Matched,
    bool Solo, bool Loop, double StartBeat, double EndBeat, double[]? LevelsDb, int? SelectedTrackId, bool CanMatch);
public interface IComparisonPanel
{
    void Show(ComparisonState state, Func<string, int, ComparisonState> action);
    void Update(ComparisonState state);
}

[McpServerToolType]
public sealed class ComparisonTools(TrackCollection tracks, Transport transport, Recorder recorder,
    AudioIo audio, EditHistory history, IEngineDispatch dispatch, IArrangementRefresh refresh,
    IAudioExporter exporter, IComparisonPanel? panel = null)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    private readonly IEngineDispatch _ui = dispatch;
    private readonly IArrangementRefresh _refresh = refresh;
    private static readonly ConditionalWeakTable<TrackCollection, Comparison> Active = new();

    [McpServerTool(Name = "compare_tracks"), ToolSafety(Safety.Change), Description(
        "Audition 2–8 alternative tracks, one at a time. Include a reference as another track. Supply aligned levelsDb (LUFS or RMS in trackIds order) or request matching to measure isolated RMS offline while stopped. No playback is started. Use comparison_action restore or keep when done.")]
    public async Task<ComparisonState> CompareTracks(int[] trackIds, double startBeat, double endBeat,
        bool matchLoudness = false, double[]? levelsDb = null, bool loop = true, bool solo = false,
        bool blind = false, bool showPanel = true)
    {
        if (trackIds.Length is < 2 or > 8 || trackIds.Distinct().Count() != trackIds.Length ||
            !double.IsFinite(startBeat) || !double.IsFinite(endBeat) || startBeat < 0 || endBeat - startBeat < .25)
            throw new ArgumentException("Choose 2–8 distinct tracks and a valid range.");
        if (levelsDb != null && (levelsDb.Length != trackIds.Length || levelsDb.Any(x => !double.IsFinite(x))))
            throw new ArgumentException("Supply one finite dB value per track.");
        var session = await Read(() =>
        {
            if (Active.TryGetValue(tracks, out var current) && current.Valid)
                throw new InvalidOperationException("Finish the current comparison first.");
            Active.Remove(tracks);
            if (recorder.IsRecording) throw new InvalidOperationException("Recording in progress.");
            return new Comparison(tracks, transport, trackIds, startBeat, endBeat, blind);
        });
        if (levelsDb == null && matchLoudness)
        {
            levelsDb = new double[trackIds.Length];
            var bounce = new ExportTools(audio, transport, tracks, history, _ui, _refresh, exporter);
            var position = await Read(() => transport.PositionBeats);
            try
            {
                for (int i = 0; i < trackIds.Length; i++)
                {
                    if (await Read(() => !session.Valid || transport.IsPlaying || recorder.IsRecording))
                        throw new InvalidOperationException("Measure while stopped, or supply levelsDb.");
                    string tmp = Path.Combine(Path.GetTempPath(), $"nota-ab-{Guid.NewGuid():N}.wav");
                    try
                    {
                        var r = await bounce.ListenRange(startBeat, endBeat-startBeat, [trackIds[i]], path: tmp, bitDepth: "float32");
                        if (!string.IsNullOrEmpty(r.Note) || r.RmsDb is not double db || !double.IsFinite(db) || db < -100)
                            throw new InvalidOperationException($"Track {trackIds[i]} silent or still loading.");
                        levelsDb[i] = db;
                    }
                    finally { File.Delete(tmp); }
                }
            }
            finally
            {
                await _ui.InvokeAsync(() => { if (session.Valid && !transport.IsPlaying && transport.PositionBeats == 0) transport.Seek(position); });
            }
        }
        return await Read(() =>
        {
            if (!session.Valid || recorder.IsRecording || Active.TryGetValue(tracks, out _))
                throw new InvalidOperationException("Project or comparison changed.");
            Active.Add(tracks, session);
            try
            {
                var state = session.Start(levelsDb, matchLoudness, loop, solo);
                if (showPanel && panel != null) panel.Show(state, (action, index) => Act(session, action, index));
                _refresh.Refresh();
                return state;
            }
            catch { Active.Remove(tracks); session.Finish(false); throw; }
        });
    }

    private ComparisonState Act(Comparison session, string action, int index)
    {
        if (!Active.TryGetValue(tracks, out var current) || session != current)
            throw new InvalidOperationException("Comparison closed.");
        if (!session.Valid)
        {
            Active.Remove(tracks);
            throw new InvalidOperationException("Project changed.");
        }
        var state = session.Action(action, index);
        if (!state.Active) Active.Remove(tracks);
        _refresh.Refresh();
        panel?.Update(state);
        return state;
    }

    [McpServerTool(Name = "comparison_action"), ToolSafety(Safety.Change), Description(
        "select (zero-based displayed index), solo, loop, match, blind (toggles), keep (mute alternatives), or restore all. Closing the panel restores the mix.")]
    public Task<ComparisonState> ComparisonAction(string action, int index = -1) => Read(() =>
        Active.TryGetValue(tracks, out var s) ? Act(s, action, index) : throw new InvalidOperationException("No comparison."));

    [McpServerTool(Name = "get_comparison"), ToolSafety(Safety.Read), Description("Current A/B choices and temporary monitoring state.")]
    public Task<ComparisonState?> GetComparison() => Read<ComparisonState?>(() =>
        Active.TryGetValue(tracks, out var s) && s.Valid ? s.State(true) : null);
}

internal sealed class Comparison
{
    private readonly TrackCollection _tracks;
    private readonly Transport _transport;
    private readonly long _generation;
    private readonly int[] _ids;
    private readonly (bool On, double Start, double End) _original;
    private readonly double _start, _end;
    private readonly Dictionary<int, (Track Track, TrackMuteSolo Mix, float Trim, int Group)> _before = new();
    private readonly int[] _order;
    private readonly Dictionary<int, TrackMuteSolo> _temporary = new();
    private int _selected;
    private bool _blind, _match, _solo, _loop;
    private double[]? _levels;

    public bool Valid => _tracks.ProjectGeneration == _generation;
    public Comparison(TrackCollection tracks, Transport transport, int[] ids, double start, double end, bool blind)
    {
        _tracks = tracks; _transport = transport; _generation = tracks.ProjectGeneration;
        _ids = ids;
        _start = start; _end = end;
        _original = (transport.LoopEnabled, transport.LoopStart, transport.LoopEnd);
        foreach (var t in RoutingGraphTools.All(tracks))
            if (t.TryGetSnapshot(out var info) && info.Kind != TrackKind.Return)
                _before.Add(t.Id, (t, t.CaptureMuteSolo(), t.MonitorGain, info.GroupId));
        if (ids.Any(id => !_before.ContainsKey(id))) throw new ArgumentException("Choose existing non-return tracks.");
        foreach (int id in ids)
            for (int p = _before[id].Group; p >= 0 && _before.ContainsKey(p); p = _before[p].Group)
                if (ids.Contains(p)) throw new ArgumentException("Do not compare a group against its own child.");
        _order = Enumerable.Range(0, ids.Length).ToArray();
        _blind = blind;
        if (blind) Random.Shared.Shuffle(_order);
    }

    public ComparisonState Start(double[]? levels, bool match, bool loop, bool solo)
    {
        _levels = levels; _match = match; _loop = loop; _solo = solo;
        Apply();
        return State(true);
    }

    public ComparisonState State(bool active)
    {
        bool hidden = _blind && active;
        var labels = _order.Select((v,i) => hidden ? ((char)('A'+i)).ToString() :
            (_before[_ids[v]].Track.IsAvailable ? _before[_ids[v]].Track.Name : "(removed)")).ToArray();
        return new(active, labels, _selected, hidden, _match, _solo, _loop, _start, _end,
            hidden ? null : _levels, hidden ? null : _ids[_order[_selected]], _levels != null);
    }

    public ComparisonState Action(string action, int index)
    {
        if (_ids.Any(i => !_before[i].Track.IsAvailable) && action != "restore")
            throw new InvalidOperationException("Track removed. Restore the remaining tracks.");
        switch (action)
        {
            case "select" when (uint)index < _order.Length: _selected = index; break;
            case "match" when _levels != null: _match = !_match; break;
            case "match": throw new InvalidOperationException("Reopen with matchLoudness or levelsDb.");
            case "loop": _loop = !_loop; break;
            case "solo": _solo = !_solo; break;
            case "blind":
                int heard = _order[_selected];
                _blind = !_blind;
                if (_blind) Random.Shared.Shuffle(_order);
                else Array.Sort(_order);
                _selected = _blind ? 0 : heard;
                break;
            case "keep": case "restore":
                var end = State(false);
                Finish(action == "keep");
                return end;
            default: throw new ArgumentException("Unknown action or invalid comparison index.");
        }
        Apply();
        return State(true);
    }

    private void Apply()
    {
        // Preserve manual mute/solo changes made outside the panel during a comparison.
        foreach (var (id, last) in _temporary)
        {
            var original = _before[id];
            if (original.Track.IsAvailable && original.Track.CaptureMuteSolo() is var current && current != last)
                _before[id] = (original.Track, current, original.Trim, original.Group);
        }
        var selected = _ids[_order[_selected]];
        var family = new HashSet<int> { selected };
        for (int p = _before[selected].Group; _before.ContainsKey(p); p = _before[p].Group) family.Add(p);
        foreach (var (id, original) in _before)
        {
            var t = original.Track;
            if (!t.IsAvailable) continue;
            bool child = false;
            for (int p = original.Group; _before.ContainsKey(p); p = _before[p].Group) child |= p == selected;
            bool mute = family.Contains(id) ? false : _ids.Contains(id) || original.Mix.IsMuted || (_solo && !child);
            if (t.CaptureMuteSolo().IsSoloed) t.SetSolo(false);
            if (t.CaptureMuteSolo().IsMuted != mute) t.SetMute(mute);
            _temporary[id] = t.CaptureMuteSolo();
            if (_ids.Contains(id))
            {
                var scale = id == selected && _match && _levels != null
                    ? Math.Pow(10, (_levels.Min() - _levels[_order[_selected]]) / 20) : 1;
                t.SetMonitorGain(original.Trim * (float)scale);
            }
        }
        if (_loop) _transport.SetLoop(true, _start, _end);
        else _transport.SetLoop(false, _original.Start, _original.End);
    }

    public void Finish(bool keep)
    {
        if (!Valid) return;
        foreach (var (id, original) in _before)
        {
            var track = original.Track;
            if (!track.IsAvailable) continue;
            if (_ids.Contains(id)) track.SetMonitorGain(original.Trim);
            if (_temporary.TryGetValue(id, out var last) && last != original.Mix && track.CaptureMuteSolo() == last)
                track.ApplyMuteSolo(original.Mix);
        }
        if (keep)
        {
            int chosen = _ids[_order[_selected]];
            foreach (int id in _ids) _before[id].Track.SetMute(id != chosen);
            for (int p = _before[chosen].Group; _before.ContainsKey(p); p = _before[p].Group)
                if (_before[p].Track.IsAvailable) _before[p].Track.SetMute(false);
        }
        _transport.SetLoop(_original.On, _original.Start, _original.End);
    }
}
