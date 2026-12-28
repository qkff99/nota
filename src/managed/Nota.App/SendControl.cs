// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Nota.Application.Editing;
using Nota.Application.Localization;
using Nota.Engine;
using Track = Nota.Engine.Track;

namespace Nota.App;

internal static class SendControl
{
    internal static Control View(Control content, int count) => count <= 2 ? content : new ScrollViewer
    {
        Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private sealed class Gesture
    {
        private readonly Track _track;
        private readonly int _bus;
        private readonly MixGesture? _edit;
        private readonly Action<double>? _changed;

        public Gesture(Control control, Track track, int bus, Mixer? mixer, Action<double>? changed)
        {
            _track = track;
            _bus = bus;
            _changed = changed;
            _edit = mixer is null ? null : new MixGesture(mixer, MixGestureTarget.Send(track.Id, bus));
            var pre = new MenuItem { Header = Loc.T("send.pre_fader"), ToggleType = MenuItemToggleType.CheckBox };
            var menu = new ContextMenu { Items = { pre } };
            menu.Opened += (_, _) => pre.IsChecked = track.IsAvailable && track.GetSendPre(bus);
            pre.Click += (_, _) => { if (track.IsAvailable) track.SetSendPre(bus, !track.GetSendPre(bus)); };
            control.ContextMenu = menu;
        }

        public void Begin()
        {
            if (!_track.IsAvailable) return;
            _edit?.Begin();
            _track.Automation.BeginWrite(AutomationTarget.Send, _bus, -1, "");
        }

        public void Set(double value)
        {
            if (!_track.IsAvailable) return;
            void Write(double v) => _track.SetSend(_bus, (float)v);
            if (_edit is null) Write(value);
            else _edit.Change(value, Write);
            _changed?.Invoke(value);
        }

        public void End()
        {
            if (_track.IsAvailable) _track.Automation.EndWrite(AutomationTarget.Send, _bus, -1, "");
            _edit?.End();
        }
    }

    public static void Attach(Knob knob, Track track, int bus, Mixer? mixer, Action<double>? changed = null)
    {
        var g = new Gesture(knob, track, bus, mixer, changed);
        knob.GestureBegin += g.Begin;
        knob.ValueChanged += g.Set;
        knob.GestureEnd += g.End;
    }

    public static void Attach(MiniFader fader, Track track, int bus, Mixer mixer)
    {
        var g = new Gesture(fader, track, bus, mixer, null);
        fader.GestureBegin += g.Begin;
        fader.ValueChanged += g.Set;
        fader.GestureEnd += g.End;
    }
}
