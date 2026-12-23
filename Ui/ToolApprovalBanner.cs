// Inline non-blocking tool approval banner shown above the composer with action-matched icons and styling.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class ToolApprovalBanner
{
    private readonly Border _host;
    private readonly Border _iconBadge;
    private readonly TextBlock _title;
    private readonly TextBlock _detail;
    private readonly Button _allowOnce;
    private readonly Button _allowChat;
    private readonly Button _autoWorkspace;
    private readonly Button _deny;
    private readonly HashSet<string> _sessionAllowed = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource<bool> _pending;
    private string _pendingKey = "";
    private readonly Action _onSwitchWorkspaceAuto;

    public ToolApprovalBanner(
        Border host, Border iconBadge, TextBlock title, TextBlock detail,
        Button allowOnce, Button allowChat, Button autoWorkspace, Button deny,
        Action onSwitchWorkspaceAuto)
    {
        _host = host;
        _iconBadge = iconBadge;
        _title = title;
        _detail = detail;
        _allowOnce = allowOnce;
        _allowChat = allowChat;
        _autoWorkspace = autoWorkspace;
        _deny = deny;
        _onSwitchWorkspaceAuto = onSwitchWorkspaceAuto;

        _allowOnce.Click += (_, _) => Resolve(true);
        _allowChat.Click += (_, _) => { if (_pendingKey.Length > 0) _sessionAllowed.Add(_pendingKey); Resolve(true); };
        _autoWorkspace.Click += (_, _) => { _onSwitchWorkspaceAuto?.Invoke(); Resolve(true); };
        _deny.Click += (_, _) => Resolve(false);
    }

    public bool IsVisible => _host.Visibility == Visibility.Visible;

    public bool HandleKey(KeyEventArgs e)
    {
        if (!IsVisible || _pending == null) return false;
        if (e.Key == Key.Escape) { Resolve(false); e.Handled = true; return true; }
        if (e.Key == Key.Y && Keyboard.Modifiers == ModifierKeys.None && !IsTypingInDraft())
        { Resolve(true); e.Handled = true; return true; }
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.None && !IsTypingInDraft())
        { if (_pendingKey.Length > 0) _sessionAllowed.Add(_pendingKey); Resolve(true); e.Handled = true; return true; }
        return false;
    }

    private bool IsTypingInDraft() => Keyboard.FocusedElement is TextBox or PasswordBox;

    public void ResetSession() => _sessionAllowed.Clear();

    public void CancelPending() => Resolve(false);

    public bool RequestApproval(string title, string detail, Func<bool> isCancelled)
    {
        if (isCancelled() || _host.Dispatcher.HasShutdownStarted) return false;
        var key = (title ?? "").Trim();
        if (_sessionAllowed.Contains(key)) return true;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _host.Dispatcher.Invoke(() =>
            {
                if (isCancelled()) { tcs.TrySetResult(false); return; }
                _pending?.TrySetResult(false);
                _pending = tcs;
                _pendingKey = key;
                _title.Text = title ?? "Allow tool action?";
                _detail.Text = (detail ?? "").Trim();
                ApplyTheme(key);
                var isWsAuto = string.Equals(LocalAgenticHydra.App.Settings.ToolPermissionMode, "WorkspaceAuto", StringComparison.OrdinalIgnoreCase);
                _autoWorkspace.Visibility = !isWsAuto && (key.Contains("file", StringComparison.OrdinalIgnoreCase) || key.Contains("move", StringComparison.OrdinalIgnoreCase))
                    ? Visibility.Visible : Visibility.Collapsed;
                _host.Visibility = Visibility.Visible;
                Animations.Ease(_host, UIElement.OpacityProperty, 0, 1, 140);
            });
        }
        catch (TaskCanceledException) { return false; }
        catch (InvalidOperationException) { return false; }

        while (!tcs.Task.Wait(35))
        {
            if (isCancelled()) { _host.Dispatcher.BeginInvoke(() => Resolve(false)); return false; }
        }
        return tcs.Task.Result;
    }

    private void ApplyTheme(string key)
    {
        var (icon, fg, bg, border) =
            key.Contains("delete", StringComparison.OrdinalIgnoreCase) ? ("trash-2", "#F59A9A", "#361D22", "#6E3A3F") :
            key.Contains("command", StringComparison.OrdinalIgnoreCase) || key.Contains("shell", StringComparison.OrdinalIgnoreCase) ? ("terminal", "#F3C37A", "#322716", "#6E562E") :
            key.Contains("web", StringComparison.OrdinalIgnoreCase) || key.Contains("fetch", StringComparison.OrdinalIgnoreCase) || key.Contains("download", StringComparison.OrdinalIgnoreCase) ? ("globe", "#77B9FE", "#1A2E44", "#3F648C") :
            key.Contains("file", StringComparison.OrdinalIgnoreCase) || key.Contains("move", StringComparison.OrdinalIgnoreCase) ? ("file-code", "#9BE7B5", "#193026", "#396B54") :
            ("shield", "#77B9FE", "#1A2E44", "#3F648C");

        _host.BorderBrush = MarkdownParser.GetBrush(border);
        if (_iconBadge != null)
        {
            _iconBadge.Background = MarkdownParser.GetBrush(bg);
            _iconBadge.BorderBrush = MarkdownParser.GetBrush(border);
            _iconBadge.Child = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { Icons.Create(icon, 15, fg) }
            };
        }
        _allowOnce.Content = Icons.ButtonLabel("check", "Allow once", "#B8F2CB", 12, 5);
        _allowChat.Content = Icons.ButtonLabel("shield-check", "Allow in chat", "#B4D8FF", 12, 5);
        _autoWorkspace.Content = Icons.ButtonLabel("folder-open", "Workspace Auto", "#F3C37A", 12, 5);
        _deny.Content = Icons.ButtonLabel("x", "Deny", "#F59A9A", 12, 5);
    }

    private void Resolve(bool allowed)
    {
        var cur = _pending;
        _pending = null;
        _pendingKey = "";
        _host.Visibility = Visibility.Collapsed;
        cur?.TrySetResult(allowed);
    }
}
