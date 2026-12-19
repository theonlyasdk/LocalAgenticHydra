// WPF application entry point, single-instance mutex, settings state, and CLI flags.
using System.Threading;
using System.Windows;
using LocalModelChat.Core;
using LocalModelChat.Ui.Dialogs;
using LocalModelChat.Ui.Helpers;
using LocalModelChat.Ui.Launcher;

namespace LocalModelChat;

public partial class App : Application
{
    private Mutex _mutex;
    private bool _ownsMutex;

    public static AppSettings Settings { get; set; } = new();
    public static string SettingsIssue { get; set; } = "";
    public static string ModelRoot { get; set; } = "";
    public static string TunedModelPath { get; set; } = "";

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine($"{AppPaths.AppName} {AppPaths.AppVersion}");
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        _mutex = new Mutex(false, @"Local\LocalModelChat");
        try { _ownsMutex = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { _ownsMutex = true; }

        if (!_ownsMutex)
        {
            AppDialog.Show(null, "Local Model Chat is already open", "Use the existing window to manage your server.");
            Shutdown(0);
            return;
        }

        if (!File.Exists(AppPaths.SettingsPath))
            AppPaths.MigrateLegacyData();

        Icons.EnsureLoaded();
        Icons.AddToResources(Resources);

        var (cfg, issue) = SettingsStore.Load();
        Settings = cfg;
        SettingsIssue = issue;
        ModelRoot = AppPaths.ResolveModelRoot(cfg);
        TunedModelPath = AppPaths.ResolveTunedModelPath(cfg, ModelRoot);
        SmoothScroll.IsEnabled = () => Settings.SmoothScroll;
        SmoothScroll.RegisterGlobal();
        LocalModelChat.Chat.MarkdownParser.ToolCallDensity = cfg.ToolCallDensity;

        var win = new LauncherWindow();
        MainWindow = win;
        win.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsMutex) _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
