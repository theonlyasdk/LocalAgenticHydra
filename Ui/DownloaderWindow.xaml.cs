// Hugging Face GGUF browser and parallel downloader dialog.
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Hub;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Dialogs;
using LocalAgenticHydra.Ui.Helpers;
using LocalAgenticHydra.Ui.Launcher;

namespace LocalAgenticHydra.Ui.Downloader;

public partial class DownloaderWindow : Window
{
    private readonly LauncherWindow _launcher;
    private readonly MemoryBudget _budget;
    private readonly DriveInfo _drive;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private CancellationTokenSource _cts;
    private TransferProgress _prog;
    private Stopwatch _clock;
    private string _op;
    private HubRepo _repo;
    private bool _direct;
    private bool _closing;

    public DownloaderWindow(Window owner, LauncherWindow launcher, string initialQuery = null)
    {
        _launcher = launcher;
        InitializeComponent();
        Owner = owner;
        Icon = owner?.Icon;

        _budget = ComputeBudget();
        _drive = new DriveInfo(Path.GetPathRoot(App.ModelRoot)!);

        HubSizeFilter.ItemsSource = new[] { "All sizes", "Under 1B" };
        HubSizeFilter.SelectedIndex = 0;
        HubRepoSort.ItemsSource = new[] { "Most downloaded", "Recently updated", "Newest", "Fewest parameters", "Most parameters", "Name A-Z" };
        HubFileSort.ItemsSource = new[] { "Smallest download", "Largest download", "Name A-Z" };
        HubRepoSort.SelectedIndex = 0;
        HubFileSort.SelectedIndex = 0;

        var ramLbl = _budget.Ram.HasValue ? $"{AppPaths.FormatSize(_budget.Ram.Value)} RAM free" : "Free RAM unknown";
        var gpuLbl = !_budget.UseCuda ? "CPU only"
            : _budget.Gpu.HasValue ? $"{AppPaths.FormatSize(_budget.Gpu.Value)} VRAM for offload"
            : "Available VRAM unknown";
        HubMemoryBudget.Text = $"This PC   {ramLbl}   /   {gpuLbl}";

        InitSkeleton(HubRepoShimmer);
        InitSkeleton(HubFileShimmer);
        AttachMenus();

        _tick.Tick += (_, _) => UpdateTransferProgress();
        Closing += OnClosingCheck;
        ContentRendered += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(initialQuery)) HubQuery.Text = initialQuery;
            HubQuery.Focus();
            _ = SearchAsync();
        };
        UpdateControls();
    }

    private MemoryBudget ComputeBudget()
    {
        long? freeRam = null;
        if (_launcher.Metrics.HasRam && _launcher.Metrics.TryReadRam(out _, out var avail))
            freeRam = (long)avail;

        var rt = RuntimeResolver.Resolve(App.Settings);
        var gl = _launcher.GpuLayersText;
        var useCuda = !System.Text.RegularExpressions.Regex.IsMatch(gl, "^0+$") && rt.Executable != null && rt.Device != "none";
        long? freeGpu = useCuda ? null : 0L;
        if (useCuda && !string.IsNullOrEmpty(_launcher.Metrics.NvidiaSmi))
        {
            var freeMiB = SystemMetrics.ReadNvidiaFreeMiB(_launcher.Metrics.NvidiaSmi);
            if (freeMiB.HasValue)
            {
                var hr = int.TryParse(_launcher.HeadroomText, out var parsed) && parsed <= 8192 ? parsed : 1536;
                freeGpu = Math.Max(0, freeMiB.Value - hr) * 1048576L;
            }
        }
        return new MemoryBudget(freeRam, freeGpu, useCuda);
    }

    private void AttachMenus()
    {
        Menus.AttachText(HubQuery);
        Menus.AttachCopy(HubStatus);
        Menus.Attach(HubRepositories,
        [
            new() { Label = "Open on Hugging Face", Enable = c => c.Row is HubRepoRow, Run = c =>
            {
                var id = ((HubRepoRow)c.Row).Id;
                var enc = string.Join("/", id.Split('/').Select(Uri.EscapeDataString));
                Process.Start(new ProcessStartInfo($"https://huggingface.co/{enc}") { UseShellExecute = true });
            } },
            new() { Label = "Copy repository ID", Enable = c => c.Row is HubRepoRow, Run = c => Clipboard.SetText(((HubRepoRow)c.Row).Id) }
        ], rows: true);

        Menus.Attach(HubVariants,
        [
            new() { Label = "Download or use variant", Enable = c => c.Row is HubVariant, Run = c =>
            {
                HubVariants.SelectedItem = c.Row;
                Menus.InvokeButton(c.Control, "HubDownload");
            } },
            new() { Label = "Copy GGUF filename", Enable = c => c.Row is HubVariant, Run = c => Clipboard.SetText(((HubVariant)c.Row).SourcePath.Split('/')[^1]) },
            new() { Label = "Show download in Explorer", Enable = c => c.Row is HubVariant v && v.Downloaded, Run = c => Menus.RevealInExplorer(((HubVariant)c.Row).EntryPath) }
        ], rows: true);
    }

    private async Task SearchAsync()
    {
        if (_cts != null) return;
        var q = HubQuery.Text.Trim();
        _repo = null;
        HubRepositories.ItemsSource = null;
        HubVariants.ItemsSource = null;
        HubFilesHeading.Text = "GGUF variants";
        HubFilesHeading.ToolTip = null;
        var compact = HubSizeFilter.SelectedIndex == 1;
        HubResultsHeading.Text = compact ? "Under 1B parameters" : q.Length > 0 ? "Search results" : "Popular repositories";

        var repoId = q.Replace("https://huggingface.co/", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/');
        _direct = System.Text.RegularExpressions.Regex.IsMatch(repoId, @"^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+$");
        if (_direct)
        {
            HubResultsHeading.Text = "Search results";
            await LoadRepoAsync(repoId, $"Opening {repoId}...");
        }
        else
        {
            await RunOpAsync("search", "Searching Hugging Face...", async ct =>
            {
                var found = await HubClient.SearchAsync(q, compact, ct);
                if (_closing) return;
                var rows = found.Where(r => !string.IsNullOrEmpty(r.Id)).Select(r => HubRepoRow.FromRepo(r, App.ModelRoot)).ToList();
                HubRepositories.ItemsSource = rows;
                ApplySort(HubRepositories, (string)HubRepoSort.SelectedItem);
                HubStatus.Text = rows.Count > 0 ? ""
                    : compact ? "No matching GGUFs under 1B. Try a different name or switch to All sizes."
                    : "No public GGUF repositories found. Try a different model name or an exact repository ID.";
            });
        }
    }

    private Task LoadRepoAsync(string repoId, string msg) => RunOpAsync("files", msg, async ct =>
    {
        var repo = await HubClient.GetRepoAsync(repoId, ct);
        if (_closing) return;
        if (repo == null || repo.Private || repo.Gated)
            throw new InvalidOperationException("This repository requires Hugging Face sign-in or access approval.");
        _repo = repo;
        if (_direct)
        {
            HubRepositories.ItemsSource = new List<HubRepoRow> { HubRepoRow.FromRepo(repo, App.ModelRoot) };
            ApplySort(HubRepositories, (string)HubRepoSort.SelectedItem);
            HubRepositories.SelectedIndex = 0;
        }
        HubFilesHeading.ToolTip = repo.Id;
        var files = HubClient.GetVariants(repo, App.ModelRoot, _budget);
        if (files.Count > 0) HubFilesHeading.Text = $"GGUF variants ({files.Count})";
        HubVariants.ItemsSource = files;
        ApplySort(HubVariants, (string)HubFileSort.SelectedItem);
        HubStatus.Text = files.Count > 0 ? "" : "No complete GGUF model files were found in this repository.";
    });

    private async Task RunOpAsync(string op, string msg, Func<CancellationToken, Task> body)
    {
        _cts = new CancellationTokenSource();
        _op = op;
        HubStatus.Text = msg;
        UpdateControls();
        try
        {
            await body(_cts.Token);
        }
        catch (Exception ex)
        {
            if (!_closing)
                HubStatus.Text = _cts.IsCancellationRequested ? "Cancelled. Partial download files were discarded." : ex.Message;
        }
        finally
        {
            _tick.Stop();
            _cts.Dispose();
            _cts = null;
            _op = null;
            if (_closing) Close();
            else UpdateControls();
        }
    }

    private void UpdateTransferProgress()
    {
        if (_op != "download" || _prog == null || HubVariants.SelectedItem is not HubVariant v) return;
        var got = _prog.Bytes;
        HubProgress.Value = Math.Min(100, 100.0 * got / Math.Max(1, v.Bytes));
        var rate = got / Math.Max(1.0, _clock.Elapsed.TotalSeconds);
        var txt = _prog.Verifying
            ? "Verifying downloaded file..."
            : $"{AppPaths.FormatSize(got)} of {AppPaths.FormatSize(v.Bytes)}  /  {AppPaths.FormatSize((long)rate)}/s";
        if (!_prog.Verifying && rate > 1 && v.Bytes > got)
        {
            var eta = TimeSpan.FromSeconds((v.Bytes - got) / rate);
            txt += eta.TotalHours >= 1
                ? $"  /  ETA {(int)eta.TotalHours}:{eta.Minutes:D2}:{eta.Seconds:D2}"
                : $"  /  ETA {eta.Minutes:D2}:{eta.Seconds:D2}";
        }
        if (!_prog.Verifying && _prog.Streams > 1) txt += $"  /  {_prog.Streams} connections";
        if (v.Files.Count > 1 && _prog.Part > 0) txt += $"  /  File {_prog.Part} of {v.Files.Count}";
        HubTransfer.Text = txt;
    }

    private void UpdateControls()
    {
        var busy = _cts != null;
        var xfer = busy && _op == "download";
        HubSearchButton.IsEnabled = !busy;
        HubQuery.IsEnabled = !busy;
        HubSizeFilter.IsEnabled = !busy;
        HubRepositories.IsEnabled = !busy;
        HubVariants.IsEnabled = !busy;
        HubRepoSort.IsEnabled = !busy && HubRepositories.HasItems;
        HubFileSort.IsEnabled = !busy && HubVariants.HasItems;
        HubDownload.IsEnabled = !busy && HubVariants.SelectedItem != null;
        HubProgress.Visibility = xfer ? Visibility.Visible : Visibility.Collapsed;
        HubTransfer.Visibility = HubProgress.Visibility;
        HubCancel.Visibility = HubProgress.Visibility;
        HubCancel.IsEnabled = xfer && !_cts!.IsCancellationRequested;

        var sel = HubVariants.SelectedItem as HubVariant;
        HubDownload.Content = sel != null && File.Exists(sel.EntryPath) ? "Use installed model" : "Download GGUF";
        string disk;
        try { disk = $"{AppPaths.FormatSize(_drive.AvailableFreeSpace)} free on {_drive.Name.TrimEnd('\\')}"; }
        catch { disk = "Free disk space unavailable"; }
        if (HubVariants.HasItems)
        {
            var inst = HubVariants.Items.OfType<HubVariant>().Count(v => v.Downloaded);
            disk += $"  /  {inst} of {HubVariants.Items.Count} downloaded";
        }
        HubStorage.Text = disk;
        var searching = busy && (_op == "search" || (_op == "files" && _direct));
        SetEmptyState(HubRepositories, HubRepoEmpty, HubRepoShimmer, searching, "No repositories to display.");
        var fp = HubRepositories.SelectedItem != null ? "No GGUF variants to display." : "Choose a repository to see its GGUF variants.";
        SetEmptyState(HubVariants, HubFileEmpty, HubFileShimmer, busy && _op == "files", fp);
    }

    private static void SetEmptyState(ListBox list, TextBlock msg, System.Windows.Shapes.Path skel, bool loading, string empty)
    {
        var showEmpty = !list.HasItems && !loading;
        msg.Text = showEmpty ? empty : "";
        var showSkel = loading && !list.HasItems;
        if (showSkel)
        {
            if (skel.Visibility == Visibility.Visible && !Equals(skel.Tag, "FadingOut")) return;
            Animations.ShowSkeleton(skel);
            if (SystemParameters.ClientAreaAnimation)
                skel.Fill.RelativeTransform.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(-0.8, 0.8, new Duration(TimeSpan.FromMilliseconds(1100))) { RepeatBehavior = RepeatBehavior.Forever });
            if (list.HasItems) list.Opacity = 0;
        }
        else if (skel.Visibility == Visibility.Visible)
        {
            Animations.Crossfade(skel, list.HasItems ? list : msg, 240,
                () => skel.Fill.RelativeTransform.BeginAnimation(TranslateTransform.XProperty, null));
        }
    }

    private static void InitSkeleton(System.Windows.Shapes.Path skel)
    {
        var baseCol = Color.FromRgb(37, 51, 67);
        var br = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0), RelativeTransform = new TranslateTransform() };
        br.GradientStops.Add(new GradientStop(baseCol, 0.25));
        br.GradientStops.Add(new GradientStop(Color.FromRgb(58, 77, 98), 0.5));
        br.GradientStops.Add(new GradientStop(baseCol, 0.75));
        skel.Fill = br;
    }

    private static void ApplySort(ListBox list, string order)
    {
        if (list.ItemsSource == null || order == null) return;
        list.Tag = order;
        var fields = order switch
        {
            "Most downloaded" => new[] { "-Downloads" },
            "Recently updated" => new[] { "-HasUpdated", "-Updated" },
            "Newest" => new[] { "-HasCreated", "-Created" },
            "Fewest parameters" => new[] { "-HasParameters", "Parameters" },
            "Most parameters" => new[] { "-HasParameters", "-Parameters" },
            "Smallest download" => new[] { "Bytes" },
            "Largest download" => new[] { "-Bytes" },
            _ => Array.Empty<string>()
        };
        var view = CollectionViewSource.GetDefaultView(list.ItemsSource);
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            foreach (var f in fields.Append("Name"))
            {
                var dir = f.StartsWith('-') ? ListSortDirection.Descending : ListSortDirection.Ascending;
                view.SortDescriptions.Add(new SortDescription(f.TrimStart('-'), dir));
            }
        }
    }

    private void OnClosingCheck(object sender, CancelEventArgs e)
    {
        if (_cts == null) return;
        e.Cancel = true;
        if (_closing) return;
        if (_op == "download" && !_cts.IsCancellationRequested)
        {
            if (!AppDialog.Show(this, "Cancel download?", "Partial download files will be discarded.",
                "Cancel download", "Keep going", DialogKind.Danger).Accepted) return;
        }
        _closing = true;
        _cts.Cancel();
        HubStatus.Text = "Closing...";
        UpdateControls();
    }

    private void Search_OnClick(object sender, RoutedEventArgs e) { if (_cts == null) _ = SearchAsync(); }
    private void SizeFilter_OnSelectionChanged(object sender, SelectionChangedEventArgs e) { if (_cts == null && IsLoaded) _ = SearchAsync(); }
    private void RepoSort_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ApplySort(HubRepositories, HubRepoSort.SelectedItem as string);
    private void FileSort_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ApplySort(HubVariants, HubFileSort.SelectedItem as string);
    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        _tick.Stop();
        _cts?.Cancel();
        HubStatus.Text = "Cancelling download...";
        UpdateControls();
    }
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();

    private void Repositories_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_cts != null || HubRepositories.SelectedItem is not HubRepoRow row) return;
        if (_repo != null && _repo.Id == row.Id) return;
        _direct = false;
        _repo = null;
        HubVariants.ItemsSource = null;
        HubFilesHeading.Text = "GGUF variants";
        HubFilesHeading.ToolTip = null;
        _ = LoadRepoAsync(row.Id, $"Loading files from {row.Id}...");
    }

    private void Variants_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateControls();
        if (_cts != null || HubVariants.SelectedItem is not HubVariant v) return;
        HubStatus.Text = File.Exists(v.EntryPath) ? "This GGUF is already installed." : "";
    }

    private async void Download_OnClick(object sender, RoutedEventArgs e)
    {
        if (_cts != null || _repo == null || HubVariants.SelectedItem is not HubVariant v) return;
        if (File.Exists(v.EntryPath))
        {
            _launcher.SelectOrAddModel(v.EntryPath);
            Close();
            return;
        }
        HubProgress.Value = 0;
        HubTransfer.Text = "";
        _prog = new TransferProgress();
        _clock = Stopwatch.StartNew();
        _tick.Start();
        var payload = new HubInstallPayload { Repo = _repo.Id, Revision = _repo.Sha, Variant = v };
        await RunOpAsync("download", $"Downloading {v.Name}...", async ct =>
        {
            var entryPath = await HubClient.DownloadVariantAsync(payload, _prog, ct);
            if (_closing) return;
            _launcher.SelectOrAddModel(entryPath);
            v.Downloaded = true;
            HubVariants.Items.Refresh();
            HubVariants.SelectedItem = v;
            if (HubRepositories.SelectedItem is HubRepoRow repoRow && !repoRow.Downloaded)
            {
                repoRow.Downloaded = true;
                HubRepositories.Items.Refresh();
                HubRepositories.SelectedItem = repoRow;
            }
            HubStatus.Text = $"Installed {v.Name} and selected it in Local Agentic Hydra.";
        });
    }
}
