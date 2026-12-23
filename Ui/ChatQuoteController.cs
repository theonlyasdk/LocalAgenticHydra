// Shows a floating "Quote" button above selected message text and inserts blockquotes into the draft.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace LocalAgenticHydra.Ui.Chat;

public sealed class ChatQuoteController
{
    private readonly ChatWindow _win;
    private readonly Popup _popup;
    private string _quoteText = "";
    private FrameworkElement _source;

    public ChatQuoteController(ChatWindow win, Popup popup)
    {
        _win = win;
        _popup = popup;
    }

    public void Attach()
    {
        _win.ChatMessages.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
            _win.Dispatcher.BeginInvoke(() => EvaluateSelection(e.OriginalSource as DependencyObject))), true);
        _win.ChatMessages.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key == Key.Escape) { Hide(); return; }
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.A)
                EvaluateSelection(e.OriginalSource as DependencyObject);
        }), true);
        _win.PreviewMouseDown += (_, e) =>
        {
            if (_popup.IsOpen && !IsInsidePopup(e.OriginalSource as DependencyObject))
                Hide();
        };
        _win.Deactivated += (_, _) => Hide();
        _win.Closed += (_, _) => Hide();
    }

    public void Hide()
    {
        _popup.IsOpen = false;
        _quoteText = "";
        _source = null;
    }

    public void ApplyQuote()
    {
        var text = _quoteText;
        var src = _source;
        Hide();
        if (string.IsNullOrWhiteSpace(text)) return;

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n').Split('\n');
        var quoted = string.Join("\n", lines.Select(l => string.IsNullOrWhiteSpace(l) ? ">" : $"> {l.TrimEnd()}"));
        var cur = _win.ChatDraft.Text;
        _win.ChatDraft.Text = string.IsNullOrWhiteSpace(cur)
            ? quoted + "\n\n"
            : cur.TrimEnd() + "\n\n" + quoted + "\n\n";

        if (src is TextBox tb) tb.Select(0, 0);
        else if (src is RichTextBox rtb) rtb.Selection.Select(rtb.Selection.End, rtb.Selection.End);

        _win.ChatDraft.CaretIndex = _win.ChatDraft.Text.Length;
        _win.ChatDraft.Focus();
    }

    private void EvaluateSelection(DependencyObject origin)
    {
        var ctrl = FindMessageControl(origin);
        if (ctrl == null) { Hide(); return; }

        string text;
        Rect startRect, endRect;
        if (ctrl is TextBox tb)
        {
            text = tb.SelectedText;
            if (string.IsNullOrWhiteSpace(text)) { Hide(); return; }
            startRect = tb.GetRectFromCharacterIndex(tb.SelectionStart);
            endRect = tb.GetRectFromCharacterIndex(tb.SelectionStart + tb.SelectionLength, true);
        }
        else if (ctrl is RichTextBox rtb)
        {
            text = rtb.Selection.Text;
            if (string.IsNullOrWhiteSpace(text)) { Hide(); return; }
            startRect = rtb.Selection.Start.GetCharacterRect(LogicalDirection.Forward);
            endRect = rtb.Selection.End.GetCharacterRect(LogicalDirection.Backward);
        }
        else { Hide(); return; }

        if (startRect.IsEmpty || double.IsInfinity(startRect.Left) || double.IsInfinity(startRect.Top))
        {
            Hide();
            return;
        }
        if (endRect.IsEmpty || double.IsInfinity(endRect.Left) || double.IsInfinity(endRect.Top))
            endRect = startRect;

        var ps = PresentationSource.FromVisual(ctrl);
        if (ps?.CompositionTarget == null) { Hide(); return; }
        var toDip = ps.CompositionTarget.TransformFromDevice;

        // Center horizontally and vertically over the selection bounds.
        var minY = Math.Min(startRect.Top, endRect.Top);
        var maxY = Math.Max(startRect.Bottom, endRect.Bottom);
        var midX = Math.Abs(endRect.Top - startRect.Top) < 4
            ? (startRect.Left + endRect.Right) * 0.5
            : ctrl.ActualWidth * 0.5;
        var midY = (minY + maxY) * 0.5;
        var screenPt = ctrl.PointToScreen(new Point(midX, midY));
        var dipPt = toDip.Transform(screenPt);

        _quoteText = text;
        _source = ctrl;
        var popW = 78.0;
        var popH = 30.0;
        _popup.HorizontalOffset = Math.Max(8, dipPt.X - popW * 0.5);
        _popup.VerticalOffset = Math.Max(8, dipPt.Y - popH * 0.5);
        _popup.IsOpen = true;
    }

    private FrameworkElement FindMessageControl(DependencyObject node)
    {
        while (node != null && node != _win.ChatMessages)
        {
            if (node is TextBox tb && tb.IsReadOnly) return tb;
            if (node is RichTextBox rtb && rtb.IsReadOnly) return rtb;
            node = node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private bool IsInsidePopup(DependencyObject node)
    {
        var child = _popup.Child;
        if (child == null) return false;
        while (node != null)
        {
            if (node == child) return true;
            node = node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }
}
