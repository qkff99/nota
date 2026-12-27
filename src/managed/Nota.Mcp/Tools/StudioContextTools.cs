// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Engine;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class StudioContextTools(TrackCollection tracks, Transport transport, EditHistory history,
    Mixer mixer, IEngineDispatch dispatch, IArrangementRefresh refresh, ITimelineSelectionAccess timeline,
    IControllerAccess controllers, IStudioAccess desktop)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    public sealed record ParameterTouch(string Kind, int TrackId, int DeviceIndex, int ParamIndex,
        string? Name, float? Value);
    public sealed record PluginEditor(int TrackId, int DeviceIndex, string PluginId, ParameterTouch? LastTouch);
    public sealed record Context(long ProjectGeneration, ulong EditCount, double PlayheadBeat, double Bpm,
        TimelineSelectionInfo Arrangement, SessionSelectionInfo Session, StudioSelection View,
        ParameterTouch? LastGesture, PluginEditor[] OpenPluginEditors);

    [McpServerTool(Name = "get_studio_context"), ToolSafety(Safety.Read), Description(
        "Read live UI selection, visible timeline, mixer, browser, selected devices, editor and selected notes "
        + "(zero-based, clip-local; none during preview), automation range and points. LastGesture is a single "
        + "mix gesture from UI, controller or tool, not proof of a human edit. Open plug-ins report their own "
        + "last touched parameter when available. Re-read before editing: indices change.")]
    public Task<Context> GetStudioContext() => Read(() => new Context(tracks.ProjectGeneration, history.EditCount,
        transport.PositionBeats, transport.Bpm, timeline.CaptureSelection(), controllers.SessionSelection(),
        desktop.Selection(), mixer.LastGesture is { } target ? Touch(target) : null, OpenEditors().ToArray()));

    private IEnumerable<PluginEditor> OpenEditors()
    {
        for (int i = 0; i <= tracks.Count; i++)
        {
            var track = i == tracks.Count ? tracks.Master : tracks.At(i);
            if (track is null) continue;
            var chain = track.Devices;
            for (int slot = -1; slot < chain.AudioEffectCount; slot++)
            {
                if (slot < 0 && !chain.HasInstrument || slot >= 0 && chain.GetAudioEffectBuiltinKind(slot) >= 0) continue;
                if (!chain.IsPluginEditorOpen(slot)) continue;
                string plugin = slot < 0 ? chain.InstrumentPluginId : chain.GetAudioEffectPluginId(slot);
                int p = chain.PeekPluginLastTouchedParameter(slot);
                yield return new(track.Id, slot, plugin, p < 0 ? null
                    : Touch(MixGestureTarget.PluginParameter(track.Id, slot, p)));
            }
        }
    }

    private ParameterTouch? Touch(MixGestureTarget gesture)
    {
        var (kind, tid, di, pi) = gesture;
        ParameterTouch Info(string name, float value) => new(kind.ToString(), tid, di, pi, name,
            float.IsFinite(value) ? value : null);
        if (kind == MixTargetKind.MasterVolume) return Info("Master", mixer.MasterVolume);
        if (tracks.FindById(tid) is not { } track) return null;
        var devices = track.Devices;
        if (pi >= 0)
        {
            if (kind == MixTargetKind.PluginParameter && di >= -1 && di < devices.AudioEffectCount
                && pi < devices.GetPluginParameterCount(di))
                return Info(devices.GetPluginParameterName(di, pi), devices.GetPluginParameter(di, pi));
            if (kind == MixTargetKind.DeviceParameter && di >= 0 && di < devices.AudioEffectCount
                && pi < devices.GetAudioEffectParameterCount(di))
                return Info(devices.GetAudioEffectParameterName(di, pi), devices.GetAudioEffectParameter(di, pi));
            if (kind == MixTargetKind.MidiDeviceParameter && di >= 0 && di < devices.MidiEffectCount
                && pi < devices.GetMidiEffectParameterCount(di))
                return Info(devices.GetMidiEffectParameterName(di, pi), devices.GetMidiEffectParameter(di, pi));
        }
        if (!track.TryGetSnapshot(out var t)) return null;
        return kind switch
        {
            MixTargetKind.TrackVolume => Info("Volume", t.Volume),
            MixTargetKind.TrackPan => Info("Pan", t.Pan),
            MixTargetKind.TrackSend => Info("Send", track.GetSend(di)),
            _ => null
        };
    }
}
