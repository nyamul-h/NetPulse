using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NetPulse.Core;

namespace NetPulse.App.Services;

/// <summary>Blocks a program with a pair of Windows Firewall rules. Needs administrator rights.</summary>
public static class Firewall
{
    /// <returns>Why this program must not be blocked, or null if it may be.</returns>
    public static string? Refusal(string path)
    {
        if (path == "") return "The program's location is not known.";
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + Path.DirectorySeparatorChar;
        if (path.StartsWith(windows, StringComparison.OrdinalIgnoreCase))
            return "This is part of Windows. Blocking it could break your internet connection.";
        if (string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            return "This is NetPulse itself.";
        if (path.Contains('"')) return "The program's location is not valid.";
        return null;
    }

    // The uninstaller removes every rule whose name starts with "NetPulse block ".
    static string RuleName(string path)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())), 0, 8);
        return "NetPulse block " + hash;
    }

    public static bool Block(string path)
    {
        if (Refusal(path) != null) return false;
        Unblock(path); // avoid duplicate rules
        var name = RuleName(path);
        bool ok = Netsh($"add rule name=\"{name}\" dir=out action=block program=\"{path}\" enable=yes") &&
                  Netsh($"add rule name=\"{name}\" dir=in action=block program=\"{path}\" enable=yes");
        if (!ok) Unblock(path);
        return ok;
    }

    public static bool Unblock(string path) => Netsh($"delete rule name=\"{RuleName(path)}\"");

    public static bool IsBlocked(string path) => Netsh($"show rule name=\"{RuleName(path)}\"");

    static bool Netsh(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "netsh.exe"), "advfirewall firewall " + arguments)
            { CreateNoWindow = true, UseShellExecute = false })!;
            return process.WaitForExit(10000) && process.ExitCode == 0;
        }
        catch (Win32Exception ex)
        {
            Log.Error("netsh failed", ex);
            return false;
        }
    }
}
