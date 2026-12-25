using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BackupSyncGui.Services;

namespace BackupSyncGui;

public partial class App : Application
{
    private MainWindow? _window;

    private bool _loginLaunch;

    internal AppSettingsService SettingsService { get; private set; } = null!;

    internal ConfigurationRegistry Registry { get; private set; } = null!;

    internal AutostartService Autostart { get; } = new AutostartService();

    internal TrayService? Tray { get; private set; }

    public string PowerShellFolder { get; private set; } = string.Empty;

    public static App Instance => (App)Current;

    /// <summary>True once the user asked to quit, so the close button really closes.</summary>
    internal bool ExitRequested { get; private set; }

    /// <summary>True when the tray icon is the only reason the process keeps running.</summary>
    internal bool TrayWanted
    {
        get
        {
            AppSettings settings = SettingsService.Settings;
            return settings.StartInTray || settings.CloseToTray || _loginLaunch;
        }
    }

    public void UpdatePowerShellFolder(string folder)
    {
        PowerShellFolder = folder;
        SettingsService.SetPowerShellFolder(folder);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        // The window can be hidden on purpose (tray, or a launch by Windows at logon), so the process
        // ends only when the user asks for it.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _loginLaunch = HasArgument(e.Args, AutostartService.LogonArgument);

        try
        {
            SettingsService = new AppSettingsService();
            Registry = new ConfigurationRegistry();

            string? folder = ScriptLocator.ResolveFolder(SettingsService.Settings.PowerShellFolder);
            if (folder is null)
            {
                folder = PromptForPowerShellFolder();
                if (folder is null)
                {
                    Shutdown();
                    return;
                }
            }
            UpdatePowerShellFolder(folder);

            // The logon task is re-registered on every start, so a task written by an older build picks up
            // the current settings without anybody touching the checkbox again.
            if (SettingsService.Settings.RunSyncAtLogon)
            {
                Autostart.Apply(true, out string _);
            }

            ApplyTrayRequirement();

            MainWindow window = new MainWindow();
            _window = window;
            MainWindow = window;
            if (!_loginLaunch && !SettingsService.Settings.StartInTray)
            {
                window.Show();
            }

            _ = RunStartupSyncsAsync();
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            MessageBox.Show(
                "BackupSync could not start.\n\n" + exception.Message,
                "BackupSync",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
        }
    }

    // ── Tray ────────────────────────────────────────────────────────────────

    /// <summary>Creates or removes the tray icon to match the settings, and wires its menu.</summary>
    internal void ApplyTrayRequirement()
    {
        bool wanted = TrayWanted;
        if (wanted && Tray is null)
        {
            TrayService tray = new TrayService();
            // BeginInvoke, not Invoke: the tray thread must never wait for the dispatcher, because tearing
            // the tray icon down waits for the tray thread. Invoke would deadlock the exit.
            tray.ShowWindowRequested += () => Dispatcher.BeginInvoke(new Action(ShowMainWindow));
            tray.SyncAllRequested += () => Dispatcher.BeginInvoke(new Action(SyncAllFromTray));
            tray.SettingsRequested += () => Dispatcher.BeginInvoke(new Action(ShowSettings));
            tray.ExitRequested += () => Dispatcher.BeginInvoke(new Action(ExitApplication));
            Tray = tray;
            return;
        }
        if (!wanted && Tray is not null)
        {
            Tray.Dispose();
            Tray = null;
        }
    }

    internal void ShowMainWindow()
    {
        if (_window is null)
        {
            return;
        }
        if (!_window.IsVisible)
        {
            _window.Show();
        }
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }
        _window.Activate();
        _window.Focus();
    }

    internal void ShowSettings()
    {
        if (_window is null)
        {
            return;
        }
        ShowMainWindow();
        _window.ShowSettingsDialog();
    }

    private void SyncAllFromTray()
    {
        ShowMainWindow();
        _window?.StartSyncAll();
    }

    /// <summary>The main window really closed: nothing is left to keep the process alive.</summary>
    internal void NotifyMainWindowClosed()
    {
        _window = null;
        Tray?.Dispose();
        Tray = null;
        Shutdown();
    }

    internal void ExitApplication()
    {
        ExitRequested = true;
        if (_window is not null && _window.IsLoaded)
        {
            _window.Close();
            return;
        }
        // A window that was never shown (logon launch, start in tray) has nothing to close: end the
        // process directly instead of waiting for a Closed event that may never come.
        _window = null;
        Tray?.Dispose();
        Tray = null;
        Shutdown();
    }

    // ── Sync on start ───────────────────────────────────────────────────────

    /// <summary>
    /// Synchronises the configurations marked "sync when BackupSync starts", one after the other. It runs
    /// on every start, so the logon task only has to start the program. Each run keeps its own console
    /// window: the engine asks questions about conflicts there, and a hidden run would wait forever for
    /// an answer nobody can see.
    /// </summary>
    private async Task RunStartupSyncsAsync()
    {
        List<string> sources = new List<string>(SettingsService.Settings.SyncOnStartSources);
        if (sources.Count == 0)
        {
            return;
        }

        int succeeded = 0;
        List<string> failed = new List<string>();
        foreach (string source in sources)
        {
            if (!ConfigurationFileService.Exists(source))
            {
                continue;
            }
            try
            {
                using Process? process = BackupSyncProcessRunner.RunSyncOnly(PowerShellFolder, source);
                if (process is null)
                {
                    failed.Add(Path.GetFileName(source));
                    continue;
                }
                await process.WaitForExitAsync().ConfigureAwait(true);
                if (process.ExitCode == 0)
                {
                    succeeded++;
                }
                else
                {
                    failed.Add(Path.GetFileName(source));
                }
            }
            catch (Exception exception)
            {
                CrashLog.Write(exception);
                failed.Add(Path.GetFileName(source));
            }
        }

        string summary = DescribeStartupSync(succeeded, failed);
        _window?.ReportStartupSync(summary);
        Tray?.ShowBalloon("BackupSync", summary);
    }

    private static string DescribeStartupSync(int succeeded, List<string> failed)
    {
        string text = succeeded == 0
            ? "No configuration was synced at start-up."
            : (succeeded == 1 ? "1 configuration synced" : succeeded + " configurations synced") + " at start-up.";
        if (failed.Count > 0)
        {
            text += " Failed: " + string.Join(", ", failed) + ".";
        }
        return text;
    }

    // ── Startup helpers ─────────────────────────────────────────────────────

    private static bool HasArgument(string[] arguments, string expected)
    {
        return arguments.Any(argument => string.Equals(argument, expected, StringComparison.OrdinalIgnoreCase));
    }

    private string? PromptForPowerShellFolder()
    {
        while (true)
        {
            MessageBoxResult answer = MessageBox.Show(
                "The BackupSync PowerShell scripts were not found next to this application.\n\n" +
                "Locate the folder that contains BackupSync.ps1, BackupSync.Common.ps1 and Start-BackupSync.ps1.",
                "BackupSync",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information);
            if (answer != MessageBoxResult.OK)
            {
                return null;
            }

            string? selected = ShellInterop.BrowseForFolder(
                "Select the folder that contains the BackupSync PowerShell scripts",
                ScriptLocator.FindDefaultCandidate());
            if (selected is null)
            {
                return null;
            }
            if (ScriptLocator.IsValidFolder(selected))
            {
                return selected;
            }
            MessageBox.Show(
                "That folder does not contain BackupSync.ps1, BackupSync.Common.ps1 and Start-BackupSync.ps1.",
                "BackupSync",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write(e.Exception);
        MessageBox.Show(
            "An unexpected error occurred.\n\n" + e.Exception.Message +
            "\n\nDetails were written to:\n" + CrashLog.FilePath,
            "BackupSync",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
