using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using BackupSyncGui.Models;

namespace BackupSyncGui.Services;

/// <summary>
/// The engine's rule evaluation, ported from Glob, Matches, IsLinked, Selected and Reserved in
/// PowerShell/BackupSync.Common.ps1. The preview must not be able to disagree with the real sync,
/// so this file mirrors those functions instead of inventing a friendlier matcher.
/// </summary>
internal sealed class SelectionRuleMatcher
{
    private static readonly string[] ReservedFirstSegments =
    {
        "backup_setup.txt",
        "backup_init.txt",
        "backup_version.txt",
        "create_copy_setup.txt",
        ".backup_sync_recovery",
        ".backup_sync.lock"
    };

    // PowerShell's -match is case-insensitive and culture-invariant by default.
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private readonly List<string> _includes = new List<string>();
    private readonly List<string> _excludes = new List<string>();
    private readonly List<string> _linkRules = new List<string>();
    private readonly Dictionary<string, Regex> _regexCache = new Dictionary<string, Regex>(StringComparer.Ordinal);

    public SelectionRuleMatcher(IEnumerable<SelectionRule> rules)
    {
        foreach (SelectionRule rule in rules)
        {
            switch (rule.Kind)
            {
                case SelectionRuleKind.Include:
                    _includes.Add(rule.Pattern);
                    break;
                case SelectionRuleKind.Exclude:
                    _excludes.Add(rule.Pattern);
                    break;
                default:
                    _linkRules.Add(rule.Pattern);
                    break;
            }
        }
    }

    /// <summary>Without an include rule every file is selected, exactly like the engine.</summary>
    public bool HasIncludes => _includes.Count > 0;

    public int IncludeCount => _includes.Count;

    public int ExcludeCount => _excludes.Count;

    public int LinkCount => _linkRules.Count;

    /// <summary>Selected() from the engine: links win over everything, then includes, then excludes.</summary>
    public bool IsSelected(string relativePath)
    {
        if (IsReserved(relativePath))
        {
            return false;
        }
        if (IsLinked(relativePath))
        {
            return false;
        }

        bool selected = _includes.Count == 0;
        for (int index = 0; index < _includes.Count; index++)
        {
            if (Matches(relativePath, _includes[index]))
            {
                selected = true;
                break;
            }
        }
        if (!selected)
        {
            return false;
        }

        for (int index = 0; index < _excludes.Count; index++)
        {
            if (Matches(relativePath, _excludes[index]))
            {
                return false;
            }
        }
        return true;
    }

    public bool IsLinked(string relativePath)
    {
        for (int index = 0; index < _linkRules.Count; index++)
        {
            if (Matches(relativePath, _linkRules[index]))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Files the engine always owns; they never sync and are never shown by the picker.</summary>
    public static bool IsReserved(string relativePath)
    {
        string[] parts = relativePath.Split('/');
        string first = parts[0];
        for (int index = 0; index < ReservedFirstSegments.Length; index++)
        {
            if (string.Equals(first, ReservedFirstSegments[index], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string last = parts[parts.Length - 1];
        // -like '*.backup-sync.lnk' / '.backup-sync-tmp-*'
        if (last.EndsWith(".backup-sync.lnk", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (last.StartsWith(".backup-sync-tmp-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    /// <summary>Glob() from the engine: * one segment, ** any depth, **/ any leading folders, ? one character.</summary>
    public static string GlobToRegex(string pattern)
    {
        StringBuilder regex = new StringBuilder(pattern.Length + 16);
        for (int index = 0; index < pattern.Length; index++)
        {
            char character = pattern[index];
            if (character == '*')
            {
                if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                {
                    index++;
                    if (index + 1 < pattern.Length && pattern[index + 1] == '/')
                    {
                        regex.Append("(?:.*/)?");
                        index++;
                    }
                    else
                    {
                        regex.Append(".*");
                    }
                }
                else
                {
                    regex.Append("[^/]*");
                }
            }
            else if (character == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(character.ToString()));
            }
        }
        return regex.ToString();
    }

    /// <summary>Matches() from the engine, including the "a folder rule covers its contents" suffix.</summary>
    public bool Matches(string relativePath, string pattern)
    {
        Regex regex = GetRegex(pattern);
        return regex.IsMatch(relativePath);
    }

    private Regex GetRegex(string pattern)
    {
        if (_regexCache.TryGetValue(pattern, out Regex? cached))
        {
            return cached;
        }

        string prefix = pattern.IndexOf('/') >= 0 ? "^" : "(?:^|/)";
        Regex created = new Regex(prefix + GlobToRegex(pattern) + "(?:/.*)?$", MatchOptions, TimeSpan.FromSeconds(2));
        _regexCache[pattern] = created;
        return created;
    }
}
