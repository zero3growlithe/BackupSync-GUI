using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace BackupSyncGui.Services;

internal sealed class ProcessCallResult
{
    public bool Started { get; init; }

    public bool TimedOut { get; init; }

    public int ExitCode { get; init; } = -1;

    public string Output { get; init; } = string.Empty;
}

/// <summary>
/// Runs a short-lived console tool with no window of its own, drains both pipes and never waits
/// forever. Used by the autostart task registration, which talks to schtasks and PowerShell.
/// </summary>
internal static class ProcessRunner
{
    public static ProcessCallResult Run(string fileName, IEnumerable<string> arguments, string workingDirectory, int timeoutMilliseconds)
    {
        try
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(fileName);
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.RedirectStandardInput = true;
            startInfo.WorkingDirectory = workingDirectory;
            foreach (string argument in arguments)
            {
                // ArgumentList quotes each argument itself, so paths with spaces and quotes survive.
                startInfo.ArgumentList.Add(argument);
            }

            using Process? process = new Process { StartInfo = startInfo };
            if (process is null)
            {
                return new ProcessCallResult { Started = false };
            }

            // Reading both pipes asynchronously keeps a full stderr buffer from blocking the child.
            StringBuilder output = new StringBuilder();
            process.OutputDataReceived += (sender, args) =>
            {
                if (args.Data is not null)
                {
                    lock (output)
                    {
                        output.AppendLine(args.Data);
                    }
                }
            };
            process.ErrorDataReceived += (sender, args) =>
            {
                if (args.Data is not null)
                {
                    lock (output)
                    {
                        output.AppendLine(args.Data);
                    }
                }
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // Anything that tries to prompt gets an immediate end of input instead of a hang.
            process.StandardInput.Close();

            bool exited = process.WaitForExit(timeoutMilliseconds);
            if (!exited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // The process may have exited between the check and the kill.
                }
                return new ProcessCallResult { Started = true, TimedOut = true, Output = Snapshot(output) };
            }
            process.WaitForExit();
            return new ProcessCallResult
            {
                Started = true,
                ExitCode = process.ExitCode,
                Output = Snapshot(output),
            };
        }
        catch (Exception exception)
        {
            return new ProcessCallResult { Started = false, Output = exception.Message };
        }
    }

    private static string Snapshot(StringBuilder output)
    {
        lock (output)
        {
            return output.ToString().Trim();
        }
    }

    /// <summary>Runs a PowerShell script through -EncodedCommand, so no path is ever parsed by a shell.</summary>
    public static ProcessCallResult RunPowerShellScript(string script, int timeoutMilliseconds)
    {
        // -EncodedCommand takes UTF-16LE base64: quotes, spaces and backslashes stay out of the command line.
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return Run(
            "powershell.exe",
            new[]
            {
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-EncodedCommand",
                encoded,
            },
            string.Empty,
            timeoutMilliseconds);
    }
}
