using System.IO;
using System.Security.Principal;
using Microsoft.Win32.TaskScheduler;

namespace NiteMetrics.App.Services;

/// <summary>
/// Manages elevated autostart via Windows Task Scheduler (highest privileges, interactive logon, no UAC prompt).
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

        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine executable path.");
        string currentUser = WindowsIdentity.GetCurrent().Name;

        TaskDefinition td = ts.NewTask();
        td.RegistrationInfo.Description = "Starts NiteMetrics lightweight hardware & ETW FPS monitor at logon.";
        td.RegistrationInfo.Author = currentUser;

        td.Principal.UserId = currentUser;
        td.Principal.LogonType = TaskLogonType.InteractiveToken;
        td.Principal.RunLevel = TaskRunLevel.Highest;

        td.Settings.Enabled = true;
        td.Settings.DisallowStartIfOnBatteries = false;
        td.Settings.StopIfGoingOnBatteries = false;
        td.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        td.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        td.Settings.Priority = System.Diagnostics.ProcessPriorityClass.Normal;

        td.Triggers.Add(new LogonTrigger
        {
            UserId = currentUser,
            Delay = TimeSpan.FromSeconds(5)
        });

        td.Actions.Add(new ExecAction(exePath, "--minimized", Path.GetDirectoryName(exePath)));

        ts.RootFolder.RegisterTaskDefinition(
            TaskName,
            td,
            TaskCreation.CreateOrUpdate,
            currentUser,
            null,
            TaskLogonType.InteractiveToken);
    }
}
