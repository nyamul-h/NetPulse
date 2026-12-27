using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using NetPulse.App.Services;
using NetPulse.Core;

namespace NetPulse.App;

/// <summary>
/// Small always-on-top speed meter. It either floats where the user drags it, or sits over the taskbar
/// next to the notification area. Windows 11 has no supported way to put a meter inside the taskbar,
/// so this is a separate window placed on top of it.
/// </summary>
public sealed class OverlayWindow : Window
{
    [StructLayout(LayoutKind.Sequential)] struct Rect32 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect32 Monitor, Work; public int Flags; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string? title);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect32 rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, int flags);
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] static extern int SetWindowLongW(IntPtr window, int index, int value);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    static readonly IntPtr Topmost_ = new(-1);
    const int NoSize = 0x1, NoMove = 0x2, NoActivate = 0x10;

    readonly Settings _settings;
    readonly Action _save;
    readonly TextBlock _down = new(), _up = new();
    bool _dragging;

    public OverlayWindow(Settings settings, Action save, Action open, Action turnOff)
    {
        _settings = settings;
        _save = save;
        Title = "NetPulse overlay";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var panel = new StackPanel();
        foreach (var (text, color) in new[] { (_down, "Accent"), (_up, "Accent2") })
        {
            text.FontSize = 12;
            text.FontWeight = FontWeights.SemiBold;
            text.MinWidth = 92; // keeps the box from changing width every second
            text.SetResourceReference(TextBlock.ForegroundProperty, color);
            panel.Children.Add(text);
        }
        var box = new Border { Child = panel, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 2, 10, 3), BorderThickness = new Thickness(1) };
        box.SetResourceReference(Border.BackgroundProperty, "Card");
        box.SetResourceReference(Border.BorderBrushProperty, "Line");
        Content = box;

        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = "Open dashboard" };
        openItem.Click += (_, _) => open();
        var hideItem = new MenuItem { Header = "Hide overlay" };
        hideItem.Click += (_, _) => turnOff();
        menu.Items.Add(openItem);
        menu.Items.Add(hideItem);
        ContextMenu = menu;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { open(); return; }
            _dragging = true;
            try { DragMove(); } // returns when the button is released
            finally { _dragging = false; }
            RememberPosition();
        };
    }

    IntPtr Handle => new WindowInteropHelper(this).Handle;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyStyle();
    }

    void ApplyStyle()
    {
        if (Handle == IntPtr.Zero) return;
        int style = GetWindowLongW(Handle, -20) | 0x80 /* tool window */ | 0x08000000 /* no activate */;
        style = _settings.OverlayClickThrough ? style | 0x20 : style & ~0x20;
        SetWindowLongW(Handle, -20, style);
    }

    /// <summary>Call on every sample and after settings change.</summary>
    public void Refresh(double down, double up, bool paused)
    {
        _down.Text = paused ? "Paused" : "↓ " + Format.Speed(down, _settings.Unit);
        _up.Text = paused ? "" : "↑ " + Format.Speed(up, _settings.Unit);
        Opacity = _settings.OverlayOpacity;

        if (_settings.Overlay == OverlayMode.Off || FullScreenAppActive()) { Hide(); return; }
        bool first = !IsVisible;
        if (first) Show();
        ApplyStyle();
        if (_dragging || ContextMenu.IsOpen) return;

        if (_settings.Overlay == OverlayMode.Taskbar) PlaceOnTaskbar();
        else if (first) PlaceFloating();
        // The taskbar and other topmost windows can cover the overlay, so raise it again.
        SetWindowPos(Handle, Topmost_, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
    }

    void PlaceFloating()
    {
        var area = SystemParameters.WorkArea;
        double left = _settings.OverlayLeft ?? area.Right - 140, top = _settings.OverlayTop ?? area.Bottom - 60;
        // A saved position can be off screen after a monitor is unplugged.
        double minX = SystemParameters.VirtualScreenLeft, minY = SystemParameters.VirtualScreenTop;
        Left = Math.Clamp(left, minX, minX + Math.Max(0, SystemParameters.VirtualScreenWidth - 60));
        Top = Math.Clamp(top, minY, minY + Math.Max(0, SystemParameters.VirtualScreenHeight - 30));
    }

    static bool Taskbar(out Rect32 bar, out int trayLeft)
    {
        trayLeft = 0;
        var window = FindWindowW("Shell_TrayWnd", null);
        if (window == IntPtr.Zero || !GetWindowRect(window, out bar)) { bar = default; return false; }
        var tray = FindWindowExW(window, IntPtr.Zero, "TrayNotifyWnd", null);
        trayLeft = tray != IntPtr.Zero && GetWindowRect(tray, out var t) ? t.Left : bar.Right - 300;
        return true;
    }

    void PlaceOnTaskbar()
    {
        // All values here are physical pixels, so Win32 calls are used instead of Left and Top.
        if (!Taskbar(out var bar, out var trayLeft) || !GetWindowRect(Handle, out var me)) return;
        int width = me.Right - me.Left, height = me.Bottom - me.Top;
        if (bar.Bottom - bar.Top > bar.Right - bar.Left) { PlaceFloating(); return; } // vertical taskbar
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfoW(MonitorFromWindow(FindWindowW("Shell_TrayWnd", null), 2), ref info))
        {
            int visible = Math.Min(bar.Bottom, info.Monitor.Bottom) - Math.Max(bar.Top, info.Monitor.Top);
            if (visible < height / 2) { Hide(); return; } // auto-hidden taskbar
        }
        int x = Math.Max(bar.Left, trayLeft - width - _settings.OverlayTaskbarGap);
        int y = bar.Top + (bar.Bottom - bar.Top - height) / 2;
        SetWindowPos(Handle, Topmost_, x, y, 0, 0, NoSize | NoActivate);
    }

    void RememberPosition()
    {
        if (_settings.Overlay == OverlayMode.Taskbar)
        {
            if (Taskbar(out _, out var trayLeft) && GetWindowRect(Handle, out var me))
                _settings.OverlayTaskbarGap = Math.Max(0, trayLeft - me.Right);
        }
        else
        {
            _settings.OverlayLeft = Left;
            _settings.OverlayTop = Top;
        }
        _save();
    }

    /// <summary>True when a game or video covers the whole screen that holds the overlay.</summary>
    bool FullScreenAppActive()
    {
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero || front == Handle) return false;
        var name = new StringBuilder(64);
        GetClassNameW(front, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        var monitor = MonitorFromWindow(front, 2);
        var mine = Handle != IntPtr.Zero && _settings.Overlay == OverlayMode.Floating
            ? MonitorFromWindow(Handle, 2) : MonitorFromWindow(FindWindowW("Shell_TrayWnd", null), 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor == mine && GetMonitorInfoW(monitor, ref info) && GetWindowRect(front, out var r)
            && r.Left <= info.Monitor.Left && r.Top <= info.Monitor.Top
            && r.Right >= info.Monitor.Right && r.Bottom >= info.Monitor.Bottom;
    }
}
