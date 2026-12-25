using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BackupSyncGui.Models;
using BackupSyncGui.Services;
using BackupSyncGui.Views;

namespace BackupSyncGui;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ConfigurationListItem> _items = new ObservableCollection<ConfigurationListItem>();

    /// <summary>True while the details pane is only displaying values, so the field handlers write nothing.</summary>
    private bool _fillingDetails;

    public MainWindow()
    {
        InitializeComponent();
        ConfigurationsListBox.ItemsSource = _items;
        Title = "BackupSync — build " + BuildInfo.ShortSha;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    // ── Tray behaviour ─────────────────────────────────────────────────────

    /// <summary>
    /// With "close to tray" on, the close button only hides the window: the process keeps running in the
    /// notification area, which is what makes a background sync at logon useful. Quitting from the tray
    /// menu sets <see cref="App.ExitRequested"/>, and that closes for real.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        TrayService? tray = App.Instance.Tray;
        if (!App.Instance.ExitRequested && tray is not null && App.Instance.SettingsService.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            tray.ShowBalloon(
                "BackupSync is still running",
                "It stays in the notification area. Right-click the icon and choose Exit to close it.");
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        App.Instance.NotifyMainWindowClosed();
    }

    // ── Called by the application ──────────────────────────────────────────

    /// <summary>Shows the summary of the syncs the start-up pass ran.</summary>
    internal void ReportStartupSync(string summary)
    {
        if (!string.IsNullOrWhiteSpace(summary))
        {
            StatusFooterTextBlock.Text = summary;
        }
    }

    internal void ShowSettingsDialog()
    {
        SettingsWindow window = new SettingsWindow { Owner = this };
        window.ShowDialog();
        if (window.ScriptsFolderChanged)
        {
            _ = RefreshAsync();
        }
    }

    internal void StartSyncAll()
    {
        SyncAll_Click(this, new RoutedEventArgs());
    }

    // ── Loading ────────────────────────────────────────────────────────────

    private async Task RefreshAsync()
    {
        string? previousSelection = (ConfigurationsListBox.SelectedItem as ConfigurationListItem)?.SourcePath;
        List<string> sources = new List<string>(App.Instance.Registry.SourcePaths);

        List<ConfigurationListItem> loaded = await Task.Run(() =>
        {
            List<ConfigurationListItem> result = new List<ConfigurationListItem>();
            foreach (string source in sources)
            {
                result.Add(ConfigurationListItem.Load(source));
            }
            result.Sort((left, right) => string.Compare(left.DisplayName, right.DisplayName, StringComparison.OrdinalIgnoreCase));
            return result;
        });

        _items.Clear();
        foreach (ConfigurationListItem item in loaded)
        {
            _items.Add(item);
        }

        EmptyStatePanel.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HeaderSummaryTextBlock.Text = DescribeCounts();
        StatusFooterTextBlock.Text = "Scripts: " + App.Instance.PowerShellFolder + "   •   F5 refreshes the list";

        if (previousSelection is not null)
        {
            ConfigurationListItem? match = _items.FirstOrDefault(
                item => string.Equals(item.SourcePath, previousSelection, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                ConfigurationsListBox.SelectedItem = match;
                UpdateDetails();
                return;
            }
        }

        if (_items.Count > 0 && ConfigurationsListBox.SelectedItem is null)
        {
            ConfigurationsListBox.SelectedIndex = 0;
        }
        UpdateDetails();
    }

    private string DescribeCounts()
    {
        if (_items.Count == 0)
        {
            return "No configurations";
        }
        int unavailable = _items.Count(item => !item.IsValid);
        string text = _items.Count == 1 ? "1 configuration" : _items.Count + " configurations";
        if (unavailable > 0)
        {
            text += "  •  " + unavailable + " needing attention";
        }
        return text;
    }

    private void UpdateDetails()
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        bool hasSelection = item is not null;
        DetailsPanel.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        DetailsEmptyTextBlock.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;

        if (item is null)
        {
            return;
        }

        DetailIconImage.Source = item.Icon;
        DetailNameTextBlock.Text = item.DisplayName;
        DetailStatusTextBlock.Text = item.StatusText;
        DetailStatusTextBlock.Foreground = item.IsStatusWarning
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("TextMutedBrush");
        DetailSourceTextBlock.Text = item.SourcePath;
        DetailDestinationTextBlock.Text = string.IsNullOrWhiteSpace(item.DestinationPath) ? "—" : item.DestinationPath;
        DetailApplicationTextBlock.Text = item.ExecutableDisplayName
            + "  •  " + item.DelaySeconds + " s delay after close"
            + (item.SyncOnCloseOnly ? "  •  no sync before launch" : "  •  sync before launch too")
            + "  •  " + item.Recovery.Describe();
        DetailRulesTextBlock.Text = item.SelectionRuleCount == 0
            ? "All files (no selection rules)"
            : item.SelectionRuleCount + " selection rule(s) in " + ConfigurationFileService.FileName;

        DetailConfigurationTextBlock.Text = item.ErrorMessage ?? string.Empty;
        DetailConfigurationTextBlock.Visibility = item.IsValid ? Visibility.Collapsed : Visibility.Visible;

        SyncOnCloseOnlyCheck.IsChecked = item.SyncOnCloseOnly;
        SyncOnCloseOnlyCheck.IsEnabled = item.CanSync && !string.IsNullOrWhiteSpace(item.ExecutablePath);
        SyncOnStartCheck.IsChecked = App.Instance.SettingsService.IsSyncOnStart(item.SourcePath);
        SyncOnStartCheck.IsEnabled = item.CanSync;
        SyncSelectedButton.IsEnabled = item.CanSync;
        LaunchSelectedButton.IsEnabled = item.CanSync && !string.IsNullOrWhiteSpace(item.ExecutablePath);
        EditFiltersButton.IsEnabled = item.HasConfigurationFile;
        OpenSourceButton.IsEnabled = Directory.Exists(item.SourcePath);
        OpenDestinationButton.IsEnabled = !string.IsNullOrWhiteSpace(item.DestinationPath) && Directory.Exists(item.DestinationPath);
        ShowWorkers(item);
    }

    /// <summary>
    /// Fills the "files copied at once" list for the selected configuration. The guard keeps the
    /// SelectionChanged handler from writing the file while the list is only being displayed.
    /// </summary>
    private void ShowWorkers(ConfigurationListItem item)
    {
        _fillingDetails = true;
        try
        {
            WorkersCombo.Items.Clear();
            for (int value = 1; value <= 8; value++)
            {
                WorkersCombo.Items.Add(value);
            }
            int workers = item.Workers < 1 ? 1 : item.Workers;
            if (workers > 8)
            {
                WorkersCombo.Items.Add(workers);
            }
            WorkersCombo.SelectedItem = workers;
            WorkersCombo.IsEnabled = item.CanSync;
        }
        finally
        {
            _fillingDetails = false;
        }
        DetailWorkersTextBlock.Text = DescribeWorkers(item.Workers);
    }

    /// <summary>One line explaining what the chosen number does, so the list is not just a number.</summary>
    private static string DescribeWorkers(int workers)
    {
        if (workers <= 1)
        {
            return "Files are copied one at a time. Raise this when a sync spends most of its time waiting on the disk.";
        }
        return workers + " files are copied at the same time. Two to four suits an SSD; more than the disk can serve "
            + "just makes every copy slower, and the deletions and conflict questions still run one at a time.";
    }

    /// <summary>
    /// Stores the worker count as the "# Workers: N" comment in backup_setup.txt, which is where the engine
    /// reads it. The guard is set while the details pane is only displaying the value.
    /// </summary>
    private async void Workers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingDetails || WorkersCombo.SelectedItem is not int workers)
        {
            return;
        }
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null || !item.HasConfigurationFile || workers == item.Workers)
        {
            return;
        }

        try
        {
            BackupConfiguration configuration = ConfigurationFileService.Read(item.SourcePath);
            configuration.Workers = workers;
            string engineScript = ScriptLocator.GetScriptPath(App.Instance.PowerShellFolder, ScriptLocator.EngineFileName);
            ConfigurationFileService.Write(item.SourcePath, configuration, engineScript);
            await RefreshAsync();
            StatusFooterTextBlock.Text = workers <= 1
                ? "BackupSync will copy one file at a time when synchronizing " + item.DisplayName + "."
                : "BackupSync will copy " + workers + " files at once when synchronizing " + item.DisplayName + ".";
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            MessageBox.Show(this, exception.Message, "BackupSync", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Selection ──────────────────────────────────────────────────────────

    private void ConfigurationsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDetails();
    }

    private void ConfigurationsListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<ListBoxItem>(source) is null)
        {
            return;
        }
        ExecuteSelected();
    }

    private void ConfigurationsListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ExecuteSelected();
        }
    }

    /// <summary>F5 re-reads the registry and re-checks every folder, so drives that
    /// appeared or disappeared while the window was open are reflected at once.</summary>
    private async void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5)
        {
            return;
        }
        e.Handled = true;
        await RefreshAsync();
        StatusFooterTextBlock.Text = "Refreshed. " + DescribeCounts() + "   •   Scripts: " + App.Instance.PowerShellFolder;
    }

    /// <summary>
    /// Double click behaviour: run the generated launcher when it exists,
    /// otherwise just run the sync.
    /// </summary>
    private void ExecuteSelected()
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null || !item.CanSync)
        {
            return;
        }
        if (item.HasLauncher)
        {
            if (StartLauncher(item))
            {
                StatusFooterTextBlock.Text = "Started the launcher for " + item.DisplayName + ".";
            }
            return;
        }
        if (StartSyncOnly(item))
        {
            StatusFooterTextBlock.Text = "Started the sync for " + item.DisplayName + " (no launcher shortcut found).";
        }
    }

    /// <summary>
    /// Runs the sync and nothing else: this is what "Sync now" means, so the application is left alone even
    /// when the configuration has a launcher shortcut (that one also starts the program and waits for it).
    /// </summary>
    private void SyncSelected_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null || !item.CanSync)
        {
            return;
        }
        if (StartSyncOnly(item))
        {
            StatusFooterTextBlock.Text = "Started the sync for " + item.DisplayName + ".";
        }
    }

    // ── Header actions ─────────────────────────────────────────────────────

    private async void AddConfiguration_Click(object sender, RoutedEventArgs e)
    {
        SetupWizardWindow wizard = new SetupWizardWindow { Owner = this };
        bool? result = wizard.ShowDialog();
        if (result == true && wizard.ConfigurationSaved)
        {
            await RefreshAsync();
            StatusFooterTextBlock.Text = "Configuration saved for " + wizard.SavedSourcePath + ".";
        }
    }

    private async void CreateSyncedCopy_Click(object sender, RoutedEventArgs e)
    {
        CreateSyncedCopyWindow window = new CreateSyncedCopyWindow { Owner = this };
        bool? result = window.ShowDialog();
        if (result == true && window.ConfigurationCreated)
        {
            await RefreshAsync();
            StatusFooterTextBlock.Text = "Synced copy created: " + window.CreatedSourcePath +
                                         " is now kept in sync with " + window.CreatedDestinationPath + ".";
        }
    }

    private async void SyncAll_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0)
        {
            MessageBox.Show(this, "There are no configurations to sync yet.", "BackupSync", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        SyncAllWindow window = new SyncAllWindow(_items.ToList()) { Owner = this };
        window.ShowDialog();
        await RefreshAsync();
    }

    // ── Details actions ────────────────────────────────────────────────────

    private void LaunchSelected_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null || !item.CanSync)
        {
            return;
        }
        if (StartLauncher(item))
        {
            StatusFooterTextBlock.Text = "Started the launcher for " + item.DisplayName + ".";
        }
    }

    /// <summary>Starts the sync pass alone, without the application and without the post-close wait.</summary>
    private bool StartSyncOnly(ConfigurationListItem item)
    {
        try
        {
            BackupSyncProcessRunner.RunSyncOnly(App.Instance.PowerShellFolder, item.SourcePath);
            return true;
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            MessageBox.Show(this, exception.Message, "BackupSync", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>Starts the launcher shortcut, or the launcher script when the shortcut is missing.</summary>
    private bool StartLauncher(ConfigurationListItem item)
    {
        try
        {
            if (item.HasLauncher)
            {
                BackupSyncProcessRunner.StartShortcut(item.LauncherPath);
            }
            else
            {
                BackupSyncProcessRunner.RunLauncher(App.Instance.PowerShellFolder, item.SourcePath);
            }
            return true;
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            MessageBox.Show(this, exception.Message, "BackupSync", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>
    /// Stores whether the launcher synchronizes before the application starts. The choice lives in the
    /// configuration file as a "# Launch: sync on close only" comment, so every shortcut honours it too.
    /// </summary>
    private async void SyncOnCloseOnly_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null || !item.HasConfigurationFile)
        {
            return;
        }

        try
        {
            BackupConfiguration configuration = ConfigurationFileService.Read(item.SourcePath);
            configuration.SyncOnCloseOnly = SyncOnCloseOnlyCheck.IsChecked == true;
            string engineScript = ScriptLocator.GetScriptPath(App.Instance.PowerShellFolder, ScriptLocator.EngineFileName);
            ConfigurationFileService.Write(item.SourcePath, configuration, engineScript);
            await RefreshAsync();
            StatusFooterTextBlock.Text = configuration.SyncOnCloseOnly
                ? "The launcher for " + item.DisplayName + " will synchronize only after the application closes."
                : "The launcher for " + item.DisplayName + " will synchronize before and after the application.";
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            MessageBox.Show(this, exception.Message, "BackupSync", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Stores whether this configuration is synced whenever BackupSync starts. The flag is a per-PC
    /// setting in settings.json, never a line in backup_setup.txt: the pair travels between machines, the
    /// decision to sync it at start-up belongs to this one.
    /// </summary>
    private void SyncOnStart_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null)
        {
            return;
        }
        bool enabled = SyncOnStartCheck.IsChecked == true;
        App.Instance.SettingsService.SetSyncOnStart(item.SourcePath, enabled);
        StatusFooterTextBlock.Text = enabled
            ? item.DisplayName + " is synced whenever BackupSync starts."
            : item.DisplayName + " is no longer synced at start-up.";
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null)
        {
            return;
        }
        ShellInterop.OpenFolder(item.SourcePath);
    }

    private void OpenDestination_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null || string.IsNullOrWhiteSpace(item.DestinationPath))
        {
            return;
        }
        ShellInterop.OpenFolder(item.DestinationPath);
    }

    private async void EditFilters_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null || !item.HasConfigurationFile)
        {
            return;
        }

        try
        {
            BackupConfiguration configuration = ConfigurationFileService.Read(item.SourcePath);
            string rulesText = configuration.RuleLines.Count == 0
                ? ConfigurationFileService.DefaultRulesText
                : string.Join(Environment.NewLine, configuration.RuleLines);

            FilterEditorWindow window = new FilterEditorWindow { Owner = this };
            window.Initialize(item.DisplayName, rulesText, item.SourcePath);
            if (window.ShowDialog() != true)
            {
                return;
            }

            configuration.RuleLines = window.RuleLines;
            string engineScript = ScriptLocator.GetScriptPath(App.Instance.PowerShellFolder, ScriptLocator.EngineFileName);
            ConfigurationFileService.Write(item.SourcePath, configuration, engineScript);
            await RefreshAsync();
            StatusFooterTextBlock.Text = "Selection rules saved for " + item.DisplayName + ".";
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            MessageBox.Show(this, exception.Message, "BackupSync", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationListItem? item = ConfigurationsListBox.SelectedItem as ConfigurationListItem;
        if (item is null)
        {
            return;
        }

        RemoveConfigurationWindow window = new RemoveConfigurationWindow { Owner = this };
        window.Initialize(item.DisplayName, item.SourcePath);
        if (window.ShowDialog() != true)
        {
            return;
        }

        try
        {
            if (window.DeleteShortcutFiles)
            {
                foreach (string file in ShortcutService.GetApplicationFiles(item.SourcePath))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception exception)
                    {
                        CrashLog.Write(exception);
                    }
                }
            }
            if (window.DeleteConfigurationFile)
            {
                string configurationPath = ConfigurationFileService.GetPath(item.SourcePath);
                if (File.Exists(configurationPath))
                {
                    File.Delete(configurationPath);
                }
            }

            App.Instance.Registry.Remove(item.SourcePath);
            // The per-PC start-up flag must not outlive the configuration in the list.
            App.Instance.SettingsService.SetSyncOnStart(item.SourcePath, false);
            await RefreshAsync();
            StatusFooterTextBlock.Text = "Removed " + item.DisplayName + " from the list.";
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            MessageBox.Show(this, exception.Message, "BackupSync", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Footer ─────────────────────────────────────────────────────────────

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ShowSettingsDialog();
    }

    // ── Visual tree helper ─────────────────────────────────────────────────

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }
            current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }
}
