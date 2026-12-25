using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BackupSyncGui.Services;

/// <summary>
/// "Run a sync when Windows logs on": a logon scheduled task that starts BackupSync with
/// <see cref="LogonArgument"/>. The argument is what tells the app it was started by Windows, so it can
/// stay out of the way (no window) and run the configurations marked "sync when BackupSync starts".
///
/// The task is registered through the ScheduledTasks module rather than schtasks.exe, because schtasks
/// cannot express the settings a logon app needs: Windows would otherwise default a new task to "start
/// only if the computer is on AC power" and "stop the task if it runs longer than three days".
/// No highest-privilege level is asked for: BackupSync copies files as the logged-on user, so the task
/// is registered without an elevation prompt.
/// </summary>
internal sealed class AutostartService
{
    public const string LogonArgument = "--login";

    private const string TaskName = "BackupSync sync at logon";

    private const int QueryTimeoutMilliseconds = 15000;

    private const int RegistrationTimeoutMilliseconds = 30000;

    /// <summary>True when the task exists, whatever its settings are.</summary>
    public bool IsEnabled(out string message)
    {
        ProcessCallResult result = ProcessRunner.Run(
            "schtasks.exe",
            new[] { "/Query", "/TN", TaskName },
            string.Empty,
            QueryTimeoutMilliseconds);
        bool exists = result.Started && !result.TimedOut && result.ExitCode == 0;
        message = exists
            ? "The logon task \"" + TaskName + "\" is registered."
            : "No logon task named \"" + TaskName + "\" exists.";
        return exists;
    }

    public bool Enable(out string message)
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable))
        {
            message = "The executable path could not be resolved, so the logon task was not registered.";
            return false;
        }

        ProcessCallResult result = ProcessRunner.RunPowerShellScript(BuildRegistrationScript(executable), RegistrationTimeoutMilliseconds);
        if (result.Started && !result.TimedOut && result.ExitCode == 0)
        {
            message = "Windows will launch BackupSync at logon (" + executable + " " + LogonArgument + ").";
            return true;
        }
        message = "The logon task could not be registered: " + Describe(result);
        return false;
    }

    public bool Disable(out string message)
    {
        // Ask first: schtasks reports a missing task with a localised message, so its exit code is the only
        // thing worth reading there, and "nothing to delete" is a success when the setting is off.
        if (!IsEnabled(out string _))
        {
            message = "There was no logon task to remove.";
            return true;
        }
        ProcessCallResult result = ProcessRunner.Run(
            "schtasks.exe",
            new[] { "/Delete", "/TN", TaskName, "/F" },
            string.Empty,
            QueryTimeoutMilliseconds);
        if (result.Started && !result.TimedOut && result.ExitCode == 0)
        {
            message = "The logon task was removed.";
            return true;
        }
        message = "The logon task could not be removed: " + Describe(result);
        return false;
    }

    /// <summary>Single writer: makes the task match the setting and reports what is live.</summary>
    public bool Apply(bool runAtLogon, out string message)
    {
        if (!runAtLogon)
        {
            return Disable(out message);
        }
        return Enable(out message);
    }

    private static string Describe(ProcessCallResult result)
    {
        if (!result.Started)
        {
            return "the command could not be started (" + result.Output + ")";
        }
        if (result.TimedOut)
        {
            return "it did not finish in time";
        }
        return string.IsNullOrWhiteSpace(result.Output)
            ? "exit code " + result.ExitCode
            : "exit code " + result.ExitCode + " — " + result.Output;
    }

    /// <summary>
    /// The registration script. AllowStartIfOnBatteries and DontStopIfGoingOnBatteries clear "start only
    /// if the computer is on AC power" and "stop on battery"; ExecutionTimeLimit Zero clears "stop the
    /// task if it runs longer than". RunLevel Limited keeps the task out of the administrator's hands.
    /// </summary>
    private static string BuildRegistrationScript(string executable)
    {
        string directory = Path.GetDirectoryName(executable) ?? string.Empty;
        StringBuilder script = new StringBuilder();
        script.Append("$ErrorActionPreference='Stop';");
        script.Append("$user=\"$env:USERDOMAIN\\$env:USERNAME\";");
        script.Append("$action=New-ScheduledTaskAction -Execute '");
        script.Append(EscapeQuotes(executable));
        script.Append("' -Argument '");
        script.Append(LogonArgument);
        script.Append("' -WorkingDirectory '");
        script.Append(EscapeQuotes(directory));
        script.Append("';");
        script.Append("$trigger=New-ScheduledTaskTrigger -AtLogOn -User $user;");
        script.Append("$principal=New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited;");
        script.Append("$settings=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries ");
        script.Append("-ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew;");
        script.Append("Register-ScheduledTask -TaskName '");
        script.Append(TaskName);
        script.Append("' -Action $action -Trigger $trigger -Principal $principal -Settings $settings ");
        script.Append("-Description 'BackupSync - sync the configurations marked for start-up at logon' -Force | Out-Null;");
        return script.ToString();
    }

    private static string EscapeQuotes(string value)
    {
        // Inside a PowerShell single-quoted string only the single quote needs doubling.
        return (value ?? string.Empty).Replace("'", "''");
    }
}
