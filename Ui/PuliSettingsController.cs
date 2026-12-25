// Controller handling the Puli 1.5 CUDA tab inside SettingsWindow.
using System.Windows;
using System.Windows.Controls;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Dialogs;
using LocalAgenticHydra.Ui.Launcher;

namespace LocalAgenticHydra.Ui.Settings;

internal sealed class PuliSettingsController
{
    private readonly Window _owner;
    private readonly LauncherWindow _launcher;
    private readonly ComboBox _strength;
    private readonly ComboBox _torchIndex;
    private readonly ComboBox _specMode;
    private readonly ComboBox _kvDtype;
    private readonly TextBox _maxContext;
    private readonly TextBox _prefill;
    private readonly TextBox _modelDir;
    private readonly TextBox _pythonPath;
    private readonly TextBox _dflashPath;
    private readonly CheckBox _prefixCache;
    private readonly CheckBox _verifyChecksums;
    private readonly CheckBox _recoverLoops;
    private readonly CheckBox _sdpaFallback;
    private readonly TextBlock _summary;

    public PuliSettingsController(
        Window owner, LauncherWindow launcher,
        ComboBox strength, ComboBox torchIndex, ComboBox specMode, ComboBox kvDtype,
        TextBox maxContext, TextBox prefill,
        TextBox modelDir, TextBox pythonPath, TextBox dflashPath,
        CheckBox prefixCache, CheckBox verifyChecksums, CheckBox recoverLoops, CheckBox sdpaFallback,
        TextBlock summary)
    {
        _owner = owner;
        _launcher = launcher;
        _strength = strength;
        _torchIndex = torchIndex;
        _specMode = specMode;
        _kvDtype = kvDtype;
        _maxContext = maxContext;
        _prefill = prefill;
        _modelDir = modelDir;
        _pythonPath = pythonPath;
        _dflashPath = dflashPath;
        _prefixCache = prefixCache;
        _verifyChecksums = verifyChecksums;
        _recoverLoops = recoverLoops;
        _sdpaFallback = sdpaFallback;
        _summary = summary;
    }

    public void Populate(AppSettings cfg)
    {
        _strength.ItemsSource = PuliLaunchHelper.Strengths;
        _strength.SelectedIndex = Math.Max(0, Array.FindIndex(PuliLaunchHelper.Strengths,
            s => string.Equals(s, cfg.PuliStrength, StringComparison.OrdinalIgnoreCase)));

        _torchIndex.ItemsSource = new[] { "Auto (match CUDA driver)", "cu130 (CUDA 13 / PyTorch 2.14)", "cu128 (CUDA 12.8)" };
        _torchIndex.SelectedIndex = Math.Max(0, Array.IndexOf(PuliLaunchHelper.TorchIndexes, cfg.PuliTorchIndex));

        _specMode.ItemsSource = new[] { "Auto (DFlash-2 if VRAM fits, else Lookup)", "Zero-VRAM Lookup (code/tools)", "DFlash-2 LowVRAM-L3 (force)", "Off (dense W=1)" };
        _specMode.SelectedIndex = Math.Max(0, Array.FindIndex(PuliLaunchHelper.SpecModes,
            s => string.Equals(s, cfg.PuliSpecMode, StringComparison.OrdinalIgnoreCase)));

        _kvDtype.ItemsSource = new[] { "BF16 (lossless exact)", "Q8 (reserved)" };
        _kvDtype.SelectedIndex = Math.Max(0, Array.FindIndex(PuliLaunchHelper.KvDtypes,
            s => string.Equals(s, cfg.PuliKvDtype, StringComparison.OrdinalIgnoreCase)));

        _maxContext.Text = (cfg.PuliMaxContext > 0 ? cfg.PuliMaxContext : 8192).ToString();
        _prefill.Text = (cfg.PuliPrefill > 0 ? cfg.PuliPrefill : 1024).ToString();
        _modelDir.Text = cfg.PuliModelDir ?? "";
        _pythonPath.Text = cfg.PuliPythonPath ?? "";
        _dflashPath.Text = cfg.PuliDFlashPath ?? "";
        _prefixCache.IsChecked = cfg.PuliPrefixCache;
        _verifyChecksums.IsChecked = cfg.PuliVerifyChecksums;
        _recoverLoops.IsChecked = cfg.PuliRecoverLoops;
        _sdpaFallback.IsChecked = cfg.PuliSdpaFallback;
        RefreshSummary(cfg);
    }

    public void RefreshSummary(AppSettings cfg)
    {
        var st = PuliLaunchHelper.Inspect(cfg, App.ModelRoot, _launcher.Metrics.NvidiaSmi);
        var df = PuliLaunchHelper.FindDFlashPath(cfg, App.ModelRoot);
        var dfNote = !string.IsNullOrEmpty(df) ? " DFlash-2 L3 detected." : "";
        _summary.Text = st.CanLaunch
            ? $"Ready on {st.GpuName} ({st.TotalVramMiB} MiB VRAM).{dfNote} Weights: {st.ModelDir}"
            : string.Join(" ", st.Issues);
    }

    public void ApplyTo(AppSettings next)
    {
        next.PuliStrength = PuliLaunchHelper.Strengths[Math.Max(0, _strength.SelectedIndex)];
        next.PuliTorchIndex = PuliLaunchHelper.TorchIndexes[Math.Max(0, _torchIndex.SelectedIndex)];
        next.PuliSpecMode = PuliLaunchHelper.SpecModes[Math.Max(0, _specMode.SelectedIndex)];
        next.PuliKvDtype = PuliLaunchHelper.KvDtypes[Math.Max(0, _kvDtype.SelectedIndex)];

        if (!int.TryParse(_maxContext.Text.Trim(), out var ctx) || ctx < 512 || ctx > 131072)
            throw new InvalidOperationException("Puli max context must be a whole number from 512 to 131072.");
        next.PuliMaxContext = ctx;

        if (!int.TryParse(_prefill.Text.Trim(), out var prefill) || prefill < 64 || prefill > 8192)
            throw new InvalidOperationException("Puli prefill chunk size must be a whole number from 64 to 8192.");
        next.PuliPrefill = prefill;

        var dir = _modelDir.Text.Trim().Trim('"');
        if (dir.Length > 0 && !PuliLaunchHelper.IsPuliPackDir(dir))
            throw new InvalidOperationException("The custom Puli model folder does not contain a valid packed model (pack.json, chat.py, SHA256SUMS).");
        next.PuliModelDir = dir;

        var py = _pythonPath.Text.Trim().Trim('"');
        if (py.Length > 0 && (!File.Exists(py) || !string.Equals(Path.GetFileName(py), "python.exe", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The custom Puli Python path must point to an existing python.exe.");
        next.PuliPythonPath = py;

        var df = _dflashPath.Text.Trim().Trim('"');
        if (df.Length > 0 && !File.Exists(df))
            throw new InvalidOperationException("The custom DFlash-2 GGUF path does not exist.");
        next.PuliDFlashPath = df;

        next.PuliPrefixCache = _prefixCache.IsChecked == true;
        next.PuliVerifyChecksums = _verifyChecksums.IsChecked == true;
        next.PuliRecoverLoops = _recoverLoops.IsChecked == true;
        next.PuliSdpaFallback = _sdpaFallback.IsChecked == true;
    }

    public void BrowseModelDir()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose the Loyal Puli 1.5 packed model folder (containing pack.json and chat.py)",
            SelectedPath = Directory.Exists(_modelDir.Text) ? _modelDir.Text : App.ModelRoot
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            _modelDir.Text = dlg.SelectedPath;
    }

    public void BrowsePython()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose Puli Python executable",
            Filter = "Python executable (python.exe)|python.exe"
        };
        if (dlg.ShowDialog(_owner) == true)
            _pythonPath.Text = dlg.FileName;
    }

    public void OpenSetup()
    {
        var preview = App.Settings.Clone();
        preview.PuliModelDir = _modelDir.Text.Trim().Trim('"');
        preview.PuliPythonPath = _pythonPath.Text.Trim().Trim('"');
        preview.PuliTorchIndex = PuliLaunchHelper.TorchIndexes[Math.Max(0, _torchIndex.SelectedIndex)];
        var dlg = new PuliSetupDialog(_owner, preview, App.ModelRoot, _launcher.Metrics.NvidiaSmi);
        if (dlg.ShowDialog() == true && dlg.Succeeded && dlg.Result != null)
        {
            _modelDir.Text = dlg.Result.ModelDir;
            _pythonPath.Text = dlg.Result.VenvPython;
            _launcher.RefreshLibrary();
            RefreshSummary(App.Settings);
        }
    }

    public async Task DownloadDFlashAsync(Func<string, Func<CancellationToken, Task>, Task> runJob)
    {
        var preview = App.Settings.Clone();
        preview.PuliPythonPath = _pythonPath.Text.Trim().Trim('"');
        var venvPy = PuliLaunchHelper.FindVenvPython(preview);
        await runJob("Downloading DFlash-2 LowVRAM-L3 (~903 MB)...", async ct =>
        {
            var path = await PuliInstaller.DownloadDFlashAsync(venvPy, App.ModelRoot, _ => { }, ct);
            _dflashPath.Text = path;
            RefreshSummary(preview);
        });
    }
}
