// Main launcher window managing model selection, server lifecycle, telemetry, and child windows.
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;
using LocalAgenticHydra.Hub;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Chat;
using LocalAgenticHydra.Ui.Dialogs;
using LocalAgenticHydra.Ui.Downloader;
using LocalAgenticHydra.Ui.Helpers;
using LocalAgenticHydra.Ui.Settings;

namespace LocalAgenticHydra.Ui.Launcher;

public partial class LauncherWindow : Window
{
    private readonly record struct NumericField(string Name, string Label, int Min, int Max, TextBox Box);

    private readonly ServerManager _srv = new();
    private readonly SystemMetrics _metrics = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly NumericField[] _fields;
    private LauncherTelemetry _telemetry;
    private ChatWindow _chatWin;
    private string _cliPath;
    private double _frameHeight;
    private bool _lanAck;
    private bool _polling;
    private bool _closing;

    public ServerManager Server => _srv;
    public SystemMetrics Metrics => _metrics;
    public ModelEntry SelectedModel => ModelPicker.SelectedItem as ModelEntry;
    public string DecodeSpeedText => DecodeSpeed.Text;
    public string GpuLayersText => GpuLayers.Text.Trim();
    public string HeadroomText => Headroom.Text.Trim();

    public LauncherWindow()
    {
        InitializeComponent();
        SmoothScroll.Attach(this);
        LocalAgenticHydraSettings.Content = Icons.Create("settings", 20, "#BCD2EC");

        _fields =
        [
            new("ContextSize", "Context size", 2048, 1048576, ContextSize),
            new("PromptCache", "RAM prompt cache", 0, 65536, PromptCache),
            new("ExpertCache", "GPU expert cache", 0, 8192, ExpertCache),
            new("GpuLayers", "GPU layers", 0, 999, GpuLayers),
            new("CpuExperts", "Expert layers on CPU", 0, 999, CpuExperts),
            new("Threads", "CPU threads", 1, 256, Threads),
            new("BatchSize", "Prompt batch size", 1, 8192, BatchSize),
            new("ParallelSlots", "Parallel slots", 1, 8, ParallelSlots),
            new("Headroom", "VRAM headroom", 0, 8192, Headroom)
        ];

        foreach (var t in new[] { "Model default", "turbo4", "turbo3", "f16", "q8_0", "q4_0" }) KvType.Items.Add(t);
        KvType.SelectedIndex = 0;
        foreach (var f in _fields) Menus.AttachText(f.Box);
        Menus.AttachText(ServerDetails, true);
        Menus.AttachCopy(Status);
        AttachContextMenus();
        ApplyLaunchDefaults(false);
        LibrarySummary.Text = "Loading models...";
        ModelMemory.Text = "—";
        UpdateButtons();

        _telemetry = new LauncherTelemetry(this, _metrics);
        _timer.Tick += async (_, _) => await TickAsync();

        Loaded += (_, _) =>
        {
            _frameHeight = ActualHeight - LauncherScroll.ActualHeight;
            Height = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            UpdateBounds(false);
        };
        LauncherContent.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged && IsLoaded && SizeToContent == SizeToContent.Manual) UpdateBounds(true);
        };
        ContentRendered += async (_, _) =>
        {
            await LoadModelsAsync();
            _timer.Start();
            if (App.Settings.OpenChatOnLaunch == "Always")
                OpenChat_OnClick(this, new RoutedEventArgs());
            _ = Task.Run(() =>
            {
                _metrics.Initialize();
                var cli = OpenCodeLauncher.FindCli();
                var puliReady = PuliLaunchHelper.Inspect(App.Settings, App.ModelRoot, _metrics.NvidiaSmi).CanLaunch;
                var noRt = App.Settings.ChatServer == "Local" && !puliReady && RuntimeResolver.Resolve(App.Settings).Executable == null;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_closing) return;
                    if (string.IsNullOrEmpty(_metrics.NvidiaSmi)) _telemetry.MarkGpuUnavailable();
                    _cliPath = cli;
                    if (noRt) PromptDownloadRuntime();
                });
            });
        };
        Closing += (_, _) => { _closing = true; _timer.Stop(); _srv.Dispose(); _metrics.Dispose(); };
    }

    public IEnumerable<ModelEntry> PickerModels => ModelPicker.Items.OfType<ModelEntry>();

    public ChatTarget GetChatTarget()
    {
        var cfg = App.Settings;
        if (cfg.ChatServer != "Local")
        {
            if (string.IsNullOrEmpty(cfg.ServerUrl) || string.IsNullOrEmpty(cfg.ServerModel)) return null;
            return new ChatTarget
            {
                Url = cfg.ServerUrl,
                Model = cfg.ServerModel,
                Name = $"{cfg.ServerModel} ({cfg.ChatServer})",
                Secret = cfg.ServerSecret,
                IsLocal = false,
                Provider = cfg.ChatServer
            };
        }
        return _srv.GetLocalTarget();
    }

    public void ApplyLaunchDefaults(bool skipLan)
    {
        var cfg = App.Settings;
        ContextSize.Text = cfg.DefaultContext;
        Threads.Text = cfg.DefaultThreads;
        BatchSize.Text = cfg.DefaultBatch;
        Headroom.Text = cfg.DefaultHeadroom;
        if (!skipLan && _srv.Server == null) LanAccess.IsChecked = cfg.DefaultLan;
    }

    public void RefreshLibrary()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = ModelPicker.Items.Count - 1; i >= 0; i--)
        {
            var e = (ModelEntry)ModelPicker.Items[i];
            var active = _srv.Server != null && string.Equals(_srv.ActiveModel?.Path, e.Path, StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(e.Path) && !active) ModelPicker.Items.RemoveAt(i);
            else known.Add(e.Path);
        }
        foreach (var e in ModelLibrary.Scan(App.ModelRoot, App.TunedModelPath, App.Settings))
            if (known.Add(e.Path)) ModelPicker.Items.Add(e);

        if (ModelPicker.SelectedItem == null && ModelPicker.Items.Count > 0) ModelPicker.SelectedIndex = 0;
        UpdateLibrarySummary();
        UpdateModelMemory();
        UpdateButtons();
    }

    public void RemoveFromPicker(ModelEntry entry)
    {
        ModelPicker.Items.Remove(entry);
        if (ModelPicker.SelectedItem == null && ModelPicker.Items.Count > 0) ModelPicker.SelectedIndex = 0;
        UpdateLibrarySummary();
        UpdateModelMemory();
        UpdateButtons();
    }

    public void SelectOrAddModel(string path)
    {
        ModelEntry entry;
        if (PuliLaunchHelper.IsPuliPackFile(path))
        {
            var dir = Path.GetDirectoryName(path)!;
            entry = PickerModels.FirstOrDefault(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase))
                    ?? ModelEntry.FromPuliDir(dir, downloaded: ModelLibrary.IsInsideLibrary(App.ModelRoot, path));
            if (!PickerModels.Contains(entry)) ModelPicker.Items.Add(entry);
        }
        else
        {
            var fi = GgufValidator.Confirm(path);
            entry = PickerModels.FirstOrDefault(m => string.Equals(m.Path, fi.FullName, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                entry = ModelEntry.FromFile(fi, App.ModelRoot, App.TunedModelPath);
                ModelPicker.Items.Add(entry);
            }
        }
        UpdateLibrarySummary();
        ModelPicker.SelectedItem = entry;
        Status.Text = $"Ready to start {SelectedBrandNoun()}.";
    }

    public bool PromptDownloadRuntime()
    {
        var pkg = App.Settings.RuntimeSource == "Managed" && !string.IsNullOrWhiteSpace(App.Settings.RuntimePackage)
            ? App.Settings.RuntimePackage
            : RuntimeResolver.HasNvidiaGpu() ? "cuda" : "vulkan";
        var msg = $"No llama.cpp inference runtime was found on this PC.\n\nWould you like to download the default Windows runtime ({pkg}) from the official ggml-org/llama.cpp GitHub releases?";
        if (!AppDialog.Show(this, "No runtime available", msg, "Download", "Not now").Accepted)
        {
            Status.Text = "No inference runtime available. You can install one in Settings.";
            return false;
        }
        var dlg = new RuntimeDownloadDialog(this, pkg);
        if (dlg.ShowDialog() == true && dlg.Succeeded)
        {
            Status.Text = $"Installed llama.cpp {dlg.InstalledTag}. Ready to start {SelectedBrandNoun()}.";
            return true;
        }
        return false;
    }

    public void StartSelectedModel(bool openClient = false)
    {
        if (SelectedModel?.IsPuliPacked == true)
        {
            var st = PuliLaunchHelper.Inspect(App.Settings, App.ModelRoot, _metrics.NvidiaSmi);
            if (!st.CanLaunch)
            {
                var dlg = new PuliSetupDialog(this, App.Settings, App.ModelRoot, _metrics.NvidiaSmi);
                if (dlg.ShowDialog() != true || !dlg.Succeeded)
                {
                    Status.Text = "Loyal Puli 1.5 setup is required before starting this model.";
                    return;
                }
                RefreshLibrary();
            }
        }
        else if (RuntimeResolver.Resolve(App.Settings).Executable == null && !PromptDownloadRuntime())
            return;
        if (openClient)
        {
            _cliPath ??= OpenCodeLauncher.FindCli();
            if (string.IsNullOrEmpty(_cliPath) || !File.Exists(_cliPath))
                throw new InvalidOperationException("OpenCode CLI not found. Install it, set LOCALAGENTICHYDRA_OPENCODE_CLI, or start the server only.");
        }
        if (LanAccess.IsChecked == true && !_lanAck)
        {
            var msg = $"{SelectedBrandNoun()} will listen on every network interface so other devices can reach the API. Anyone on this network with the API key shown in the server details can use the model.\n\nThe API uses HTTP without encryption. Enable it only on a trusted network.";
            if (!AppDialog.Show(this, "Allow LAN access?", msg, "Allow LAN access", "Keep local only").Accepted)
            {
                LanAccess.IsChecked = false;
                Status.Text = "LAN access was cancelled. The server will listen on this PC only.";
                return;
            }
            _lanAck = true;
        }
        _srv.OpenClientOnReady = openClient;
        Status.Text = $"Loading {SelectedModel?.Name}...";
        _srv.Start(App.Settings, SelectedModel, ReadLaunchSettings(), false, LanAccess.IsChecked == true, _metrics.NvidiaSmi);
    }

    public void UpdateButtons()
    {
        var running = _srv.Server != null;
        ModelPicker.IsEnabled = !running;
        BrowseButton.IsEnabled = !running;
        DownloadButton.IsEnabled = !running;
        Advanced.IsEnabled = !running;
        LanAccess.IsEnabled = !running;
        StartButton.IsEnabled = (SelectedModel != null && !running) || (_srv.Ready && (_srv.Client == null || _srv.Client.HasExited));
        StartServerButton.IsEnabled = SelectedModel != null || running;
        StartServerButton.Content = running ? "Stop Server" : "Start Server Only";
        var brand = RuntimeResolver.GetSelectedBrand(App.Settings, SelectedModel);
        StartServerButton.ToolTip = running ? $"Stop {_srv.RuntimeBrand} and free model memory." : $"Start the {brand} API with the selected model.";
        ServerMenu.Header = $"{brand} server details";
        AutomationProperties.SetName(ServerDetails, $"{brand} connection details");
        StartButton.Content = _srv.Ready ? "Open OpenCode CLI" : "Start Model and OpenCode";
        LogButton.IsEnabled = !string.IsNullOrEmpty(_srv.LogPath) && File.Exists(_srv.LogPath);
        CopyApiUrl.IsEnabled = _srv.Ready;
        if (ServerMenu.IsExpanded) UpdateServerDetails();
        _chatWin?.UpdateControls();
    }

    public void UpdateLibrarySummary()
    {
        var n = ModelPicker.Items.Count;
        var lbl = n == 1 ? "1 available model" : $"{n} available models";
        try
        {
            var free = new DriveInfo(Path.GetPathRoot(App.ModelRoot)!).AvailableFreeSpace;
            lbl += $"  /  {free / (1024d * 1024 * 1024):N1} GiB free";
        }
        catch (Exception ex) { AppPaths.Log($"Could not read free disk space: {ex.Message}", "Warning"); }
        LibrarySummary.Text = lbl;
        LibrarySummary.ToolTip = App.ModelRoot;
    }

    public void UpdateModelMemory()
    {
        if (SelectedModel == null) { ModelMemory.Text = "No model selected"; return; }
        if (SelectedModel.IsPuliPacked)
        {
            var pb = PuliLaunchHelper.GetPackWeightBytes(SelectedModel.Path);
            ModelMemory.Text = pb > 0
                ? $"~{pb.Value / (double)(1L << 30):N1} GiB packed (~7.4 GiB peak VRAM)"
                : "~7.0 GiB packed (~7.4 GiB peak VRAM)";
            return;
        }
        var fi = new FileInfo(SelectedModel.Path);
        var bytes = fi.Exists ? GgufValidator.GetWeightBytes(fi) : null;
        ModelMemory.Text = bytes >= 1L << 30 ? $"~{bytes.Value / (double)(1L << 30):N1} GiB for weights"
            : bytes > 0 ? $"~{bytes.Value / (double)(1L << 20):N1} MiB for weights" : "Unavailable";
    }

    public void StopServerAndReset()
    {
        _srv.Stop();
        Status.Text = $"{SelectedBrandNoun()} stopped.";
        UpdateButtons();
    }

    public string SelectedBrandNoun() =>
        SelectedModel?.IsPuliPacked == true ? "Puli 1.5 CUDA"
        : RuntimeResolver.GetSelectedBrand(App.Settings, SelectedModel) == "BasinKV" ? "BasinKV" : "llama-server";

    public void SetStatus(string msg) => Status.Text = msg;
    public void AnimateLeft(double target) => WindowBounds.SetAnimatedValue(this, LeftProperty, target, true);

    private void UpdateBounds(bool animate)
    {
        var area = WindowBounds.GetWorkArea(this);
        var m = LauncherContent.Margin;
        var h = Math.Min(area.Height, LauncherContent.ActualHeight + m.Top + m.Bottom + _frameHeight);
        var top = Math.Max(area.Top, Math.Min(Top, area.Bottom - h));
        var left = Math.Max(area.Left, Math.Min(Left, area.Right - ActualWidth));
        WindowBounds.SetAnimatedValue(this, TopProperty, top, animate);
        WindowBounds.SetAnimatedValue(this, LeftProperty, left, animate);
        WindowBounds.SetAnimatedValue(this, HeightProperty, h, animate);
    }

    private void AttachContextMenus()
    {
        Menus.Attach(LauncherContent,
        [
            new() { Label = "Open chat", Run = c => Menus.InvokeButton(c.Control, "OpenChat") },
            new() { Label = "NVFP4 & NVIDIA Helper...", Run = _ => OpenNvfp4Helper() },
            new() { Label = "Loyal Puli 1.5 Setup...", Run = _ => OpenPuliSetup() },
            new() { Label = "Open models folder", Run = c => Menus.InvokeButton(c.Control, "ModelsFolder") },
            new() { Label = "View server log", Enable = _ => LogButton.IsEnabled, Run = c => Menus.InvokeButton(c.Control, "LogButton") },
            new() { Label = "Copy local API URL", Enable = _ => _srv.Ready, Run = c => Menus.InvokeButton(c.Control, "CopyApiUrl") }
        ]);
        Menus.Attach(ModelPicker,
        [
            new() { Label = "Copy model name", Enable = _ => SelectedModel != null, Run = _ => Clipboard.SetText(SelectedModel.Name) },
            new() { Label = "Copy model path", Enable = _ => SelectedModel != null, Run = _ => Clipboard.SetText(SelectedModel.Path) },
            new() { Label = "Show model in Explorer", Enable = _ => SelectedModel != null, Run = _ => Menus.RevealInExplorer(SelectedModel.Path) },
            new() { Label = "NVFP4 & NVIDIA Helper...", Run = _ => OpenNvfp4Helper(SelectedModel?.Path) },
            new() { Label = "Browse local files", Enable = _ => _srv.Server == null, Run = c => Menus.InvokeButton(c.Control, "BrowseButton") },
            new() { Label = "Download models", Enable = _ => _srv.Server == null, Run = c => Menus.InvokeButton(c.Control, "DownloadButton") }
        ]);
    }

    private async Task LoadModelsAsync()
    {
        var modelRoot = App.ModelRoot;
        var tuned = App.TunedModelPath;
        var last = App.Settings.LastModelPath;
        var (scanned, restored) = await Task.Run(() =>
        {
            var list = ModelLibrary.Scan(modelRoot, tuned, App.Settings);
            ModelEntry extra = null;
            if (!string.IsNullOrEmpty(last) &&
                !list.Any(m => string.Equals(m.Path, last, StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(last))
            {
                try
                {
                    extra = PuliLaunchHelper.IsPuliPackFile(last)
                        ? ModelEntry.FromPuliDir(Path.GetDirectoryName(last)!, ModelLibrary.IsInsideLibrary(modelRoot, last))
                        : ModelEntry.FromFile(GgufValidator.Confirm(last), modelRoot, tuned);
                }
                catch (Exception ex) { AppPaths.Log($"Could not restore last model: {ex.Message}", "Warning"); }
            }
            return (list, extra);
        });
        if (_closing) return;
        foreach (var e in scanned) ModelPicker.Items.Add(e);
        if (restored != null) ModelPicker.Items.Add(restored);
        var match = string.IsNullOrEmpty(last) ? null : PickerModels.FirstOrDefault(m => string.Equals(m.Path, last, StringComparison.OrdinalIgnoreCase));
        if (match != null) ModelPicker.SelectedItem = match;
        else if (ModelPicker.Items.Count > 0) ModelPicker.SelectedIndex = 0;
        else Status.Text = "No models found. Use Browse or Download to add a GGUF file.";
        UpdateModelMemory();
        UpdateLibrarySummary();
        UpdateButtons();
        _chatWin?.RefreshModels();
        if (SelectedModel != null && _srv.Server == null) Status.Text = $"Ready to start {SelectedBrandNoun()}.";
    }

    private Dictionary<string, object> ReadLaunchSettings()
    {
        var map = new Dictionary<string, object>();
        foreach (var f in _fields)
        {
            var raw = f.Box.Text.Trim();
            if (raw.Length == 0) continue;
            if (!int.TryParse(raw, out var n) || n < f.Min || n > f.Max)
            {
                f.Box.Focus();
                throw new InvalidOperationException($"{f.Label} must be a whole number from {f.Min} to {f.Max}.");
            }
            map[f.Name] = n;
        }
        if (KvType.SelectedIndex > 0) map["KvType"] = (string)KvType.SelectedItem;
        return map;
    }

    private void UpdateServerDetails()
    {
        string text;
        if (!_srv.Ready)
            text = _srv.Server != null ? "Server is loading." : "Server is stopped. Start a model to see connection details.";
        else
        {
            var lines = new List<string> { $"Local API base URL: {_srv.Url}/v1" };
            if (_srv.LanEnabled)
            {
                var addrs = ServerManager.GetLanAddresses();
                if (addrs.Length == 0) lines.Add("Waiting for an IPv4 network address.");
                foreach (var a in addrs) lines.Add($"LAN API base URL: http://{a}:{_srv.Port}/v1");
            }
            else lines.Add("LAN access is off.");
            lines.Add($"Model ID: {_srv.ActiveModel.Id}");
            lines.Add($"API key: {_srv.ApiKey}");
            text = string.Join(Environment.NewLine, lines);
        }
        if (ServerDetails.Text != text) ServerDetails.Text = text;
    }

    private async Task TickAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            _telemetry.Update(_srv.LogPath);
            if (_srv.Server == null) return;

            if (_srv.Ready && _srv.Server.HasExited)
                throw new InvalidOperationException($"{SelectedBrandNoun()} exited with code {_srv.Server.ExitCode}. See the server log.");

            if (_srv.Ready && _srv.Client != null && _srv.Client.HasExited)
            {
                var code = _srv.Client.ExitCode;
                var early = (DateTime.UtcNow - _srv.ClientStarted).TotalSeconds < 4;
                Status.Text = code != 0 || early
                    ? $"OpenCode closed (exit code {code}). The model is still running. Click Open OpenCode CLI to retry."
                    : "OpenCode closed. The model is still running.";
                _srv.Client = null;
            }
            if (!_srv.Ready && await _srv.CheckReadyAsync())
            {
                _srv.Ready = true;
                Status.Text = $"{_srv.ActiveModel.Name} is running ({_srv.GpuProfile} mode).";
                if (_srv.OpenClientOnReady)
                {
                    try { LaunchCli(); Status.Text += " OpenCode CLI launched."; }
                    catch (Exception ex) { Status.Text = ex.Message; }
                }
            }
            UpdateButtons();
        }
        catch (Exception ex)
        {
            var retry = !_srv.Ready && _srv.GpuProfile == "fast" &&
                (ex.Message.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("cudaMalloc", StringComparison.OrdinalIgnoreCase));
            var model = _srv.ActiveModel;
            var opts = _srv.ActiveSettings;
            var lan = _srv.LanEnabled;
            _srv.Stop();
            if (retry)
            {
                try
                {
                    _srv.Start(App.Settings, model, opts, true, lan, _metrics.NvidiaSmi);
                    Status.Text = "Fast mode ran out of GPU memory. Retrying in standard mode...";
                }
                catch (Exception e2) { Status.Text = e2.Message; }
            }
            else Status.Text = ex.Message;
            UpdateButtons();
        }
        finally
        {
            _polling = false;
        }
    }

    private void LaunchCli()
    {
        _cliPath ??= OpenCodeLauncher.FindCli();
        _srv.Client = OpenCodeLauncher.Launch(_cliPath, _srv.Url, _srv.ApiKey, _srv.ActiveModel, _srv.ActiveContext, _srv.Job);
        _srv.ClientStarted = DateTime.UtcNow;
    }

    private void ModelPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateModelMemory();
        UpdateButtons();
        if (_srv.Server == null)
            Status.Text = SelectedModel != null
                ? $"Ready to start {SelectedBrandNoun()}."
                : "No models found. Use Browse or Download to add a GGUF file.";
        if (SelectedModel != null && SelectedModel.Path != App.Settings.LastModelPath)
        {
            var next = App.Settings.Clone();
            next.LastModelPath = SelectedModel.Path;
            try { SettingsStore.Save(next); App.Settings = next; }
            catch (Exception ex) { Status.Text = $"Could not remember the selected model. {ex.Message}"; }
        }
    }

    private void ResetSettings_OnClick(object sender, RoutedEventArgs e)
    {
        foreach (var f in _fields) f.Box.Clear();
        ApplyLaunchDefaults(true);
        KvType.SelectedIndex = 0;
    }

    private void ServerMenu_OnExpanded(object sender, RoutedEventArgs e) => UpdateServerDetails();
    private void ServerMenu_OnCollapsed(object sender, RoutedEventArgs e) => ServerDetails.Clear();

    private void ModelsFolder_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(App.ModelRoot);
            Process.Start("explorer.exe", $"\"{App.ModelRoot}\"");
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void CopyApiUrl_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_srv.Ready) return;
        try { Clipboard.SetText($"{_srv.Url}/v1"); Status.Text = "Local API base URL copied."; }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Browse_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a GGUF model or Puli 1.5 pack.json",
            Filter = "Supported models (*.gguf;pack.json)|*.gguf;pack.json|GGUF models (*.gguf)|*.gguf|Loyal Puli 1.5 pack (pack.json)|pack.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        try { SelectOrAddModel(dlg.FileName); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Download_OnClick(object sender, RoutedEventArgs e)
    {
        try { new DownloaderWindow(this, this).ShowDialog(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void OpenChat_OnClick(object sender, RoutedEventArgs e)
    {
        if (_chatWin != null)
        {
            if (_chatWin.WindowState == WindowState.Minimized) _chatWin.WindowState = WindowState.Normal;
            _chatWin.Activate();
            return;
        }
        _chatWin = new ChatWindow(this);
        _chatWin.Closed += (_, _) =>
        {
            _chatWin = null;
            if (_closing || App.Settings.OpenChatOnLaunch != "Ask") return;
            var res = AppDialog.Show(
                this,
                "Always open Chat on launch?",
                "Would you like Local Agentic Hydra to open the Chat window automatically when the app starts?",
                "Always open",
                "Not now");
            var next = App.Settings.Clone();
            next.OpenChatOnLaunch = res.Accepted ? "Always" : "Never";
            try { SettingsStore.Save(next); App.Settings = next; }
            catch (Exception ex) { Status.Text = ex.Message; }
        };
        _chatWin.Show();
    }

    private void Nvfp4_OnClick(object sender, RoutedEventArgs e) => OpenNvfp4Helper(SelectedModel?.Path);
    private void Puli_OnClick(object sender, RoutedEventArgs e) => OpenPuliSetup();

    private void OpenNvfp4Helper(string modelPath = null)
    {
        var dlg = new Nvfp4Dialog(
            this,
            modelPath ?? SelectedModel?.Path,
            outPath =>
            {
                SelectOrAddModel(outPath);
                Status.Text = $"Added {Path.GetFileName(outPath)}.";
            },
            query => new DownloaderWindow(this, this, query).ShowDialog());
        dlg.ShowDialog();
    }

    private void OpenPuliSetup()
    {
        var dlg = new PuliSetupDialog(this, App.Settings, App.ModelRoot, _metrics.NvidiaSmi);
        if (dlg.ShowDialog() == true && dlg.Succeeded)
        {
            RefreshLibrary();
            if (dlg.Result != null)
            {
                var pack = Path.Combine(dlg.Result.ModelDir, "pack.json");
                if (File.Exists(pack)) SelectOrAddModel(pack);
            }
            Status.Text = "Loyal Puli 1.5 CUDA setup complete.";
        }
    }

    private void Settings_OnClick(object sender, RoutedEventArgs e)
    {
        try { new SettingsWindow(this).ShowDialog(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Start_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_srv.Ready)
            {
                LaunchCli();
                Status.Text = $"{_srv.ActiveModel.Name} is running ({_srv.GpuProfile} mode). OpenCode CLI launched.";
            }
            else StartSelectedModel(true);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        UpdateButtons();
    }

    private void StartServer_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_srv.Server != null) StopServerAndReset();
            else StartSelectedModel(false);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        UpdateButtons();
    }

    private void Log_OnClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start("notepad.exe", $"\"{_srv.LogPath}\""); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void About_OnClick(object sender, RoutedEventArgs e) => new AboutWindow(this).ShowDialog();
}
