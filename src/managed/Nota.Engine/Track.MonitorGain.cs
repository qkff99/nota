// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using Nota.Engine.Interop;

namespace Nota.Engine;

public sealed partial class Track
{
    /// <summary>Temporary post-fader trim for live comparison, independent of automation and offline export.</summary>
    public float MonitorGain
    {
        get
        {
            EnsureAvailable();
            return NativeMethods.MonitorGain(_engine.Handle, Id, 0, 0);
        }
    }

    /// <summary>Set a live-only monitor factor. Use unity to restore normal monitoring.</summary>
    public void SetMonitorGain(float gain)
    {
        EnsureAvailable();
        if (!float.IsFinite(gain) || gain < 0 || gain > 1)
            throw new ArgumentOutOfRangeException(nameof(gain));
        if (NativeMethods.MonitorGain(_engine.Handle, Id, 1, gain) < 0)
            throw new InvalidOperationException("Select a regular track for monitoring.");
    }
}
