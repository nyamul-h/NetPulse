using System;
using System.Drawing;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using NetPulse.Core;
using Forms = System.Windows.Forms;

namespace NetPulse.App.Services;

/// <summary>Notification area icons with the live speed drawn into them.</summary>
public sealed class TrayIcons : IDisposable
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

    readonly Forms.NotifyIcon _main = new();
    readonly Forms.NotifyIcon _second = new();
    readonly Forms.ToolStripMenuItem _pause;
    IntPtr _mainHandle, _secondHandle;
    readonly Forms.ToolStripMenuItem _overlay = new("Overlay");
    string _lastMain = "", _lastSecond = "";
    static readonly Color DownColor = Color.FromArgb(56, 213, 255), UpColor = Color.FromArgb(120, 160, 255);

    public TrayIcons(Action open, Action togglePause, Action exit, Action<OverlayMode> setOverlay)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open dashboard", null, (_, _) => open());
        _pause = new Forms.ToolStripMenuItem("Pause monitoring", null, (_, _) => togglePause());
        menu.Items.Add(_pause);
        foreach (var (label, mode) in new[] { ("Off", OverlayMode.Off), ("Floating", OverlayMode.Floating), ("On taskbar", OverlayMode.Taskbar) })
            _overlay.DropDownItems.Add(new Forms.ToolStripMenuItem(label, null, (_, _) => setOverlay(mode)) { Tag = mode });
        menu.Items.Add(_overlay);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());
        foreach (var icon in new[] { _main, _second })
        {
            icon.ContextMenuStrip = menu;
            icon.DoubleClick += (_, _) => open();
        }
        Show(0, 0, false, false, true, SpeedUnit.Auto);
        _main.Visible = true;
    }

    public void Show(double down, double up, bool paused, bool separate, bool showSpeed, SpeedUnit unit)
    {
        _pause.Text = paused ? "Resume monitoring" : "Pause monitoring";
        var tip = paused ? "NetPulse (paused)" : $"Down {Format.Speed(down, unit)}\nUp {Format.Speed(up, unit)}";
        _main.Text = tip;
        _second.Text = tip;

        string a = paused ? "II" : Format.Compact(down), b = paused ? "" : Format.Compact(up);
        if (!showSpeed) { a = "↓↑"; b = ""; separate = false; }

        var main = separate ? $"D{a}" : $"C{a}|{b}";
        if (main != _lastMain)
        {
            _lastMain = main;
            Replace(_main, ref _mainHandle, separate ? Draw(a, DownColor, "↓", UpColor) : Draw(a, DownColor, b, UpColor));
        }
        _second.Visible = separate;
        if (separate && b != _lastSecond)
        {
            _lastSecond = b;
            Replace(_second, ref _secondHandle, Draw(b, UpColor, "↑", UpColor));
        }
        else if (!separate) _lastSecond = "\0";
    }

    public void ShowOverlayMode(OverlayMode mode)
    {
        foreach (Forms.ToolStripMenuItem item in _overlay.DropDownItems) item.Checked = (OverlayMode)item.Tag! == mode;
    }

    static void Replace(Forms.NotifyIcon target, ref IntPtr handle, IntPtr next)
    {
        target.Icon = Icon.FromHandle(next);
        if (handle != IntPtr.Zero) DestroyIcon(handle); // otherwise GDI handles leak every second
        handle = next;
    }

    static IntPtr Draw(string top, Color topColor, string bottom, Color bottomColor)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.FromArgb(24, 26, 31));
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Segoe UI", top.Length > 3 || bottom.Length > 3 ? 11.5f : 14f,
                FontStyle.Bold, GraphicsUnit.Pixel);
            using var center = new StringFormat(StringFormat.GenericTypographic)
            { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var t = new SolidBrush(topColor);
            using var u = new SolidBrush(bottomColor);
            if (bottom == "") g.DrawString(top, font, t, new RectangleF(0, 0, 32, 32), center);
            else
            {
                g.DrawString(top, font, t, new RectangleF(0, 0, 32, 16), center);
                g.DrawString(bottom, font, u, new RectangleF(0, 16, 32, 16), center);
            }
        }
        return bitmap.GetHicon();
    }

    public void Notify(Alert alert) => _main.ShowBalloonTip(5000, alert.Title, alert.Message, Forms.ToolTipIcon.Warning);

    public void Dispose()
    {
        foreach (var icon in new[] { _main, _second })
        {
            icon.Visible = false;
            icon.Dispose();
        }
        if (_mainHandle != IntPtr.Zero) DestroyIcon(_mainHandle);
        if (_secondHandle != IntPtr.Zero) DestroyIcon(_secondHandle);
    }
}
