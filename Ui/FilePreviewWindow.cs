// In-app syntax-highlighted source editor (Ctrl+S), live auto-reloading WebView2 HTML preview, and JS error capture.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Helpers;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class FilePreviewWindow : Window
{
    public static Action<string> SendErrorsToAiHandler { get; set; }

    private readonly string _fullPath;
    private readonly string _inlineHtml;
    private readonly bool _isHtml;
    private readonly TextBlock _codeBlock;
    private readonly TextBox _editor;
    private readonly ScrollViewer _sourceView;
    private readonly Grid _previewHost;
    private readonly List<string> _consoleErrors = new();
    private readonly Button _errorsBtn;
    private WebView2 _webView;
    private FileSystemWatcher _watcher;
    private bool _webInitStarted;
    private bool _editing;

    private FilePreviewWindow(string fullPath, string relLabel, string inlineHtml = null)
    {
        _fullPath = fullPath;
        _inlineHtml = inlineHtml;
        var ext = !string.IsNullOrEmpty(fullPath) ? Path.GetExtension(fullPath).ToLowerInvariant() : ".html";
        _isHtml = inlineHtml != null || ext is ".html" or ".htm" or ".svg";

        Title = string.IsNullOrWhiteSpace(relLabel) ? (string.IsNullOrEmpty(fullPath) ? "Live Preview" : Path.GetFileName(fullPath)) : relLabel;
        Width = 940;
        Height = 660;
        MinWidth = 500;
        MinHeight = 360;
        Background = MarkdownParser.GetBrush("#141920");
        Foreground = MarkdownParser.GetBrush("#ECF2FA");
        FontFamily = new FontFamily("Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel();
        var topBar = new Border
        {
            Background = MarkdownParser.GetBrush("#1B2430"),
            BorderBrush = MarkdownParser.GetBrush("#304054"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8, 12, 8)
        };
        var barDock = new DockPanel();
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnStyle = Application.Current?.TryFindResource("MiniActionButton") as Style;

        Button MakeBtn(string icon, string label, string fg, Action onClick, string tip = null)
        {
            var b = new Button
            {
                Style = btnStyle,
                Content = Icons.ButtonLabel(icon, label, fg, 11.5, 5),
                Foreground = MarkdownParser.GetBrush(fg),
                Background = MarkdownParser.GetBrush("#233040"),
                BorderBrush = MarkdownParser.GetBrush("#34475E"),
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = tip ?? label
            };
            b.Click += (_, _) => onClick();
            return b;
        }

        _codeBlock = new TextBlock
        {
            FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
            FontSize = MarkdownParser.CodeFontSize,
            TextWrapping = TextWrapping.NoWrap,
            Padding = new Thickness(14, 10, 14, 10)
        };
        _editor = new TextBox
        {
            FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
            FontSize = MarkdownParser.CodeFontSize,
            Background = MarkdownParser.GetBrush("#0E141B"),
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            CaretBrush = MarkdownParser.GetBrush("#77B9FE"),
            BorderThickness = new Thickness(0),
            AcceptsReturn = true,
            AcceptsTab = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12, 10, 12, 10),
            Visibility = Visibility.Collapsed
        };
        _sourceView = new ScrollViewer
        {
            Content = _codeBlock,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = MarkdownParser.GetBrush("#10151C")
        };
        _previewHost = new Grid
        {
            Visibility = Visibility.Collapsed,
            Background = MarkdownParser.GetBrush("#0E1217")
        };

        void ShowSource()
        {
            _editing = false;
            _editor.Visibility = Visibility.Collapsed;
            _sourceView.Visibility = Visibility.Visible;
            _previewHost.Visibility = Visibility.Collapsed;
            LoadSource();
        }

        void ShowEditor()
        {
            if (string.IsNullOrEmpty(_fullPath) || !File.Exists(_fullPath)) return;
            _editing = true;
            _sourceView.Visibility = Visibility.Collapsed;
            _previewHost.Visibility = Visibility.Collapsed;
            _editor.Text = File.ReadAllText(_fullPath, Encoding.UTF8);
            _editor.Visibility = Visibility.Visible;
            _editor.Focus();
        }

        void ShowPreview()
        {
            _editing = false;
            _editor.Visibility = Visibility.Collapsed;
            _sourceView.Visibility = Visibility.Collapsed;
            _previewHost.Visibility = Visibility.Visible;
            _ = EnsurePreviewLoadedAsync();
        }

        _errorsBtn = MakeBtn("alert-triangle", "0 errors", "#F3C37A", () =>
        {
            if (_consoleErrors.Count == 0) return;
            var msg = $"Fix these JavaScript/runtime errors in `{Title}`:\n\n" + string.Join("\n", _consoleErrors.Select(e => $"- {e}"));
            SendErrorsToAiHandler?.Invoke(msg);
            MarkdownParser.ToolNoticeHandler?.Invoke("ok", "Sent preview errors to chat composer.");
        }, "Send captured JS console errors to AI");
        _errorsBtn.Visibility = Visibility.Collapsed;

        if (_isHtml)
        {
            btns.Children.Add(MakeBtn("code", "Source", "#DCE7F5", ShowSource));
            btns.Children.Add(MakeBtn("eye", "Preview", "#9ACDFF", ShowPreview));
            btns.Children.Add(MakeBtn("columns-2", "Desktop", "#B9C7D8", () => SetPreviewWidth(double.NaN)));
            btns.Children.Add(MakeBtn("columns-2", "Mobile", "#B9C7D8", () => SetPreviewWidth(412)));
        }
        if (!string.IsNullOrEmpty(_fullPath))
        {
            btns.Children.Add(MakeBtn("pencil", "Edit", "#F3C37A", ShowEditor, "Edit file (Ctrl+S to save)"));
            btns.Children.Add(MakeBtn("save", "Save", "#9BE7B5", SaveEditor, "Save changes (creates checkpoint)"));
        }
        btns.Children.Add(_errorsBtn);
        btns.Children.Add(MakeBtn("refresh-cw", "Reload", "#B9C7D8", () => { if (_previewHost.Visibility == Visibility.Visible) _ = ReloadPreviewAsync(); else LoadSource(); }));
        if (!string.IsNullOrEmpty(_fullPath))
        {
            btns.Children.Add(MakeBtn("folder-open", "Explorer", "#B9C7D8", () => { try { Process.Start("explorer.exe", $"/select,\"{_fullPath}\""); } catch { } }));
            if (_isHtml)
                btns.Children.Add(MakeBtn("external-link", "Browser", "#9ACDFF", () => { try { Process.Start(new ProcessStartInfo(_fullPath) { UseShellExecute = true }); } catch { } }));
        }
        btns.Children.Add(MakeBtn("copy", "Copy", "#B9C7D8", () =>
        {
            try
            {
                var txt = _inlineHtml ?? (File.Exists(_fullPath) ? File.ReadAllText(_fullPath) : "");
                Clipboard.SetText(txt);
                MarkdownParser.ToolNoticeHandler?.Invoke("ok", "Copied source.");
            }
            catch { }
        }));

        barDock.Children.Add(btns);
        DockPanel.SetDock(btns, Dock.Right);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(Icons.Badge(_isHtml ? "globe" : "file-code", "#77B9FE", "#1A2E44", 26, 13, 6));
        titleRow.Children.Add(new TextBlock
        {
            Text = Title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Margin = new Thickness(8, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        barDock.Children.Add(titleRow);
        topBar.Child = barDock;
        root.Children.Add(topBar);
        DockPanel.SetDock(topBar, Dock.Top);

        var body = new Grid();
        body.Children.Add(_sourceView);
        body.Children.Add(_editor);
        body.Children.Add(_previewHost);
        root.Children.Add(body);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _editing) { SaveEditor(); e.Handled = true; }
        };
        Closed += (_, _) => { _watcher?.Dispose(); };

        LoadSource();
        if (_isHtml) ShowPreview();
        StartWatcher();
    }

    public static void Open(Window owner, string fullPath, string relLabel = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return;
        new FilePreviewWindow(fullPath, relLabel) { Owner = owner }.Show();
    }

    public static void OpenSnippet(Window owner, string code, string lang)
    {
        var html = string.Equals(lang, "svg", StringComparison.OrdinalIgnoreCase)
            ? $"<!doctype html><html><body style='margin:0;background:#10151c;display:grid;place-items:center;min-height:100vh'>{code}</body></html>"
            : code;
        new FilePreviewWindow(null, $"Inline {lang?.ToUpperInvariant() ?? "HTML"} preview", html) { Owner = owner }.Show();
    }

    private void SaveEditor()
    {
        if (!_editing || string.IsNullOrEmpty(_fullPath)) return;
        try
        {
            var cpId = FileCheckpointStore.CaptureBeforeWrite("manual", "edit", _fullPath, Title);
            File.WriteAllText(_fullPath, _editor.Text, new UTF8Encoding(false));
            FileCheckpointStore.RecordAfterWrite(cpId, _fullPath);
            MarkdownParser.ToolNoticeHandler?.Invoke("ok", $"Saved {Path.GetFileName(_fullPath)}.");
            if (_isHtml) _ = ReloadPreviewAsync();
        }
        catch (Exception ex) { MarkdownParser.ToolNoticeHandler?.Invoke("err", ex.Message); }
    }

    private void StartWatcher()
    {
        if (string.IsNullOrEmpty(_fullPath) || !File.Exists(_fullPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(_fullPath);
            if (string.IsNullOrEmpty(dir)) return;
            _watcher = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size, EnableRaisingEvents = true };
            long lastReload = 0;
            void Trigger(object _, FileSystemEventArgs e)
            {
                var now = Environment.TickCount64;
                if (now - lastReload < 350) return;
                lastReload = now;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_editing) return;
                    if (_previewHost.Visibility == Visibility.Visible) _ = ReloadPreviewAsync();
                    else LoadSource();
                });
            }
            _watcher.Changed += Trigger;
            _watcher.Created += Trigger;
        }
        catch { }
    }

    private void LoadSource()
    {
        _codeBlock.Inlines.Clear();
        try
        {
            var text = _inlineHtml ?? File.ReadAllText(_fullPath, Encoding.UTF8);
            var lang = _inlineHtml != null ? "html" : Path.GetExtension(_fullPath).TrimStart('.');
            SyntaxHighlighter.AddHighlightedRuns(_codeBlock.Inlines, text, lang);
        }
        catch (Exception ex)
        {
            _codeBlock.Inlines.Add(new Run($"Could not read file: {ex.Message}") { Foreground = MarkdownParser.GetBrush("#F59A9A") });
        }
    }

    private void SetPreviewWidth(double w)
    {
        if (_webView == null) return;
        _webView.Width = w;
        _webView.HorizontalAlignment = double.IsNaN(w) ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
    }

    private async Task EnsurePreviewLoadedAsync()
    {
        if (_webInitStarted) { await ReloadPreviewAsync(); return; }
        _webInitStarted = true;
        try
        {
            _webView = new WebView2();
            _previewHost.Children.Add(_webView);
            Directory.CreateDirectory(AppPaths.WebViewDir);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: AppPaths.WebViewDir);
            await _webView.EnsureCoreWebView2Async(env);
            await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                "window.addEventListener('error', e => window.chrome?.webview?.postMessage({type:'err', msg: String(e.message || e.error)}));" +
                "window.addEventListener('unhandledrejection', e => window.chrome?.webview?.postMessage({type:'err', msg: String(e.reason)}));" +
                "const _oe = console.error; console.error = (...a) => { window.chrome?.webview?.postMessage({type:'err', msg: a.join(' ')}); _oe.apply(console, a); };");
            _webView.CoreWebView2.WebMessageReceived += (_, e) =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                    if (doc.RootElement.TryGetProperty("msg", out var m))
                    {
                        var msg = m.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(msg))
                        {
                            _consoleErrors.Add(msg);
                            Dispatcher.BeginInvoke(() =>
                            {
                                _errorsBtn.Content = Icons.ButtonLabel("alert-triangle", $"{_consoleErrors.Count} error{(_consoleErrors.Count == 1 ? "" : "s")}", "#F3C37A", 11.5, 5);
                                _errorsBtn.Visibility = Visibility.Visible;
                            });
                        }
                    }
                }
                catch { }
            };
            await ReloadPreviewAsync();
        }
        catch (Exception ex)
        {
            _previewHost.Children.Clear();
            _previewHost.Children.Add(new TextBlock
            {
                Text = $"Live preview unavailable: {ex.Message}",
                Foreground = MarkdownParser.GetBrush("#F59A9A"),
                Margin = new Thickness(16),
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private Task ReloadPreviewAsync()
    {
        if (_webView?.CoreWebView2 == null) return Task.CompletedTask;
        _consoleErrors.Clear();
        _errorsBtn.Visibility = Visibility.Collapsed;
        try
        {
            if (_inlineHtml != null) _webView.CoreWebView2.NavigateToString(_inlineHtml);
            else _webView.CoreWebView2.Navigate(new Uri(_fullPath).AbsoluteUri);
        }
        catch { }
        return Task.CompletedTask;
    }
}
