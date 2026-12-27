using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using NetPulse.Core;

namespace NetPulse.App.Services;

/// <summary>
/// Start with Windows. An elevated scheduled task (no UAC prompt at logon) is only created when the
/// program is installed under Program Files. Elevating a file in a user-writable folder at every logon
/// would let any other program replace it and gain administrator rights.
/// </summary>
public static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "NetPulse";

    static string Exe => Environment.ProcessPath!;

    static bool InProgramFiles => Exe.StartsWith(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase);

    /// <returns>A sentence describing what was set up.</returns>
    public static string Apply(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (!enabled)
        {
            key.DeleteValue(Name, false);
            if (Schtasks("/Query", "/TN", Name) == 0 && Schtasks("/Delete", "/TN", Name, "/F") != 0)
                throw new UnauthorizedAccessException("Run NetPulse as administrator to remove its startup task.");
            return "NetPulse will not start with Windows.";
        }

        if (MonitorService.IsElevated && InProgramFiles && CreateTask())
        {
            key.DeleteValue(Name, false);
            return "NetPulse will start with Windows, with per-app monitoring.";
        }
        key.SetValue(Name, $"\"{Exe}\" --tray");
        return "NetPulse will start with Windows without administrator rights. For per-app monitoring at startup, " +
               "install it, run it as administrator, then turn this option off and on.";
    }

    // Registered from XML because the command-line defaults stop a task after 3 days and on battery power.
    static bool CreateTask()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = SecurityElement.Escape(identity.Name);
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author">
                <UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel>
              </Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{SecurityElement.Escape(Exe)}</Command><Arguments>--tray</Arguments></Exec>
              </Actions>
            </Task>
            """;
        // Kept under Program Files, where other programs cannot swap the file before it is read.
        var file = Path.Combine(Path.GetDirectoryName(Exe)!, "startup-task.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            return Schtasks("/Create", "/TN", Name, "/XML", file, "/F") == 0;
        }
        finally { File.Delete(file); }
    }

    static int Schtasks(params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
            {
                CreateNoWindow = true,
                UseShellExecute = false
            };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var process = Process.Start(info)!;
            return process.WaitForExit(10000) ? process.ExitCode : -1;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Error("schtasks failed", ex);
            return -1;
        }
    }
}
