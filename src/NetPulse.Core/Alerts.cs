namespace NetPulse.Core;

public sealed record Alert(string Title, string Message);

/// <summary>A threshold must hold for SustainSeconds before firing, then stays quiet for Cooldown.</summary>
public sealed class AlertEvaluator
{
    readonly Dictionary<string, DateTime> _since = new();
    readonly Dictionary<string, DateTime> _fired = new();
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromMinutes(10);

    bool Check(string key, bool over, DateTime now, int sustainSeconds)
    {
        if (!over) { _since.Remove(key); return false; }
        if (!_since.TryGetValue(key, out var since)) _since[key] = since = now;
        if ((now - since).TotalSeconds < sustainSeconds) return false;
        if (_fired.TryGetValue(key, out var last) && now - last < Cooldown) return false;
        _fired[key] = now;
        return true;
    }

    public List<Alert> Evaluate(Settings s, double down, double up,
                                IEnumerable<ProcessUsage> apps, long bytesToday, DateTime now)
    {
        var alerts = new List<Alert>();
        const double MB = 1048576;
        if (Check("down", s.AlertDownloadMBps > 0 && down >= s.AlertDownloadMBps * MB, now, s.AlertSustainSeconds))
            alerts.Add(new("High download speed", $"Downloading at {Format.Speed(down)}"));
        if (Check("up", s.AlertUploadMBps > 0 && up >= s.AlertUploadMBps * MB, now, s.AlertSustainSeconds))
            alerts.Add(new("High upload speed", $"Uploading at {Format.Speed(up)}"));

        var seen = new HashSet<string>();
        foreach (var g in apps.GroupBy(a => a.Name))
        {
            double rate = g.Sum(a => a.DownRate + a.UpRate);
            string key = "app:" + g.Key;
            seen.Add(key);
            if (Check(key, s.AlertAppMBps > 0 && rate >= s.AlertAppMBps * MB, now, s.AlertSustainSeconds))
                alerts.Add(new("Heavy bandwidth use", $"{g.Key} is using {Format.Speed(rate)}"));
        }
        foreach (var key in _since.Keys.Where(k => k.StartsWith("app:") && !seen.Contains(k)).ToList())
            _since.Remove(key);

        if (s.AlertDailyGB > 0 && bytesToday >= s.AlertDailyGB * 1024 * MB)
        {
            // Once per local day, independent of the cooldown.
            string key = "day:" + now.ToLocalTime().ToString("yyyy-MM-dd");
            if (_fired.TryAdd(key, now))
                alerts.Add(new("Daily data limit reached", $"{Format.Bytes(bytesToday)} used today"));
        }
        return alerts;
    }
}
