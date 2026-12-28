using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Threading;
using NetPulse.App.Native;
using NetPulse.Core;

namespace NetPulse.App.Services;

public sealed record AdapterInfo(string Id, string Name, string Type, string Addresses, long LinkBitsPerSecond, bool Counted);

public sealed record Snapshot(
    double Down, double Up,
    long SessionDown, long SessionUp,
    long TodayDown, long TodayUp,
    long? PingMs, bool Connected,
    IReadOnlyList<AdapterInfo> Adapters,
    IReadOnlyList<ProcessUsage> Processes,
    IReadOnlyList<Connection> Connections,
    bool PerAppActive, string PerAppStatus, bool Paused, string PlanText,
    bool Full = true); // false: only the speed, session totals and pause state are new

/// <summary>Samples everything on a timer thread and raises Updated. The UI never does this work itself.</summary>
public sealed class MonitorService : IDisposable
{
    readonly Settings _settings;
    readonly HistoryStore _history;
    readonly Accountant _accountant = new(ProcessInfo.Resolve);
    readonly CounterTracker _counters = new();
    readonly AlertEvaluator _alerts = new();
    readonly object _gate = new();
    readonly NewAppDetector _newApps;
    readonly Timer _timer;
    EtwNetworkTrace? _trace;
    HashSet<IPAddress> _localAddresses = new();
    DateTime _lastTick = DateTime.UtcNow, _lastFlush = DateTime.UtcNow, _lastPing = DateTime.MinValue;
    long _sessionDown, _sessionUp, _lostEvents;
    long? _ping;
    int _pinging;
    bool _disposed;
    volatile bool _paused;
    string _perAppStatus = "";
    string _adapterKey = "";
    readonly RateWindow _rate = new();
    List<NetworkInterface> _countedNics = new();
    Snapshot? _full;
    DateTime _lastRead = DateTime.UtcNow;
    long _pendingDown, _pendingUp; // adapter bytes not yet written to history

    public event Action<Snapshot>? Updated;
    public event Action<Alert>? Alerted;

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public bool Paused
    {
        get => _paused;
        set
        {
            lock (_gate)
            {
                _paused = value;
                // Traffic during the pause must not appear as a spike afterwards.
                _counters.Forget();
                _accountant.DiscardPending();
                _rate.Clear();
                _pendingDown = _pendingUp = 0;
                _full = null;
                _lastTick = _lastRead = DateTime.UtcNow;
            }
        }
    }

    public MonitorService(Settings settings, HistoryStore history)
    {
        _settings = settings;
        _history = history;
        _newApps = new NewAppDetector(history);
        _timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        if (!IsElevated)
            _perAppStatus = "Per-app speed needs administrator rights, because Windows only lets administrators " +
                            "read kernel network events. Adapter speed and connections work without them.";
        else
        {
            try
            {
                _trace = new EtwNetworkTrace(OnNetworkEvent);
                _trace.Start();
                _perAppStatus = "Measured: per-app bytes come from Windows kernel network events.";
            }
            catch (Win32Exception ex)
            {
                Log.Error("Could not start ETW", ex);
                _trace = null;
                _perAppStatus = "Per-app monitoring could not start: " + ex.Message;
            }
        }
        _timer.Change(0, Timeout.Infinite);
    }

    void OnNetworkEvent(NetworkEvent e)
    {
        if (_paused || e.IsLoopback) return;
        // Decide which end is local by address, which is safer than relying on field order.
        var local = e.Source;
        var remote = e.Destination;
        var addresses = Volatile.Read(ref _localAddresses);
        if (addresses.Contains(remote.Address) && !addresses.Contains(local.Address))
            (local, remote) = (remote, local);
        _accountant.Add(e.Pid, e.Bytes, e.IsUpload, e.Protocol, local, remote, DateTime.UtcNow);
    }

    void Tick()
    {
        var started = DateTime.UtcNow;
        try
        {
            Snapshot? snapshot = null;
            List<Alert> alerts = new();
            lock (_gate)
            {
                if (_disposed) return;
                snapshot = Sample(alerts);
            }
            Updated?.Invoke(snapshot);
            if (_settings.Notifications)
                foreach (var alert in alerts) Alerted?.Invoke(alert);
        }
        catch (Exception ex) { Log.Error("Sampling failed", ex); }
        finally
        {
            var wait = _settings.RefreshMilliseconds - (int)(DateTime.UtcNow - started).TotalMilliseconds;
            lock (_gate)
                if (!_disposed) _timer.Change(Math.Max(20, wait), Timeout.Infinite);
        }
    }

    /// <summary>Reads the byte counters of the counted adapters. Cheap enough to run ten times a second.</summary>
    (long Down, long Up) ReadCounters()
    {
        long down = 0, up = 0;
        foreach (var nic in _countedNics)
        {
            try
            {
                var stats = nic.GetIPStatistics();
                var delta = _counters.Delta(nic.Id, stats.BytesReceived, stats.BytesSent);
                down += delta.Down;
                up += delta.Up;
            }
            catch (NetworkInformationException) { /* unplugged; the next full sample drops it */ }
        }
        return (down, up);
    }

    Snapshot Sample(List<Alert> alerts)
    {
        var now = DateTime.UtcNow;
        var read = ReadCounters();
        double downRate = 0, upRate = 0;
        if (!_paused)
        {
            (downRate, upRate) = _rate.Add(now, read.Down, read.Up, Math.Max((now - _lastRead).TotalSeconds, 0.001));
            _pendingDown += read.Down;
            _pendingUp += read.Up;
            _sessionDown += read.Down;
            _sessionUp += read.Up;
        }
        _lastRead = now;

        // Processes, connections and history are heavier, so they stay at once a second or slower.
        var due = TimeSpan.FromMilliseconds(Math.Max(1000, _settings.RefreshMilliseconds) - 50);
        if (_full != null && now - _lastTick < due)
            return _full with { Down = downRate, Up = upRate, SessionDown = _sessionDown, SessionUp = _sessionUp, Full = false };

        double seconds = Math.Max((now - _lastTick).TotalSeconds, 0.001);
        _lastTick = now;

        var adapters = new List<AdapterInfo>();
        var addresses = new HashSet<IPAddress>();
        var counted = new List<NetworkInterface>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            try
            {
                var properties = nic.GetIPProperties();
                var unicast = properties.UnicastAddresses.Select(a => a.Address).ToList();
                foreach (var a in unicast) addresses.Add(a);
                bool gateway = properties.GatewayAddresses.Any(g =>
                    !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
                // Virtual switches have no gateway, so Automatic does not count their traffic twice.
                bool use = _settings.AdapterId == "" ? gateway : _settings.AdapterId == nic.Id;
                adapters.Add(new AdapterInfo(nic.Id, nic.Name, nic.NetworkInterfaceType.ToString(),
                    string.Join(", ", unicast.Where(a => !a.IsIPv6LinkLocal).Select(a => a.ToString())),
                    nic.Speed, use));
                if (!use) continue;
                counted.Add(nic);
            }
            catch (NetworkInformationException ex) { Log.Error($"Adapter {nic.Name} could not be read", ex); }
        }
        Volatile.Write(ref _localAddresses, addresses);

        // An adapter that drops and returns starts from a fresh baseline.
        var key = string.Join("|", counted.Select(n => n.Id));
        _countedNics = counted;
        if (key != _adapterKey)
        {
            _adapterKey = key;
            _counters.Forget();
            ReadCounters(); // take the new baseline now
        }

        var connections = ConnectionTable.Read();
        var perPid = connections.Where(c => c.State is "Established" or "Open")
            .GroupBy(c => c.Pid).ToDictionary(g => g.Key, g => g.Count());
        foreach (var pid in perPid.Keys) _accountant.Touch(pid, now);
        var processes = _accountant.Sample(seconds, now, ProcessInfo.IsAlive, ProcessInfo.Snapshot(), perPid);

        if (!_paused)
        {
            _history.AddTotal(now, _pendingDown, _pendingUp);
            foreach (var p in processes)
            {
                _history.AddApp(now, p.Name, p.Path, p.DownDelta, p.UpDelta);
                if (p.DownDelta + p.UpDelta == 0 ||
                    string.Equals(p.Path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
                var found = _newApps.Observe(p.Name, p.Path, now);
                if (found != null && _settings.NewAppAlerts) alerts.Add(found);
            }
        }

        if ((now - _lastFlush).TotalSeconds >= 60)
        {
            _lastFlush = now;
            try { _history.Flush(); }
            catch (System.IO.IOException ex) { Log.Error("History write failed", ex); }
            if (_trace != null) _lostEvents = _trace.LostEvents;
        }
        if ((now - _lastPing).TotalSeconds >= 5) { _lastPing = now; StartPing(); }

        var midnight = DateTime.Today.ToUniversalTime();
        var today = _history.TotalSince(midnight);
        if (!_paused)
            alerts.AddRange(_alerts.Evaluate(_settings, _pendingDown / seconds, _pendingUp / seconds, processes,
                today.Down + today.Up, now));
        _pendingDown = _pendingUp = 0;

        var planText = "";
        if (_settings.PlanLimitGB > 0)
        {
            var (start, next) = Plan.Period(DateTime.Now, _settings.PlanRenewDay);
            var used = _history.TotalSince(start.ToUniversalTime());
            long bytes = used.Down + used.Up;
            double left = _settings.PlanLimitGB * 1073741824 - bytes;
            planText = (left >= 0 ? $"Plan: {Format.Bytes(left)} left of {_settings.PlanLimitGB:0.##} GB"
                                  : $"Plan: {Format.Bytes(-left)} over {_settings.PlanLimitGB:0.##} GB") +
                       $", renews {next:d MMM}";
            // Only mark a warning as given when it can actually be shown.
            if (_settings.Notifications && Plan.Check(_history, start, bytes, _settings.PlanLimitGB) is { } warning)
                alerts.Add(warning);
        }

        var status = _trace?.Failure ?? _perAppStatus;
        if (_lostEvents > 0) status += " Windows dropped some trace data, so per-app figures may be low.";

        return _full = new Snapshot(downRate, upRate, _sessionDown, _sessionUp, today.Down, today.Up, _ping,
            adapters.Any(a => a.Counted), adapters, processes, connections,
            _trace != null && _trace.Failure == null, status, _paused, planText);
    }

    async void StartPing()
    {
        if (Interlocked.Exchange(ref _pinging, 1) == 1) return;
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(_settings.PingHost, 2000);
            _ping = reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or ArgumentException)
        {
            _ping = null;
        }
        finally { Volatile.Write(ref _pinging, 0); }
    }

    public void ResetData()
    {
        lock (_gate)
        {
            _history.Clear();
            _newApps.Forget();
            _accountant.Reset();
            _counters.Forget();
            _sessionDown = _sessionUp = 0;
            _pendingDown = _pendingUp = 0;
            _full = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _timer.Dispose();
        _trace?.Dispose();
    }
}
