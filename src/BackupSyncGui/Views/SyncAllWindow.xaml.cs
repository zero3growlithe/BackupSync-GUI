using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using BackupSyncGui.Models;
using BackupSyncGui.Services;

namespace BackupSyncGui.Views;

/// <summary>
/// Runs one sync pass for every configuration, one at a time, and reports the result. Each sync keeps its own
/// console window, so the bars here follow the progress file the engine writes rather than its output.
/// </summary>
public partial class SyncAllWindow : Window
{
    private readonly List<ConfigurationListItem> _items;

    private readonly DispatcherTimer _progressTimer;

    private bool _stopRequested;

    private string? _progressFilePath;

    public SyncAllWindow(IReadOnlyList<ConfigurationListItem> items)
    {
        InitializeComponent();
        _items = new List<ConfigurationListItem>(items);
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _progressTimer.Tick += ProgressTimer_Tick;
        Loaded += SyncAllWindow_Loaded;
    }

    public int CompletedCount { get; private set; }

    public int FailedCount { get; private set; }

    public int SkippedCount { get; private set; }

    private async void SyncAllWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string powerShellFolder = App.Instance.PowerShellFolder;
            for (int index = 0; index < _items.Count; index++)
            {
                ConfigurationListItem item = _items[index];

                if (_stopRequested)
                {
                    SkippedCount += _items.Count - index;
                    AddResult("Stopped by request; " + (_items.Count - index) + " configuration(s) not synced.");
                    break;
                }
                if (!item.CanSync)
                {
                    SkippedCount++;
                    AddResult("Skipped " + item.DisplayName + " — " + (item.ErrorMessage ?? "not configured."));
                    continue;
                }

                ProgressTextBlock.Text = "Syncing " + (index + 1) + " of " + _items.Count + ": " + item.DisplayName;
                AddResult("→ " + item.DisplayName + "  (" + item.DestinationPath + ")");
                string progressFile = SyncProgressReader.CreatePath();
                try
                {
                    ResetProgressDisplay();
                    StartProgressPolling(progressFile);
                    using Process? process = BackupSyncProcessRunner.RunSyncOnly(
                        powerShellFolder,
                        item.SourcePath,
                        progressFile);
                    if (process is null)
                    {
                        FailedCount++;
                        AddResult("   could not start Windows PowerShell");
                        continue;
                    }
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(true);
                    if (process.ExitCode == 0)
                    {
                        CompletedCount++;
                        AddResult("   finished");
                    }
                    else
                    {
                        FailedCount++;
                        AddResult("   failed with exit code " + process.ExitCode);
                    }
                }
                catch (Exception exception)
                {
                    CrashLog.Write(exception);
                    FailedCount++;
                    AddResult("   failed: " + exception.Message);
                }
                finally
                {
                    // The console window can still be held open by a conflict prompt; the file is ours alone.
                    StopProgressPolling();
                    SyncProgressReader.TryDelete(progressFile);
                }
            }

            OverallProgressBar.Value = 100;
            OverallTextBlock.Text = string.Empty;
            FileProgressBar.Visibility = Visibility.Collapsed;
            FileTextBlock.Visibility = Visibility.Collapsed;
            ProgressTextBlock.Text = "Done: " + CompletedCount + " synced, " + FailedCount + " failed, " + SkippedCount + " skipped.";
            StopButton.IsEnabled = false;
            CloseButton.IsEnabled = true;
            CloseButton.Focus();
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            StopProgressPolling();
            ProgressTextBlock.Text = "The batch stopped: " + exception.Message;
            StopButton.IsEnabled = false;
            CloseButton.IsEnabled = true;
        }
    }

    private void StartProgressPolling(string progressFile)
    {
        _progressFilePath = progressFile;
        _progressTimer.Start();
        UpdateProgressDisplay();
    }

    private void StopProgressPolling()
    {
        _progressTimer.Stop();
        _progressFilePath = null;
    }

    private void ProgressTimer_Tick(object? sender, EventArgs e)
    {
        UpdateProgressDisplay();
    }

    /// <summary>
    /// Reads the newest line the engine wrote. A missing or half-written file leaves the bars where they are:
    /// the engine started a few milliseconds ago, or it is between two files.
    /// </summary>
    private void UpdateProgressDisplay()
    {
        if (_progressFilePath is null)
        {
            return;
        }
        SyncProgress? progress = SyncProgressReader.TryRead(_progressFilePath);
        if (progress is null)
        {
            return;
        }
        OverallProgressBar.Value = Math.Clamp(progress.Percent, 0, 100);
        OverallTextBlock.Text = progress.Status;
        if (progress.HasCurrentFile)
        {
            FileProgressBar.Visibility = Visibility.Visible;
            FileTextBlock.Visibility = Visibility.Visible;
            FileProgressBar.Value = Math.Clamp(progress.FilePercent, 0, 100);
            FileTextBlock.Text = SyncProgressReader.DescribeCurrentFile(progress);
        }
        else
        {
            FileProgressBar.Visibility = Visibility.Collapsed;
            FileTextBlock.Visibility = Visibility.Collapsed;
        }
    }

    private void ResetProgressDisplay()
    {
        OverallProgressBar.Value = 0;
        OverallTextBlock.Text = string.Empty;
        FileProgressBar.Value = 0;
        FileProgressBar.Visibility = Visibility.Collapsed;
        FileTextBlock.Text = string.Empty;
        FileTextBlock.Visibility = Visibility.Collapsed;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _stopRequested = true;
        StopButton.IsEnabled = false;
        ProgressTextBlock.Text = "Stopping after the current configuration…";
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void AddResult(string message)
    {
        ResultsListBox.Items.Add(message);
        if (ResultsListBox.Items.Count > 0)
        {
            ResultsListBox.ScrollIntoView(ResultsListBox.Items[ResultsListBox.Items.Count - 1]);
        }
    }
}
