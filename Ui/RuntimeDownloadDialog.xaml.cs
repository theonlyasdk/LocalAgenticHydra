// Modal progress dialog for downloading and verifying the default llama.cpp runtime.
using System.Windows;
using System.Windows.Media;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Dialogs;

public partial class RuntimeDownloadDialog : Window
{
    private readonly string _pkg;
    private readonly CancellationTokenSource _cts = new();
    private bool _running;
    private bool _done;

    public string InstalledTag { get; private set; }
    public bool Succeeded => _done;

    public RuntimeDownloadDialog(Window owner, string pkg = "cpu")
    {
        InitializeComponent();
        Owner = owner;
        _pkg = string.IsNullOrWhiteSpace(pkg) ? "cpu" : pkg;
        GlyphBox.Child = Icons.Create("download", 18, "#77B9FE");
        var arch = string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase)
            ? "arm64" : "x64";
        PackageText.Text = $"{_pkg} ({arch})";
        DestText.Text = AppPaths.RuntimeRoot;
        DestText.ToolTip = AppPaths.RuntimeRoot;

        Loaded += async (_, _) => await RunDownloadAsync();
        Closing += (_, e) =>
        {
            if (_running)
            {
                _cts.Cancel();
                e.Cancel = true;
            }
        };
    }

    private async Task RunDownloadAsync()
    {
        _running = true;
        var prog = new Progress<RuntimeDownloadProgress>(ApplyProgress);
        try
        {
            InstalledTag = await RuntimeInstaller.InstallAsync(AppPaths.RuntimeRoot, _pkg, prog, _cts.Token);
            _done = true;
            StatusText.Text = $"llama.cpp {InstalledTag} is ready to use.";
            StatusText.Foreground = (Brush)new BrushConverter().ConvertFromString("#9BE7B5")!;
            DownloadBar.IsIndeterminate = false;
            DownloadBar.Value = 100;
            PercentText.Text = "100%";
            EtaText.Text = "Complete";
            CancelBtn.Visibility = Visibility.Collapsed;
            DoneBtn.Visibility = Visibility.Visible;
            DoneBtn.Focus();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Download cancelled.";
            StatusText.Foreground = (Brush)new BrushConverter().ConvertFromString("#F3C37A")!;
            DownloadBar.IsIndeterminate = false;
            EtaText.Text = "Cancelled";
            CancelBtn.Content = "Close";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Download failed: {ex.Message}";
            StatusText.Foreground = (Brush)new BrushConverter().ConvertFromString("#F59A9A")!;
            DownloadBar.IsIndeterminate = false;
            EtaText.Text = "Failed";
            CancelBtn.Content = "Close";
        }
        finally
        {
            _running = false;
        }
    }

    private void ApplyProgress(RuntimeDownloadProgress p)
    {
        StatusText.Text = p.StatusText;
        DownloadBar.IsIndeterminate = p.IsIndeterminate;
        if (!p.IsIndeterminate)
        {
            DownloadBar.Value = p.Percent;
            PercentText.Text = $"{p.Percent:N1}%";
        }
        else
        {
            PercentText.Text = p.Stage switch
            {
                RuntimeDownloadStage.Checking => "Checking...",
                RuntimeDownloadStage.Verifying => "Verifying...",
                RuntimeDownloadStage.Extracting => "Extracting...",
                _ => "—"
            };
        }

        if (!string.IsNullOrEmpty(p.Tag)) ReleaseText.Text = p.Tag;
        if (!string.IsNullOrEmpty(p.Filename))
        {
            ArchiveText.Text = p.Filename;
            ArchiveText.ToolTip = p.Filename;
        }
        if (!string.IsNullOrEmpty(p.Destination))
        {
            DestText.Text = p.Destination;
            DestText.ToolTip = p.Destination;
        }
        if (p.TotalBytes > 0)
            SizeText.Text = $"{p.DownloadedBytes / 1048576d:N1} / {p.TotalBytes / 1048576d:N1} MiB";
        if (p.BytesPerSecond > 0)
            SpeedText.Text = $"{p.BytesPerSecond / 1048576d:N1} MiB/s";
        if (p.Eta is { } eta)
            EtaText.Text = eta.TotalSeconds >= 1 ? $"ETA {eta:mm\\:ss}" : "Almost done";
        if (!string.IsNullOrEmpty(p.Digest))
            VerifyText.Text = p.Stage switch
            {
                RuntimeDownloadStage.Verifying => $"Checking {p.Digest}",
                RuntimeDownloadStage.Extracting or RuntimeDownloadStage.Complete => $"SHA-256 verified: {p.Digest}",
                _ => $"Expected {p.Digest}"
            };
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            CancelBtn.IsEnabled = false;
            CancelBtn.Content = "Cancelling...";
            _cts.Cancel();
        }
        else
        {
            DialogResult = _done;
            Close();
        }
    }

    private void Done_OnClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
