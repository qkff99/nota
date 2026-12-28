// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;
using Nota.Application;
using Nota.Application.Editing;
using Nota.Engine;
using Nota.Mcp.Devices;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class MixPlanTools(TrackCollection tracks, Mixer mixer, Transport transport, EditHistory history,
    IEngineDispatch dispatch, IArrangementRefresh refresh, IProjectVersionsAccess project, IPluginCatalog catalog,
    ISettingsService? settings = null) : ArrangementEdits(history, dispatch, refresh)
{
    public sealed record Edit(int TrackId, string Target, float? Value = null, int DeviceIndex = -1,
        int ParamIndex = -1, int? Kind = null, string? PluginId = null, string? ParamId = null,
        int? SourceTrackId = null, bool? Pre = null, float? GainDb = null,
        AutomationPoint[]? Points = null, bool Replace = false);
    public sealed record Plan(string Revision, bool Applied, string[] Changes);
    private readonly PluginAvailability _plugins = new(catalog, settings);

    [McpServerTool(Name = "apply_mix"), ToolSafety(Safety.Change), Description(
        "Preview ordered insert(kind/pluginId), volume, pan, send(deviceIndex=bus), sidechain, device_param, plugin_param. Value or points. Commit with dryRun=false and expectedRevision. New FX validate at commit. One undo.")]
    public Task<Plan> ApplyMix(Edit[] edits, bool dryRun = true, string? expectedRevision = null, string? projectPath = null)
        => Read(() =>
    {
        Require(!transport.IsPlaying && edits.Length is > 0 and <= 4096, "Stop playback and supply 1..4096 edits.");
        if (projectPath != null)
            Require(project.ProjectPath != null && Path.GetFullPath(projectPath).Equals(Path.GetFullPath(project.ProjectPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "Project changed.");
        var state = new List<object>();
        var changes = new List<string>();
        var counts = new Dictionary<int, int>();
        var touched = new HashSet<(int, string, int, int, string?)>();
        var actions = new List<Action>();
        foreach (var e in edits)
        {
            var t = tracks.FindById(e.TrackId) ?? throw new ArgumentException($"Missing track {e.TrackId}.");
            Require(t.Id != tracks.Master.Id && t.IsAvailable, "Expected regular, group or return track.");
            var d = t.Devices;
            if (!counts.TryGetValue(t.Id, out int count))
            {
                Require(t.TryGetSnapshot(out var info), "Track changed.");
                counts[t.Id] = count = d.AudioEffectCount;
                state.Add(new { t.Id, t.Name, info, devices = Enumerable.Range(0,count).Select(d.GetAudioEffectId).ToArray() });
            }
            int j = e.DeviceIndex;
            if (e.Target == "insert")
            {
                Require(e.Value == null && e.Points == null && (e.Kind.HasValue != (e.PluginId != null))
                    && (j == -1 || j == count), "Insert expects one kind or pluginId at the end of the chain.");
                int index = -1;
                if (e.Kind is int k)
                {
                    Require(DeviceTools.Kinds.Any(z => z.Kind == k), "Unknown effect kind.");
                    var builtin = Nota.Application.BuiltinDeviceCatalog.Find(Nota.Application.BuiltinDeviceType.AudioEffect,k);
                    Require(Nota.Application.Features.FeatureFlags.IsOn(builtin?.Feature), "Experimental effect is disabled.");
                }
                else
                {
                    index = _plugins.Entries().Where(x => !x.IsInstrument && x.Id == e.PluginId)
                        .Select(x => x.Index).DefaultIfEmpty(-1).First();
                    Require(index >= 0 && _plugins.CanInsert(index), "Insert needs an enabled effect.");
                }
                int slot = count;
                counts[t.Id]++;
                changes.Add($"{t.Name} + FX {slot} · {e.PluginId ?? e.Kind.ToString()}");
                actions.Add(() =>
                {
                    int added = e.Kind is int kind ? d.AddAudioEffectIndex(kind) : d.AddAudioPluginIndex(index);
                    Require(added == slot && d.AudioEffectCount == slot + 1, "Could not insert effect.");
                    if (index >= 0)
                    {
                        // Inserts attach on the authoring thread. Resolve their parameter table before
                        // subsequent edits and keep the attachment inside the same history group.
                        tracks.WaitForPluginLoads(15000);
                        Require(d.GetPluginLoadStatus(slot).State == PluginLoadState.Loaded,
                            "Insert did not finish loading. Mix cancelled.");
                    }
                });
                continue;
            }
            if (e.Target == "sidechain")
            {
                int source = e.SourceTrackId ?? -2;
                Require(j >= 0 && j < count && (source == -1 || (source != t.Id && tracks.FindById(source) != null))
                    && (e.GainDb is null or >= -120 and <= 60) && touched.Add((t.Id, e.Target, j, -1, null)),
                    "Bad or duplicate sidechain.");
                if (j < d.AudioEffectCount)
                {
                    Require(d.DoesAudioEffectAcceptSidechain(j) && t.TryGetRoutingSidechain(-1,-1,1,j,out _), "No sidechain input.");
                    t.TryGetRoutingSidechain(-1,-1,1,j,out var oldKey);
                    state.Add(oldKey);
                }
                changes.Add($"{t.Name} · key {source} → FX {j}");
                actions.Add(() =>
                {
                    Require(d.DoesAudioEffectAcceptSidechain(j), "New device does not accept a sidechain.");
                    Require(t.TryGetRoutingSidechain(-1,-1,1,j,out var old), "Sidechain disappeared.");
                    var key = old with { Source = source, Part = -1, TapPre = e.Pre ?? old.TapPre, GainDb = e.GainDb ?? old.GainDb };
                    Require(t.SetRoutingSidechain(-1,-1,1,j,key) == 0 &&
                        t.TryGetRoutingSidechain(-1,-1,1,j,out var actual) && actual == key, "Sidechain rejected.");
                });
                continue;
            }
            var target = e.Target switch
            {
                "volume" => AutomationTarget.Volume, "pan" => AutomationTarget.Pan,
                "send" => AutomationTarget.Send, "device_param" => AutomationTarget.DeviceParameter,
                "plugin_param" => AutomationTarget.PluginParameter,
                _ => throw new ArgumentException($"Unknown mix target {e.Target}.")
            };
            bool plugin = target == AutomationTarget.PluginParameter;
            bool param = plugin || target == AutomationTarget.DeviceParameter;
            bool send = target == AutomationTarget.Send;
            Require(param ? j >= (plugin ? -1 : 0) && j < count : send ? j >= 0 && j < tracks.ReturnCount : j == -1,
                "Invalid device or return.");
            Require((e.Value.HasValue != (e.Points != null)) && (!param || (plugin ? !string.IsNullOrEmpty(e.ParamId) : e.ParamIndex >= 0))
                && (param || e.ParamIndex == -1) && (plugin || e.ParamId == null)
                && touched.Add((t.Id, e.Target, j, plugin ? -1 : e.ParamIndex, e.ParamId)), "Duplicate or incomplete edit.");
            int Resolve()
            {
                if (!param) return -1;
                if (plugin)
                {
                    for (int k = 0; k < d.GetPluginParameterCount(j); k++)
                        if (d.GetPluginParameterId(j,k) == e.ParamId) return k;
                    throw new ArgumentException("Missing plug-in parameter. Check loading and id.");
                }
                Require(d.GetAudioEffectBuiltinKind(j) >= 0 && e.ParamIndex < d.GetAudioEffectParameterCount(j),
                    "Missing built-in parameter.");
                return e.ParamIndex;
            }
            float Get(int k)
            {
                if (param) return plugin ? d.GetPluginParameter(j,k) : d.GetAudioEffectParameter(j,k);
                if (send) return t.GetSend(j);
                Require(t.TryGetSnapshot(out var now), "Missing track.");
                return target == AutomationTarget.Pan ? now.Pan : now.Volume;
            }
            void Validate(int k)
            {
                bool native = param && !plugin;
                float lo = native ? d.GetAudioEffectParameterMin(j,k) : target == AutomationTarget.Pan ? -1 : 0;
                float hi = native ? d.GetAudioEffectParameterMax(j,k) : 1;
                if (e.Points is { } pts)
                {
                    Require(pts.Length > 0, "Empty envelope.");
                    CheckPoints(pts,lo,hi);
                }
                else Require(e.Value >= lo && e.Value <= hi, "Value out of range.");
            }
            int existing = -1;
            var lanes = t.Automation;
            if (j < d.AudioEffectCount || !param)
            {
                int k = Resolve();
                Validate(k);
                state.Add(new { current = Get(k), pre = send && t.GetSendPre(j) });
                for (int i = 0; i < lanes.Count; i++)
                {
                    if (!lanes.TryGetInfo(i, out var l) || l.Target != target || l.DeviceIndex != j
                        || (param && l.ParameterIndex != k) || (lanes.TryGetPath(i, out int chain, out _) && chain >= 0)) continue;
                    Require(e.Points != null && e.Replace && !lanes.IsOverridden(i) && existing < 0,
                        "Automated or overridden. Replace the exact envelope explicitly.");
                    existing = i;
                    state.Add(lanes.GetPoints(i));
                }
            }
            changes.Add($"{t.Name} · {e.Target} {j} " + (e.Points == null ? $"{e.Value}" : $"{e.Points.Length} points"));
            actions.Add(() =>
            {
                int k = Resolve();
                Validate(k);
                if (send && e.Pre is bool pre) t.SetSendPre(j, pre);
                if (e.Points is { } pts)
                {
                    int lane = existing >= 0 ? existing : plugin ? lanes.AddPluginLane(j,e.ParamId!) : lanes.Add(target,j,k);
                    Require(lane >= 0, "Envelope creation rejected.");
                    lanes.SetPoints(lane,pts);
                    Require(lanes.GetPoints(lane).SequenceEqual(pts), "Envelope readback failed.");
                    return;
                }
                var v = e.Value!.Value;
                var gesture = target switch
                {
                    AutomationTarget.Volume => MixGestureTarget.Volume(t.Id),
                    AutomationTarget.Pan => MixGestureTarget.Pan(t.Id),
                    AutomationTarget.Send => MixGestureTarget.Send(t.Id,j),
                    AutomationTarget.PluginParameter => MixGestureTarget.PluginParameter(t.Id,j,k),
                    _ => MixGestureTarget.DeviceParameter(t.Id,j,k)
                };
                MixEdit.Step(mixer, () =>
                {
                    if (target == AutomationTarget.Volume) t.SetVolume(v);
                    else if (target == AutomationTarget.Pan) t.SetPan(v);
                    else if (send) t.SetSend(j,v);
                    else if (plugin) d.SetPluginParameter(j,k,v);
                    else d.SetAudioEffectParameter(j,k,v);
                }, gesture);
                Require(Math.Abs(Get(k)-v) <= .0001f, "Readback differs. Check automation, quantization or feedback routing.");
            });
        }
        var revision = Revision(tracks, new { project.ProjectPath, edits, state });
        if (!dryRun)
        {
            Require(revision == expectedRevision, "Preview this exact mix on the current revision.");
            Commit(() =>
            {
                foreach (var action in actions) { AssistantToken.ThrowIfCancellationRequested(); action(); }
                return true;
            });
        }
        return new Plan(revision,!dryRun,changes.ToArray());
    });
}
