using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using NetPulse.App.Services;
using NetPulse.Core;

namespace NetPulse.App;

public partial class MainWindow : Window
{
    readonly Settings _settings;
    readonly MonitorService _monitor;
    readonly HistoryStore _history;
    readonly Action _save;
    readonly Action _elevate;
    readonly string _dataDirectory;
    readonly ObservableCollection<AppRow> _apps = new();
    readonly ObservableCollection<AppRow> _top = new();
    readonly Dictionary<(int, string), AppRow> _rows = new();
    readonly List<(double, double)> _live = new();
    Snapshot? _last;
    bool _exiting, _sorting;

    public event Action? PauseRequested;
    public event Action? ExitRequested;
    public event Action? SettingsSaved;

    record HistoryRow(string Name, string Down, string Up);

    public MainWindow(Settings settings, MonitorService monitor, HistoryStore history,
                      Action save, Action elevate, string dataDirectory)
    {
        _settings = settings;
        _monitor = monitor;
        _history = history;
        _save = save;
        _elevate = elevate;
        _dataDirectory = dataDirectory;
        InitializeComponent();
        AppsGrid.ItemsSource = _apps;
        TopGrid.ItemsSource = _top;
        NavDashboard.IsChecked = true;
        PeriodBox.SelectedIndex = 0;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _settings.MinimizeToTray) Hide();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible && _last != null) Apply(_last, false); };
    }

    public void CloseForExit()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            if (_settings.MinimizeToTray) Hide();
            // Exiting calls Close() again, which WPF forbids while this close is still in progress.
            else Dispatcher.BeginInvoke(() => ExitRequested?.Invoke());
        }
        base.OnClosing(e);
    }

    public void Apply(Snapshot s) => Apply(s, true);

    void Apply(Snapshot s, bool record)
    {
        _last = s;
        if (record && !s.Paused)
        {
            // The graph always spans 90 seconds, whatever the refresh interval.
            LiveGraph.Capacity = Math.Max(90, 90_000 / _settings.RefreshMilliseconds);
            _live.Add((s.Down, s.Up));
            while (_live.Count > LiveGraph.Capacity) _live.RemoveAt(0);
        }
        if (!IsVisible) return; // nothing to draw while hidden in the tray

        var unit = _settings.Unit;
        PauseButton.Content = s.Paused ? "Resume monitoring" : "Pause monitoring";
        StatusText.Text = (s.Paused ? "Paused. " : "") + s.PerAppStatus;
        ElevateButton.Visibility = MonitorService.IsElevated ? Visibility.Collapsed : Visibility.Visible;

        DownText.Text = Format.Speed(s.Down, unit);
        UpText.Text = Format.Speed(s.Up, unit);
        TotalText.Text = Format.Speed(s.Down + s.Up, unit);
        PingText.Text = (s.PingMs is long ms ? $"Ping {ms} ms" : "Ping: no reply") +
                        (s.Connected ? " · Connected" : " · Disconnected");
        PlanText.Text = s.PlanText;
        TodayText.Text = Format.Bytes(s.TodayDown + s.TodayUp);
        SessionText.Text = $"↓ {Format.Bytes(s.TodayDown)}  ↑ {Format.Bytes(s.TodayUp)}\n" +
                           $"Session: {Format.Bytes(s.SessionDown + s.SessionUp)}";
        LiveGraph.Points = _live;
        LiveGraph.InvalidateVisual();
        if (record && !s.Full) return; // the rest has not changed

        AdapterText.Text = s.Adapters.Count == 0 ? "No active network adapter" : string.Join("\n",
            s.Adapters.Where(a => a.Counted).DefaultIfEmpty(s.Adapters[0]).Select(a =>
                $"{a.Name} ({a.Type}) · {(a.LinkBitsPerSecond > 0 ? a.LinkBitsPerSecond / 1_000_000 + " Mbps link" : "link speed unknown")} · {a.Addresses}"));
        ConnectionsText.Text = $"{s.Connections.Count(c => c.State == "Established")} active TCP connections";

        UpdateRows(s, unit);
        UpdateDetails();
    }

    void UpdateRows(Snapshot s, SpeedUnit unit)
    {
        var ordered = s.Processes
            .OrderByDescending(p => p.DownRate + p.UpRate)
            .ThenByDescending(p => p.DownTotal + p.UpTotal)
            .ThenByDescending(p => p.Connections)
            .ThenBy(p => p.Name).ThenBy(p => p.Pid).ToList();
        var seen = new HashSet<(int, string)>();
        var rows = new List<AppRow>();
        foreach (var p in ordered)
        {
            var key = (p.Pid, p.Name);
            if (!seen.Add(key)) continue;
            if (!_rows.TryGetValue(key, out var row)) _rows[key] = row = new AppRow(p);
            row.Update(p, s.PerAppActive, unit);
            rows.Add(row);
        }
        foreach (var key in _rows.Keys.Where(k => !seen.Contains(k)).ToList()) _rows.Remove(key);

        _sorting = true;
        var selected = AppsGrid.SelectedItem;
        // Do not reorder under the pointer, or a click could land on the wrong row.
        Sync(_apps, rows, AppsGrid.IsMouseOver);
        Sync(_top, rows.Take(8).ToList(), TopGrid.IsMouseOver);
        if (selected != null && _apps.Contains((AppRow)selected)) AppsGrid.SelectedItem = selected;
        _sorting = false;
    }

    static void Sync(ObservableCollection<AppRow> target, List<AppRow> wanted, bool keepOrder)
    {
        for (int i = target.Count - 1; i >= 0; i--)
            if (!wanted.Contains(target[i])) target.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            int at = target.IndexOf(wanted[i]);
            if (at < 0) target.Insert(keepOrder ? target.Count : Math.Min(i, target.Count), wanted[i]);
            else if (!keepOrder && at != i) target.Move(at, i);
        }
    }

    void UpdateDetails()
    {
        if (_last == null) return;
        if (AppsGrid.SelectedItem is not AppRow row)
        {
            DetailName.Text = "Select an application";
            DetailPath.Text = DetailStats.Text = DetailConnections.Text = BlockNote.Text = "";
            BlockButton.Visibility = Visibility.Collapsed;
            return;
        }
        var p = row.Usage;
        DetailName.Text = p.Name;
        DetailPath.Text = p.Path == "" ? "Path not available (protected or closed process)" : p.Path;
        DetailStats.Text = $"PID {p.Pid} · {row.Activity}\n" +
                           $"Download {row.Down}    Upload {row.Up}\n" +
                           (_last.PerAppActive
                               ? $"Downloaded {Format.Bytes(p.DownTotal)}    Uploaded {Format.Bytes(p.UpTotal)}\n(since NetPulse started)"
                               : "Byte counts need per-app monitoring.");

        bool blocked = IsBlocked(p.Path);
        var refusal = Firewall.Refusal(p.Path);
        BlockButton.Visibility = Visibility.Visible;
        BlockButton.Content = blocked ? "Unblock internet" : "Block internet";
        BlockButton.IsEnabled = MonitorService.IsElevated && (blocked || refusal == null);
        BlockNote.Text = !MonitorService.IsElevated ? "Blocking needs administrator rights."
            : blocked ? "Blocked by Windows Firewall." : refusal ?? "";

        var text = new StringBuilder();
        foreach (var c in _last.Connections.Where(c => c.Pid == p.Pid).OrderBy(c => c.Protocol).ThenBy(c => c.State))
            text.AppendLine($"{c.Protocol}  {c.State}\n  local  {c.Local}\n  remote {c.Remote?.ToString() ?? "not tracked by Windows for UDP"}");
        var udp = p.Remotes.Where(r => r.Protocol == Protocol.UDP).OrderByDescending(r => r.LastSeenUtc).Take(30).ToList();
        if (udp.Count > 0)
        {
            text.AppendLine("\nUDP peers seen in the last minute:");
            foreach (var r in udp) text.AppendLine($"  {r.Local} → {r.Remote}");
        }
        var value = text.Length == 0 ? "No open connections" : text.ToString();
        // Rewriting unchanged text would reset the scroll position every second.
        if (DetailConnections.Text != value) DetailConnections.Text = value;
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        var pages = new FrameworkElement[] { DashboardPage, AppsPage, HistoryPage, SettingsPage, SpeedPage };
        int index = int.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture);
        for (int i = 0; i < pages.Length; i++)
            pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        pages[index].BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        if (index == 2) LoadHistory();
        if (index == 3) LoadSettings();
    }

    void AppsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_sorting) UpdateDetails();
    }

    void TopGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (TopGrid.SelectedItem is not AppRow row) return;
        ((RadioButton)((Panel)NavDashboard.Parent).Children[1]).IsChecked = true;
        AppsGrid.SelectedItem = row;
        AppsGrid.ScrollIntoView(row);
    }

    void Pause_Click(object sender, RoutedEventArgs e) => PauseRequested?.Invoke();
    void Exit_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();
    void Elevate_Click(object sender, RoutedEventArgs e) => _elevate();

    // Blocking

    bool IsBlocked(string path) => _settings.BlockedApps.Contains(path, StringComparer.OrdinalIgnoreCase);

    void Block_Click(object sender, RoutedEventArgs e)
    {
        if (AppsGrid.SelectedItem is not AppRow row) return;
        var path = row.Usage.Path;
        if (IsBlocked(path)) Unblock(path);
        else
        {
            if (MessageBox.Show(this, $"Block all internet access for this program?\n\n{path}\n\n" +
                    "It stays blocked, even after a restart, until you unblock it.", "NetPulse",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (!Firewall.Block(path))
            {
                MessageBox.Show(this, "Windows Firewall did not accept the rule.", "NetPulse");
                return;
            }
            _settings.BlockedApps.Add(path);
            _save();
        }
        UpdateDetails();
    }

    void Unblock(string path)
    {
        if (!MonitorService.IsElevated)
        {
            MessageBox.Show(this, "Unblocking needs administrator rights. Use 'Enable per-app monitoring' first.", "NetPulse");
            return;
        }
        // If the rule was already removed in Windows, just drop it from the list.
        if (!Firewall.Unblock(path) && Firewall.IsBlocked(path))
        {
            MessageBox.Show(this, "Windows Firewall could not remove the rule.", "NetPulse");
            return;
        }
        _settings.BlockedApps.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _save();
    }

    void Unblock_Click(object sender, RoutedEventArgs e)
    {
        if (BlockedList.SelectedItem is not string path) return;
        Unblock(path);
        BlockedList.ItemsSource = _settings.BlockedApps.ToList();
    }

    // Speed test

    CancellationTokenSource? _test;

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_test != null)
        {
            _test.Cancel();
            return;
        }
        using var cancel = _test = new CancellationTokenSource();
        TestButton.Content = "Cancel";
        TestDownText.Text = TestUpText.Text = "—";
        TestStatus.Text = "Testing…";
        // Progress<T> brings updates back to the UI thread. Late ones are ignored after the test ends.
        var progress = new Progress<SpeedProgress>(p =>
        {
            if (_test != cancel) return;
            (p.Uploading ? TestUpText : TestDownText).Text = Format.Speed(p.BytesPerSecond, SpeedUnit.Bits);
        });
        try
        {
            var result = await new SpeedTest().Run(progress, cancel.Token);
            _test = null;
            TestDownText.Text = Format.Speed(result.DownBytesPerSecond, SpeedUnit.Bits);
            TestUpText.Text = Format.Speed(result.UpBytesPerSecond, SpeedUnit.Bits);
            TestStatus.Text = $"Done. About {Format.Bytes(result.BytesUsed)} of data used.";
        }
        catch (OperationCanceledException) { TestStatus.Text = "Cancelled."; }
        catch (System.Net.Http.HttpRequestException ex)
        {
            Log.Error("Speed test failed", ex);
            TestStatus.Text = ex.Message;
        }
        finally
        {
            _test = null;
            TestButton.Content = "Start test";
        }
    }

    // History

    DateTime HistorySince => DateTime.UtcNow - PeriodBox.SelectedIndex switch
    {
        1 => TimeSpan.FromDays(30),
        2 => TimeSpan.FromDays(84),
        _ => TimeSpan.FromHours(24)
    };

    void Period_Changed(object sender, SelectionChangedEventArgs e) => LoadHistory();
    void Refresh_Click(object sender, RoutedEventArgs e) => LoadHistory();

    void LoadHistory()
    {
        if (HistoryGraph == null) return;
        try
        {
            var period = (Period)Math.Max(0, PeriodBox.SelectedIndex);
            var points = _history.Query(period, HistorySince);
            HistoryGraph.Points = points.Select(p => ((double)p.Down, (double)p.Up)).ToList();
            HistoryGraph.Labels = points.Select(p => p.LocalStart.ToString(period == Period.Hourly ? "HH:00" : "d MMM")).ToList();
            HistoryGraph.InvalidateVisual();
            HistoryTotal.Text = $"Downloaded {Format.Bytes(points.Sum(p => p.Down))} (blue)    " +
                                $"Uploaded {Format.Bytes(points.Sum(p => p.Up))} (violet)";
            HistoryApps.ItemsSource = _history.Apps(HistorySince)
                .Select(a => new HistoryRow(a.Name, Format.Bytes(a.Down), Format.Bytes(a.Up))).ToList();
        }
        catch (IOException ex)
        {
            Log.Error("History could not be read", ex);
            HistoryTotal.Text = "History could not be read: " + ex.Message;
        }
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv",
            FileName = $"netpulse-{DateTime.Now:yyyy-MM-dd}.csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            // The byte order mark lets Excel read non-English application names.
            File.WriteAllText(dialog.FileName, _history.ExportCsv(HistorySince), new UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Export failed: " + ex.Message, "NetPulse");
        }
    }

    // Settings

    void LoadSettings()
    {
        var s = _settings;
        StartBox.IsChecked = s.StartWithWindows;
        MinimizeBox.IsChecked = s.MinimizeToTray;
        TrayBox.IsChecked = s.ShowTraySpeed;
        SeparateBox.IsChecked = s.SeparateTrayIcons;
        DarkBox.IsChecked = s.DarkTheme;
        NotifyBox.IsChecked = s.Notifications;
        ElevateBox.IsChecked = s.AskElevationAtStart;
        OverlayBox.SelectedIndex = (int)s.Overlay;
        ClickThroughBox.IsChecked = s.OverlayClickThrough;
        OpacitySlider.Value = s.OverlayOpacity;
        RefreshBox.SelectedItem = RefreshBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(i => (string)i.Tag == s.RefreshMilliseconds.ToString(CultureInfo.InvariantCulture))
            ?? RefreshBox.Items[3]; // 1 second
        UnitBox.ItemsSource = Enum.GetValues<SpeedUnit>();
        UnitBox.SelectedItem = s.Unit;

        var adapters = new Dictionary<string, string> { [""] = "Automatic (all adapters with internet access)" };
        foreach (var a in _last?.Adapters ?? Array.Empty<AdapterInfo>()) adapters[a.Id] = a.Name;
        if (!adapters.ContainsKey(s.AdapterId)) adapters[s.AdapterId] = "Selected adapter (not connected)";
        AdapterBox.ItemsSource = adapters.ToList();
        AdapterBox.SelectedValue = s.AdapterId;

        PingBox.Text = s.PingHost;
        AlertDownBox.Text = s.AlertDownloadMBps.ToString(CultureInfo.CurrentCulture);
        AlertUpBox.Text = s.AlertUploadMBps.ToString(CultureInfo.CurrentCulture);
        AlertAppBox.Text = s.AlertAppMBps.ToString(CultureInfo.CurrentCulture);
        AlertDailyBox.Text = s.AlertDailyGB.ToString(CultureInfo.CurrentCulture);
        SustainBox.Text = s.AlertSustainSeconds.ToString(CultureInfo.CurrentCulture);
        NewAppBox.IsChecked = s.NewAppAlerts;
        PlanBox.Text = s.PlanLimitGB.ToString(CultureInfo.CurrentCulture);
        PlanDayBox.Text = s.PlanRenewDay.ToString(CultureInfo.CurrentCulture);
        BlockedList.ItemsSource = s.BlockedApps.ToList();
        SettingsResult.Text = "";
        PermissionText.Text = MonitorService.IsElevated
            ? "Monitoring permission: administrator. Per-app monitoring is available."
            : "Monitoring permission: standard user. Use 'Enable per-app monitoring' above to grant administrator rights.";
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        var boxes = new[] { AlertDownBox, AlertUpBox, AlertAppBox, AlertDailyBox, SustainBox, PlanBox, PlanDayBox };
        var values = new double[boxes.Length];
        for (int i = 0; i < boxes.Length; i++)
            if (!double.TryParse(boxes[i].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out values[i])
                || !double.IsFinite(values[i]) || values[i] < 0)
            {
                SettingsResult.Text = "Alert and plan values must be numbers, 0 or higher.";
                boxes[i].Focus();
                return;
            }

        var s = _settings;
        bool startupChanged = s.StartWithWindows != (StartBox.IsChecked == true);
        s.StartWithWindows = StartBox.IsChecked == true;
        s.MinimizeToTray = MinimizeBox.IsChecked == true;
        s.ShowTraySpeed = TrayBox.IsChecked == true;
        s.SeparateTrayIcons = SeparateBox.IsChecked == true;
        s.DarkTheme = DarkBox.IsChecked == true;
        s.Notifications = NotifyBox.IsChecked == true;
        s.AskElevationAtStart = ElevateBox.IsChecked == true;
        s.Overlay = (OverlayMode)Math.Max(0, OverlayBox.SelectedIndex);
        s.OverlayClickThrough = ClickThroughBox.IsChecked == true;
        s.OverlayOpacity = OpacitySlider.Value;
        s.RefreshMilliseconds = int.Parse((string)((ComboBoxItem)RefreshBox.SelectedItem).Tag, CultureInfo.InvariantCulture);
        s.Unit = (SpeedUnit)UnitBox.SelectedItem;
        s.AdapterId = AdapterBox.SelectedValue as string ?? "";
        s.PingHost = PingBox.Text.Trim();
        s.AlertDownloadMBps = values[0];
        s.AlertUploadMBps = values[1];
        s.AlertAppMBps = values[2];
        s.AlertDailyGB = values[3];
        s.AlertSustainSeconds = (int)Math.Min(values[4], 3600);
        s.PlanLimitGB = values[5];
        s.PlanRenewDay = (int)Math.Clamp(values[6], 1, 31);
        s.NewAppAlerts = NewAppBox.IsChecked == true;

        string message = "Saved.";
        if (startupChanged)
        {
            try { message += " " + Startup.Apply(s.StartWithWindows); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                Log.Error("Startup setting failed", ex);
                s.StartWithWindows = !s.StartWithWindows;
                message = "Saved, but the startup setting could not be changed: " + ex.Message;
            }
        }
        _save();
        Themes.Apply(s.DarkTheme);
        LiveGraph.InvalidateVisual();
        SettingsResult.Text = message;
        SettingsSaved?.Invoke();
    }

    void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Delete all saved usage history and reset the totals? This cannot be undone.",
                "NetPulse", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            _monitor.ResetData();
            _live.Clear();
            SettingsResult.Text = "Usage data was reset.";
        }
        catch (IOException ex) { SettingsResult.Text = "Reset failed: " + ex.Message; }
    }

    void Logs_Click(object sender, RoutedEventArgs e)
    {
        // Explorer runs as the signed-in user even when NetPulse is elevated.
        var info = new System.Diagnostics.ProcessStartInfo("explorer.exe");
        info.ArgumentList.Add(Path.Combine(_dataDirectory, "logs"));
        System.Diagnostics.Process.Start(info);
    }
}
