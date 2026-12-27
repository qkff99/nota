// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.Security.Cryptography;
using System.Text.Json;
using Nota.Engine;

namespace Nota.Mcp.Tools;

// The caller dispatches once. Keep validation, comparison and mutation together on the
// control thread; in particular, never await between checking a revision and committing it.
public abstract class ArrangementEdits : ToolGroup
{
    private readonly EditHistory _history;
    private readonly IArrangementRefresh _refresh;

    protected ArrangementEdits(EditHistory history, IEngineDispatch dispatch, IArrangementRefresh refresh)
        : base(dispatch, refresh, history.BeginGroup, history.EndGroup)
    {
        _history = history;
        _refresh = refresh;
    }

    protected string Revision(TrackCollection tracks, object state) =>
        $"{tracks.ProjectGeneration}:{_history.EditCount}:{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state)))}";

    internal static void Require(bool ok, string error)
    {
        if (!ok) throw new ArgumentException(error);
    }

    protected T Commit<T>(Func<T> apply)
    {
        T result;
        _history.BeginGroup();
        try { result = apply(); }
        catch (Exception e)
        {
            if (!_history.CancelGroup())
                throw new InvalidOperationException("Nested undo group. The outer caller must roll back.", e);
            _refresh.Refresh();
            throw;
        }
        _history.EndGroup();
        _refresh.Refresh();
        return result;
    }

    internal static void CheckSpace(Track track, double start, double length, int skip = -1)
    {
        Require(double.IsFinite(start) && start >= 0 && double.IsFinite(start + length) && length > 0, "Invalid clip bounds.");
        if (!track.TryGetSnapshot(out var t)) throw new ArgumentException("Track unavailable.");
        for (int i = 0; i < t.ClipCount; i++)
        {
            if (i == skip) continue;
            if (!track.Clips.TryGetSnapshot(i, out var other)) throw new ArgumentException("Clip unavailable.");
            if (start < other.StartBeat + other.LengthBeats - 1e-8 && start + length > other.StartBeat + 1e-8)
                throw new ArgumentException($"Would overwrite clip {i} on {track.Name}.");
        }
    }

    internal static void CheckPoints(AutomationPoint[] points, float low, float high)
    {
        double previous = -1;
        foreach (var p in points)
        {
            if (!double.IsFinite(p.Beat) || p.Beat < 0 || p.Beat < previous || !float.IsFinite(p.Value)
                || p.Value < low || p.Value > high || !float.IsFinite(p.Curve) || p.Curve is < -1 or > 1)
                throw new ArgumentException("Invalid envelope. Check time order, values and curves.");
            previous = p.Beat;
        }
    }
}
