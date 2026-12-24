using System.Diagnostics;
using System.IO;
using Microsoft.Win32.TaskScheduler;

namespace NiteMetrics.App.Services;

/// <summary>
/// Manages elevated autostart via Windows Task Scheduler (highest privileges, no UAC prompt at logon).
/// </summary>
public static class StartupTaskService
{
    private const string TaskName = "NiteMetrics";

    public static bool IsEnabled()
    {
        try
        {
            using var ts = new TaskService();
            return ts.FindTask(TaskName) != null;
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var ts = new TaskService();
        if (!enabled)
        {
            ts.RootFolder.DeleteTask(TaskName, exceptionOnNotExists: false);
            return;
        }

        string exePath = Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("Unable to determine executable path.");

        TaskDefinition td = ts.NewTask();
        td.RegistrationInfo.Description = "Starts NiteMetrics lightweight hardware & ETW FPS monitor at logon.";
        td.Principal.RunLevel = TaskRunLevel.Highest;
        td.Settings.DisallowStartIfOnBatteries = false;
        td.Settings.StopIfGoingOnBatteries = false;
        td.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        td.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;

        td.Triggers.Add(new LogonTrigger { UserId = Environment.UserName });
        td.Actions.Add(new ExecAction(exePath, "--minimized", Path.GetDirectoryName(exePath)));

        ts.RootFolder.RegisterTaskDefinition(TaskName, td);
    }
}
