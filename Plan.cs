namespace NetPulse.Core;

/// <summary>Monthly data plan: which billing period we are in and how far through the limit.</summary>
public static class Plan
{
    static DateTime DayIn(int year, int month, int day) =>
        new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));

    /// <returns>Local start of the current period and of the next one.</returns>
    public static (DateTime Start, DateTime Next) Period(DateTime localNow, int renewDay)
    {
        renewDay = Math.Clamp(renewDay, 1, 31);
        var month = new DateTime(localNow.Year, localNow.Month, 1);
        if (localNow.Date < DayIn(month.Year, month.Month, renewDay)) month = month.AddMonths(-1);
        var next = month.AddMonths(1);
        return (DayIn(month.Year, month.Month, renewDay), DayIn(next.Year, next.Month, renewDay));
    }

    /// <returns>100 or 80 once that share of the limit is used, otherwise 0.</returns>
    public static int Threshold(long usedBytes, double limitGB)
    {
        if (limitGB <= 0) return 0;
        double share = usedBytes / (limitGB * 1073741824);
        return share >= 1 ? 100 : share >= 0.8 ? 80 : 0;
    }

    /// <summary>Returns a warning the first time each threshold is reached in a period, across restarts.</summary>
    public static Alert? Check(HistoryStore history, DateTime periodStart, long usedBytes, double limitGB)
    {
        int level = Threshold(usedBytes, limitGB);
        if (level == 0) return null;
        // The limit is part of the key, so raising it allows new warnings.
        var key = FormattableString.Invariant($"plan:{periodStart:yyyy-MM-dd}:{limitGB}");
        int.TryParse(history.GetMeta(key), out var warned);
        if (level <= warned) return null;
        history.SetMeta(key, level.ToString());
        return new Alert(level == 100 ? "Data plan used up" : "Data plan at 80%",
            $"{Format.Bytes(usedBytes)} of {limitGB:0.##} GB used in this period");
    }
}

/// <summary>Reports programs that use the network for the first time.</summary>
public sealed class NewAppDetector
{
    public static readonly TimeSpan Learning = TimeSpan.FromHours(24);
    readonly HistoryStore _history;
    readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

    public NewAppDetector(HistoryStore history) => _history = history;

    public void Forget() => _seen.Clear();

    public Alert? Observe(string name, string path, DateTime utcNow)
    {
        if (path == "" || !_seen.Add(path)) return null;
        // For the first day everything is new, so it is only recorded.
        if (!long.TryParse(_history.GetMeta("learning_since"), out var since))
            _history.SetMeta("learning_since", (since = utcNow.Ticks).ToString());
        bool isNew = _history.AddKnown(path.ToLowerInvariant());
        return isNew && utcNow.Ticks - since >= Learning.Ticks
            ? new Alert("New app using the internet", $"{name}\n{path}")
            : null;
    }
}
