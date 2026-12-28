// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Nota.Infrastructure;

// Comparison-only projections. Never serialise this view into a project or a recovery file.
internal static class ProjectComparison
{
    internal static void IgnorePlaybackValues(ProjectDocument doc)
    {
        foreach (var t in doc.Tracks)
        {
            foreach (var effect in t.Devices)
                if (effect.PluginId is { } id) effect.PluginId = CatalogId(id);
            foreach (var lane in t.Automation)
            {
                if (lane.Chain is not null || lane.Points.Length == 0) continue;
                int i = lane.DeviceIndex, j = lane.ParamIndex;
                switch ((Nota.Engine.AutomationTarget)lane.Target)
                {
                    case Nota.Engine.AutomationTarget.PluginParameter when !string.IsNullOrEmpty(lane.PluginParamId):
                        // The index is resolved asynchronously, the persisted address is the stable id.
                        lane.ParamIndex = -1;
                        break;
                    case Nota.Engine.AutomationTarget.Volume: t.Volume = 0; break;
                    case Nota.Engine.AutomationTarget.Pan: t.Pan = 0; break;
                    case Nota.Engine.AutomationTarget.Send:
                        if (lane.ReturnTrack is int r)
                            i = (uint)r < doc.Tracks.Count ? doc.Tracks[r].ReturnIndex : -1;
                        if ((uint)i < t.Sends.Length) t.Sends[i] = 0;
                        break;
                    case Nota.Engine.AutomationTarget.DeviceParameter when (uint)i < t.Devices.Count:
                        if ((uint)j < t.Devices[i].Params.Length) t.Devices[i].Params[j] = 0;
                        break;
                }
            }
        }
        foreach (var track in doc.Tracks)
            if (track.Instrument is { PluginId: { } id, State: { } path } && Pigments(id)
                && doc.StateBlobs.TryGetValue(path, out var raw))
                doc.StateBlobs[path] = StableState(raw);
    }

    internal static void ForHistory(JsonObject t, string? bundle, System.Collections.Generic.IReadOnlyList<JsonObject> tracks)
    {
        if (t["devices"] is JsonArray chain)
            foreach (var effect in chain)
                if (effect is JsonObject fx && fx["pluginId"] is JsonValue id) fx["pluginId"] = CatalogId(id.ToString());
        if (t["automation"] is JsonArray lanes)
        {
            foreach (var lane in lanes)
            {
                if (lane is not JsonObject l || l["chain"] != null || l["points"] is not JsonArray { Count: > 0 }) continue;
                int i = l["deviceIndex"]?.GetValue<int>() ?? -1, j = l["paramIndex"]?.GetValue<int>() ?? -1;
                switch ((Nota.Engine.AutomationTarget)(l["target"]?.GetValue<int>() ?? -1))
                {
                    case Nota.Engine.AutomationTarget.PluginParameter when !string.IsNullOrEmpty(l["pluginParamId"]?.ToString()):
                        l.Remove("paramIndex");
                        break;
                    case Nota.Engine.AutomationTarget.Volume: t.Remove("volume"); break;
                    case Nota.Engine.AutomationTarget.Pan: t.Remove("pan"); break;
                    case Nota.Engine.AutomationTarget.Send when t["sends"] is JsonArray sends:
                        if (l["returnTrack"] is JsonValue ret && ret.TryGetValue<int>(out int r))
                            i = (uint)r < tracks.Count ? tracks[r]["returnIndex"]?.GetValue<int>() ?? -1 : -1;
                        if ((uint)i < sends.Count) sends[i] = 0;
                        break;
                    case Nota.Engine.AutomationTarget.DeviceParameter when t["devices"] is JsonArray devices
                        && (uint)i < devices.Count && (devices[i]?["params"]) is JsonArray pars && (uint)j < pars.Count:
                        pars[j] = 0; break;
                }
            }
        }
        if (t["sends"] is JsonArray levels)
            while (levels.Count > 0 && levels[^1]?.ToString() == "0") levels.RemoveAt(levels.Count - 1);
        if (t["preSendMask"]?.ToString() == "0") t.Remove("preSendMask");
        if (bundle is null || t["instrument"] is not JsonObject inst || !Pigments(inst["pluginId"]?.ToString())
            || inst["state"]?.ToString() is not string path) return;
        try
        {
            if (!path.StartsWith("plugin-states/", StringComparison.Ordinal) || path.Length != 50 ||
                !path.EndsWith(".bin", StringComparison.Ordinal) || !IsHex(path.AsSpan(14,32))) return;
            var file = new FileInfo(Path.Combine(bundle, path));
            if (file.Exists && file.Length < 16 * 1024 * 1024)
                inst["state"] = Convert.ToHexString(SHA256.HashData(StableState(File.ReadAllBytes(file.FullName))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* raw state remains */ }
    }

    private static string CatalogId(string id)
    {
        if (!id.StartsWith("VST3-MAGNETIC MATTER-", StringComparison.OrdinalIgnoreCase)) return id;
        int index = Nota.Engine.PluginHost.FindIndex(id);
        return index >= 0 ? Nota.Engine.PluginHost.GetId(index) ?? id : id;
    }

    private static bool IsHex(ReadOnlySpan<char> text)
    {
        foreach (char ch in text) if (!Uri.IsHexDigit(ch)) return false;
        return true;
    }

    private static bool Pigments(string? id) => id?.StartsWith("VST3-Pigments-", StringComparison.OrdinalIgnoreCase) == true;
    private const string Alphabet = ".ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+";

    // JUCE VC2 plugin state stores each component in the little-endian MemoryBlock alphabet.
    // Compare decoded chunks so an oscillator volume serialised as -0 or 0 compares equal.
    // Unknown formats keep the raw bytes. Preserve additional XML and all other state.
    internal static byte[] StableState(byte[] raw)
    {
        if (!raw.AsSpan().StartsWith("VC2!"u8) || raw.Length > 16 * 1024 * 1024) return raw;
        using var buffer = new MemoryStream(raw.Length);
        int startOfXml = 8;
        foreach (var tag in new[] { "IComponent", "IEditController" })
        {
            int start = raw.AsSpan().IndexOf(Encoding.ASCII.GetBytes("<" + tag + ">"));
            if (start < startOfXml) return raw;
            int content = start + tag.Length + 2;
            buffer.Write(raw.AsSpan(startOfXml,content-startOfXml));
            var block = raw.AsSpan(content);
            int dot = block.IndexOf((byte)'.');
            if (dot is < 1 or > 9 || !int.TryParse(block[..dot], out int count) || count < 48 || count > raw.Length) return raw;
            int length = (count * 8 + 5) / 6;
            if (block.Length <= dot + 1 + length || block[dot+1+length] != '<') return raw;
            var data = block.Slice(dot+1, length);
            var decoded = new byte[count];
            int accumulator = 0, bits = 0, at = 0;
            foreach (byte value in data)
            {
                int v = Alphabet.IndexOf((char)value);
                if (v < 0) return raw;
                accumulator |= v << bits;
                bits += 6;
                if (bits < 8) continue;
                decoded[at++] = (byte)accumulator;
                accumulator >>= 8;
                bits -= 8;
            }
            ReadOnlySpan<byte> prefix = "19 RandTuring_Register 4 "u8;
            int pos = decoded.AsSpan().IndexOf(prefix);
            if (pos < 0) return raw;
            pos += prefix.Length;
            if (pos+4 > count || !decoded.AsSpan(pos+4).StartsWith(" 13 Sequence_Name "u8)) return raw;
            decoded.AsSpan(pos,4).Clear();
            ReadOnlySpan<byte> negative = "Engine1_VA3Osc_Osc2Volume -0 "u8;
            int sign = decoded.AsSpan().IndexOf(negative);
            if (sign >= 0)
            {
                sign += negative.Length-3;
                buffer.Write(decoded.AsSpan(0,sign));
                buffer.Write(decoded.AsSpan(sign+1));
            }
            else buffer.Write(decoded);
            startOfXml = content + dot + 1 + length;
        }
        buffer.Write(raw.AsSpan(startOfXml));
        return buffer.ToArray();
    }
}
