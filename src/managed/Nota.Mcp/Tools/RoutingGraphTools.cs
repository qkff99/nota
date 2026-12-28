// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Application;
using Nota.Engine;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class RoutingGraphTools(TrackCollection tracks, MidiIo midi, Mixer mixer, EditHistory history,
    IEngineDispatch dispatch, IArrangementRefresh refresh)
    : ToolGroup(dispatch, refresh, history.BeginGroup, history.EndGroup)
{
    internal static IEnumerable<Track> All(TrackCollection tracks)
    {
        for (int i = 0; i < tracks.Count; i++)
            if (tracks.At(i) is { } t) yield return t;
    }

    private static object? Key(DeviceChain chain, int slot)
    {
        var key = slot < 0 ? chain.GetInstrumentSidechainKey() : chain.GetAudioEffectSidechainKey(slot);
        if (key is not { SourceTrackId: >= 0 } source) return null;
        if (slot < 0) return source;
        return new { source.SourceTrackId, source.Part, tapPre = chain.GetAudioEffectSidechainTapPre(slot),
            gainDb = chain.GetAudioEffectSidechainGain(slot), mix = chain.GetAudioEffectSidechainMix(slot) };
    }

    private static object Rack(DeviceChain devices, int slot)
    {
        var rack = devices.EffectRackAt(slot);
        return new { rack.Mode, rack.DryWet, rack.ChainSelect,
            chains = Enumerable.Range(0, rack.ChainCount).Select(c => new
            {
                index = c, name = rack.GetChainName(c), gain = rack.GetChainGain(c), pan = rack.GetChainPan(c),
                muted = rack.IsChainMuted(c), soloed = rack.IsChainSoloed(c),
                inserts = Enumerable.Range(0, rack.GetChainDeviceCount(c)).Select(j => new
                {
                    index = j, name = rack.GetChainDeviceName(c, j), bypass = rack.IsChainDeviceBypassed(c, j),
                    key = devices.GetRackChainSidechain(slot, c, j)
                }).ToArray()
            }).ToArray() };
    }

    internal static object[] Chain(Track track)
    {
        var d = track.Devices;
        return Enumerable.Range(0, d.AudioEffectCount).Select(i => (object)new
        {
            index = i, name = d.GetAudioEffectName(i), bypassed = d.IsAudioEffectBypassed(i),
            sidechain = Key(d, i), rack = d.GetAudioEffectBuiltinKind(i) == 5 ? Rack(d, i) : null
        }).ToArray();
    }

    private object Row(Track t, (int Id, int Bus)[] returns)
    {
        if (!t.TryGetSnapshot(out var info)) throw new InvalidOperationException("Track changed");
        var d = t.Devices;
        int output = t.GetMainOutput();
        var rack = t.Rack;
        var input = t.GetInput();
        return new
        {
            t.Id, t.Name, type = info.Kind.ToString(), info.GroupId, info.IsMuted, info.IsSoloed, info.IsArmed,
            info.Volume, info.Pan, t.Monitor, t.RecordInputSource, input.FirstChannel, input.Width,
            main = output == -2 ? (info.GroupId >= 0 ? info.GroupId : tracks.Master.Id) : output,
            followsGroup = output == -2, midiFrom = t.GetMidiSources(), midiOffsetMs = t.GetMidiOffsetMs(),
            sends = returns.Select(r => new { r.Id, r.Bus, level = t.GetSend(r.Bus), preFader = t.GetSendPre(r.Bus) }).Where(r => r.level > 0 || r.preFader).ToArray(),
            instrument = d.InstrumentKind, instrumentKey = d.HasInstrument ? Key(d, -1) : null,
            instrumentRack = d.InstrumentKind is 3 or 4 ? Enumerable.Range(0, rack.ChainCount).Select(c => new
            {
                index = c, name = rack.GetChainName(c), instrument = rack.GetChainInstrumentName(c),
                gain = rack.GetChainGain(c), pan = rack.GetChainPan(c),
                muted = rack.IsChainMuted(c), soloed = rack.IsChainSoloed(c),
                inserts = Enumerable.Range(0, rack.GetChainDeviceCount(c)).Select(j => new
                {
                    index = j, name = rack.GetChainDeviceName(c,j), bypass = rack.IsChainDeviceBypassed(c,j),
                    key = d.GetRackChainSidechain(-1, c, j)
                }).ToArray()
            }).ToArray() : null,
            midiEffects = Enumerable.Range(0, d.MidiEffectCount).Select(i => new
                { index = i, kind = d.GetMidiEffectKind(i), bypass = d.IsMidiEffectBypassed(i) }).ToArray(),
            inserts = Chain(t), d.LatencySamples
        };
    }

    [McpServerTool(Name = "get_routing_graph"), ToolSafety(Safety.Read), Description(
        "Snapshot of track, group, master, MIDI, send, sidechain and rack paths. Main -1 is disconnected. Latency is in samples.")]
    public Task<object> GetRoutingGraph() => Read<object>(() =>
    {
        var all = All(tracks).ToArray();
        var returns = all.Where(t => t.TryGetSnapshot(out var s) && s.Kind == TrackKind.Return)
            .Select(t => (t.Id, Bus: tracks.GetReturnIndex(t.Id))).Where(r => r.Bus >= 0).ToArray();
        var master = tracks.Master;
        return new
        {
            tracks.ProjectGeneration, master = new { master.Id, mixer.MasterVolume, mixer.MasterPan,
                master.Devices.LatencySamples, inserts = Chain(master) },
            tracks = all.Select(t => Row(t, returns)).ToArray(),
            midi = Nota.Application.Midi.MidiRoutesQuery.Rows(tracks, midi, null, null).ToArray()
        };
    });
}
