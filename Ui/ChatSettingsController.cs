// Controls the in-window Chat Settings popup, animated tab underline, and drag-to-switch tabs.
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Ui.Helpers;
using WinForms = System.Windows.Forms;

namespace LocalAgenticHydra.Ui.Chat;

internal sealed class ChatSettingsController
{
    private readonly ChatWindow _win;
    private readonly Action<bool> _onSaved;
    private readonly Button[] _tabs;
    private readonly StackPanel[] _panels;
    private int _activeIdx;
    private bool _draggingTabs;
    private Point _dragStart;
    private bool _dragMoved;
    private bool _loading;

    public ChatSettingsController(ChatWindow win, Action<bool> onSaved)
    {
        _win = win;
        _onSaved = onSaved;
        _tabs = [win.SettingsTabGeneral, win.SettingsTabAppearance, win.SettingsTabTools, win.SettingsTabGeneration];
        _panels = [win.SettingsPanelGeneral, win.SettingsPanelAppearance, win.SettingsPanelTools, win.SettingsPanelGeneration];

        PopulateChoices();
        WireEvents();
    }

    public void Toggle() => _win.ChatSettingsPopup.IsOpen = !_win.ChatSettingsPopup.IsOpen;

    private void PopulateChoices()
    {
        _win.SettingsOpenChatBox.ItemsSource = new[] { "Ask", "Always", "Never" };
        _win.SettingsAutoStartBox.ItemsSource = new[] { "Ask", "Always", "Never" };
        _win.SettingsSendShortcutBox.ItemsSource = new[] { "Enter", "Ctrl+Enter" };
        _win.SettingsToolDensityBox.ItemsSource = new[] { "Compact", "Standard", "Detailed" };
        _win.SettingsToolProfileBox.ItemsSource = new[] { "Basic", "Coding", "Full" };
        _win.SettingsThinkingEffortBox.ItemsSource = new[] { "Off", "Low", "Medium", "High" };

        _win.SettingsThinkingPatternBox.SelectedValuePath = "Id";
        _win.SettingsThinkingPatternBox.ItemsSource = ThinkingPatterns.All;
    }

    private void WireEvents()
    {
        _win.ChatSettingsPopup.Opened += (_, _) =>
        {
            _win.SettingsStatusText.Text = "";
            _win.SettingsStatusText.Visibility = Visibility.Collapsed;
            LoadFromSettings(App.Settings);
            SelectTab(0, animate: false);
            _win.Dispatcher.BeginInvoke(() => MoveIndicator(_activeIdx, animate: false), System.Windows.Threading.DispatcherPriority.Loaded);
        };

        foreach (var tab in _tabs)
            tab.Click += Tab_OnClick;

        _win.SettingsTabStrip.PreviewMouseLeftButtonDown += TabStrip_OnPreviewMouseLeftButtonDown;
        _win.SettingsTabStrip.PreviewMouseMove += TabStrip_OnPreviewMouseMove;
        _win.SettingsTabStrip.PreviewMouseLeftButtonUp += (_, _) => StopTabDrag();
        _win.SettingsTabStrip.LostMouseCapture += (_, _) => _draggingTabs = false;

        _win.SettingsBrowseWorkspaceBtn.Click += BrowseWorkspace_OnClick;

        foreach (var cb in new[]
        {
            _win.SettingsOpenChatBox, _win.SettingsAutoStartBox, _win.SettingsSendShortcutBox,
            _win.SettingsToolDensityBox, _win.SettingsToolProfileBox, _win.SettingsThinkingPatternBox, _win.SettingsThinkingEffortBox
        })
            cb.SelectionChanged += (_, _) => ApplyChanges();

        foreach (var chk in new[]
        {
            _win.SettingsAutoTitlesCheck, _win.SettingsExpandThinkingCheck, _win.SettingsThinkingRandomCheck, _win.SettingsTokenFadeCheck,
            _win.SettingsHidePartialMarkdownCheck, _win.SettingsSmoothScrollCheck, _win.SettingsEnableToolsCheck, _win.SettingsAllowWebFetchCheck, _win.SettingsEnableShellCheck
        })
        {
            chk.Checked += (_, _) => ApplyChanges();
            chk.Unchecked += (_, _) => ApplyChanges();
        }

        foreach (var tb in new[] { _win.SettingsWorkspaceBox, _win.SettingsReplyTokensBox, _win.SettingsTemperatureBox })
            tb.LostFocus += (_, _) => ApplyChanges();
    }

    private void LoadFromSettings(AppSettings cfg)
    {
        _loading = true;
        try
        {
            _win.SettingsOpenChatBox.SelectedItem = cfg.OpenChatOnLaunch ?? "Ask";
            _win.SettingsAutoStartBox.SelectedItem = cfg.ChatAutoStart ?? "Ask";
            _win.SettingsSendShortcutBox.SelectedItem = cfg.SendShortcut ?? "Enter";
            _win.SettingsAutoTitlesCheck.IsChecked = cfg.AutoTitles;
            _win.SettingsExpandThinkingCheck.IsChecked = cfg.ExpandThinking;

            _win.SettingsToolDensityBox.SelectedItem = cfg.ToolCallDensity ?? "Standard";
            _win.SettingsThinkingPatternBox.SelectedValue = ThinkingPatterns.Get(cfg.ThinkingPattern).Id;
            _win.SettingsThinkingRandomCheck.IsChecked = cfg.ThinkingRandom;
            _win.SettingsTokenFadeCheck.IsChecked = cfg.TokenFade;
            _win.SettingsHidePartialMarkdownCheck.IsChecked = cfg.HidePartialMarkdown;
            _win.SettingsSmoothScrollCheck.IsChecked = cfg.SmoothScroll;

            _win.SettingsEnableToolsCheck.IsChecked = cfg.EnableTools;
            _win.SettingsAllowWebFetchCheck.IsChecked = cfg.AllowWebFetch;
            _win.SettingsEnableShellCheck.IsChecked = cfg.EnableShellTool;
            _win.SettingsToolProfileBox.SelectedItem = cfg.ToolProfile is "Basic" or "Coding" or "Full" ? cfg.ToolProfile : "Full";
            _win.SettingsWorkspaceBox.Text = cfg.ToolsWorkspace ?? "";

            _win.SettingsReplyTokensBox.Text = cfg.ReplyTokens.ToString(CultureInfo.InvariantCulture);
            _win.SettingsTemperatureBox.Text = cfg.Temperature ?? "";
            _win.SettingsThinkingEffortBox.SelectedItem = cfg.ThinkingEffort ?? "Medium";
        }
        finally
        {
            _loading = false;
        }
    }

    private void SelectTab(int idx, bool animate)
    {
        idx = Math.Clamp(idx, 0, _tabs.Length - 1);
        _activeIdx = idx;

        for (var i = 0; i < _tabs.Length; i++)
        {
            var on = i == idx;
            _tabs[i].Foreground = MarkdownParser.GetBrush(on ? "#ECF2FA" : "#8EA0B5");
            _tabs[i].FontWeight = on ? FontWeights.SemiBold : FontWeights.Medium;
            _panels[i].Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        if (animate)
        {
            var activePanel = _panels[idx];
            activePanel.Opacity = 0;
            activePanel.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(150))));
        }

        MoveIndicator(idx, animate);
    }

    private void MoveIndicator(int idx, bool animate)
    {
        var strip = _win.SettingsTabStrip;
        if (strip.ActualWidth <= 0) return;
        var colW = strip.ActualWidth / _tabs.Length;
        var targetW = Math.Max(48, colW - 20);
        var targetX = idx * colW + (colW - targetW) / 2.0;

        if (!animate)
        {
            _win.SettingsIndicatorTx.BeginAnimation(TranslateTransform.XProperty, null);
            _win.SettingsTabIndicator.BeginAnimation(FrameworkElement.WidthProperty, null);
            _win.SettingsIndicatorTx.X = targetX;
            _win.SettingsTabIndicator.Width = targetW;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(210));
        _win.SettingsIndicatorTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetX, dur) { EasingFunction = ease });
        _win.SettingsTabIndicator.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(targetW, dur) { EasingFunction = ease });
    }

    private void Tab_OnClick(object sender, RoutedEventArgs e)
    {
        if (_dragMoved) { _dragMoved = false; return; }
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out var idx) && idx != _activeIdx)
            SelectTab(idx, animate: true);
    }

    private void TabStrip_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(_win.SettingsTabStrip);
        _dragMoved = false;
        _draggingTabs = true;
    }

    private void TabStrip_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingTabs) return;
        if (e.LeftButton != MouseButtonState.Pressed) { StopTabDrag(); return; }

        var pos = e.GetPosition(_win.SettingsTabStrip);
        if (!_dragMoved)
        {
            if (Math.Abs(pos.X - _dragStart.X) < 6) return;
            _dragMoved = true;
            _win.SettingsTabStrip.CaptureMouse();
        }

        var colW = _win.SettingsTabStrip.ActualWidth / _tabs.Length;
        if (colW <= 0) return;
        var idx = Math.Clamp((int)(pos.X / colW), 0, _tabs.Length - 1);
        if (idx != _activeIdx) SelectTab(idx, animate: true);
    }

    private void StopTabDrag()
    {
        if (!_draggingTabs) return;
        _draggingTabs = false;
        if (_win.SettingsTabStrip.IsMouseCaptured) _win.SettingsTabStrip.ReleaseMouseCapture();
    }

    private void BrowseWorkspace_OnClick(object sender, RoutedEventArgs e)
    {
        _win.ChatSettingsPopup.StaysOpen = true;
        try
        {
            using var dlg = new WinForms.FolderBrowserDialog
            {
                Description = "Select workspace folder for file tools",
                SelectedPath = string.IsNullOrWhiteSpace(_win.SettingsWorkspaceBox.Text) ? AppPaths.WorkspaceDir : _win.SettingsWorkspaceBox.Text
            };
            if (dlg.ShowDialog() == WinForms.DialogResult.OK)
            {
                _win.SettingsWorkspaceBox.Text = dlg.SelectedPath;
                ApplyChanges();
            }
        }
        finally
        {
            _win.ChatSettingsPopup.StaysOpen = false;
            _win.ChatSettingsPopup.IsOpen = true;
        }
    }

    private void ApplyChanges()
    {
        if (_loading) return;

        var replyTok = App.Settings.ReplyTokens;
        if (int.TryParse(_win.SettingsReplyTokensBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTok))
        {
            if (parsedTok < 64)
            {
                _win.SettingsStatusText.Text = "Max reply tokens must be at least 64.";
                _win.SettingsStatusText.Visibility = Visibility.Visible;
                return;
            }
            replyTok = parsedTok;
        }
        else if (!string.IsNullOrWhiteSpace(_win.SettingsReplyTokensBox.Text))
        {
            _win.SettingsStatusText.Text = "Max reply tokens must be a valid number.";
            _win.SettingsStatusText.Visibility = Visibility.Visible;
            return;
        }

        var tempStr = _win.SettingsTemperatureBox.Text.Trim();
        if (!string.IsNullOrEmpty(tempStr) &&
            (!double.TryParse(tempStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var tempVal) || tempVal < 0 || tempVal > 2))
        {
            _win.SettingsStatusText.Text = "Temperature must be 0.0–2.0.";
            _win.SettingsStatusText.Visibility = Visibility.Visible;
            return;
        }

        _win.SettingsStatusText.Text = "";
        _win.SettingsStatusText.Visibility = Visibility.Collapsed;

        var next = App.Settings.Clone();
        var prevDensity = next.ToolCallDensity ?? "Standard";

        next.OpenChatOnLaunch = _win.SettingsOpenChatBox.SelectedItem?.ToString() ?? "Ask";
        next.ChatAutoStart = _win.SettingsAutoStartBox.SelectedItem?.ToString() ?? "Ask";
        next.SendShortcut = _win.SettingsSendShortcutBox.SelectedItem?.ToString() ?? "Enter";
        next.AutoTitles = _win.SettingsAutoTitlesCheck.IsChecked == true;
        next.ExpandThinking = _win.SettingsExpandThinkingCheck.IsChecked == true;

        next.ToolCallDensity = _win.SettingsToolDensityBox.SelectedItem?.ToString() ?? "Standard";
        next.ThinkingPattern = _win.SettingsThinkingPatternBox.SelectedValue?.ToString() ?? next.ThinkingPattern;
        next.ThinkingRandom = _win.SettingsThinkingRandomCheck.IsChecked == true;
        next.TokenFade = _win.SettingsTokenFadeCheck.IsChecked == true;
        next.HidePartialMarkdown = _win.SettingsHidePartialMarkdownCheck.IsChecked == true;
        next.SmoothScroll = _win.SettingsSmoothScrollCheck.IsChecked == true;

        next.EnableTools = _win.SettingsEnableToolsCheck.IsChecked == true;
        next.AllowWebFetch = _win.SettingsAllowWebFetchCheck.IsChecked == true;
        next.EnableShellTool = _win.SettingsEnableShellCheck.IsChecked == true;
        next.ToolProfile = _win.SettingsToolProfileBox.SelectedItem?.ToString() ?? "Full";
        next.ToolsWorkspace = _win.SettingsWorkspaceBox.Text.Trim();

        next.ReplyTokens = replyTok;
        next.Temperature = tempStr;
        next.ThinkingEffort = _win.SettingsThinkingEffortBox.SelectedItem?.ToString() ?? "Medium";

        SettingsStore.Save(next);
        App.Settings = next;
        MarkdownParser.ToolCallDensity = next.ToolCallDensity;
        MarkdownParser.ExpandThinking = next.ExpandThinking;
        var densityChanged = !string.Equals(prevDensity, next.ToolCallDensity, StringComparison.OrdinalIgnoreCase);

        _onSaved(densityChanged);
    }
}
