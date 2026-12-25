using System;
using System.Collections.Generic;
using System.IO;
using BackupSyncGui.Services;

namespace BackupSyncGui.Models;

/// <summary>
/// Parsed representation of one source folder's backup_setup.txt.
/// </summary>
internal sealed class BackupConfiguration
{
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>Destination exactly as written on line 1.</summary>
    public string RawDestinationLine { get; set; } = string.Empty;

    /// <summary>Destination with environment variables expanded and made absolute.</summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>Executable exactly as written on line 2, empty for manual sync.</summary>
    public string ExecutableLine { get; set; } = string.Empty;

    /// <summary>Executable with environment variables expanded and made absolute.</summary>
    public string ResolvedExecutablePath { get; set; } = string.Empty;

    public int DelaySeconds { get; set; } = 10;

    /// <summary>
    /// How many files the engine copies at once, from the "# Workers: N" comment. One means the plain
    /// one-file-at-a-time loop, which is what every configuration written before the setting existed gets.
    /// </summary>
    public int Workers { get; set; } = 1;

    /// <summary>
    /// True when the configuration carries the "# Launch: sync on close" marker: the launcher then starts
    /// the application without synchronizing first and leaves the whole sync to the run after it closes.
    /// It is a comment, so the setting stays invisible to the positional parser (and to older engines).
    /// </summary>
    public bool SyncOnCloseOnly { get; set; }

    /// <summary>
    /// How long the copies in ".backup_sync_recovery" are kept, from the "# Recovery: keep ..." comment.
    /// Everything is kept when the comment is missing, which is what older configuration files do.
    /// </summary>
    public RecoveryRetention Recovery { get; set; } = RecoveryRetention.KeepEverything;

    /// <summary>Everything after the positional settings, minus the "# Script:" comment.</summary>
    public List<string> RuleLines { get; set; } = new List<string>();

    public string? ScriptComment { get; set; }

    public bool HasExecutable => !string.IsNullOrWhiteSpace(ExecutableLine);

    public string ExecutableDisplayName =>
        HasExecutable ? Path.GetFileName(ResolvedExecutablePath) : "Manual sync only";

    public int SelectionRuleCount => ConfigurationFileService.CountSelectionRules(RuleLines);
}

/// <summary>Retention of the recovery copies: unlimited, the last <see cref="Value"/> runs, or the last days.</summary>
internal enum RecoveryRetentionMode
{
    KeepEverything,
    KeepRuns,
    KeepDays,
}

/// <summary>One retention choice: the mode plus the number it applies to (runs or days).</summary>
internal sealed class RecoveryRetention
{
    /// <summary>A fresh instance each time, so a caller cannot change the default by accident.</summary>
    public static RecoveryRetention KeepEverything => new RecoveryRetention(RecoveryRetentionMode.KeepEverything, 0);

    public RecoveryRetention()
    {
    }

    public RecoveryRetention(RecoveryRetentionMode mode, int value)
    {
        Mode = mode;
        Value = value;
    }

    public RecoveryRetentionMode Mode { get; set; }

    /// <summary>Runs or days, depending on <see cref="Mode"/>; ignored for <see cref="RecoveryRetentionMode.KeepEverything"/>.</summary>
    public int Value { get; set; } = 20;

    public bool IsUnlimited => Mode == RecoveryRetentionMode.KeepEverything;

    /// <summary>Text for the details pane and the status bar.</summary>
    public string Describe()
    {
        return Mode switch
        {
            RecoveryRetentionMode.KeepRuns => "recovery: the last " + Value + " run(s)",
            RecoveryRetentionMode.KeepDays => "recovery: runs newer than " + Value + " day(s)",
            _ => "recovery: every run kept",
        };
    }
}
