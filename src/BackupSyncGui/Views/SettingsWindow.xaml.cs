using System;
using System.Windows;
using System.Windows.Media;
using BackupSyncGui.Services;

namespace BackupSyncGui.Views;

/// <summary>
/// Settings that belong to this PC: the Windows logon task, the notification-area behaviour and the
/// folder the PowerShell scripts live in. The per-configuration "sync at start-up" flags live in the
/// main window's details panel, beside the configuration they belong to.
/// </summary>
public partial class SettingsWindow : Window
{
    private bool _loading;

    public SettingsWindow()
    {
        InitializeComponent();
        _loading = true;
        AppSettings settings = App.Instance.SettingsService.Settings;
        RunSyncAtLogonCheckBox.IsChecked = settings.RunSyncAtLogon;
        StartInTrayCheckBox.IsChecked = settings.StartInTray;
        CloseToTrayCheckBox.IsChecked = settings.CloseToTray;
        ScriptsFolderTextBlock.Text = App.Instance.PowerShellFolder;
        _loading = false;
        DescribeAutostartState();
    }

    /// <summary>True when the scripts folder was changed, so the main window reloads its list.</summary>
    public bool ScriptsFolderChanged { get; private set; }

    // ── Windows logon ──────────────────────────────────────────────────────

    private void RunSyncAtLogon_Click(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        bool enabled = RunSyncAtLogonCheckBox.IsChecked == true;
        if (!App.Instance.Autostart.Apply(enabled, out string message))
        {
            // The task is the truth: a checkbox that could not be honoured must not claim it was.
            _loading = true;
            RunSyncAtLogonCheckBox.IsChecked = !enabled;
            _loading = false;
            AutostartStatusTextBlock.Text = message;
            AutostartStatusTextBlock.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }
        App.Instance.SettingsService.SetRunSyncAtLogon(enabled);
        AutostartStatusTextBlock.Text = message;
        AutostartStatusTextBlock.Foreground = (Brush)FindResource("TextMutedBrush");
    }

    private void DescribeAutostartState()
    {
        App.Instance.Autostart.IsEnabled(out string message);
        AutostartStatusTextBlock.Text = message;
        AutostartStatusTextBlock.Foreground = (Brush)FindResource("TextMutedBrush");
    }

    // ── Notification area ──────────────────────────────────────────────────

    private void TrayOption_Click(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        App.Instance.SettingsService.SetTrayOptions(
            StartInTrayCheckBox.IsChecked == true,
            CloseToTrayCheckBox.IsChecked == true);
        // The icon is created or removed right here, so the option takes effect without a restart.
        App.Instance.ApplyTrayRequirement();
    }

    // ── Scripts folder ─────────────────────────────────────────────────────

    private void ChangeScriptsFolder_Click(object sender, RoutedEventArgs e)
    {
        string? selected = ShellInterop.BrowseForFolder(
            "Select the folder that contains the BackupSync PowerShell scripts",
            App.Instance.PowerShellFolder);
        if (selected is null)
        {
            return;
        }
        if (!ScriptLocator.IsValidFolder(selected))
        {
            MessageBox.Show(
                this,
                "That folder does not contain " + ScriptLocator.EngineFileName + ", " +
                ScriptLocator.CommonFileName + ", " + ScriptLocator.StartScriptFileName + ", " +
                ScriptLocator.CopyScriptFileName + " and " + ScriptLocator.LinkScriptFileName + ".",
                "BackupSync",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }
        App.Instance.UpdatePowerShellFolder(selected);
        ScriptsFolderTextBlock.Text = selected;
        ScriptsFolderChanged = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
