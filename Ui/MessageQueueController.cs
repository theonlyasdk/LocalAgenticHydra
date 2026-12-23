// Collapsible "Queued Messages" panel docked above the chat composer with send-now, edit, and delete actions.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class MessageQueueController
{
    private readonly Border _panel;
    private readonly TextBlock _countText;
    private readonly TextBlock _subtitle;
    private readonly System.Windows.Shapes.Path _chevron;
    private readonly ScrollViewer _scroller;
    private readonly StackPanel _list;
    private readonly RotateTransform _chevRotate = new(0);
    private readonly MessageQueue _store = new();
    private readonly Style _iconBtnStyle;
    private readonly Action<QueuedMessage> _onSendNow;
    private readonly Action<QueuedMessage> _onEdit;
    private readonly Action<QueuedMessage> _onDelete;
    private string _activeConvId;
    private bool _expanded = true;

    public MessageQueueController(
        Border panel,
        Border header,
        TextBlock countText,
        TextBlock subtitle,
        System.Windows.Shapes.Path chevron,
        ScrollViewer scroller,
        StackPanel list,
        Style iconBtnStyle,
        Action<QueuedMessage> onSendNow,
        Action<QueuedMessage> onEdit,
        Action<QueuedMessage> onDelete)
    {
        _panel = panel;
        _countText = countText;
        _subtitle = subtitle;
        _chevron = chevron;
        _scroller = scroller;
        _list = list;
        _iconBtnStyle = iconBtnStyle;
        _onSendNow = onSendNow;
        _onEdit = onEdit;
        _onDelete = onDelete;

        _chevron.RenderTransformOrigin = new Point(0.5, 0.5);
        _chevron.RenderTransform = _chevRotate;
        header.Cursor = Cursors.Hand;
        header.MouseLeftButtonUp += (_, _) => ToggleExpanded();
    }

    public int Count(string convId) => _store.Count(convId);

    public QueuedMessage Enqueue(string convId, string text, string hiddenContext = null, string displayNote = null)
    {
        var item = _store.Enqueue(convId, text, hiddenContext, displayNote);
        if (item != null && string.Equals(convId, _activeConvId, StringComparison.Ordinal))
        {
            _expanded = true;
            Refresh(isBusy: true);
        }
        return item;
    }

    public QueuedMessage Dequeue(string convId)
    {
        var item = _store.Dequeue(convId);
        if (string.Equals(convId, _activeConvId, StringComparison.Ordinal))
            Refresh(isBusy: false);
        return item;
    }

    public QueuedMessage TakeById(string convId, string id)
    {
        var item = _store.TakeById(convId, id);
        if (string.Equals(convId, _activeConvId, StringComparison.Ordinal))
            Refresh(isBusy: false);
        return item;
    }

    public bool ReplaceText(string convId, string id, string newText)
    {
        var ok = _store.ReplaceText(convId, id, newText);
        if (ok && string.Equals(convId, _activeConvId, StringComparison.Ordinal))
            Refresh(isBusy: true);
        return ok;
    }

    public void MoveToFront(string convId, string id)
    {
        if (_store.MoveToFront(convId, id) && string.Equals(convId, _activeConvId, StringComparison.Ordinal))
            Refresh(isBusy: true);
    }

    public void Clear(string convId)
    {
        _store.Clear(convId);
        if (string.Equals(convId, _activeConvId, StringComparison.Ordinal))
            Refresh(isBusy: false);
    }

    public void ShowConversation(string convId, bool isBusy)
    {
        _activeConvId = convId;
        Refresh(isBusy);
    }

    public void Refresh(bool isBusy)
    {
        var items = _store.GetItems(_activeConvId);
        if (items.Count == 0)
        {
            _list.Children.Clear();
            _panel.Visibility = Visibility.Collapsed;
            return;
        }

        var wasHidden = _panel.Visibility != Visibility.Visible;
        _countText.Text = items.Count.ToString();
        _subtitle.Text = isBusy
            ? "Sends after model finishes working"
            : "Paused — click arrow to send next";

        _list.Children.Clear();
        foreach (var item in items)
            _list.Children.Add(BuildRow(item, isBusy));

        _scroller.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
        _chevRotate.Angle = _expanded ? 0 : 180;
        _panel.Visibility = Visibility.Visible;

        if (wasHidden && SystemParameters.ClientAreaAnimation)
            Animations.Ease(_panel, UIElement.OpacityProperty, 0, 1, 160);
    }

    private void ToggleExpanded()
    {
        _expanded = !_expanded;
        _scroller.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            _chevRotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(_expanded ? 0 : 180, new Duration(TimeSpan.FromMilliseconds(160))) { EasingFunction = ease });
        }
        else
        {
            _chevRotate.Angle = _expanded ? 0 : 180;
        }
    }

    private FrameworkElement BuildRow(QueuedMessage item, bool isBusy)
    {
        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 2, 0, 2) };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        actions.Children.Add(MakeIconBtn("arrow-right", isBusy ? "Send now (stops current reply)" : "Send now", "#B9C9DC", () => _onSendNow?.Invoke(item)));
        actions.Children.Add(MakeIconBtn("pencil", "Edit queued message", "#9EB0C4", () => _onEdit?.Invoke(item)));
        actions.Children.Add(MakeIconBtn("trash-2", "Remove from queue", "#F2B0BE", () => _onDelete?.Invoke(item)));
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var clock = Icons.Create("clock-3", 12.5, "#9EB0C4");
        clock.Margin = new Thickness(0, 0, 8, 0);
        clock.VerticalAlignment = VerticalAlignment.Center;
        left.Children.Add(clock);

        var preview = item.PreviewText;
        var hasAtt = !string.IsNullOrEmpty(item.DisplayNote);
        var txt = new TextBlock
        {
            Text = preview,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Foreground = MarkdownParser.GetBrush("#ECF2FA"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 560,
            ToolTip = hasAtt ? $"{item.Text}\n\nAttachments: {item.DisplayNote}" : item.Text
        };
        left.Children.Add(txt);
        row.Children.Add(left);

        return new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4, 3, 2, 3),
            Child = row
        };
    }

    private Button MakeIconBtn(string iconName, string tip, string strokeHex, Action onClick)
    {
        var b = new Button
        {
            Style = _iconBtnStyle,
            Width = 24,
            Height = 24,
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = tip,
            Content = Icons.Create(iconName, 12.5, strokeHex)
        };
        b.Click += (_, _) => onClick();
        return b;
    }
}
