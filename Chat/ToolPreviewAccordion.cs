// Collapsible live-streaming file content preview accordion with reliable bottom auto-scroll.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LocalAgenticHydra.Chat;

internal sealed class ToolPreviewAccordion
{
    private readonly DockPanel _row;
    private readonly Border _box;
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _text;
    private readonly System.Windows.Shapes.Path _chevron;
    private readonly RotateTransform _chevRot;
    private readonly bool _hasDiff;

    private bool _expanded;
    private bool _userToggled;
    private bool _stickBottom = true;

    public ToolPreviewAccordion(DockPanel row, StackPanel body, string preview, string diff, bool isRunning)
    {
        _row = row;
        _hasDiff = !string.IsNullOrEmpty(diff);
        var hasPreview = !string.IsNullOrEmpty(preview) || _hasDiff;
        _expanded = isRunning && hasPreview;
        _chevRot = new RotateTransform(_expanded ? 0 : -90);
        _chevron = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 0 0 L 3.5 3.5 L 7 0"),
            Stroke = MarkdownParser.GetBrush("#7F95AE"),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _chevRot,
            Visibility = hasPreview ? Visibility.Visible : Visibility.Collapsed
        };
        // Insert after status glyph (index 0) so ToolCardRenderer can safely swap index 0.
        row.Children.Insert(1, _chevron);
        DockPanel.SetDock(_chevron, Dock.Right);

        _text = new TextBlock
        {
            Text = preview ?? "",
            FontFamily = MarkdownParser.MonoFont,
            FontSize = 11,
            Foreground = MarkdownParser.GetBrush("#B8CBE0"),
            TextWrapping = TextWrapping.NoWrap
        };
        UIElement content = _hasDiff ? ToolCardEffects.BuildDiffPanel(diff) : _text;
        _scroll = new ScrollViewer
        {
            Content = content,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0)
        };
        // Pin to bottom on the exact layout pass where ExtentHeight grows so lines never lag behind.
        _scroll.ScrollChanged += (_, e) =>
        {
            if (e.ExtentHeightChange > 0 && _stickBottom)
            {
                _scroll.ScrollToEnd();
                return;
            }
            if (e.VerticalChange < -0.5 && e.ExtentHeightChange <= 0.1)
                _stickBottom = _scroll.ScrollableHeight - _scroll.VerticalOffset <= 20;
            else if (e.VerticalChange > 0.5 && e.ExtentHeightChange <= 0.1)
                _stickBottom = _scroll.ScrollableHeight - _scroll.VerticalOffset <= 20;
        };

        _box = new Border
        {
            Background = MarkdownParser.GetBrush("#0E141B"),
            BorderBrush = MarkdownParser.GetBrush("#223040"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            CornerRadius = new CornerRadius(0),
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(8, 6, 4, 4),
            ClipToBounds = true,
            Child = _scroll,
            Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed
        };
        body.Children.Add(_box);

        row.Cursor = hasPreview ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        row.Background = Brushes.Transparent;
        // Handle on tunneling down so RichTextBox does not capture the mouse and swallow mouse-up.
        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!_hasDiff && string.IsNullOrEmpty(_text.Text)) return;
            SetExpanded(!_expanded, fromUser: true);
            e.Handled = true;
        };
    }

    public void Update(string text, bool done)
    {
        if (string.IsNullOrEmpty(text)) return;
        _text.Text = text;
        if (_chevron.Visibility != Visibility.Visible)
        {
            _chevron.Visibility = Visibility.Visible;
            _row.Cursor = System.Windows.Input.Cursors.Hand;
        }
        if (!done)
        {
            SetExpanded(true, fromUser: false);
            if (_stickBottom) _scroll.ScrollToEnd();
        }
        else
        {
            SetExpanded(false, fromUser: false);
        }
    }

    public void SetExpanded(bool expand, bool fromUser)
    {
        if (fromUser) _userToggled = true;
        if (!fromUser && _userToggled) return;
        if (_expanded == expand) return;
        _expanded = expand;

        if (!expand && SystemParameters.ClientAreaAnimation && !fromUser)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(140));
            _chevRot.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(-90, dur) { EasingFunction = ease });
            var curH = _box.ActualHeight > 0 ? _box.ActualHeight : 140;
            var closeAnim = new DoubleAnimation(curH, 0, dur) { EasingFunction = ease };
            closeAnim.Completed += (_, _) =>
            {
                _box.Visibility = Visibility.Collapsed;
                _box.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                _box.MaxHeight = double.PositiveInfinity;
            };
            _box.BeginAnimation(FrameworkElement.MaxHeightProperty, closeAnim);
            return;
        }

        // Expand immediately during live streaming so MaxHeight animations never clip text or fight ScrollToEnd.
        _box.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
        _box.MaxHeight = double.PositiveInfinity;
        _chevRot.BeginAnimation(RotateTransform.AngleProperty, null);
        _chevRot.Angle = expand ? 0 : -90;
        _box.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        if (expand && !fromUser)
        {
            _stickBottom = true;
            _scroll.ScrollToEnd();
        }
    }
}
