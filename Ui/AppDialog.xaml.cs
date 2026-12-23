// Reusable dark-themed confirmation, error, and text-input dialog.
using System.Windows;
using System.Windows.Input;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Dialogs;

public enum DialogKind { Info, Error, Danger }

public sealed record DialogResultInfo(bool Accepted, bool Declined, bool Remember, string Text);

public partial class AppDialog : Window
{
    private string _outcome = "";

    public AppDialog(Window owner, string title, string msg, string accept, string cancel,
        DialogKind kind, string inputLabel, string value, int inputLimit, bool remember)
    {
        InitializeComponent();
        if (owner != null && owner.IsLoaded)
        {
            Owner = owner;
            Icon = owner.Icon;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        Title = title;
        DialogTitle.Text = title;
        DialogMessage.Text = msg ?? "";
        DialogGlyph.Child = Icons.Create(
            kind == DialogKind.Danger ? "trash-2" : kind == DialogKind.Error ? "terminal" : "message-square",
            17, "#BCD2EC");

        DialogAccept.Content = accept;
        DialogAccept.IsDefault = kind != DialogKind.Danger;
        if (kind == DialogKind.Danger)
        {
            DialogAccept.Background = MarkdownParser.GetBrush("#F2A7B7");
            DialogAccept.Foreground = MarkdownParser.GetBrush("#391522");
        }
        DialogCancel.Content = cancel;
        DialogCancel.Visibility = string.IsNullOrEmpty(cancel) ? Visibility.Collapsed : Visibility.Visible;
        DialogRemember.Visibility = remember ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrEmpty(inputLabel))
        {
            InputArea.Visibility = Visibility.Visible;
            DialogInputLabel.Content = inputLabel;
            DialogInput.Text = value ?? "";
            DialogInput.MaxLength = inputLimit;
            Menus.AttachText(DialogInput);
        }

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
        ContentRendered += (_, _) =>
        {
            if (InputArea.Visibility == Visibility.Visible)
            {
                DialogInput.Focus();
                DialogInput.SelectAll();
            }
            else if (DialogCancel.Visibility == Visibility.Visible)
            {
                DialogCancel.Focus();
            }
        };
    }

    public static DialogResultInfo Show(Window owner, string title, string message,
        string accept = "OK", string cancel = "", DialogKind kind = DialogKind.Info,
        string inputLabel = null, string value = null, int inputLimit = 160, bool remember = false)
    {
        var dlg = new AppDialog(owner, title, message, accept, cancel, kind, inputLabel, value, inputLimit, remember);
        dlg.ShowDialog();
        return new DialogResultInfo(
            dlg._outcome == "accept",
            dlg._outcome == "decline",
            dlg._outcome.Length > 0 && dlg.DialogRemember.IsChecked == true,
            dlg.DialogInput.Text.Trim());
    }

    private void Accept_OnClick(object sender, RoutedEventArgs e)
    {
        if (InputArea.Visibility == Visibility.Visible && string.IsNullOrWhiteSpace(DialogInput.Text)) return;
        _outcome = "accept";
        Close();
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        _outcome = "decline";
        Close();
    }
}
