using System;
using System.Collections.Generic;

namespace BackupSyncGui.Models;

/// <summary>What a rule votes: + includes, - excludes, $ links instead of copying.</summary>
internal enum SelectionRuleKind
{
    Include,
    Exclude,
    Link
}

/// <summary>
/// One line of the rule format that BackupSync.Common.ps1 understands. Patterns use forward
/// slashes, are relative to the source folder and carry no trailing slash.
/// </summary>
internal sealed class SelectionRule
{
    public SelectionRule(SelectionRuleKind kind, string pattern)
    {
        Kind = kind;
        Pattern = pattern;
    }

    public SelectionRuleKind Kind { get; }

    public string Pattern { get; }

    public string Sign
    {
        get
        {
            switch (Kind)
            {
                case SelectionRuleKind.Include:
                    return "+";
                case SelectionRuleKind.Exclude:
                    return "-";
                default:
                    return "$";
            }
        }
    }

    /// <summary>The line exactly as it is written to backup_setup.txt.</summary>
    public string Line => Sign + Pattern;

    public string KindLabel
    {
        get
        {
            switch (Kind)
            {
                case SelectionRuleKind.Include:
                    return "include";
                case SelectionRuleKind.Exclude:
                    return "skip";
                default:
                    return "link";
            }
        }
    }

    /// <summary>True when the pattern names one path and holds no wildcard.</summary>
    public bool IsExactPath => Pattern.IndexOf('*') < 0 && Pattern.IndexOf('?') < 0;

    public SelectionRule WithKind(SelectionRuleKind kind) => new SelectionRule(kind, Pattern);

    public static string NormalizePattern(string? text)
    {
        return (text ?? string.Empty).Trim().Replace('\\', '/').TrimEnd('/');
    }

    /// <summary>
    /// Reads one typed rule. A leading +, - or $ picks the kind; without a sign the rule includes,
    /// which is what an explorer pick means.
    /// </summary>
    public static bool TryCreate(string? text, out SelectionRule? rule, out string error)
    {
        rule = null;
        error = string.Empty;

        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "Type a pattern or a path first.";
            return false;
        }

        SelectionRuleKind kind = SelectionRuleKind.Include;
        string body = trimmed;
        char sign = trimmed[0];
        if (sign == '+' || sign == '-' || sign == '$')
        {
            body = trimmed.Substring(1);
            if (sign == '-')
            {
                kind = SelectionRuleKind.Exclude;
            }
            else if (sign == '$')
            {
                kind = SelectionRuleKind.Link;
            }
        }

        string pattern = NormalizePattern(body);
        if (!TryValidatePattern(pattern, out error))
        {
            return false;
        }

        rule = new SelectionRule(kind, pattern);
        return true;
    }

    /// <summary>The validation SetSelectionRules applies, so nothing typed here is rejected later.</summary>
    public static bool TryValidatePattern(string pattern, out string error)
    {
        error = string.Empty;
        if (pattern.Length == 0)
        {
            error = "The rule has no pattern after the sign.";
            return false;
        }
        if (pattern.StartsWith("/", StringComparison.Ordinal))
        {
            error = "Rules are relative to the source folder, so a pattern cannot start with a slash.";
            return false;
        }
        if (pattern.Length >= 2 && pattern[1] == ':' && char.IsLetter(pattern[0]))
        {
            error = "Rules are relative to the source folder, so a pattern cannot contain a drive letter.";
            return false;
        }
        string[] segments = pattern.Split('/');
        for (int index = 0; index < segments.Length; index++)
        {
            if (segments[index] == "..")
            {
                error = "Rules cannot climb out of the source folder with '..'.";
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Splits rule text into rules and the # comment lines that came with it. Blank lines and lines
    /// that do not parse are dropped, which is what the engine does with them anyway.
    /// </summary>
    public static void ParseLines(IEnumerable<string> lines, List<SelectionRule> rules, List<string> comments)
    {
        foreach (string line in lines)
        {
            string trimmed = (line ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            if (trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                comments.Add(trimmed);
                continue;
            }
            if (TryCreate(trimmed, out SelectionRule? rule, out _) && rule is not null)
            {
                rules.Add(rule);
            }
        }
    }
}
