using System.Net;

namespace NetPulse.Core;

public enum Protocol { TCP, UDP }
public enum Presence { Foreground, Windowed, Background, Exited }

public record ProcessIdentity(int Pid, string Name, string Path, DateTime StartedUtc);

public sealed record ProcessUsage(
    int Pid, string Name, string Path,
    double DownRate, double UpRate,
    long DownTotal, long UpTotal,
    long DownDelta, long UpDelta,
    Presence Presence, int Connections,
    IReadOnlyList<RemoteSeen> Remotes);

public sealed record RemoteSeen(Protocol Protocol, IPEndPoint Local, IPEndPoint Remote, DateTime LastSeenUtc);

/// <summary>
/// Turns individual per-PID byte events into per-process rates and totals.
/// Only measured bytes go in here; nothing is apportioned or estimated.
/// Add() is called from the event thread, Sample() from the monitor thread.
/// </summary>
public sealed class Accountant
{
    sealed class Entry
    {
        public required ProcessIdentity Id;
        public long PendingDown, PendingUp, TotalDown, TotalUp;
        public DateTime LastActiveUtc;
        public bool Exited;
        public readonly Dictionary<(Protocol, IPEndPoint, IPEndPoint), DateTime> Remotes = new();
    }

    readonly object _gate = new();
    readonly Dictionary<int, Entry> _live = new();
    readonly List<Entry> _retired = new();
    readonly Func<int, ProcessIdentity?> _resolve;

    public Accountant(Func<int, ProcessIdentity?> resolve) => _resolve = resolve;

    public void Add(int pid, long bytes, bool isUpload, Protocol protocol,
                    IPEndPoint? local, IPEndPoint? remote, DateTime nowUtc)
    {
        lock (_gate)
        {
            var e = GetEntry(pid, nowUtc);
            if (isUpload) e.PendingUp += bytes; else e.PendingDown += bytes;
            e.LastActiveUtc = nowUtc;
            if (local != null && remote != null && (e.Remotes.Count < 200 || e.Remotes.ContainsKey((protocol, local, remote))))
                e.Remotes[(protocol, local, remote)] = nowUtc;
        }
    }

    Entry GetEntry(int pid, DateTime nowUtc)
    {
        if (_live.TryGetValue(pid, out var e) && !e.Exited) return e;
        if (e != null) _retired.Add(e); // PID was reused by a new process
        var id = _resolve(pid) ?? new ProcessIdentity(pid, $"Exited process {pid}", "", DateTime.MinValue);
        e = new Entry { Id = id, LastActiveUtc = nowUtc };
        _live[pid] = e;
        return e;
    }

    /// <summary>Makes a process visible (for example because it holds connections) even with no traffic yet.</summary>
    public void Touch(int pid, DateTime nowUtc)
    {
        lock (_gate) GetEntry(pid, nowUtc).LastActiveUtc = nowUtc;
    }

    /// <summary>Drops bytes collected while monitoring was paused.</summary>
    public void DiscardPending()
    {
        lock (_gate)
            foreach (var e in _live.Values.Concat(_retired)) e.PendingDown = e.PendingUp = 0;
    }

    public void Reset()
    {
        lock (_gate) { _live.Clear(); _retired.Clear(); }
    }

    /// <param name="isAlive">Returns false when the process behind this identity has ended.</param>
    public List<ProcessUsage> Sample(double seconds, DateTime nowUtc, Func<ProcessIdentity, bool> isAlive,
                                     Func<int, Presence> presence, IReadOnlyDictionary<int, int> connectionCounts)
    {
        seconds = Math.Max(seconds, 0.001);
        var result = new List<ProcessUsage>();
        lock (_gate)
        {
            foreach (var e in _retired.Where(r => r.PendingDown + r.PendingUp > 0))
                result.Add(Take(e, seconds, Presence.Exited, 0));
            _retired.Clear();

            var remove = new List<int>();
            foreach (var (pid, e) in _live)
            {
                if (!e.Exited && !isAlive(e.Id)) e.Exited = true;
                foreach (var old in e.Remotes.Where(r => (nowUtc - r.Value).TotalSeconds > 60).Select(r => r.Key).ToList())
                    e.Remotes.Remove(old);

                int count = !e.Exited && connectionCounts.TryGetValue(pid, out var n) ? n : 0;
                bool pending = e.PendingDown + e.PendingUp > 0;
                // Exited processes stay listed for a minute so short transfers can still be seen.
                if (e.Exited && !pending && (nowUtc - e.LastActiveUtc).TotalSeconds > 60) { remove.Add(pid); continue; }
                result.Add(Take(e, seconds, e.Exited ? Presence.Exited : presence(pid), count));
            }
            foreach (var pid in remove) _live.Remove(pid);
        }
        return result;
    }

    static ProcessUsage Take(Entry e, double seconds, Presence presence, int connections)
    {
        long down = e.PendingDown, up = e.PendingUp;
        e.PendingDown = e.PendingUp = 0;
        e.TotalDown += down;
        e.TotalUp += up;
        var remotes = e.Remotes.Select(r => new RemoteSeen(r.Key.Item1, r.Key.Item2, r.Key.Item3, r.Value)).ToList();
        return new ProcessUsage(e.Id.Pid, e.Id.Name, e.Id.Path, down / seconds, up / seconds,
            e.TotalDown, e.TotalUp, down, up, presence, connections, remotes);
    }
}

/// <summary>Converts cumulative adapter byte counters into deltas.</summary>
public sealed class CounterTracker
{
    readonly Dictionary<string, (long Down, long Up)> _last = new();

    public (long Down, long Up) Delta(string id, long down, long up)
    {
        var result = (Down: 0L, Up: 0L);
        // The first reading is only a baseline. A counter going backwards means the adapter was reset.
        if (_last.TryGetValue(id, out var prev))
            result = (Math.Max(0, down - prev.Down), Math.Max(0, up - prev.Up));
        _last[id] = (down, up);
        return result;
    }

    public void Forget() => _last.Clear();
}

/// <summary>Averages speed over the last half second, so fast refresh stays readable.</summary>
public sealed class RateWindow
{
    static readonly TimeSpan Length = TimeSpan.FromMilliseconds(500);
    readonly Queue<(DateTime At, long Down, long Up, double Seconds)> _samples = new();

    public (double Down, double Up) Add(DateTime now, long down, long up, double seconds)
    {
        _samples.Enqueue((now, down, up, seconds));
        while (_samples.Count > 1 && now - _samples.Peek().At >= Length) _samples.Dequeue();
        double time = Math.Max(_samples.Sum(s => s.Seconds), 0.001);
        return (_samples.Sum(s => s.Down) / time, _samples.Sum(s => s.Up) / time);
    }

    public void Clear() => _samples.Clear();
}
