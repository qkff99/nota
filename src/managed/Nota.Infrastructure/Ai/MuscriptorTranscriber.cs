// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.
//
// Optional local MuScriptor (muscriptor.cpp + Vulkan) transcription backend.
// Reuses GGUF checkpoints already downloaded by the NeuralNote plugin
// (%APPDATA%\NeuralNote\models\muscriptor-{large,medium,small}-f16.gguf).

using System.Diagnostics;
using System.Text.Json;
using Nota.Application;
using Nota.Engine;

namespace Nota.Infrastructure;

public readonly record struct MuscriptorNote(double Onset, double Offset, int Pitch, int Program, bool IsDrum, string Group, float Amplitude);

public sealed record MuscriptorResult(
    string Model,
    string Device,
    string Backend,
    double LoadMs,
    double TranscribeMs,
    double Rtf,
    IReadOnlyList<MuscriptorNote> Notes);

public static class MuscriptorTranscriber
{
    public const int SampleRate = 16000;

    private static readonly string[] ModelOrder = ["large", "medium", "small"];

    public static string? CliPath
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("NOTA_MUSCRIPTOR_CLI");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
            string[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "muscriptor-cli.exe"),
                Path.Combine(AppContext.BaseDirectory, "muscriptor-cli"),
                @"E:\ai_studio\tools\muscriptor\build\muscriptor-cli.exe",
            ];
            return candidates.FirstOrDefault(File.Exists);
        }
    }

    public static string ModelsDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("NOTA_MUSCRIPTOR_MODELS");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NeuralNote", "models");
        }
    }

    public static string[] InstalledModels()
    {
        var dir = ModelsDir;
        if (!Directory.Exists(dir)) return [];
        return ModelOrder.Where(size => File.Exists(Path.Combine(dir, $"muscriptor-{size}-f16.gguf"))).ToArray();
    }

    public static string? ResolveModelPath(string? size = null)
    {
        var dir = ModelsDir;
        if (!Directory.Exists(dir)) return null;
        if (!string.IsNullOrWhiteSpace(size) && !size.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var p = Path.Combine(dir, $"muscriptor-{size.ToLowerInvariant()}-f16.gguf");
            return File.Exists(p) ? p : null;
        }
        foreach (var s in ModelOrder)
        {
            var p = Path.Combine(dir, $"muscriptor-{s}-f16.gguf");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static bool IsAvailable => CliPath is not null && ResolveModelPath() is not null;

    public static MuscriptorResult Transcribe(
        float[] mono16k,
        string? modelSize = null,
        string? instruments = null,
        CancellationToken ct = default)
    {
        var cli = CliPath ?? throw new InvalidOperationException("muscriptor-cli.exe not found.");
        var model = ResolveModelPath(modelSize) ?? throw new InvalidOperationException(
            $"MuScriptor model '{modelSize ?? "auto"}' not found in {ModelsDir}.");

        string tmpWav = Path.Combine(Path.GetTempPath(), $"nota-msl-{Guid.NewGuid():N}.wav");
        string tmpJson = Path.Combine(Path.GetTempPath(), $"nota-msl-{Guid.NewGuid():N}.json");
        try
        {
            using (var w = new WavWriter(tmpWav, SampleRate, 1, WavBitDepth.Float32))
                w.WriteFrames(mono16k, mono16k.Length);

            var psi = new ProcessStartInfo
            {
                FileName = cli,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
            psi.ArgumentList.Add("--input");
            psi.ArgumentList.Add(tmpWav);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(tmpJson);
            if (!string.IsNullOrWhiteSpace(instruments))
            {
                psi.ArgumentList.Add("--instruments");
                psi.ArgumentList.Add(instruments);
            }

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start muscriptor-cli.");
            using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            ct.ThrowIfCancellationRequested();

            if (proc.ExitCode != 0 || !File.Exists(tmpJson))
                throw new InvalidOperationException($"muscriptor-cli failed (exit {proc.ExitCode}): {stderr.Trim()}");

            using var doc = JsonDocument.Parse(File.ReadAllText(tmpJson));
            var root = doc.RootElement;
            var rawNotes = root.GetProperty("notes");

            // Estimate velocity from each note's local attack/body RMS in mono16k (MuScriptor predicts no velocity).
            var rawRms = new float[rawNotes.GetArrayLength()];
            float maxRms = 0f;
            int idx = 0;
            foreach (var n in rawNotes.EnumerateArray())
            {
                double onset = n.GetProperty("onset").GetDouble();
                double offset = n.GetProperty("offset").GetDouble();
                int s0 = Math.Clamp((int)(onset * SampleRate), 0, Math.Max(0, mono16k.Length - 1));
                int s1 = Math.Clamp((int)(Math.Min(offset, onset + 0.12) * SampleRate), s0 + 1, mono16k.Length);
                double sum = 0;
                for (int i = s0; i < s1; i++) sum += (double)mono16k[i] * mono16k[i];
                float rms = s1 > s0 ? (float)Math.Sqrt(sum / (s1 - s0)) : 0f;
                rawRms[idx++] = rms;
                if (rms > maxRms) maxRms = rms;
            }

            var list = new List<MuscriptorNote>(rawRms.Length);
            idx = 0;
            foreach (var n in rawNotes.EnumerateArray())
            {
                float norm = maxRms > 1e-6f ? Math.Clamp(rawRms[idx] / maxRms, 0f, 1f) : 0.75f;
                float amp = Math.Clamp(0.45f + 0.45f * norm, 0.3f, 0.98f);
                list.Add(new MuscriptorNote(
                    n.GetProperty("onset").GetDouble(),
                    n.GetProperty("offset").GetDouble(),
                    n.GetProperty("pitch").GetInt32(),
                    n.GetProperty("program").GetInt32(),
                    n.GetProperty("isDrum").GetBoolean(),
                    n.GetProperty("group").GetString() ?? "unknown",
                    amp));
                idx++;
            }

            return new MuscriptorResult(
                root.GetProperty("model").GetString() ?? Path.GetFileName(model),
                root.GetProperty("device").GetString() ?? "",
                root.GetProperty("backend").GetString() ?? "",
                root.GetProperty("loadMs").GetDouble(),
                root.GetProperty("transcribeMs").GetDouble(),
                root.GetProperty("rtf").GetDouble(),
                list);
        }
        finally
        {
            try { File.Delete(tmpWav); } catch { }
            try { File.Delete(tmpJson); } catch { }
        }
    }
}
