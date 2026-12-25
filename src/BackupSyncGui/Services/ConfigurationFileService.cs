using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BackupSyncGui.Models;

namespace BackupSyncGui.Services;

/// <summary>
/// Reads and writes backup_setup.txt. The byte layout matches Setup-BackupSync.ps1:
/// UTF-8 with BOM, CRLF line endings, destination / executable / delay then rules.
/// </summary>
internal static class ConfigurationFileService
{
    public const string FileName = "backup_setup.txt";

    /// <summary>Comment the launcher looks for; see <see cref="BackupConfiguration.SyncOnCloseOnly"/>.</summary>
    public const string SyncOnCloseOnlyMarker = "# Launch: sync on close only";

    /// <summary>
    /// Prefix of the comment the engine parses for recovery retention; see
    /// <see cref="BackupConfiguration.Recovery"/>. Like the launch marker it is a comment, so the positional
    /// parser skips it and an older engine simply keeps every run.
    /// </summary>
    public const string RecoveryMarkerPrefix = "# Recovery: keep ";

    /// <summary>Comment the engine reads in ReadWorkerCount for the number of files copied at once.</summary>
    public const string WorkersMarkerPrefix = "# Workers: ";

    private const string DefaultRuleComment =
        "# Optional rules below: + includes, - excludes; no rules means all files.\r\n" +
        "# Example: +Saves\r\n" +
        "# Example: -**/cache/**\r\n" +
        "# Example: -*.zip";

    public static string DefaultRulesText => DefaultRuleComment.Replace("\r\n", "\n");

    public static string GetPath(string sourceFolder)
    {
        return Path.Combine(sourceFolder, FileName);
    }

    public static bool Exists(string sourceFolder)
    {
        return File.Exists(GetPath(sourceFolder));
    }

    public static string NormalizePath(string path)
    {
        return Path.GetFullPath(path).TrimEnd('\\', '/');
    }

    public static BackupConfiguration Read(string sourceFolder)
    {
        string[] lines = File.ReadAllLines(GetPath(sourceFolder));
        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
        {
            throw new InvalidDataException("The first configuration line must be the destination folder.");
        }

        string rawDestination = lines[0].Trim().Trim('"');
        string expandedDestination = Environment.ExpandEnvironmentVariables(rawDestination);
        string absoluteDestination = Path.IsPathRooted(expandedDestination)
            ? expandedDestination
            : Path.Combine(sourceFolder, expandedDestination);

        BackupConfiguration configuration = new BackupConfiguration
        {
            SourcePath = sourceFolder,
            RawDestinationLine = rawDestination,
            DestinationPath = NormalizePath(absoluteDestination),
        };

        int index = 1;
        if (index < lines.Length && !IsPositionalBoundary(lines[index]))
        {
            configuration.ExecutableLine = lines[index].Trim().Trim('"');
            index++;
        }
        if (index < lines.Length && !IsPositionalBoundary(lines[index]))
        {
            string candidate = lines[index].Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                if (!int.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delay) || delay < 0)
                {
                    throw new InvalidDataException("Delay must be a nonnegative integer.");
                }
                configuration.DelaySeconds = delay;
            }
            index++;
        }

        for (int i = index; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.TrimStart().StartsWith("# Script:", StringComparison.OrdinalIgnoreCase))
            {
                configuration.ScriptComment = line.Trim();
                continue;
            }
            if (IsSyncOnCloseOnlyMarker(line))
            {
                configuration.SyncOnCloseOnly = true;
                continue;
            }
            if (TryParseRecoveryMarker(line, out RecoveryRetention retention))
            {
                configuration.Recovery = retention;
                continue;
            }
            if (TryParseWorkersMarker(line, out int workers))
            {
                configuration.Workers = workers;
                continue;
            }
            configuration.RuleLines.Add(line);
        }
        while (configuration.RuleLines.Count > 0 &&
               string.IsNullOrWhiteSpace(configuration.RuleLines[configuration.RuleLines.Count - 1]))
        {
            configuration.RuleLines.RemoveAt(configuration.RuleLines.Count - 1);
        }

        if (configuration.HasExecutable)
        {
            string expandedExecutable = Environment.ExpandEnvironmentVariables(configuration.ExecutableLine);
            string absoluteExecutable = Path.IsPathRooted(expandedExecutable)
                ? expandedExecutable
                : Path.Combine(sourceFolder, expandedExecutable);
            configuration.ResolvedExecutablePath = NormalizePath(absoluteExecutable);
        }

        return configuration;
    }

    public static void Write(string sourceFolder, BackupConfiguration configuration, string engineScriptPath)
    {
        List<string> lines = new List<string>
        {
            configuration.RawDestinationLine,
            configuration.ExecutableLine,
            configuration.DelaySeconds.ToString(CultureInfo.InvariantCulture),
        };
        lines.AddRange(configuration.RuleLines);
        if (configuration.SyncOnCloseOnly)
        {
            lines.Add(SyncOnCloseOnlyMarker);
        }
        if (!configuration.Recovery.IsUnlimited)
        {
            lines.Add(FormatRecoveryMarker(configuration.Recovery));
        }
        if (configuration.Workers > 1)
        {
            lines.Add(FormatWorkersMarker(configuration.Workers));
        }
        lines.Add("# Script: " + engineScriptPath);

        string text = string.Join("\r\n", lines) + "\r\n";
        File.WriteAllText(GetPath(sourceFolder), text, new UTF8Encoding(true));
    }

    /// <summary>Mirrors the wizard: keep a timestamped copy before overwriting.</summary>
    public static string? BackupExisting(string sourceFolder)
    {
        string path = GetPath(sourceFolder);
        if (!File.Exists(path))
        {
            return null;
        }
        string backupPath = path + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".bak";
        File.Copy(path, backupPath, false);
        return backupPath;
    }

    public static int CountSelectionRules(IEnumerable<string> ruleLines)
    {
        int count = 0;
        foreach (string line in ruleLines)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }
            count++;
        }
        return count;
    }

    /// <summary>
    /// Validates rule text exactly like SetSelectionRules in BackupSync.Common.ps1.
    /// </summary>
    public static bool TryParseRules(string text, out List<string> ruleLines, out string error)
    {
        ruleLines = new List<string>();
        error = string.Empty;

        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                ruleLines.Add(line.TrimEnd());
                continue;
            }
            if (!Regex.IsMatch(trimmed, "^[+\\-$].+"))
            {
                error = "Line " + (index + 1) + ": a selection rule must start with +, - or $ (for a link), or be a # comment: " + trimmed;
                return false;
            }
            string pattern = trimmed.Substring(1).Trim().Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrWhiteSpace(pattern))
            {
                error = "Line " + (index + 1) + ": the rule has no pattern after the sign.";
                return false;
            }
            if (pattern.StartsWith("/", StringComparison.Ordinal))
            {
                error = "Line " + (index + 1) + ": rules must be relative paths, not absolute.";
                return false;
            }
            if (pattern.Length >= 2 && char.IsLetter(pattern[0]) && pattern[1] == ':')
            {
                error = "Line " + (index + 1) + ": rules cannot start with a drive letter.";
                return false;
            }
            string[] segments = pattern.Split('/');
            foreach (string segment in segments)
            {
                if (segment == "..")
                {
                    error = "Line " + (index + 1) + ": rules cannot contain '..'.";
                    return false;
                }
            }
            ruleLines.Add(line.TrimEnd());
        }

        while (ruleLines.Count > 0 && string.IsNullOrWhiteSpace(ruleLines[ruleLines.Count - 1]))
        {
            ruleLines.RemoveAt(ruleLines.Count - 1);
        }
        return true;
    }

    /// <summary>
    /// Builds the "# Recovery: keep <n> runs" / "<n> days" comment. The engine parses the same two spellings
    /// in ReadRecoveryRetention, so the wording has to stay in step with BackupSync.Common.ps1.
    /// </summary>
    public static string FormatRecoveryMarker(RecoveryRetention retention)
    {
        int value = retention.Value < 1 ? 1 : retention.Value;
        string unit = retention.Mode == RecoveryRetentionMode.KeepDays ? "days" : "runs";
        return RecoveryMarkerPrefix + value.ToString(CultureInfo.InvariantCulture) + " " + unit;
    }

    /// <summary>True for a "# Recovery: keep ..." comment, whatever the number or unit.</summary>
    public static bool IsRecoveryMarker(string line)
    {
        return TryParseRecoveryMarker(line, out _);
    }

    /// <summary>
    /// Reads the retention out of a "# Recovery: keep <n> runs|days" comment. "keep all" and any wording the
    /// engine does not know mean unlimited, which is the safe reading of an unknown line.
    /// </summary>
    public static bool TryParseRecoveryMarker(string line, out RecoveryRetention retention)
    {
        retention = RecoveryRetention.KeepEverything;
        Match match = Regex.Match(line, "^\\s*#\\s*Recovery:\\s*keep\\s+(.+?)\\s*$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        string value = match.Groups[1].Value;
        Match runs = Regex.Match(value, "^(\\d+)\\s+runs?$", RegexOptions.IgnoreCase);
        if (runs.Success && int.TryParse(runs.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int runCount))
        {
            retention = new RecoveryRetention(RecoveryRetentionMode.KeepRuns, Math.Max(1, runCount));
            return true;
        }

        Match days = Regex.Match(value, "^(\\d+)\\s+days?$", RegexOptions.IgnoreCase);
        if (days.Success && int.TryParse(days.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dayCount))
        {
            retention = new RecoveryRetention(RecoveryRetentionMode.KeepDays, Math.Max(1, dayCount));
            return true;
        }

        return true;
    }

    /// <summary>
    /// Builds the "# Workers: <n>" comment. BackupSync.Common.ps1 parses the same spelling in
    /// ReadWorkerCount, and the engine clamps the number to 1..16 on its own.
    /// </summary>
    public static string FormatWorkersMarker(int workers)
    {
        int value = workers < 1 ? 1 : workers > 16 ? 16 : workers;
        return WorkersMarkerPrefix + value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>True for a "# Workers: <n>" comment, whatever the number.</summary>
    public static bool IsWorkersMarker(string line)
    {
        return TryParseWorkersMarker(line, out _);
    }

    /// <summary>Reads the worker count out of a "# Workers: <n>" comment, clamped to 1..16 like the engine.</summary>
    public static bool TryParseWorkersMarker(string line, out int workers)
    {
        workers = 1;
        Match match = Regex.Match(line, "^\\s*#\\s*Workers:\\s*(\\d+)\\s*$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            workers = Math.Max(1, Math.Min(16, parsed));
        }

        return true;
    }

    /// <summary>True for the "# Launch: sync on close only" comment the launcher reads.</summary>
    public static bool IsSyncOnCloseOnlyMarker(string line)
    {
        return Regex.IsMatch(line, "^\\s*#\\s*Launch:\\s*sync\\s+on\\s+close", RegexOptions.IgnoreCase);
    }

    private static bool IsPositionalBoundary(string line)
    {
        return Regex.IsMatch(line, "^\\s*[+\\-$]");
    }
}
