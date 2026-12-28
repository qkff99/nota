// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Nota.Application.Editing;
using Nota.Engine;

namespace Nota.Mcp.Tools;

[McpServerToolType]
public sealed class ParameterSearchTools(TrackCollection tracks, Mixer mixer, EditHistory history, Transport transport,
    IEngineDispatch dispatch, IArrangementRefresh refresh, IProjectVersionsAccess? project = null) : ArrangementEdits(history, dispatch, refresh)
{
    public sealed record Parameter(int Index, string Id, string Name, float Value, string Display, string Category);
    public sealed record Page(int Total, int Matches, Parameter[] Parameters);

    [McpServerTool(Name = "search_plugin_parameters"), ToolSafety(Safety.Read), Description(
        "Plug-in controls by words or #id. MIDI hidden by default. Instrument index -1.")]
    public Task<Page> SearchPluginParameters(int trackId, int deviceIndex, string query = "", bool includeMidi = false,
        int offset = 0, int limit = 100) => Read(() =>
    {
        Require(offset >= 0 && limit is >= 1 and <= 256, "Check offset and limit.");
        var chain = GetTrack(trackId, deviceIndex).Devices;
        int n = chain.GetPluginParameterCount(deviceIndex);
        string[] words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int matched = 0;
        var found = new List<Parameter>();
        for (int i = 0; i < n; i++)
        {
            string key = chain.GetPluginParameterName(deviceIndex,i);
            string lower = key.Trim().ToLowerInvariant();
            if (!includeMidi && (lower.Length == 0 || lower.StartsWith("midi",StringComparison.Ordinal)
                || lower.Contains("unused parameter",StringComparison.Ordinal) || lower.Contains("(reserved)",StringComparison.Ordinal))) continue;
            string category = Category(lower);
            string id = chain.GetPluginParameterId(deviceIndex,i);
            if (!words.All(w => w.StartsWith('#') ? w[1..] == id :
                lower.Contains(w,StringComparison.OrdinalIgnoreCase) || category.Contains(w,StringComparison.OrdinalIgnoreCase))) continue;
            if (matched++ < offset || found.Count == limit) continue;
            found.Add(new(i,id,key,chain.GetPluginParameter(deviceIndex,i),chain.GetPluginParameterText(deviceIndex,i),category));
        }
        return new Page(n,matched,found.ToArray());
    });

    private Track GetTrack(int id,int device)
    {
        var t = (id==tracks.Master.Id ? tracks.Master : tracks.FindById(id)) ?? throw new ArgumentException("Track missing.");
        Require(device >= -1 && device < t.Devices.AudioEffectCount, "Missing device.");
        return t;
    }

    private static string Category(string key)
    {
        if (key.Contains("cutoff") || key.Contains("filter") || key.Contains("resonance")) return "filter";
        if (key.Contains("volume") || key.Contains("gain") || key.Contains("level") || key.Contains("trim")) return "level";
        if (key.Contains("pitch") || key.Contains("bend") || key.Contains("coarse") || key.Contains("tune")) return "pitch";
        if (key.Contains("attack") || key.Contains("decay") || key.Contains("release") || key.Contains("sustain")) return "envelope";
        if (key.Contains("drive") || key.Contains("satur")) return "saturation";
        if (key.Contains("pan") || key.Contains("width") || key.Contains("stereo")) return "stereo";
        if (key.Contains("lfo") || key.Contains("macro") || key.Contains("modu")) return "modulation";
        return "other";
    }

    private static (double Value, string Unit) Parse(string text)
    {
        var m = Regex.Match(text.Trim().Replace('−','-'), @"^([+-]?\d+(?:[.,]\d+)?)\s*(kHz|Hz|dB|ms|s|sec|%|st|semitones?|:1|x)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!m.Success || !double.TryParse(m.Groups[1].Value.Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out double v) ||
            !double.IsFinite(v)) throw new ArgumentException("Expected numeric display units. Use normalized edit for switches or labels.");
        return m.Groups[2].Value.ToLowerInvariant() switch
        {
            "khz" => (v*1000,"hz"), "s" or "sec" => (v*1000,"ms"), "semitone" or "semitones" => (v,"st"),
            var unit => (v,unit)
        };
    }

    [McpServerTool(Name = "set_plugin_unit"), ToolSafety(Safety.Change), Description(
        "Set monotonic plug-in control in display units (ms, s, dB, %, Hz, kHz, st). Stopped only. Reverts on mismatch.")]
    public Task<Parameter> SetPluginUnit(int trackId,int deviceIndex,string paramId,string expectedName,string value,
        double? tolerance = null, string? projectPath = null) => Read(() =>
    {
        if (projectPath != null)
            Require(project?.ProjectPath != null && Path.GetFullPath(projectPath).Equals(Path.GetFullPath(project.ProjectPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "Project changed.");
        Require(!transport.IsPlaying && trackId != tracks.Master.Id, "Stop playback and select a track or bus.");
        var t = GetTrack(trackId,deviceIndex);
        var d = t.Devices;
        int index = Enumerable.Range(0,d.GetPluginParameterCount(deviceIndex))
            .Single(i => d.GetPluginParameterId(deviceIndex,i) == paramId && d.GetPluginParameterName(deviceIndex,i) == expectedName);
        for (int i=0;i<t.Automation.Count;i++)
            if (t.Automation.TryGetInfo(i, out var l) && l.Target==AutomationTarget.PluginParameter
                && l.DeviceIndex==deviceIndex && l.ParameterIndex==index) throw new ArgumentException("Parameter has automation.");
        var (goal,unit) = Parse(value);
        double eps = tolerance ?? (unit is "st" or ":1" ? .001 : Math.Max(.001,Math.Abs(goal)*.001));
        Require(eps >= 0 && double.IsFinite(eps), "Invalid tolerance in Hz, ms, dB, st or percentage points.");
        var before = d.GetPluginParameter(deviceIndex,index);
        string Display() => d.GetPluginParameterText(deviceIndex,index);
        double Numeric()
        {
            var (actual,u) = Parse(Display());
            Require(u==unit, $"Control displays {u}, request uses {unit}.");
            return actual;
        }
        double initial = Numeric();
        return Commit(() =>
        {
            void Write(float v) => d.SetPluginParameter(deviceIndex,index,v);
            MixEdit.Step(mixer, () =>
            {
                if (Math.Abs(initial-goal)<=eps) return;
                try
                {
                    float lo=0, hi=1;
                    // Sample inside extrema so displays such as "-inf dB" at zero do not spoil calibration.
                    Write(.24f);
                    double a = Numeric();
                    Write(.76f);
                    double b = Numeric();
                    Require(a!=b,"No monotonic display. Use normalized edit.");
                    for (int j=0;j<24;j++)
                    {
                        float mid=(lo+hi)*.5f;
                        Write(mid);
                        double got=Numeric();
                        if (Math.Abs(got-goal)<=eps) return;
                        if ((got<goal)==(a<b)) lo=mid;
                        else hi=mid;
                    }
                    throw new ArgumentException("Out of range or resolution. Original parameter restored.");
                }
                catch { Write(before); throw; }
            }, MixGestureTarget.PluginParameter(t.Id,deviceIndex,index));
            return new Parameter(index,paramId,expectedName,d.GetPluginParameter(deviceIndex,index),Display(),Category(expectedName.ToLowerInvariant()));
        });
    });
}
