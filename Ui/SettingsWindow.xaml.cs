// Settings window covering Runtime, Servers, Chat, Thinking, Defaults, Models, and Files tabs.
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;
using LocalAgenticHydra.Hub;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Dialogs;
using LocalAgenticHydra.Ui.Downloader;
using LocalAgenticHydra.Ui.Helpers;
using LocalAgenticHydra.Ui.Launcher;

namespace LocalAgenticHydra.Ui.Settings;

public partial class SettingsWindow : Window
{
    private static readonly string[] Sources = ["Auto", "Managed", "Custom"];
    private static readonly string[] Packages = ["cpu", "vulkan", "cuda", "turboquant-vulkan", "turboquant-cpu"];
    private static readonly string[] AutoStarts = ["Ask", "Always", "Never"];

    private readonly LauncherWindow _launcher;
    private readonly AppSettings _orig;
    private readonly FileInfo _detected;
    private readonly Dictionary<string, ChatTurn> _samples;
    private PuliSettingsController _puli;

    private CancellationTokenSource _cts;
    private bool _closing;
    private bool _draggingTabs;
    private string _rtMode;
    private string _customPath;
    private string _modelRoot;
    private (string Provider, string Url, string Key, List<string> Models)? _discovery;

    public SettingsWindow(LauncherWindow launcher)
    {
        _launcher = launcher;
        _orig = App.Settings;
        _customPath = _orig.RuntimePath;
        _modelRoot = App.ModelRoot;
        _detected = RuntimeResolver.Resolve(_orig, "Auto").Executable;
        _samples = ChatUsage.LoadProviderSamples();

        InitializeComponent();
        Helpers.SmoothScroll.Attach(this);
        Owner = launcher;
        Icon = launcher.Icon;
        var work = WindowBounds.GetWorkArea(launcher);
        MaxHeight = Math.Max(MinHeight, work.Height);
        MaxWidth = Math.Max(MinWidth, work.Width);

        PopulateControls();
        _puli = new PuliSettingsController(
            this, _launcher, PuliStrength, PuliTorchIndex, PuliSpecMode, PuliKvDtype, PuliMaxContext, PuliPrefill,
            PuliModelDir, PuliPythonPath, PuliDFlashPath, PuliPrefixCache, PuliVerifyChecksums, PuliRecoverLoops, PuliSdpaFallback, PuliSummary);
        _puli.Populate(_orig);
        AttachHandlers();
        RefreshManagedModels();
        UpdateUi();
    }

    private void PopulateControls()
    {
        RuntimeSource.ItemsSource = new[] { "Automatic detection", "Local Agentic Hydra-managed llama.cpp", "Choose an existing executable" };
        RuntimeSource.SelectedIndex = Math.Max(0, Array.IndexOf(Sources, _orig.RuntimeSource));
        RuntimeDevice.ItemsSource = new[] { "Auto", "CPU only" };
        RuntimeDevice.SelectedItem = _orig.RuntimeDevice;
        if (RuntimeDevice.SelectedIndex < 0) RuntimeDevice.SelectedIndex = 0;
        RuntimePackage.ItemsSource = new[] { "CPU", "Vulkan GPU", "NVIDIA CUDA GPU", "TurboQuant Vulkan GPU", "TurboQuant CPU" };
        RuntimePackage.SelectedIndex = Math.Max(0, Array.IndexOf(Packages, _orig.RuntimePackage));

        var brand = RuntimeResolver.GetSelectedBrand(_orig, _launcher.SelectedModel);
        var serverLabels = new List<string> { $"Local Agentic Hydra local {brand}" };
        for (var i = 1; i < ProviderCatalog.AllNames.Length - 1; i++)
        {
            var nm = ProviderCatalog.AllNames[i];
            serverLabels.Add(ProviderCatalog.Get(nm).Label ?? nm);
        }
        serverLabels.Add("Custom OpenAI-compatible server");
        ChatServer.ItemsSource = serverLabels;
        ChatServer.SelectedIndex = Math.Max(0, Array.IndexOf(ProviderCatalog.AllNames, _orig.ChatServer));

        ChatAutoStart.ItemsSource = new[] { "Ask first", "Always start and send", "Never start from chat" };
        ChatAutoStart.SelectedIndex = Math.Max(0, Array.IndexOf(AutoStarts, _orig.ChatAutoStart));
        SendShortcut.ItemsSource = new[] { "Enter", "Ctrl+Enter" };
        SendShortcut.SelectedIndex = _orig.SendShortcut == "Ctrl+Enter" ? 1 : 0;

        ThinkingRandom.IsChecked = _orig.ThinkingRandom;
        var selPat = LocalAgenticHydra.Chat.ThinkingPatterns.Get(_orig.ThinkingPattern);
        foreach (var pat in LocalAgenticHydra.Chat.ThinkingPatterns.All)
        {
            var item = LocalAgenticHydra.Chat.ThinkingPatterns.CreatePreviewItem(pat);
            ThinkingPatterns.Items.Add(item);
            if (pat.Id == selPat.Id) ThinkingPatterns.SelectedItem = item;
        }

        RuntimePath.Text = _orig.RuntimePath;
        ServerUrl.Text = _orig.ServerUrl;
        ServerModel.Text = _orig.ServerModel;
        ReplyTokens.Text = _orig.ReplyTokens.ToString();
        Temperature.Text = _orig.Temperature;
        DefaultContext.Text = _orig.DefaultContext;
        DefaultThreads.Text = _orig.DefaultThreads;
        DefaultBatch.Text = _orig.DefaultBatch;
        DefaultHeadroom.Text = _orig.DefaultHeadroom;
        foreach (var tb in new[] { RuntimePath, ServerUrl, ServerModel, ReplyTokens, Temperature, DefaultContext, DefaultThreads, DefaultBatch, DefaultHeadroom })
            Menus.AttachText(tb);

        AutoTitles.IsChecked = _orig.AutoTitles;
        TokenFade.IsChecked = _orig.TokenFade;
        HidePartialMarkdown.IsChecked = _orig.HidePartialMarkdown;
        SmoothScroll.IsChecked = _orig.SmoothScroll;
        DefaultLan.IsChecked = _orig.DefaultLan;

        ModelsPath.Text = App.ModelRoot;
        AppDataPath.Text = AppPaths.DataDir;
        RuntimeFolderPath.Text = AppPaths.RuntimeRoot;
        SettingsModelsFolder.Tag = App.ModelRoot;
        SettingsDataFolder.Tag = AppPaths.DataDir;
        SettingsRuntimeFolder.Tag = AppPaths.RuntimeRoot;
        foreach (var tb in new[] { ModelsPath, AppDataPath, RuntimeFolderPath }) Menus.AttachText(tb, true);

        KeyHint.Text = !string.IsNullOrEmpty(_orig.ServerSecret)
            ? "A key is saved for the current URL. Leave blank to keep it for that URL."
            : "Saved keys are encrypted for your Windows account.";
        if (_orig.ChatServer != "Local" && _orig.ServerModels.Count > 0)
        {
            RemoteModels.ItemsSource = _orig.ServerModels;
            RemoteModels.Visibility = Visibility.Visible;
        }
        SettingsStatus.Text = App.SettingsIssue;
    }

    private void AttachHandlers()
    {
        ManagedModels.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(async (_, e) =>
        {
            if (_cts != null || e.OriginalSource is not Button { Tag: string act, DataContext: LibraryRow row }) return;
            if (act is not ("locate" or "remove" or "redownload")) return;
            e.Handled = true;
            try
            {
                switch (act)
                {
                    case "locate": Menus.RevealInExplorer(row.Entry.Path); break;
                    case "remove": await HandleRemoveAsync(row.Entry); break;
                    case "redownload": await HandleRedownloadAsync(row.Entry); break;
                }
            }
            catch (Exception ex)
            {
                RefreshManagedModels();
                AppDialog.Show(this, "Model action failed", ex.Message, kind: DialogKind.Error);
            }
        }));

        SettingsTabs.PreviewMouseLeftButtonDown += Tabs_OnPreviewMouseDown;
        SettingsTabs.PreviewMouseMove += Tabs_OnPreviewMouseMove;
        SettingsTabs.PreviewMouseLeftButtonUp += Tabs_OnPreviewMouseUp;
        SettingsTabs.LostMouseCapture += (_, _) => _draggingTabs = false;

        Closing += (_, e) =>
        {
            if (_cts == null) return;
            e.Cancel = true;
            _closing = true;
            _cts.Cancel();
            SettingsStatus.Text = "Cancelling...";
        };
    }

    private void Tabs_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var tab = FindTabItem(e.OriginalSource as DependencyObject);
        if (tab == null) return;
        _draggingTabs = true;
        SettingsTabs.SelectedItem = tab;
        SettingsTabs.CaptureMouse();
    }

    private void Tabs_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingTabs) return;
        if (e.LeftButton != MouseButtonState.Pressed) { StopTabDrag(); return; }
        foreach (var obj in SettingsTabs.Items)
        {
            if (obj is not TabItem tab) continue;
            var x = e.GetPosition(tab).X;
            if (x >= 0 && x <= tab.ActualWidth)
            {
                if (!ReferenceEquals(SettingsTabs.SelectedItem, tab)) SettingsTabs.SelectedItem = tab;
                break;
            }
        }
    }

    private void Tabs_OnPreviewMouseUp(object sender, MouseButtonEventArgs e) => StopTabDrag();

    private void StopTabDrag()
    {
        if (!_draggingTabs) return;
        _draggingTabs = false;
        if (SettingsTabs.IsMouseCaptured) SettingsTabs.ReleaseMouseCapture();
    }

    private TabItem FindTabItem(DependencyObject src)
    {
        while (src != null && src != SettingsTabs)
        {
            if (src is TabItem tab && SettingsTabs.Items.Contains(tab)) return tab;
            src = src is Visual or Visual3D ? VisualTreeHelper.GetParent(src) : LogicalTreeHelper.GetParent(src);
        }
        return null;
    }

    private void RefreshManagedModels()
    {
        var prev = (ManagedModels.SelectedItem as LibraryRow)?.Path;
        var rows = _launcher.PickerModels.Select(entry =>
        {
            var fi = new FileInfo(entry.Path);
            var inside = ModelLibrary.IsInsideLibrary(App.ModelRoot, entry.Path);
            var active = _launcher.Server.Server != null && string.Equals(_launcher.Server.ActiveModel?.Path, entry.Path, StringComparison.OrdinalIgnoreCase);
            var bytes = fi.Exists ? GgufValidator.GetWeightBytes(fi) : null;
            var size = bytes.HasValue ? AppPaths.FormatSize(bytes.Value) : fi.Exists ? "Incomplete GGUF" : "File unavailable";
            var src = entry.Downloaded ? "Hugging Face download" : inside ? "Model library" : "Added from disk";
            return new LibraryRow
            {
                Entry = entry,
                Name = entry.Name,
                Path = entry.Path,
                Info = $"{src} / {size}",
                CanLocate = fi.Exists,
                CanRemove = !active,
                CanRedownload = inside && entry.Downloaded && !active,
                RemoveLabel = inside ? "Delete model files" : "Remove from picker"
            };
        }).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();

        ManagedModels.ItemsSource = rows;
        ManagedModels.SelectedItem = rows.FirstOrDefault(r => r.Path == prev);
        ManagedModelCount.Text = rows.Count == 1 ? "1 available model" : $"{rows.Count} available models";
        ManagedModelsEmpty.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateUi()
    {
        var enabled = _cts == null;
        var mode = Sources[Math.Max(0, RuntimeSource.SelectedIndex)];
        if (_rtMode == "Custom") _customPath = RuntimePath.Text;
        var custom = mode == "Custom";
        RuntimePath.IsReadOnly = !custom;
        RuntimePath.IsEnabled = enabled;
        BrowseRuntime.IsEnabled = enabled && custom;
        foreach (UIElement el in new UIElement[] { RuntimeSource, RuntimeDevice, ChatServer, ExternalFields, SaveSettings, ManagedModels, ManageRefresh, SettingsChooseModels, ExportSettings, RestoreSettings })
            el.IsEnabled = enabled;
        RuntimePackage.IsEnabled = enabled && mode != "Auto";
        InstallRuntime.IsEnabled = RuntimePackage.IsEnabled;
        ManageGetModels.IsEnabled = enabled && _launcher.Server.Server == null;

        ExternalFields.Visibility = ChatServer.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
        var provider = ProviderCatalog.AllNames[Math.Max(0, ChatServer.SelectedIndex)];
        var info = ProviderCatalog.Get(provider);
        ProviderHint.Text = info.Cloud
            ? "Enter a provider API key and choose a chat model. Chat requests, including automatic titles, go to this provider."
            : info.Hint ?? "Start your inference server, then test its connection and choose a model.";
        ProviderTitle.Text = ChatServer.SelectedItem as string ?? "";
        ProviderFeatures.Text = info.Features;
        ProviderPerformance.Text = info.Performance;
        ProviderDocs.Tag = info.Docs;
        ProviderDocs.Visibility = string.IsNullOrEmpty(info.Docs) ? Visibility.Collapsed : Visibility.Visible;

        if (_samples.TryGetValue(provider, out var s))
            ProviderSample.Text = $"Last measured in LocalAgenticHydra: {(s.RateEstimated ? "~" : "")}{s.TokensPerSecond:N1} tok/s ({s.ModelShortName})";
        else if (provider == "Local" && _launcher.Server.Ready && !string.IsNullOrEmpty(_launcher.DecodeSpeedText))
            ProviderSample.Text = _launcher.DecodeSpeedText;
        else
            ProviderSample.Text = "Send a chat message to see measured speed when the server provides token stats.";

        var pkg = Packages[Math.Max(0, RuntimePackage.SelectedIndex)];
        var inst = RuntimeResolver.GetManagedRuntime(pkg);
        if (mode == "Auto") RuntimePath.Text = _detected?.FullName ?? "";
        else if (mode == "Managed") RuntimePath.Text = inst?.FullName ?? "";
        else if (_rtMode != "Custom") RuntimePath.Text = !string.IsNullOrEmpty(_customPath) ? _customPath : _detected?.FullName ?? "";
        _rtMode = mode;

        RuntimeSummary.Text = mode == "Auto"
            ? (_detected != null ? "Automatic detection found this executable. Choose the managed runtime to install a build." : "No executable detected. Choose the managed runtime to install a build, or browse to an existing executable.")
            : inst != null ? $"Installed: {inst.FullName}" : "Download a verified Windows archive from the official llama.cpp releases.";
    }

    private string ReadServerKey(string baseUrl)
    {
        if (ForgetKey.IsChecked == true) return "";
        if (!string.IsNullOrEmpty(ServerKey.Password)) return ServerKey.Password.Trim();
        return string.Equals(baseUrl, _orig.ServerUrl, StringComparison.Ordinal) ? SettingsStore.UnprotectSecret(_orig.ServerSecret) : "";
    }

    private (string Url, string Key) ReadConnection(string provider)
    {
        var url = SettingsStore.ResolveServerUrl(ServerUrl.Text);
        var key = ReadServerKey(url);
        if (ProviderCatalog.Get(provider).Cloud)
        {
            if (new Uri(url).Scheme != "https") throw new InvalidOperationException("Use an HTTPS URL for a cloud inference provider.");
            if (string.IsNullOrEmpty(key)) throw new InvalidOperationException($"Enter an API key for {provider}.");
        }
        return (url, key);
    }

    private async Task RunJobAsync(string msg, Func<CancellationToken, Task> body)
    {
        _cts = new CancellationTokenSource();
        SettingsStatus.Text = msg;
        UpdateUi();
        try { await body(_cts.Token); }
        catch (Exception ex) { if (!_closing) SettingsStatus.Text = ex.Message; }
        finally
        {
            _cts.Dispose();
            _cts = null;
            if (_closing) Close();
            else UpdateUi();
        }
    }

    private Task HandleRemoveAsync(ModelEntry entry)
    {
        if (_launcher.Server.Server != null && string.Equals(_launcher.Server.ActiveModel?.Path, entry.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stop the server before removing the active model.");

        var inside = ModelLibrary.IsInsideLibrary(App.ModelRoot, entry.Path);
        if (!inside || !File.Exists(entry.Path))
        {
            if (!AppDialog.Show(this, "Remove model from picker?",
                $"Remove '{entry.Name}' from this session's picker? Its files stay on disk.", "Remove", "Keep model").Accepted)
                return Task.CompletedTask;
            _launcher.RemoveFromPicker(entry);
            RefreshManagedModels();
            SettingsStatus.Text = $"Removed {entry.Name} from the picker.";
            return Task.CompletedTask;
        }

        var parts = ModelLibrary.GetShardsForDelete(entry);
        var dir = Path.GetDirectoryName(entry.Path);
        if (!AppDialog.Show(this, "Delete model files?",
            $"Move {parts.Count} GGUF file(s) for '{entry.Name}' to the Recycle Bin?\n\n{dir}",
            "Delete files", "Keep model", DialogKind.Danger).Accepted)
            return Task.CompletedTask;

        ModelLibrary.SendToRecycleBin(App.ModelRoot, entry, parts);
        _launcher.RefreshLibrary();
        RefreshManagedModels();
        SettingsStatus.Text = $"Removed {entry.Name} from the picker.";
        return Task.CompletedTask;
    }

    private async Task HandleRedownloadAsync(ModelEntry entry)
    {
        if (_launcher.Server.Server != null && string.Equals(_launcher.Server.ActiveModel?.Path, entry.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stop the server before redownloading the active model.");
        if (!AppDialog.Show(this, "Redownload model?",
            $"Download a fresh copy of '{entry.Name}' from Hugging Face? Local Agentic Hydra verifies the download before replacing the old files.",
            "Redownload", "Keep model").Accepted) return;

        var rec = ModelLibrary.ReadDownloadRecord(App.ModelRoot, entry);
        HubInstallPayload payload = null;
        if (rec != null) payload = ModelLibrary.BuildReinstallPayload(App.ModelRoot, entry, rec);
        else
        {
            var ask = AppDialog.Show(this, "Find the original download",
                "This download was made before Local Agentic Hydra kept source records.",
                "Find model", "Cancel", inputLabel: "Hugging Face repository ID or URL");
            if (!ask.Accepted) return;
            var repoId = ask.Text.Replace("https://huggingface.co/", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/');
            await RunJobAsync("Looking up the original model on Hugging Face...", async ct =>
            {
                var repo = await HubClient.GetRepoAsync(repoId, ct);
                var variant = HubClient.GetVariants(repo, App.ModelRoot, null).FirstOrDefault(v => string.Equals(v.EntryPath, entry.Path, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("That repository did not match the downloaded variant.");
                payload = ModelLibrary.BuildReinstallPayload(App.ModelRoot, entry, new HubDownloadRecord
                {
                    Repo = repo.Id, Revision = repo.Sha, SourcePath = variant.SourcePath, Files = variant.Files
                });
            });
        }
        if (payload == null || _closing) return;
        await RunJobAsync($"Downloading {entry.Name}...", async ct =>
        {
            var prog = new TransferProgress();
            var path = await HubClient.DownloadVariantAsync(payload, prog, ct);
            GgufValidator.Confirm(path);
            _launcher.RefreshLibrary();
            RefreshManagedModels();
            SettingsStatus.Text = $"Redownloaded {entry.Name}.";
        });
    }

    private static string ReadOptInt(TextBox tb, string label, int min, int max)
    {
        var raw = tb.Text.Trim();
        if (raw.Length == 0) return "";
        if (!int.TryParse(raw, out var n) || n < min || n > max)
            throw new InvalidOperationException($"{label} must be a whole number from {min} to {max}.");
        return n.ToString();
    }

    private void RuntimeSelection_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded) UpdateUi(); }

    private void ChatServer_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var provider = ProviderCatalog.AllNames[Math.Max(0, ChatServer.SelectedIndex)];
        if (provider != "Local")
        {
            ServerUrl.Text = provider == _orig.ChatServer ? _orig.ServerUrl : ProviderCatalog.Get(provider).BaseUrl;
            ServerModel.Text = provider == _orig.ChatServer ? _orig.ServerModel : "";
            ServerKey.Clear();
            ForgetKey.IsChecked = false;
            RemoteModels.Visibility = Visibility.Collapsed;
        }
        UpdateUi();
    }

    private void BrowseRuntime_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose llama-server.exe", Filter = "llama.cpp server (llama-server.exe)|llama-server.exe" };
        if (dlg.ShowDialog(this) == true) RuntimePath.Text = dlg.FileName;
    }

    private async void InstallRuntime_OnClick(object sender, RoutedEventArgs e)
    {
        var pkg = Packages[Math.Max(0, RuntimePackage.SelectedIndex)];
        Animations.StartShimmer(RuntimeSummaryShimmer);
        Animations.ShowSkeleton(RuntimeSummaryShimmer);
        RuntimeSummary.Opacity = 0;
        try
        {
            await RunJobAsync("Checking llama.cpp releases...", async ct =>
            {
                var prog = new Progress<string>(s => Dispatcher.Invoke(() => { if (!_closing) SettingsStatus.Text = s; }));
                var tag = await RuntimeInstaller.InstallAsync(AppPaths.RuntimeRoot, pkg, prog, ct);
                if (_closing) return;
                RuntimeSource.SelectedIndex = 1;
                SettingsStatus.Text = $"llama.cpp {tag} installed. Save to use this build.";
            });
        }
        finally
        {
            Animations.Crossfade(RuntimeSummaryShimmer, RuntimeSummary, 240);
        }
    }

    private async void LoadModels_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var provider = ProviderCatalog.AllNames[Math.Max(0, ChatServer.SelectedIndex)];
            var (url, key) = ReadConnection(provider);
            RemoteModels.Visibility = Visibility.Collapsed;
            Animations.StartShimmer(RemoteModelsShimmer);
            Animations.ShowSkeleton(RemoteModelsShimmer);
            try
            {
                await RunJobAsync("Checking the server...", async ct =>
                {
                    var models = await ChatClient.ListModelsAsync(url, key, ct);
                    if (_closing) return;
                    _discovery = (provider, url, key, models);
                    RemoteModels.ItemsSource = models;
                    if (models.Count == 1 && string.IsNullOrEmpty(ServerModel.Text)) RemoteModels.SelectedIndex = 0;
                    SettingsStatus.Text = $"Connected. {models.Count} model IDs returned.";
                });
            }
            finally
            {
                if (RemoteModels.HasItems) Animations.Crossfade(RemoteModelsShimmer, RemoteModels, 240);
                else Animations.FadeOutCollapse(RemoteModelsShimmer, 200);
            }
        }
        catch (Exception ex) { SettingsStatus.Text = ex.Message; }
    }

    private void RemoteModels_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RemoteModels.SelectedItem is string id) ServerModel.Text = id;
    }

    private void ProviderDocs_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url } && url.Length > 0)
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void ManageGetModels_OnClick(object sender, RoutedEventArgs e)
    {
        try { new DownloaderWindow(this, _launcher).ShowDialog(); RefreshManagedModels(); }
        catch (Exception ex) { AppDialog.Show(this, "Could not open downloader", ex.Message, kind: DialogKind.Error); }
    }

    private void ManageRefresh_OnClick(object sender, RoutedEventArgs e)
    {
        try { _launcher.RefreshLibrary(); RefreshManagedModels(); SettingsStatus.Text = "Model library refreshed."; }
        catch (Exception ex) { AppDialog.Show(this, "Could not refresh models", ex.Message, kind: DialogKind.Error); }
    }

    private void OpenFolder_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        try { Directory.CreateDirectory(path); Process.Start("explorer.exe", $"\"{path}\""); }
        catch (Exception ex) { SettingsStatus.Text = ex.Message; }
    }

    private void ChooseModels_OnClick(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "Choose the folder that contains your GGUF models", SelectedPath = _modelRoot };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            _modelRoot = dlg.SelectedPath;
            ModelsPath.Text = _modelRoot;
            SettingsStatus.Text = "Save to use the new model library.";
        }
    }

    private void OpenAppLog_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(AppPaths.LogPath)) AppPaths.Log("Application log opened from Settings.");
            Process.Start("notepad.exe", ProcessArgs.Quote(AppPaths.LogPath));
        }
        catch (Exception ex) { SettingsStatus.Text = ex.Message; }
    }

    private void Export_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = "Back up Local Agentic Hydra", Filter = "Zip archive (*.zip)|*.zip", FileName = "LocalAgenticHydra-backup.zip" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            SettingsBackup.Export(dlg.FileName);
            SettingsStatus.Text = $"Backup saved to {dlg.FileName}. API keys stay encrypted for this Windows account.";
        }
        catch (Exception ex) { SettingsStatus.Text = ex.Message; }
    }

    private void Restore_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Restore Local Agentic Hydra backup", Filter = "Zip archive (*.zip)|*.zip" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            App.Settings = SettingsBackup.Restore(dlg.FileName, App.Settings);
            Close();
            AppDialog.Show(null, "Backup restored", "Close and reopen Local Agentic Hydra to use the restored settings and chats.");
        }
        catch (Exception ex) { SettingsStatus.Text = ex.Message; }
    }

    private void OpenPuliSetup_OnClick(object sender, RoutedEventArgs e) => _puli.OpenSetup();
    private void BrowsePuliModel_OnClick(object sender, RoutedEventArgs e) => _puli.BrowseModelDir();
    private void BrowsePuliPython_OnClick(object sender, RoutedEventArgs e) => _puli.BrowsePython();
    private async void DownloadPuliDFlash_OnClick(object sender, RoutedEventArgs e) => await _puli.DownloadDFlashAsync(RunJobAsync);

    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = _orig.Clone();
            next.RuntimeSource = Sources[Math.Max(0, RuntimeSource.SelectedIndex)];
            next.RuntimePath = next.RuntimeSource == "Custom" ? RuntimePath.Text.Trim().Trim('"') : _customPath;
            next.RuntimeDevice = RuntimeDevice.SelectedItem as string ?? "Auto";
            next.RuntimePackage = Packages[Math.Max(0, RuntimePackage.SelectedIndex)];
            if (next.RuntimeSource == "Custom" && (string.IsNullOrEmpty(next.RuntimePath) || !Path.IsPathRooted(next.RuntimePath) ||
                !string.Equals(Path.GetFileName(next.RuntimePath), "llama-server.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(next.RuntimePath)))
                throw new InvalidOperationException("Choose an existing llama-server.exe.");
            if (next.RuntimeSource == "Managed" && RuntimeResolver.GetManagedRuntime(next.RuntimePackage) == null)
                throw new InvalidOperationException("Install the selected Windows build before choosing the managed runtime.");

            next.ChatServer = ProviderCatalog.AllNames[Math.Max(0, ChatServer.SelectedIndex)];
            if (next.ChatServer != "Local")
            {
                var (url, key) = ReadConnection(next.ChatServer);
                next.ServerUrl = url;
                next.ServerModel = ServerModel.Text.Trim();
                if (next.ServerModel.Length == 0) throw new InvalidOperationException("Enter a model ID or select one from the server results.");
                next.ServerSecret = SettingsStore.ProtectSecret(key);
                if (_discovery.HasValue && _discovery.Value.Provider == next.ChatServer && _discovery.Value.Url == url && _discovery.Value.Key == key)
                    next.ServerModels = _discovery.Value.Models;
                else if (_orig.ChatServer != next.ChatServer || _orig.ServerUrl != url || SettingsStore.UnprotectSecret(_orig.ServerSecret) != key)
                    next.ServerModels = new();
            }

            if (!int.TryParse(ReplyTokens.Text.Trim(), out var maxTok) || maxTok < 1 || maxTok > 131072)
                throw new InvalidOperationException("Maximum reply tokens must be a whole number from 1 to 131072.");
            next.ReplyTokens = maxTok;

            var temp = Temperature.Text.Trim();
            if (temp.Length > 0 && (!double.TryParse(temp, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) || double.IsNaN(t) || t < 0 || t > 2))
                throw new InvalidOperationException("Temperature must be a number from 0 to 2.");
            next.Temperature = temp;

            next.ChatAutoStart = AutoStarts[Math.Max(0, ChatAutoStart.SelectedIndex)];
            next.SendShortcut = SendShortcut.SelectedItem as string ?? "Enter";
            next.ThinkingRandom = ThinkingRandom.IsChecked == true;
            if (ThinkingPatterns.SelectedItem is ListBoxItem li && li.Tag is ValueTuple<ThinkingPattern, ThinkingView> pair)
                next.ThinkingPattern = pair.Item1.Id;

            next.DefaultContext = ReadOptInt(DefaultContext, "Context tokens", 2048, 1048576);
            next.DefaultThreads = ReadOptInt(DefaultThreads, "CPU threads", 1, 256);
            next.DefaultBatch = ReadOptInt(DefaultBatch, "Prompt batch size", 1, 8192);
            next.DefaultHeadroom = ReadOptInt(DefaultHeadroom, "VRAM headroom", 0, 8192);
            next.AutoTitles = AutoTitles.IsChecked == true;
            next.TokenFade = TokenFade.IsChecked == true;
            next.HidePartialMarkdown = HidePartialMarkdown.IsChecked == true;
            next.SmoothScroll = SmoothScroll.IsChecked == true;
            next.DefaultLan = DefaultLan.IsChecked == true;
            next.ModelRoot = _modelRoot != App.ModelRoot ? _modelRoot : _orig.ModelRoot;
            _puli.ApplyTo(next);

            SettingsStore.Save(next);
            App.Settings = next;
            App.SettingsIssue = "";
            if (next.ModelRoot != _orig.ModelRoot)
            {
                App.ModelRoot = AppPaths.ResolveModelRoot(next);
                App.TunedModelPath = AppPaths.ResolveTunedModelPath(next, App.ModelRoot);
                _launcher.RefreshLibrary();
            }
            if (next.DefaultContext != _orig.DefaultContext || next.DefaultThreads != _orig.DefaultThreads ||
                next.DefaultBatch != _orig.DefaultBatch || next.DefaultHeadroom != _orig.DefaultHeadroom || next.DefaultLan != _orig.DefaultLan)
                _launcher.ApplyLaunchDefaults(false);
            _launcher.UpdateButtons();
            Close();
        }
        catch (Exception ex) { SettingsStatus.Text = ex.Message; }
    }
}
