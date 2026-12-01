using System.Windows;
using System.Windows.Threading;
using SteamRouteTool.Services;
using SteamRouteTool.ViewModels;

namespace SteamRouteTool;

public sealed record AppPages(DiagnosticsViewModel Diagnostics, ManagementViewModel Management);

public partial class App : Application
{
    const string Brand = "Dota 2 网络助手";
    Mutex? mutex;
    EventWaitHandle? showEvent;
    RegisteredWaitHandle? showRegistration;
    NotifyIcon? tray;
    DiagnosticsViewModel? diagnostics;
    ManagementViewModel? management;
    DispatcherTimer? refreshTimer;
    DispatcherTimer? processTimer;
    HttpClient? http;
    bool exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        mutex = new Mutex(false, @"Local\Dota2RouteTool", out bool created);
        showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Dota2RouteTool.Show");
        if (!created) { showEvent.Set(); Shutdown(); return; }

        try
        {
            DotaSettingsStore settingsStore = new();
            SdrDatabase db = new(Path.Combine(DotaSettingsStore.DirectoryPath, "sdr.sqlite"));
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Dota2RouteTool/1.0");
            SdrCatalog catalog = new(db, new SdrConfigClient(http));
            management = new ManagementViewModel(catalog, settingsStore, settingsStore.Load());
            diagnostics = new DiagnosticsViewModel(catalog, management);
        }
        catch (Exception ex) when (DiagnosticsViewModel.StorageError(ex))
        {
            MessageBox.Show($"无法打开本地配置 · {ex.Message}", Brand, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        MainWindow window = new() { DataContext = new AppPages(diagnostics, management) };
        MainWindow = window;
        tray = new NotifyIcon { Text = Brand, Visible = true };
        void ShowWindow()
        {
            window.Show();
            window.WindowState = WindowState.Normal;
            window.Activate();
        }
        tray.Click += ShowWindow;
        tray.BalloonClick += ShowWindow;
        tray.ContextMenuRequested += () => tray.ShowMenu(
        [
            new NotifyIcon.MenuItem("打开 Dota 2 网络助手", ShowWindow, IsDefault: true),
            null,
            new NotifyIcon.MenuItem("退出", () => { exiting = true; Shutdown(); })
        ]);
        window.Closing += (_, args) =>
        {
            if (exiting) { return; }
            args.Cancel = true;
            window.Hide();
            management.SaveDraft();
        };
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized && !exiting) { window.Hide(); }
        };
        SessionEnding += (_, _) => { exiting = true; Shutdown(); };
        showRegistration = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) => Dispatcher.BeginInvoke(ShowWindow),
            null, Timeout.Infinite, executeOnlyOnce: false);

        if (!e.Args.Contains("--minimized")) { ShowWindow(); }
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        refreshTimer.Tick += async (_, _) => await diagnostics.RefreshDueAsync();
        refreshTimer.Start();
        processTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        processTimer.Tick += async (_, _) => await management.CheckGameAsync();
        processTimer.Start();
        _ = diagnostics.RefreshDueAsync();
        if (window.IsVisible) { _ = diagnostics.MeasureIfStaleAsync(); }
        _ = management.CheckGameAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        exiting = true;
        refreshTimer?.Stop();
        processTimer?.Stop();
        diagnostics?.Dispose();
        management?.SaveDraft();
        showRegistration?.Unregister(null);
        showEvent?.Dispose();
        tray?.Dispose();
        http?.Dispose();
        mutex?.Dispose();
        base.OnExit(e);
    }
}
