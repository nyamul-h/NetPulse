using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetPulse.Core;

public sealed class Settings
{
    public bool StartWithWindows { get; set; }
    public bool ShowTraySpeed { get; set; } = true;
    public bool SeparateTrayIcons { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public int RefreshMilliseconds { get; set; } = 1000;
    public SpeedUnit Unit { get; set; } = SpeedUnit.Auto;
    public bool DarkTheme { get; set; } = true;
    /// <summary>Empty means automatic: every connected adapter that has a default gateway.</summary>
    public string AdapterId { get; set; } = "";
    public bool Notifications { get; set; } = true;
    public double AlertDownloadMBps { get; set; }
    public double AlertUploadMBps { get; set; }
    public double AlertAppMBps { get; set; }
    public double AlertDailyGB { get; set; }
    public int AlertSustainSeconds { get; set; } = 5;
    public string PingHost { get; set; } = "1.1.1.1";
    public bool AskElevationAtStart { get; set; }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public void Clamp()
    {
        RefreshMilliseconds = Math.Clamp(RefreshMilliseconds, 500, 10000);
        AlertSustainSeconds = Math.Clamp(AlertSustainSeconds, 0, 3600);
        static double Limit(double v) => double.IsFinite(v) && v > 0 ? v : 0;
        AlertDownloadMBps = Limit(AlertDownloadMBps);
        AlertUploadMBps = Limit(AlertUploadMBps);
        AlertAppMBps = Limit(AlertAppMBps);
        AlertDailyGB = Limit(AlertDailyGB);
        AdapterId ??= "";
        if (string.IsNullOrWhiteSpace(PingHost)) PingHost = "1.1.1.1";
    }

    public static Settings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new();
                s.Clamp();
                return s;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("Could not read settings, using defaults", ex);
        }
        return new();
    }

    public void Save(string path)
    {
        Clamp();
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, path, true);
    }
}

public static class Log
{
    static readonly object Gate = new();
    static string? _path;

    public static void Init(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "netpulse.log");
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex == null ? message : $"{message}: {ex}");

    static void Write(string level, string message)
    {
        if (_path == null) return;
        try
        {
            lock (Gate)
            {
                if (File.Exists(_path) && new FileInfo(_path).Length > 1_000_000)
                    File.Move(_path, _path + ".old", true);
                File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { /* logging must never take the app down */ }
        catch (UnauthorizedAccessException) { }
    }
}
