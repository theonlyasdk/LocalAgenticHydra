// Guided 3-step helper for checking NVFP4 GGUFs, installing CUDA, and quantizing models.
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;
using LocalAgenticHydra.Runtime;
using Microsoft.Win32;

namespace LocalAgenticHydra.Ui.Dialogs;

public partial class Nvfp4Dialog : Window
{
    private readonly Action<string> _onModelCreated;
    private readonly Action<string> _openDownloader;
    private string _modelPath = "";
    private string _quant = "";
    private Nvfp4Status _status = Nvfp4Status.Unknown;
    private Process _proc;
    private CancellationTokenSource _cts;

    public Nvfp4Dialog(Window owner, string initialModelPath, Action<string> onModelCreated = null, Action<string> openDownloader = null)
    {
        _onModelCreated = onModelCreated;
        _openDownloader = openDownloader;
        InitializeComponent();
        Owner = owner;
        Icon = owner?.Icon;
        QuantBox.ItemsSource = new[] { "Q4_K_M", "IQ4_XS", "IQ4_NL", "MXFP4_MOE" };
        QuantBox.SelectedIndex = 0;
        if (!string.IsNullOrEmpty(initialModelPath) && File.Exists(initialModelPath))
            SetModel(initialModelPath);
        RefreshCudaState();
        UpdateConvertState();
        Closing += (_, e) =>
        {
            if (_proc is { HasExited: false })
            {
                if (!AppDialog.Show(this, "Cancel conversion?", "The NVFP4 conversion is still running. Stop it now?",
                    "Stop", "Keep going", DialogKind.Danger).Accepted) { e.Cancel = true; return; }
                CancelRunning();
            }
        };
    }

    private void SetModel(string path)
    {
        _modelPath = path;
        ModelPathBox.Text = Path.GetFileName(path);
        ModelPathBox.ToolTip = path;
        var (st, q, _) = GgufReader.InspectNvfp4(path);
        _status = st;
        _quant = q;
        switch (st)
        {
            case Nvfp4Status.Ready:
                ModelDot.Fill = MarkdownParser.GetBrush("#4CD4A9");
                ModelStatus.Text = "Ready for NVFP4! This file has the scale data modern llama.cpp needs.";
                break;
            case Nvfp4Status.MissingScales:
                ModelDot.Fill = MarkdownParser.GetBrush("#E8B84B");
                ModelStatus.Text = "Old NVFP4 format (missing .scale data). Download a newer copy or pick a standard quant.";
                break;
            case Nvfp4Status.NotNvfp4:
                ModelDot.Fill = MarkdownParser.GetBrush("#6EB5FF");
                ModelStatus.Text = string.IsNullOrEmpty(q) ? "Valid GGUF model (not NVFP4 yet)." : $"Format: {q} (not NVFP4 yet).";
                break;
            default:
                ModelDot.Fill = MarkdownParser.GetBrush("#E66A6A");
                ModelStatus.Text = "Could not read this file as a GGUF model.";
                break;
        }
        UpdateConvertState();
    }

    private FileInfo FindQuantizer()
    {
        foreach (var pkg in new[] { "cuda", "turboquant-vulkan", "vulkan", "turboquant-cpu", "cpu" })
        {
            var exe = RuntimeResolver.GetManagedRuntime(pkg);
            if (exe?.DirectoryName == null) continue;
            var q = Path.Combine(exe.DirectoryName, "llama-quantize.exe");
            if (File.Exists(q)) return new FileInfo(q);
        }
        var pathHit = RuntimeResolver.FindOnPath("llama-quantize.exe");
        return pathHit != null ? new FileInfo(pathHit) : null;
    }

    private void RefreshCudaState()
    {
        var cuda = RuntimeResolver.GetManagedRuntime("cuda");
        if (cuda != null)
        {
            CudaDot.Fill = MarkdownParser.GetBrush("#4CD4A9");
            CudaStatus.Text = "Installed and ready (you can switch to it in Settings).";
            InstallCudaBtn.Content = "Use CUDA";
        }
        else
        {
            CudaDot.Fill = MarkdownParser.GetBrush("#8EA0B5");
            CudaStatus.Text = "Not installed yet. Recommended for RTX 50-series GPUs.";
            InstallCudaBtn.Content = "Install CUDA";
        }
    }

    private void UpdateConvertState()
    {
        var busy = _proc is { HasExited: false };
        PickFileBtn.IsEnabled = !busy;
        InstallCudaBtn.IsEnabled = !busy;
        FindHfBtn.IsEnabled = !busy;
        QuantBox.IsEnabled = !busy;
        CancelConvertBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ConvertBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        if (busy)
        {
            ConvertBtn.IsEnabled = false;
            ConvertHint.Text = "Converting... you can watch progress below.";
            return;
        }

        var quantizer = FindQuantizer();
        var isFull = _quant is "F16" or "BF16" or "F32";
        if (string.IsNullOrEmpty(_modelPath))
        {
            ConvertBtn.IsEnabled = false;
            ConvertHint.Text = "Pick a full-size F16 or BF16 model in Step 1 first.";
        }
        else if (_status == Nvfp4Status.Ready)
        {
            ConvertBtn.IsEnabled = false;
            ConvertHint.Text = "This model is already NVFP4 and ready to run!";
        }
        else if (_status == Nvfp4Status.MissingScales)
        {
            ConvertBtn.IsEnabled = false;
            ConvertHint.Text = "Old NVFP4 files can't be fixed here — download a newer NVFP4 or Q4_K_M copy.";
        }
        else if (!isFull)
        {
            ConvertBtn.IsEnabled = false;
            ConvertHint.Text = $"Can only convert from F16/BF16/F32 (this file is {(_quant.Length > 0 ? _quant : "already compressed")}).";
        }
        else if (quantizer == null)
        {
            ConvertBtn.IsEnabled = false;
            ConvertHint.Text = "Click Install CUDA in Step 2 to get the converter tool.";
        }
        else
        {
            var fmt = QuantBox.SelectedItem as string ?? "Q4_K_M";
            ConvertBtn.IsEnabled = true;
            ConvertHint.Text = $"Saves a new -{fmt}.gguf copy (llama-quantize doesn't write NVFP4 yet).";
        }
    }

    private void PickFile_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose a GGUF model", Filter = "GGUF models (*.gguf)|*.gguf" };
        if (dlg.ShowDialog(this) == true) SetModel(dlg.FileName);
    }

    private void InstallCuda_OnClick(object sender, RoutedEventArgs e)
    {
        var existing = RuntimeResolver.GetManagedRuntime("cuda");
        if (existing != null)
        {
            var next = App.Settings.Clone();
            next.RuntimeSource = "Managed";
            next.RuntimePackage = "cuda";
            next.RuntimeDevice = "Auto";
            SettingsStore.Save(next);
            App.Settings = next;
            CudaStatus.Text = "Switched to NVIDIA CUDA GPU! Restart the server if running.";
            InstallCudaBtn.Content = "Active";
            return;
        }
        var dlg = new RuntimeDownloadDialog(this, "cuda");
        dlg.ShowDialog();
        RefreshCudaState();
        UpdateConvertState();
    }

    private async void Convert_OnClick(object sender, RoutedEventArgs e)
    {
        var q = FindQuantizer();
        if (q == null || string.IsNullOrEmpty(_modelPath)) return;
        var fmt = QuantBox.SelectedItem as string ?? "Q4_K_M";
        var dir = Path.GetDirectoryName(_modelPath) ?? "";
        var stem = Path.GetFileNameWithoutExtension(_modelPath);
        var outPath = Path.Combine(dir, $"{stem}-{fmt}.gguf");
        if (File.Exists(outPath) && !AppDialog.Show(this, "Overwrite file?",
            $"{Path.GetFileName(outPath)} already exists. Replace it?", "Replace", "Cancel", DialogKind.Danger).Accepted)
            return;

        ConvertLog.Visibility = Visibility.Visible;
        ConvertLog.Text = $"Running: {q.Name} \"{Path.GetFileName(_modelPath)}\" \"{Path.GetFileName(outPath)}\" {fmt}\n";
        _cts = new CancellationTokenSource();
        var psi = new ProcessStartInfo(q.FullName, ProcessArgs.Join([_modelPath, outPath, fmt]))
        {
            WorkingDirectory = q.DirectoryName!,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, ev) => { if (ev.Data != null) AppendLog(ev.Data); };
        proc.ErrorDataReceived += (_, ev) => { if (ev.Data != null) AppendLog(ev.Data); };
        _proc = proc;
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        UpdateConvertState();

        try
        {
            await proc.WaitForExitAsync(_cts.Token);
            if (proc.ExitCode == 0 && File.Exists(outPath))
            {
                ConvertHint.Text = $"Done! Saved {Path.GetFileName(outPath)}.";
                _onModelCreated?.Invoke(outPath);
                SetModel(outPath);
            }
            else
            {
                ConvertHint.Text = $"Conversion failed (code {proc.ExitCode}). See log below.";
            }
        }
        catch (OperationCanceledException)
        {
            ConvertHint.Text = "Conversion cancelled.";
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        }
        finally
        {
            _proc = null;
            _cts?.Dispose();
            _cts = null;
            proc.Dispose();
            UpdateConvertState();
        }
    }

    private void AppendLog(string line) => Dispatcher.BeginInvoke(() =>
    {
        ConvertLog.AppendText(line + "\n");
        ConvertLog.ScrollToEnd();
    });

    private void CancelRunning()
    {
        _cts?.Cancel();
        try { if (_proc is { HasExited: false }) ProcessJob.KillTree(_proc); } catch { }
    }

    private void CancelConvert_OnClick(object sender, RoutedEventArgs e) => CancelRunning();

    private void FindHf_OnClick(object sender, RoutedEventArgs e)
    {
        _openDownloader?.Invoke("NVFP4");
        Close();
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
