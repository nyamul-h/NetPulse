using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetPulse.Core;

namespace NetPulse.App;

/// <summary>One process in the app lists. Updated in place so selection and scrolling survive refreshes.</summary>
public sealed class AppRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public ProcessUsage Usage { get; private set; }
    bool _measured;
    SpeedUnit _unit;

    public AppRow(ProcessUsage usage)
    {
        Usage = usage;
        Icon = IconFor(usage.Path);
    }

    public ImageSource? Icon { get; }
    public string Name => Usage.Name;
    public int Pid => Usage.Pid;
    public string Down => _measured ? Format.Speed(Usage.DownRate, _unit) : "—";
    public string Up => _measured ? Format.Speed(Usage.UpRate, _unit) : "—";
    public string Total => _measured ? Format.Bytes(Usage.DownTotal + Usage.UpTotal) : "—";
    public int Connections => Usage.Connections;
    public string Activity => Usage.Presence switch
    {
        Presence.Foreground => "Foreground",
        Presence.Windowed => "Open window",
        Presence.Exited => "Closed",
        _ => _measured && Usage.DownRate + Usage.UpRate > 0 ? "Background traffic" : "Background"
    };

    public void Update(ProcessUsage usage, bool measured, SpeedUnit unit)
    {
        Usage = usage;
        _measured = measured;
        _unit = unit;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    static readonly Dictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);

    static ImageSource? IconFor(string path)
    {
        if (path == "") return null;
        if (Icons.TryGetValue(path, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon != null)
            {
                image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(20, 20));
                image.Freeze();
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        return Icons[path] = image;
    }
}
