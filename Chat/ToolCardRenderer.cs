// Builds single tool-call cards with live progress bars, collapsible file previews, and action strips.
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Chat;

internal static class ToolCardRenderer
{
    public static BlockUIContainer BuildToolCard(string json)
    {
        string id = "", name = "tool", arg = "", status = "ok", detail = "", preview = "", diff = "", checkpointId = "";
        double progress = -1;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("id", out var iEl)) id = iEl.GetString() ?? "";
            if (r.TryGetProperty("name", out var n)) name = n.GetString() ?? "tool";
            if (r.TryGetProperty("arg", out var a)) arg = a.GetString() ?? "";
            if (r.TryGetProperty("status", out var s)) status = s.GetString() ?? "ok";
            if (r.TryGetProperty("detail", out var d)) detail = d.GetString() ?? "";
            if (r.TryGetProperty("preview", out var pv)) preview = pv.GetString() ?? "";
            if (r.TryGetProperty("diff", out var df)) diff = df.GetString() ?? "";
            if (r.TryGetProperty("checkpointId", out var cp)) checkpointId = cp.GetString() ?? "";
            if (r.TryGetProperty("progress", out var pEl) && pEl.ValueKind == JsonValueKind.Number)
                progress = pEl.GetDouble();
        }
        catch { /* Show fallback raw label while streaming. */ }

        var (label, accent, iconName) = ResolveToolMeta(name);
        var isErr = string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) ||
                    detail.StartsWith("Error:", StringComparison.OrdinalIgnoreCase);
        var isRunning = string.Equals(status, "running", StringComparison.OrdinalIgnoreCase);
        if (isRunning && !string.IsNullOrEmpty(id) && ToolProgressHub.TryGetLatest(id, out var snap))
        {
            if (!string.IsNullOrWhiteSpace(snap.Arg)) arg = snap.Arg;
            if (!string.IsNullOrWhiteSpace(snap.Detail)) detail = snap.Detail;
            if (snap.Progress >= 0) progress = snap.Progress;
            if (snap.DoneOk.HasValue)
            {
                isRunning = false;
                isErr = !snap.DoneOk.Value;
                status = isErr ? "error" : "ok";
            }
        }
        // For web_search, show the result count on the top row and the query underneath.
        var topSub = name == "web_search" ? detail : arg;
        var bottomSub = name == "web_search" ? arg : detail;
        var dotColor = isErr ? "#F59A9A" : isRunning ? "#77B9FE" : "#9BE7B5";

        var row = new DockPanel { LastChildFill = true };
        var animKey = !string.IsNullOrEmpty(id) ? id : $"{name}|{arg}|{topSub}";
        var shouldAnimate = MarkdownParser.AnimateToolCards && ToolCardEffects.TryMarkAnimated(animKey);
        row.Children.Add(ToolCardEffects.BuildToolStatusGlyph(isRunning, isErr, dotColor));
        DockPanel.SetDock(row.Children[^1], Dock.Right);

        var icon = Icons.Create(iconName, 14, accent);
        icon.Margin = new Thickness(0, 0, 8, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        DockPanel.SetDock(icon, Dock.Left);

        var density = MarkdownParser.ToolCallDensity ?? "Standard";
        var isCompact = string.Equals(density, "Compact", StringComparison.OrdinalIgnoreCase);
        var isDetailed = string.Equals(density, "Detailed", StringComparison.OrdinalIgnoreCase);

        row.MinHeight = isCompact ? 20 : 22;
        row.VerticalAlignment = VerticalAlignment.Center;

        var textStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = isCompact ? 11.5 : 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18
        };
        if (isRunning) ToolCardEffects.ApplyShimmer(labelBlock);
        textStack.Children.Add(labelBlock);
        var topSubBlock = new TextBlock
        {
            Text = topSub ?? "",
            FontFamily = MarkdownParser.DefaultUiFont,
            FontSize = isCompact ? 11 : 12,
            Foreground = MarkdownParser.GetBrush("#9FB2C9"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 340,
            Visibility = string.IsNullOrWhiteSpace(topSub) ? Visibility.Collapsed : Visibility.Visible
        };
        textStack.Children.Add(topSubBlock);
        row.Children.Add(textStack);

        var body = new StackPanel();
        body.Children.Add(row);
        var normDetail = new TextBlock
        {
            Text = bottomSub ?? "",
            FontFamily = MarkdownParser.DefaultUiFont,
            FontSize = 11.5,
            Foreground = MarkdownParser.GetBrush(isErr ? "#F59A9A" : "#7F95AE"),
            Margin = new Thickness(22, isCompact ? 2 : 3, 0, 0),
            TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            Visibility = !string.IsNullOrWhiteSpace(bottomSub) && (!isCompact || isErr) ? Visibility.Visible : Visibility.Collapsed
        };
        body.Children.Add(normDetail);

        var isWriteTool = name is "create_file" or "append_file" or "edit_file";
        if (isWriteTool && !string.IsNullOrEmpty(id) &&
            ToolPreviewHub.TryGetLatest(id, out var pvSnap) && !string.IsNullOrEmpty(pvSnap.Text))
        {
            preview = pvSnap.Text;
        }
        ToolPreviewAccordion previewAccordion = null;
        if (isWriteTool)
            previewAccordion = new ToolPreviewAccordion(row, body, preview, diff, isRunning);

        if (!isRunning && name is "create_file" or "append_file" or "edit_file" or "move_rename_file" or "delete_file")
        {
            var bar = BuildMutationActionBar(name, arg, checkpointId);
            if (bar.Children.Count > 0) body.Children.Add(bar);
        }

        var borderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isRunning ? "#3B5F88" : isErr ? "#6E3A3F" : "#2A3747"));
        var curRunning = isRunning;
        var curErr = isErr;
        var pad = isCompact ? new Thickness(9, 4, 9, 4) : isDetailed ? new Thickness(12, 8, 12, 8) : new Thickness(10, 6, 10, 6);
        UIElement cardChild = body;

        if (!string.IsNullOrEmpty(id) && isRunning)
        {
            cardChild = AttachLiveUpdates(
                id, name, label, accent, iconName, topSub, bottomSub, isCompact, isDetailed,
                progress, row, body, labelBlock, topSubBlock, normDetail, previewAccordion,
                borderBrush, ref pad,
                (run, err) => { curRunning = run; curErr = err; });
        }

        var box = new Border
        {
            Tag = "tool-card",
            DataContext = new ToolCardInfo(id, name, label, accent, iconName, arg, topSub, bottomSub, isRunning, isErr, shouldAnimate),
            CornerRadius = new CornerRadius(8),
            Margin = isCompact ? new Thickness(0, 2, 0, 3) : isDetailed ? new Thickness(0, 3, 0, 6) : new Thickness(0, 2, 0, 4),
            Padding = pad,
            Background = MarkdownParser.GetBrush("#141B23"),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = cardChild
        };

        if (shouldAnimate) ToolCardEffects.ApplyClipReveal(box);
        ToolCardEffects.AttachToolHover(box, borderBrush, () => curRunning ? "#3B5F88" : curErr ? "#6E3A3F" : "#2A3747");
        return new BlockUIContainer(box) { Margin = new Thickness(0) };
    }

    private static (string Label, string Accent, string IconName) ResolveToolMeta(string name) => name switch
    {
        "web_search" => ("Web search", "#77B9FE", "file-search"),
        "fetch_url" => ("Fetch URL", "#77B9FE", "link"),
        "download_url" => ("Download", "#77B9FE", "download"),
        "read_file" => ("Read file", "#9BE7B5", "file-text"),
        "create_file" => ("Create file", "#9BE7B5", "file-text"),
        "append_file" => ("Append file", "#89D4C8", "file-text"),
        "edit_file" => ("Edit file", "#F3C37A", "pencil"),
        "move_rename_file" => ("Move file", "#F3C37A", "folder-open"),
        "delete_file" => ("Delete file", "#F59A9A", "trash-2"),
        "list_files" => ("List files", "#B9C7D8", "folder-open"),
        "grep_search" => ("Grep search", "#77B9FE", "file-search"),
        "glob_files" => ("Find files", "#B9C7D8", "file-search"),
        "get_file_outline" => ("File outline", "#9BE7B5", "list-checks"),
        "run_command" => ("Run command", "#F3C37A", "terminal"),
        _ => (name, "#9FB2C9", "file-text")
    };

    private static StackPanel BuildMutationActionBar(string name, string arg, string checkpointId)
    {
        var actionBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 6, 0, 0) };
        var miniStyle = Application.Current?.TryFindResource("MiniActionButton") as Style;
        Button MakeMiniBtn(string iconName, string text, string tip, string fgHex, Action onClick)
        {
            var b = new Button
            {
                Style = miniStyle,
                Content = Icons.ButtonLabel(iconName, text, fgHex, 11, 4),
                ToolTip = tip,
                Foreground = MarkdownParser.GetBrush(fgHex),
                Background = MarkdownParser.GetBrush("#1A232E"),
                BorderBrush = MarkdownParser.GetBrush("#2A3747"),
                Margin = new Thickness(0, 0, 5, 0)
            };
            b.PreviewMouseLeftButtonDown += (_, e) => { onClick(); e.Handled = true; };
            return b;
        }
        if (!string.IsNullOrEmpty(checkpointId))
        {
            actionBar.Children.Add(MakeMiniBtn("undo-2", "Undo", "Revert this file change from checkpoint", "#F3C37A", () =>
            {
                var (ok, msg) = FileCheckpointStore.Revert(checkpointId);
                MarkdownParser.ToolNoticeHandler?.Invoke(ok ? "ok" : "err", msg);
            }));
            if (!string.IsNullOrWhiteSpace(arg) && name != "delete_file")
            {
                actionBar.Children.Add(MakeMiniBtn("diff", "Diff", "Open side-by-side diff against checkpoint", "#B38CFF", () =>
                    MarkdownParser.DiffViewerHandler?.Invoke(checkpointId, arg, MarkdownParser.WorkspaceRootProvider?.Invoke() ?? AppPaths.WorkspaceDir)));
            }
        }
        if (!string.IsNullOrWhiteSpace(arg) && name != "delete_file")
        {
            var wsRoot = MarkdownParser.WorkspaceRootProvider?.Invoke() ?? AppPaths.WorkspaceDir;
            var full = Path.IsPathRooted(arg) ? arg : Path.Combine(wsRoot, arg.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
            {
                actionBar.Children.Add(MakeMiniBtn("eye", "Open", "Preview file in app", "#9ACDFF", () =>
                    LocalAgenticHydra.Ui.Chat.FilePreviewWindow.Open(Application.Current?.MainWindow, full, arg)));
                actionBar.Children.Add(MakeMiniBtn("folder-open", "Folder", "Reveal in Explorer", "#B9C7D8", () =>
                {
                    try { Process.Start("explorer.exe", $"/select,\"{full}\""); } catch { }
                }));
            }
            actionBar.Children.Add(MakeMiniBtn("copy", "Copy path", "Copy relative path", "#8EA0B5", () =>
            {
                try { Clipboard.SetText(arg); MarkdownParser.ToolNoticeHandler?.Invoke("ok", $"Copied {arg}"); } catch { }
            }));
        }
        return actionBar;
    }

    private static UIElement AttachLiveUpdates(
        string id,
        string name,
        string label,
        string accent,
        string iconName,
        string topSub,
        string bottomSub,
        bool isCompact,
        bool isDetailed,
        double progress,
        DockPanel row,
        StackPanel body,
        TextBlock labelBlock,
        TextBlock topSubBlock,
        TextBlock normDetail,
        ToolPreviewAccordion previewAccordion,
        SolidColorBrush borderBrush,
        ref Thickness pad,
        Action<bool, bool> setState)
    {
        Border fillRect = null;
        StackPanel invBody = null;
        TextBlock invTopSub = null;
        TextBlock invDetail = null;
        RectangleGeometry invClip = null;
        Grid progressGrid = null;
        UIElement cardChild = body;
        var curP = Math.Clamp(progress, 0, 1);

        if (progress >= 0)
        {
            var invRow = new DockPanel { LastChildFill = true };
            var invIcon = Icons.Create(iconName, 14, "#0C1520");
            invIcon.Margin = new Thickness(0, 0, 8, 0);
            invIcon.VerticalAlignment = VerticalAlignment.Center;
            invRow.Children.Add(invIcon);
            DockPanel.SetDock(invIcon, Dock.Left);

            var invTextStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            invTextStack.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = isCompact ? 11.5 : 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = MarkdownParser.GetBrush("#0C1520"),
                VerticalAlignment = VerticalAlignment.Center,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                LineHeight = isCompact ? 16 : 18
            });
            invTopSub = new TextBlock
            {
                Text = topSub ?? "",
                FontFamily = MarkdownParser.DefaultUiFont,
                FontSize = isCompact ? 11 : 12,
                Foreground = MarkdownParser.GetBrush("#142233"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                LineHeight = isCompact ? 16 : 18,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 340,
                Visibility = string.IsNullOrWhiteSpace(topSub) ? Visibility.Collapsed : Visibility.Visible
            };
            invTextStack.Children.Add(invTopSub);
            invRow.Children.Add(invTextStack);

            invDetail = new TextBlock
            {
                Text = bottomSub ?? "",
                FontFamily = MarkdownParser.DefaultUiFont,
                FontSize = 11.5,
                Foreground = MarkdownParser.GetBrush("#142233"),
                Margin = new Thickness(22, isCompact ? 2 : 3, 0, 0),
                TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
                TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                Visibility = string.IsNullOrWhiteSpace(bottomSub) ? Visibility.Collapsed : Visibility.Visible
            };
            invBody = new StackPanel { Margin = pad, IsHitTestVisible = false };
            invBody.Children.Add(invRow);
            invBody.Children.Add(invDetail);

            body.Margin = pad;
            fillRect = new Border { Background = MarkdownParser.GetBrush(accent), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            invClip = new RectangleGeometry(new Rect(0, 0, 0, 0));
            invBody.Clip = invClip;

            progressGrid = new Grid();
            progressGrid.Children.Add(fillRect);
            progressGrid.Children.Add(body);
            progressGrid.Children.Add(invBody);
            pad = new Thickness(0);
            cardChild = progressGrid;
        }

        void ApplyProgressWidth()
        {
            if (progressGrid == null || fillRect == null || invClip == null) return;
            var w = progressGrid.ActualWidth;
            var h = progressGrid.ActualHeight;
            if (w <= 0 || h <= 0) return;
            var fw = w * curP;
            fillRect.Width = fw;
            invClip.Rect = new Rect(0, 0, fw, h);
        }

        void OnHubUpdate(string callId, double p, string d, bool? doneOk, string nextArg)
        {
            if (!string.Equals(callId, id, StringComparison.Ordinal)) return;
            body.Dispatcher.BeginInvoke(() =>
            {
                if (!string.IsNullOrWhiteSpace(nextArg))
                {
                    if (name == "web_search" && doneOk != null)
                    {
                        normDetail.Text = nextArg;
                        normDetail.Visibility = !isCompact ? Visibility.Visible : Visibility.Collapsed;
                    }
                    else
                    {
                        topSubBlock.Text = nextArg;
                        topSubBlock.Visibility = Visibility.Visible;
                        if (invTopSub != null) { invTopSub.Text = nextArg; invTopSub.Visibility = Visibility.Visible; }
                    }
                }
                if (!string.IsNullOrWhiteSpace(d))
                {
                    if (name == "web_search" && doneOk != null)
                    {
                        topSubBlock.Text = d;
                        topSubBlock.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        normDetail.Text = d;
                        normDetail.Visibility = !isCompact || doneOk == false ? Visibility.Visible : Visibility.Collapsed;
                        if (invDetail != null) { invDetail.Text = d; invDetail.Visibility = Visibility.Visible; }
                    }
                }
                if (p >= 0 && progressGrid != null)
                {
                    curP = Math.Clamp(p, 0, 1);
                    ApplyProgressWidth();
                }
                if (doneOk != null)
                {
                    var failed = !doneOk.Value;
                    setState(false, failed);
                    row.Children.RemoveAt(0);
                    var doneGlyph = ToolCardEffects.BuildToolStatusGlyph(false, failed, failed ? "#F59A9A" : "#9BE7B5");
                    row.Children.Insert(0, doneGlyph);
                    DockPanel.SetDock(doneGlyph, Dock.Right);
                    labelBlock.Foreground = MarkdownParser.GetBrush("#ECF2FA");
                    normDetail.Foreground = MarkdownParser.GetBrush(failed ? "#F59A9A" : "#7F95AE");
                    borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                    borderBrush.Color = (Color)ColorConverter.ConvertFromString(failed ? "#6E3A3F" : "#2A3747");
                    if (fillRect != null && invBody != null)
                    {
                        fillRect.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(260))));
                        invBody.Visibility = Visibility.Collapsed;
                    }
                    previewAccordion?.SetExpanded(false, false);
                }
            });
        }

        void OnPreviewUpdate(string callId, ToolPreviewSnapshot pv)
        {
            if (!string.Equals(callId, id, StringComparison.Ordinal) || previewAccordion == null) return;
            body.Dispatcher.BeginInvoke(() => previewAccordion.Update(pv.Text, pv.Done));
        }

        if (progressGrid != null) progressGrid.SizeChanged += (_, _) => ApplyProgressWidth();
        body.Loaded += (_, _) =>
        {
            ToolProgressHub.Updated += OnHubUpdate;
            if (ToolProgressHub.TryGetLatest(id, out var s))
                OnHubUpdate(id, s.Progress, s.Detail, s.DoneOk, s.Arg);
            if (previewAccordion != null)
            {
                ToolPreviewHub.Updated += OnPreviewUpdate;
                if (ToolPreviewHub.TryGetLatest(id, out var ps))
                    OnPreviewUpdate(id, ps);
            }
        };
        body.Unloaded += (_, _) =>
        {
            ToolProgressHub.Updated -= OnHubUpdate;
            if (previewAccordion != null) ToolPreviewHub.Updated -= OnPreviewUpdate;
        };
        return cardChild;
    }
}
