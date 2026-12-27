using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using NetPulse.App.Services;
using NetPulse.Core;

namespace NetPulse.App;

public partial class App : Application
{
    Mutex? _instance;
    EventWaitHandle? _showSignal;
    RegisteredWaitHandle? _showWait;
    HistoryStore? _history;
    MonitorService? _monitor;
    TrayIcons? _tray;
    OverlayWindow? _overlay;
    Snapshot? _latest;
    MainWindow? _window;
    Settings _settings = new();
    string _dataDirectory = "";
    bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var exeDirectory = AppContext.BaseDirectory;
        // Portable mode: a file named portable.txt next to the program keeps all data in .\data
        _dataDirectory = File.Exists(Path.Combine(exeDirectory, "portable.txt"))
            ? Path.Combine(exeDirectory, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetPulse");

        bool owned;
        try { owned = ClaimSingleInstance(e.Args.Contains("--restarted")); }
        catch (UnauthorizedAccessException)
        {
            // A copy running as administrator does not let a standard one open its handles.
            MessageBox.Show("NetPulse is already running. Open it from its icon near the clock.", "NetPulse");
            owned = false;
        }
        if (!owned)
        {
            _instance?.Dispose();
            _instance = null;
            Shutdown();
            return;
        }

        try
        {
            Directory.CreateDirectory(_dataDirectory);
            Log.Init(Path.Combine(_dataDirectory, "logs"));
            _settings = Settings.Load(SettingsPath);
            _history = new HistoryStore(Path.Combine(_dataDirectory, "history.db"));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"NetPulse could not open its data folder:\n{_dataDirectory}\n\n{ex.Message}", "NetPulse");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled UI error", args.Exception);
            MessageBox.Show("Something went wrong. Details are in the log file.\n\n" + args.Exception.Message, "NetPulse");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("Fatal error", args.ExceptionObject as Exception);

        if (_settings.AskElevationAtStart && !MonitorService.IsElevated && !e.Args.Contains("--restarted") && Elevate())
            return;

        Themes.Apply(_settings.DarkTheme);
        _monitor = new MonitorService(_settings, _history);
        _window = new MainWindow(_settings, _monitor, _history, SaveSettings, () => Elevate(), _dataDirectory);
        _tray = new TrayIcons(ShowDashboard, TogglePause, ExitApp, SetOverlay);
        _overlay = new OverlayWindow(_settings, SaveSettings, ShowDashboard, () => SetOverlay(OverlayMode.Off));
        _window.SettingsSaved += RefreshOverlay;

        _monitor.Updated += snapshot => Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            _tray.Show(snapshot.Down, snapshot.Up, snapshot.Paused, _settings.SeparateTrayIcons,
                       _settings.ShowTraySpeed, _settings.Unit);
            _window.Apply(snapshot);
            _latest = snapshot;
            RefreshOverlay();
        });
        _monitor.Alerted += alert => Dispatcher.BeginInvoke(() => { if (!_exiting) _tray.Notify(alert); });
        _window.PauseRequested += TogglePause;
        _window.ExitRequested += ExitApp;

        _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal!,
            (_, _) => Dispatcher.BeginInvoke(ShowDashboard), null, Timeout.Infinite, false);

        _monitor.Start();
        if (!e.Args.Contains("--tray")) ShowDashboard();
    }

    bool ClaimSingleInstance(bool restarted)
    {
        _instance = new Mutex(false, @"Local\NetPulse.SingleInstance");
        bool owned;
        // After an elevation restart, give the old copy time to close.
        try { owned = _instance.WaitOne(restarted ? 8000 : 0); }
        catch (AbandonedMutexException) { owned = true; }
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\NetPulse.Show", out bool createdNew);
        if (!owned && !createdNew) _showSignal.Set();
        return owned;
    }

    string SettingsPath => Path.Combine(_dataDirectory, "settings.json");

    void SaveSettings()
    {
        try { _settings.Save(SettingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Settings not saved", ex);
            MessageBox.Show("Settings could not be saved: " + ex.Message, "NetPulse");
        }
    }

    void ShowDashboard()
    {
        if (_window == null || _exiting) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    void RefreshOverlay()
    {
        if (_exiting) return;
        _overlay?.Refresh(_latest?.Down ?? 0, _latest?.Up ?? 0, _latest?.Paused ?? false);
        _tray?.ShowOverlayMode(_settings.Overlay);
    }

    void SetOverlay(OverlayMode mode)
    {
        _overlay?.Hide(); // a hidden overlay is placed again when next shown
        _settings.Overlay = mode;
        // Choosing a mode from the tray also unlocks the overlay, in case click-through hid its menu.
        _settings.OverlayClickThrough = false;
        SaveSettings();
        RefreshOverlay();
    }

    void TogglePause()
    {
        if (_monitor != null) _monitor.Paused = !_monitor.Paused;
    }

    /// <summary>Restarts with administrator rights. Returns false if the user declines the prompt.</summary>
    bool Elevate()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute = true, Verb = "runas", Arguments = "--restarted" });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Info("Elevation not granted: " + ex.Message);
            return false;
        }
        ExitApp();
        return true;
    }

    void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _overlay?.Close();
        _window?.CloseForExit();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _monitor?.Dispose();
        _history?.Flush();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showWait?.Unregister(null);
        _monitor?.Dispose();
        _tray?.Dispose();
        _history?.Dispose();
        _showSignal?.Dispose();
        if (_instance != null)
        {
            _instance.ReleaseMutex();
            _instance.Dispose();
        }
        base.OnExit(e);
    }
}
