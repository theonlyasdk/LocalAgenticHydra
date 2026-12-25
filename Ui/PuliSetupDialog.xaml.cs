// Modal dialog that checks prerequisites and automatically installs/repairs Loyal Puli 1.5 CUDA.
using System.Windows;
using System.Windows.Media;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Ui.Dialogs;

public partial class PuliSetupDialog : Window
{
    private readonly AppSettings _cfg;
    private readonly string _modelRoot;
    private readonly string _nvidiaSmi;
    private CancellationTokenSource _cts;
    private bool _running;

    public PuliSetupResult Result { get; private set; }
    public bool Succeeded { get; private set; }

    public PuliSetupDialog(Window owner, AppSettings cfg, string modelRoot, string nvidiaSmi = null, bool autoStart = false)
    {
        _cfg = cfg;
        _modelRoot = modelRoot;
        _nvidiaSmi = nvidiaSmi;
        InitializeComponent();
        Owner = owner;
        Icon = owner?.Icon;
        GlyphBox.Child = Icons.Create("download", 18, "#77B9FE");
        RefreshChecks();

        Loaded += async (_, _) =>
        {
            if (autoStart) await RunSetupAsync();
        };
        Closing += (_, e) =>
        {
            if (_running)
            {
                _cts?.Cancel();
                e.Cancel = true;
            }
        };
    }

    private void RefreshChecks()
    {
        var st = PuliLaunchHelper.Inspect(_cfg, _modelRoot, _nvidiaSmi);
        GpuLine.Text = st.HasNvidiaGpu
            ? $"GPU: {st.GpuName} ({st.TotalVramMiB} MiB VRAM, CUDA driver {st.CudaMajor}.x)"
            : "GPU: No NVIDIA GPU found (required for packed CUDA)";
        GpuLine.Foreground = BrushFor(st.HasNvidiaGpu && (st.TotalVramMiB == 0 || st.TotalVramMiB >= PuliLaunchHelper.MinVramMiB));

        if (!string.IsNullOrEmpty(st.VenvPython))
            PythonLine.Text = $"Python env: Ready ({st.VenvPython})";
        else if (!string.IsNullOrEmpty(st.BasePython))
            PythonLine.Text = $"Python env: Will create .venv using {st.BasePython}";
        else
            PythonLine.Text = "Python env: Missing Python 3.11–3.13 (install Python 3.12 first)";
        PythonLine.Foreground = BrushFor(!string.IsNullOrEmpty(st.VenvPython) || !string.IsNullOrEmpty(st.BasePython));

        ModelLine.Text = !string.IsNullOrEmpty(st.ModelDir)
            ? $"Weights: Found ({st.ModelDir})"
            : $"Weights: Will download {PuliLaunchHelper.RepoId} (~7.0 GB)";
        ModelLine.Foreground = BrushFor(!string.IsNullOrEmpty(st.ModelDir));

        ServerLine.Text = st.HasServerScript
            ? $"CUDA server script: Ready ({PuliLaunchHelper.ServerScriptPath})"
            : "CUDA server script: Will generate puli_server.py with Windows SDPA fallback";
        ServerLine.Foreground = BrushFor(true);
    }

    private static Brush BrushFor(bool ok) =>
        (Brush)new BrushConverter().ConvertFromString(ok ? "#9BE7B5" : "#F59A9A")!;

    private async Task RunSetupAsync()
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();
        StartSetupBtn.IsEnabled = false;
        RefreshBtn.IsEnabled = false;
        CancelBtn.Content = "Cancel";
        DoneBtn.Visibility = Visibility.Collapsed;
        LogBox.Clear();
        SetupBar.IsIndeterminate = true;
        var prog = new Progress<PuliSetupProgress>(ApplyProgress);
        try
        {
            Result = await PuliInstaller.SetupAsync(_cfg, _modelRoot, prog, _cts.Token, _nvidiaSmi);
            Succeeded = true;
            var next = App.Settings.Clone();
            next.PuliModelDir = Result.ModelDir;
            next.PuliPythonPath = Result.VenvPython;
            SettingsStore.Save(next);
            App.Settings = next;
            StatusText.Text = "Puli 1.5 CUDA is ready to run.";
            StatusText.Foreground = BrushFor(true);
            SetupBar.IsIndeterminate = false;
            SetupBar.Value = 100;
            PercentText.Text = "100%";
            StartSetupBtn.Visibility = Visibility.Collapsed;
            CancelBtn.Visibility = Visibility.Collapsed;
            DoneBtn.Visibility = Visibility.Visible;
            DoneBtn.Focus();
            RefreshChecks();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Setup cancelled.";
            StatusText.Foreground = (Brush)new BrushConverter().ConvertFromString("#F3C37A")!;
            SetupBar.IsIndeterminate = false;
            PercentText.Text = "Cancelled";
            CancelBtn.Content = "Close";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message.Split('\n')[0];
            StatusText.Foreground = BrushFor(false);
            LogBox.AppendText(Environment.NewLine + "ERROR: " + ex.Message + Environment.NewLine);
            LogBox.ScrollToEnd();
            SetupBar.IsIndeterminate = false;
            PercentText.Text = "Failed";
            CancelBtn.Content = "Close";
            AppPaths.Log($"Puli 1.5 setup failed: {ex.Message}", "Error");
        }
        finally
        {
            _running = false;
            StartSetupBtn.IsEnabled = true;
            RefreshBtn.IsEnabled = true;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void ApplyProgress(PuliSetupProgress p)
    {
        StatusText.Text = p.StatusText;
        SetupBar.IsIndeterminate = p.IsIndeterminate;
        if (p.Percent > 0)
        {
            SetupBar.Value = p.Percent;
            PercentText.Text = $"{p.Percent:N0}%";
        }
        if (!string.IsNullOrEmpty(p.LogLine))
        {
            LogBox.AppendText(p.LogLine + Environment.NewLine);
            LogBox.ScrollToEnd();
        }
    }

    private async void StartSetup_OnClick(object sender, RoutedEventArgs e) => await RunSetupAsync();
    private void Refresh_OnClick(object sender, RoutedEventArgs e) => RefreshChecks();

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            CancelBtn.IsEnabled = false;
            CancelBtn.Content = "Cancelling...";
            _cts?.Cancel();
        }
        else
        {
            DialogResult = Succeeded;
            Close();
        }
    }

    private void Done_OnClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
