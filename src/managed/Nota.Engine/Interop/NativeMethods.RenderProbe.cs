// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.Runtime.InteropServices;

namespace Nota.Engine.Interop;

internal static partial class NativeMethods
{
    [LibraryImport(Library, EntryPoint = "nota_probe_monitor_gain")]
    internal static partial float MonitorGain(EngineHandle engine, int track, int write, float value);

    [LibraryImport(Library, EntryPoint = "nota_probe_configure")]
    internal static unsafe partial int ProbeConfigure(EngineHandle engine, int* triples, int count,
        double seconds, int profile);

    [LibraryImport(Library, EntryPoint = "nota_probe_row")]
    internal static unsafe partial int ProbeRow(EngineHandle engine, int kind, int track, int index, double* row);

    [LibraryImport(Library, EntryPoint = "nota_probe_read")]
    internal static unsafe partial int ProbeRead(EngineHandle engine, int slot, float* stereo, int frames, double* stamps);
}
