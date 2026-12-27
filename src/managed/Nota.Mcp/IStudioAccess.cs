// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

namespace Nota.Mcp;

/// <summary>Desktop-only state. Capture on the serialized UI thread.</summary>
public interface IStudioAccess
{
    StudioSelection Selection();
    void Record(bool enabled);
    void RefreshAudioEditor(int trackId, bool structural);
    string WriteTake(float[] frames, int sampleRate, int channels);
}

public sealed record StudioSelection(
    string? KeyboardScope, bool ArrangementVisible, double VisibleStartBeat, double VisibleEndBeat,
    int[] VisibleTracks, int[] SelectedTracks, int? MixerTrack, BrowserSelection? Browser,
    ClipEditorSelection? Editor, DeviceSelectionInfo[] SelectedDevices, AutomationSelection? Automation);
public sealed record BrowserSelection(string Kind, string Name, string? Path);
public sealed record ClipEditorSelection(string Kind, int TrackId, int? ClipIndex, int? Scene,
    bool Previewing, SelectedNote[] Notes);
public sealed record SelectedNote(int TrackId, int? ClipIndex, int NoteIndex, int Pitch, double Start,
    double Length, float Velocity, int Articulation, bool Muted, int ExpressionId);
public sealed record DeviceSelectionInfo(int TrackId, string Section, int Index, int? Chain = null, int? Slot = null);
public sealed record AutomationSelection(int TrackId, int? LaneIndex, string Target, int DeviceIndex,
    int ParamIndex, string ParamId, int Chain, int Slot, double StartBeat, double EndBeat, SelectedPoint[] Points);
public sealed record SelectedPoint(int PointIndex, double Beat, float Value, float Curve);
