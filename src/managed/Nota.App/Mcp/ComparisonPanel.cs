// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Nota.Application.Localization;
using Nota.Mcp.Tools;

namespace Nota.App;

// Owned, non-modal audition panel. The same controller serves MCP and the buttons.
internal sealed class ComparisonPanel : IComparisonPanel
{
    private sealed class AuditionWindow : NotaWindow
    {
        public AuditionWindow(Control body) => SetBody(body);
    }

    private Window? _window;
    private readonly List<Button> _choices = new();
    private readonly Dictionary<string, CheckBox> _switches = new();
    private TextBlock? _status;
    private Func<string, int, ComparisonState>? _action;

    public void Show(ComparisonState state, Func<string, int, ComparisonState> action)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop
            || desktop.MainWindow is not { } owner) return;
        _action = null;
        _window?.Close();
        _choices.Clear();
        _switches.Clear();
        _action = action;
        var body = new StackPanel { Margin = new Thickness(18), Spacing = 12 };
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = NotaPalette.TextSecondary };
        var choices = new WrapPanel();
        for (int i = 0; i < state.Labels.Length; ++i)
        {
            int index = i;
            var button = new Button { MinWidth = 72, Margin = new Thickness(0, 0, 5, 5),
                HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => Run("select", index);
            _choices.Add(button);
            choices.Children.Add(button);
        }
        body.Children.Add(choices);
        body.Children.Add(_status);
        var switches = new WrapPanel();
        foreach (var (key, text) in new[] { ("match", Loc.T("comparison.match")), ("loop", Loc.T("comparison.loop")),
                                            ("solo", Loc.T("comparison.solo")), ("blind", Loc.T("comparison.blind")) })
        {
            var box = new CheckBox { Content = text, Margin = new Thickness(0, 0, 16, 5) };
            box.Click += (_, _) => Run(key);
            switches.Children.Add(box);
            _switches.Add(key, box);
        }
        body.Children.Add(switches);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var keep = new Button { Content = Loc.T("comparison.keep"), Classes = { "primary" } };
        keep.Click += (_, _) => Run("keep");
        var restore = new Button { Content = Loc.T("comparison.restore"), Classes = { "ghost" } };
        restore.Click += (_, _) => Run("restore");
        commands.Children.Add(keep);
        commands.Children.Add(restore);
        body.Children.Add(commands);
        var window = new AuditionWindow(body)
        {
            Title = Loc.T("comparison.title"), Width = 460, MinWidth = 360, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = NotaPalette.Panel,
            ShowInTaskbar = false, CanResize = false
        };
        _window = window;
        window.Closed += (_, _) =>
        {
            if (_window != window) return;
            _window = null;
            Run("restore");
        };
        Update(state);
        window.Show(owner);
    }

    private void Run(string action, int index = -1)
    {
        try { _action?.Invoke(action, index); }
        catch (Exception ex) { if (_status != null) _status.Text = ex.Message; }
    }

    public void Update(ComparisonState state)
    {
        if (!state.Active)
        {
            _action = null;
            _window?.Close();
            return;
        }
        if (_window == null || _status == null) return;
        for (int i = 0; i < _choices.Count; ++i)
        {
            var b = _choices[i];
            b.Content = state.Labels[i];
            b.Background = i == state.Selected ? NotaPalette.Accent : NotaPalette.SurfaceRaised;
            b.Foreground = i == state.Selected ? NotaPalette.TextOnAccent : NotaPalette.TextPrimary;
        }
        _switches["match"].IsChecked = state.Matched;
        _switches["match"].IsEnabled = state.CanMatch;
        _switches["solo"].IsChecked = state.Solo;
        _switches["loop"].IsChecked = state.Loop;
        _switches["blind"].IsChecked = state.Blind;
        _status.Text = Loc.F("comparison.beats", state.StartBeat.ToString("0.##"), state.EndBeat.ToString("0.##")) +
            "   ·   " + (state.Solo ? Loc.T("comparison.solo") : Loc.T("comparison.in_mix")) +
            (state.Matched ? "   ·   " + Loc.T("comparison.matched") : "");
    }
}
