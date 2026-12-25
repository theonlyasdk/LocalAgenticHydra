// Conjoins adjacent tool cards and collapses consecutive identical calls into collapsible groups.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Chat;

internal sealed record ToolCardInfo(
    string Id,
    string Name,
    string Label,
    string Accent,
    string IconName,
    string Arg,
    string TopSub,
    string BottomSub,
    bool IsRunning,
    bool IsErr,
    bool ShouldAnimate);

internal static class ToolCardGroupRenderer
{
    public static void ConjoinToolCards(IEnumerable<Block> blocks, bool group = true)
    {
        if (group) GroupSameToolCards(blocks);
        var list = blocks as IList<Block> ?? blocks.ToList();
        var i = 0;
        while (i < list.Count)
        {
            if (list[i] is not BlockUIContainer { Child: Border { Tag: "tool-card" } }) { i++; continue; }
            var start = i;
            while (i < list.Count && list[i] is BlockUIContainer { Child: Border { Tag: "tool-card" } }) i++;
            var count = i - start;
            for (var k = 0; k < count; k++)
            {
                var box = (Border)((BlockUIContainer)list[start + k]).Child;
                if (count == 1)
                {
                    box.CornerRadius = new CornerRadius(8);
                    box.BorderThickness = new Thickness(1);
                    box.Margin = new Thickness(0, 2, 0, 4);
                }
                else if (k == 0)
                {
                    box.CornerRadius = new CornerRadius(8, 8, 0, 0);
                    box.BorderThickness = new Thickness(1, 1, 1, 1);
                    box.Margin = new Thickness(0, 2, 0, 0);
                }
                else if (k == count - 1)
                {
                    box.CornerRadius = new CornerRadius(0, 0, 8, 8);
                    box.BorderThickness = new Thickness(1, 0, 1, 1);
                    box.Margin = new Thickness(0, 0, 0, 4);
                }
                else
                {
                    box.CornerRadius = new CornerRadius(0);
                    box.BorderThickness = new Thickness(1, 0, 1, 1);
                    box.Margin = new Thickness(0);
                }
            }
        }
    }

    private static void GroupSameToolCards(IEnumerable<Block> blocks)
    {
        var list = blocks.ToList();
        var i = 0;
        while (i < list.Count)
        {
            if (list[i] is not BlockUIContainer { Child: Border { Tag: "tool-card", DataContext: ToolCardInfo first } })
            {
                i++;
                continue;
            }
            var start = i;
            var group = new List<ToolCardInfo> { first };
            i++;
            while (i < list.Count &&
                   list[i] is BlockUIContainer { Child: Border { Tag: "tool-card", DataContext: ToolCardInfo next } } &&
                   string.Equals(next.Name, first.Name, StringComparison.Ordinal))
            {
                group.Add(next);
                i++;
            }
            if (group.Count < 2) continue;
            // Never collapse running write-tool cards into a group, because groups omit live preview accordions.
            if (group.Any(g => g.IsRunning && g.Name is "create_file" or "append_file" or "edit_file")) continue;

            var firstBuc = (BlockUIContainer)list[start];
            firstBuc.Child = BuildGroupedToolCard(group);
            for (var k = start + 1; k < i; k++)
            {
                if (blocks is BlockCollection bc) bc.Remove(list[k]);
                else if (blocks is IList<Block> bl) bl.Remove(list[k]);
            }
        }
    }

    private static Border BuildGroupedToolCard(List<ToolCardInfo> group)
    {
        var hydrated = new List<ToolCardInfo>(group.Count);
        foreach (var raw in group)
        {
            var g = raw;
            if (g.IsRunning && !string.IsNullOrEmpty(g.Id) &&
                ToolProgressHub.TryGetLatest(g.Id, out var snap))
            {
                var nextArg = !string.IsNullOrWhiteSpace(snap.Arg) ? snap.Arg : g.Arg;
                var nextDetail = !string.IsNullOrWhiteSpace(snap.Detail) ? snap.Detail : (g.Name == "web_search" ? g.TopSub : g.BottomSub);
                var nextTop = g.Name == "web_search" ? nextDetail : nextArg;
                var nextBot = g.Name == "web_search" ? nextArg : nextDetail;
                var nextRunning = snap.DoneOk == null;
                var nextErr = snap.DoneOk.HasValue ? !snap.DoneOk.Value : g.IsErr;
                g = g with { Arg = nextArg, TopSub = nextTop, BottomSub = nextBot, IsRunning = nextRunning, IsErr = nextErr };
            }
            hydrated.Add(g);
        }
        group = hydrated;

        var first = group[0];
        var anyRunning = group.Any(g => g.IsRunning);
        var anyErr = group.Any(g => g.IsErr);
        var allErr = group.All(g => g.IsErr);
        var grpIsRunning = anyRunning;
        var grpIsAllErr = allErr;
        var dotColor = allErr ? "#F59A9A" : anyRunning ? "#77B9FE" : anyErr ? "#F3C37A" : "#9BE7B5";

        var density = MarkdownParser.ToolCallDensity ?? "Standard";
        var isCompact = string.Equals(density, "Compact", StringComparison.OrdinalIgnoreCase);
        var isDetailed = string.Equals(density, "Detailed", StringComparison.OrdinalIgnoreCase);

        var header = new DockPanel { LastChildFill = true, MinHeight = isCompact ? 20 : 22, VerticalAlignment = VerticalAlignment.Center, Cursor = System.Windows.Input.Cursors.Hand, Background = Brushes.Transparent };
        var glyph = ToolCardEffects.BuildToolStatusGlyph(anyRunning, allErr, dotColor);
        header.Children.Add(glyph);
        DockPanel.SetDock(glyph, Dock.Right);

        var chevron = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 0 0 L 3.5 3.5 L 7 0"),
            Stroke = MarkdownParser.GetBrush("#7F95AE"),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        header.Children.Add(chevron);
        DockPanel.SetDock(chevron, Dock.Right);

        var icon = Icons.Create(first.IconName, 14, first.Accent);
        icon.Margin = new Thickness(0, 0, 8, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(icon);
        DockPanel.SetDock(icon, Dock.Left);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var labelBlock = new TextBlock
        {
            Text = first.Label,
            FontSize = isCompact ? 11.5 : 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18
        };
        if (anyRunning) ToolCardEffects.ApplyShimmer(labelBlock);
        titleStack.Children.Add(labelBlock);
        titleStack.Children.Add(new TextBlock
        {
            Text = $"{group.Count} calls",
            FontFamily = MarkdownParser.DefaultUiFont,
            FontSize = isCompact ? 11 : 12,
            Foreground = MarkdownParser.GetBrush("#9FB2C9"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = isCompact ? 16 : 18
        });
        header.Children.Add(titleStack);

        var borderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(anyRunning ? "#3B5F88" : allErr ? "#6E3A3F" : "#2A3747"));
        var itemStates = new List<(string Id, bool Running, bool Err)>(group.Count);
        var itemsPanel = new StackPanel { Margin = new Thickness(22, isCompact ? 4 : 6, 0, 0), ClipToBounds = true };
        for (var idx = 0; idx < group.Count; idx++)
        {
            var g = group[idx];
            var curIdx = idx;
            itemStates.Add((g.Id, g.IsRunning, g.IsErr));
            var itemRow = new DockPanel();
            var subStatus = ToolCardEffects.BuildToolStatusGlyph(g.IsRunning, g.IsErr, g.IsErr ? "#F59A9A" : g.IsRunning ? "#77B9FE" : "#9BE7B5");
            subStatus.Margin = new Thickness(8, 2, 0, 0);
            subStatus.VerticalAlignment = VerticalAlignment.Top;
            itemRow.Children.Add(subStatus);
            DockPanel.SetDock(subStatus, Dock.Right);

            var subText = new StackPanel();
            var subTop = new TextBlock
            {
                Text = g.TopSub ?? "",
                FontFamily = MarkdownParser.DefaultUiFont,
                FontSize = isCompact ? 11 : 11.5,
                Foreground = MarkdownParser.GetBrush("#B8CBE0"),
                TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
                Visibility = string.IsNullOrWhiteSpace(g.TopSub) ? Visibility.Collapsed : Visibility.Visible
            };
            subText.Children.Add(subTop);
            var subBot = new TextBlock
            {
                Text = g.BottomSub ?? "",
                FontFamily = MarkdownParser.DefaultUiFont,
                FontSize = 11,
                Margin = new Thickness(0, string.IsNullOrWhiteSpace(g.TopSub) ? 0 : 2, 0, 0),
                Foreground = MarkdownParser.GetBrush(g.IsErr ? "#F59A9A" : "#7F95AE"),
                TextTrimming = isDetailed ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                TextWrapping = isDetailed ? TextWrapping.Wrap : TextWrapping.NoWrap,
                Visibility = !string.IsNullOrWhiteSpace(g.BottomSub) && (!isCompact || g.IsErr) ? Visibility.Visible : Visibility.Collapsed
            };
            subText.Children.Add(subBot);
            itemRow.Children.Add(subText);

            var itemWrap = new Border
            {
                Padding = new Thickness(0, idx == 0 ? 1 : (isCompact ? 3 : 5), 0, idx == group.Count - 1 ? 1 : (isCompact ? 3 : 5)),
                BorderBrush = MarkdownParser.GetBrush("#202C3B"),
                BorderThickness = new Thickness(0, idx > 0 && !isCompact ? 1 : 0, 0, 0),
                ClipToBounds = true,
                Child = itemRow
            };
            if (g.ShouldAnimate) ToolCardEffects.ApplyClipReveal(itemWrap, 20);
            if (!string.IsNullOrEmpty(g.Id) && g.IsRunning)
            {
                void OnSubUpdate(string callId, double _, string d, bool? doneOk, string nextArg)
                {
                    if (!string.Equals(callId, g.Id, StringComparison.Ordinal)) return;
                    itemRow.Dispatcher.BeginInvoke(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(nextArg))
                        {
                            if (g.Name == "web_search" && doneOk != null)
                            {
                                subBot.Text = nextArg;
                                subBot.Visibility = !isCompact ? Visibility.Visible : Visibility.Collapsed;
                            }
                            else
                            {
                                subTop.Text = nextArg;
                                subTop.Visibility = Visibility.Visible;
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(d))
                        {
                            if (g.Name == "web_search" && doneOk != null)
                            {
                                subTop.Text = d;
                                subTop.Visibility = Visibility.Visible;
                            }
                            else
                            {
                                subBot.Text = d;
                                subBot.Visibility = !isCompact || doneOk == false ? Visibility.Visible : Visibility.Collapsed;
                            }
                        }
                        if (doneOk != null)
                        {
                            var failed = !doneOk.Value;
                            itemStates[curIdx] = (g.Id, false, failed);
                            itemRow.Children.RemoveAt(0);
                            var doneSub = ToolCardEffects.BuildToolStatusGlyph(false, failed, failed ? "#F59A9A" : "#9BE7B5");
                            doneSub.Margin = new Thickness(8, 2, 0, 0);
                            doneSub.VerticalAlignment = VerticalAlignment.Top;
                            itemRow.Children.Insert(0, doneSub);
                            DockPanel.SetDock(doneSub, Dock.Right);
                            subBot.Foreground = MarkdownParser.GetBrush(failed ? "#F59A9A" : "#7F95AE");

                            var grpRunning = itemStates.Any(s => s.Running);
                            var grpAllErr = itemStates.All(s => s.Err);
                            var grpAnyErr = itemStates.Any(s => s.Err);
                            grpIsRunning = grpRunning;
                            grpIsAllErr = grpAllErr;
                            var grpColor = grpAllErr ? "#F59A9A" : grpRunning ? "#77B9FE" : grpAnyErr ? "#F3C37A" : "#9BE7B5";
                            header.Children.RemoveAt(0);
                            var grpGlyph = ToolCardEffects.BuildToolStatusGlyph(grpRunning, grpAllErr, grpColor);
                            header.Children.Insert(0, grpGlyph);
                            DockPanel.SetDock(grpGlyph, Dock.Right);
                            if (!grpRunning)
                            {
                                labelBlock.Foreground = MarkdownParser.GetBrush("#ECF2FA");
                                borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                                borderBrush.Color = (Color)ColorConverter.ConvertFromString(grpAllErr ? "#6E3A3F" : "#2A3747");
                            }
                        }
                    });
                }
                itemRow.Loaded += (_, _) =>
                {
                    ToolProgressHub.Updated += OnSubUpdate;
                    if (ToolProgressHub.TryGetLatest(g.Id, out var s))
                        OnSubUpdate(g.Id, s.Progress, s.Detail, s.DoneOk, s.Arg);
                };
                itemRow.Unloaded += (_, _) => ToolProgressHub.Updated -= OnSubUpdate;
            }
            itemsPanel.Children.Add(itemWrap);
        }

        var chevRotate = new RotateTransform(0);
        chevron.RenderTransform = chevRotate;
        var expanded = true;
        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            expanded = !expanded;
            e.Handled = true;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(160));
            chevRotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(expanded ? 0 : -90, dur) { EasingFunction = ease });

            if (!SystemParameters.ClientAreaAnimation)
            {
                itemsPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            if (expanded)
            {
                itemsPanel.Visibility = Visibility.Visible;
                itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                itemsPanel.MaxHeight = double.PositiveInfinity;
                itemsPanel.Measure(new Size(Math.Max(220, itemsPanel.ActualWidth > 0 ? itemsPanel.ActualWidth : 440), double.PositiveInfinity));
                var h = Math.Max(20, itemsPanel.DesiredSize.Height);
                var anim = new DoubleAnimation(0, h, dur) { EasingFunction = ease };
                anim.Completed += (_, _) =>
                {
                    itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                    itemsPanel.MaxHeight = double.PositiveInfinity;
                };
                itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, anim);
            }
            else
            {
                var curH = itemsPanel.ActualHeight > 0 ? itemsPanel.ActualHeight : itemsPanel.DesiredSize.Height;
                var anim = new DoubleAnimation(curH, 0, dur) { EasingFunction = ease };
                anim.Completed += (_, _) =>
                {
                    itemsPanel.Visibility = Visibility.Collapsed;
                    itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                    itemsPanel.MaxHeight = double.PositiveInfinity;
                };
                itemsPanel.BeginAnimation(FrameworkElement.MaxHeightProperty, anim);
            }
        };

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(itemsPanel);

        var box = new Border
        {
            Tag = "tool-card",
            CornerRadius = new CornerRadius(8),
            Margin = isCompact ? new Thickness(0, 2, 0, 3) : isDetailed ? new Thickness(0, 3, 0, 6) : new Thickness(0, 2, 0, 4),
            Padding = isCompact ? new Thickness(9, 4, 9, 4) : isDetailed ? new Thickness(12, 8, 12, 8) : new Thickness(10, 6, 10, 6),
            Background = MarkdownParser.GetBrush("#141B23"),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = body
        };
        ToolCardEffects.AttachToolHover(box, borderBrush, () => grpIsRunning ? "#3B5F88" : grpIsAllErr ? "#6E3A3F" : "#2A3747");
        return box;
    }
}
