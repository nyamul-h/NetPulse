using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using NetPulse.Core;

namespace NetPulse.App.Native;

public static class ProcessInfo
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(IntPtr process, out int code);

    delegate bool EnumProc(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr state);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern int GetWindowTextLengthW(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr window, out int pid);

    const int QueryLimited = 0x1000;

    public static ProcessIdentity? Resolve(int pid)
    {
        if (pid == 0) return new ProcessIdentity(0, "System Idle", "", DateTime.MinValue);
        if (pid == 4) return new ProcessIdentity(4, "System (Windows kernel)", "", DateTime.MinValue);

        var handle = OpenProcess(QueryLimited, false, pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var path = new StringBuilder(1024);
                int size = path.Capacity;
                var started = GetProcessTimes(handle, out var created, out _, out _, out _)
                    ? DateTime.FromFileTimeUtc(created) : DateTime.MinValue;
                if (QueryFullProcessImageNameW(handle, 0, path, ref size))
                    return new ProcessIdentity(pid, Path.GetFileNameWithoutExtension(path.ToString()), path.ToString(), started);
            }
            finally { CloseHandle(handle); }
        }
        // Protected processes refuse the query; the name alone is still available.
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return new ProcessIdentity(pid, p.ProcessName, "", DateTime.MinValue);
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    public static bool IsAlive(ProcessIdentity id)
    {
        if (id.Pid is 0 or 4) return true;
        if (id.StartedUtc == DateTime.MinValue) return Resolve(id.Pid)?.Name == id.Name;
        var handle = OpenProcess(QueryLimited, false, id.Pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            return GetExitCodeProcess(handle, out var code) && code == 259 /* still active */
                && GetProcessTimes(handle, out var created, out _, out _, out _)
                && DateTime.FromFileTimeUtc(created) == id.StartedUtc;
        }
        finally { CloseHandle(handle); }
    }

    /// <summary>Returns a lookup for the current window state of each PID.</summary>
    public static Func<int, Presence> Snapshot()
    {
        var windowed = new HashSet<int>();
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && GetWindowTextLengthW(window) > 0)
            {
                GetWindowThreadProcessId(window, out var pid);
                windowed.Add(pid);
            }
            return true;
        }, IntPtr.Zero);
        GetWindowThreadProcessId(GetForegroundWindow(), out var front);
        return pid => pid == front ? Presence.Foreground
            : windowed.Contains(pid) ? Presence.Windowed : Presence.Background;
    }
}
