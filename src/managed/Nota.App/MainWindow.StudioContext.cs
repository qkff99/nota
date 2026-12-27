// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nota.Application;
using Nota.Engine;
using Nota.Infrastructure;
using Nota.Mcp;
using Nota.Presentation;

namespace Nota.App;

public sealed class StudioAccessBridge(TimelineSelectionBridge timeline) : IStudioAccess
{
    private MainWindow Window => timeline.Target as MainWindow
        ?? throw new InvalidOperationException("The Nota window is not ready.");

    public StudioSelection Selection() => Window.CaptureStudioSelection();
    public void Record(bool enabled) => Window.SetVocalRecording(enabled);
    public void RefreshAudioEditor(int trackId, bool structural) => Window.RefreshVocalEditor(trackId, structural);

    // This method runs on a worker. It never dereferences the window or the engine.
    public string WriteTake(float[] frames, int sampleRate, int channels)
    {
        string directory = Path.Combine(Path.GetTempPath(), "nota_listen");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, $"take_{Guid.NewGuid():N}.wav");
        using var writer = new WavWriter(file, sampleRate, channels, WavBitDepth.Float32);
        writer.WriteFrames(frames, frames.Length / channels);
        return file;
    }
}

public partial class MainWindow
{
    internal void RefreshVocalEditor(int trackId, bool structural)
    {
        if (_audioEditor is null || SessionAudioEditorOpen || _audioEditorTrackId != trackId) return;
        if (!structural) { _audioEditor.Reload(); return; }
        bool shown = ClipEditorShown(_audioEditor);
        ResetClipEditor();
        if (shown && !DetailFloating) SetHost(ClipDetailHost, ClipPlaceholder());
    }

    internal void SetVocalRecording(bool enabled)
    {
        if (_vm is null) throw new InvalidOperationException("Transport is unavailable.");
        if (_vm.Transport.RecordOn == enabled)
            throw new InvalidOperationException("Transport changed. Check the recording state.");
        _vm.Transport.RecordOn = enabled;
    }

    internal StudioSelection CaptureStudioSelection()
    {
        var (left, right, visible) = Timeline.StudioViewport();
        return new StudioSelection(ScopeOf(FocusManager?.GetFocusedElement())?.ToString(),
            Timeline.IsEffectivelyVisible, left, right, visible, Timeline.SelectedTrackIds().ToArray(),
            IsMixerShown ? _mixer?.StudioSelection : null, Browser.StudioItem(), StudioClipEditor(),
            _deviceChain?.StudioDevices() ?? [], Timeline.StudioAutomation());
    }

    private ClipEditorSelection? StudioClipEditor()
    {
        if (RemoteRoll is { } roll)
        {
            bool slot = roll.IsSessionSlot;
            int trackId = slot ? _sessionSlotTrack : roll.ActiveClip.TrackId;
            var selected = new List<SelectedNote>();
            if (!roll.Previewing && roll.SelectionIndices.Count > 0)
            {
                var (clips, indices) = roll.SourceByClip();
                for (int k = 0; k < clips.Count; k++)
                {
                    var c = clips[k];
                    foreach (int i in indices[k].Order())
                    {
                        var n = c.Notes[i];
                        selected.Add(new SelectedNote(slot ? trackId : c.TrackId, slot ? null : c.ClipIndex,
                            i, n.Pitch, n.StartBeat, n.LengthBeats, n.Velocity, n.ArticulationId,
                            n.IsMuted, n.ExpressionId));
                    }
                }
            }
            return new("piano", trackId, slot ? null : roll.ActiveClip.ClipIndex,
                slot ? _sessionSlotScene : null, roll.Previewing, selected.ToArray());
        }
        if (_audioEditor is { IsEffectivelyVisible: true } && ClipEditorShown(_audioEditor))
            return new("audio", _audioEditorTrackId, SessionAudioEditorOpen ? null : _audioEditorClipIndex,
                SessionAudioEditorOpen ? Nota.Engine.Session.AudioClipScene(_audioEditorClipIndex) : null, false, []);
        if (_patternView is { IsEffectivelyVisible: true } && ClipEditorShown(_patternView))
            return new("pattern", _patternTrackId, _patternScene >= 0 ? null : _patternClipIndex,
                _patternScene >= 0 ? _patternScene : null, false, []);
        return null;
    }
}

public sealed partial class ArrangementView
{
    internal (double Start, double End, int[] VisibleTracks) StudioViewport()
    {
        if (_lanes.Bounds.Width <= 0 || !IsEffectivelyVisible) return (0, 0, []);
        double y = _scroller.Offset.Y, bottom = y + _scroller.Viewport.Height;
        var (lo, hi) = VisibleRowRange();
        var rows = new List<int>();
        for (int i = lo; i <= hi; i++)
            if (RowTop(i + 1) > y && RowTop(i) < bottom) rows.Add(_tracks[i].Id);
        return (Math.Max(0, XToBeat(0)), XToBeat(_lanes.Bounds.Width), rows.ToArray());
    }

    internal AutomationSelection? StudioAutomation()
    {
        if (!HasAutoSelection || _autoSelTrack is not { } row) return null;
        var track = _engine?.Tracks.FindById(row.Id);
        int lane = track is null || IsMasterVolume(row) ? -1 : FindAutoLane(row, track.Automation);
        int param = row.AutoTarget == AutomationTarget.PluginParameter && row.AutoChain < 0
            ? ResolvePluginParamIndex(row) : row.AutoParamIndex;
        var points = row.AutoPoints.Select((p, i) => new SelectedPoint(i, p.Beat, p.Value, p.Curve))
            .Where(p => p.Beat >= _autoSelStart - 1e-6 && p.Beat <= _autoSelEnd + 1e-6).ToArray();
        return new(row.Id, lane < 0 ? null : lane, row.AutoTarget.ToString(), row.AutoDeviceIndex,
            param, row.AutoParamId, row.AutoChain, row.AutoSlot, _autoSelStart, _autoSelEnd, points);
    }
}

public sealed partial class BrowserView
{
    internal BrowserSelection? StudioItem()
    {
        if (!IsEffectivelyVisible || _collapsed || _active < 0 || _active >= _pages.Length || IsCustomTab(_active)
            || _pages[_active]?.SelectedItem is not BrowserItem { IsGroup: false } row) return null;
        return new(row.Kind.ToString(), row.Name,
            row.Kind is BrowserItemKind.Sample or BrowserItemKind.MidiFile or BrowserItemKind.SoundFont ? row.Path : null);
    }
}

public sealed partial class MixerView
{
    internal int? StudioSelection => _selectedId > 0 ? _selectedId : null;
}

public sealed partial class DeviceChainView
{
    internal DeviceSelectionInfo[] StudioDevices()
    {
        if (!IsEffectivelyVisible || _trackId <= 0) return [];
        if (_rackSel is { } rack)
        {
            bool midi = rack.Rack <= MidiEffectRack.AddressBase;
            var section = midi ? DeviceSection.Midi : rack.Rack < 0 ? DeviceSection.Instrument : DeviceSection.Audio;
            return [new(_trackId, section.ToString(),
                midi ? MidiEffectRack.IndexFromAddress(rack.Rack) : rack.Rack, rack.Chain, rack.Index)];
        }
        return _sel.Members.Select(d => new DeviceSelectionInfo(_trackId, d.Section.ToString(), d.Index)).ToArray();
    }
}
