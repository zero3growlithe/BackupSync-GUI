using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace BackupSyncGui.Services;

/// <summary>One child of the source folder, as listed in the filter picker.</summary>
internal sealed class SourceTreeEntry
{
    public SourceTreeEntry(string relativePath, string name, bool isDirectory, bool isReparsePoint, long length)
    {
        RelativePath = relativePath;
        Name = name;
        IsDirectory = isDirectory;
        IsReparsePoint = isReparsePoint;
        Length = length;
    }

    /// <summary>Forward-slashed path relative to the source folder, exactly like a rule pattern.</summary>
    public string RelativePath { get; }

    public string Name { get; }

    public bool IsDirectory { get; }

    /// <summary>A link or junction: the engine stops on these unless a $ rule covers them.</summary>
    public bool IsReparsePoint { get; }

    /// <summary>File size in bytes, 0 for folders.</summary>
    public long Length { get; }

    /// <summary>Lower-case extension including the dot, empty when the name has none.</summary>
    public string Extension
    {
        get
        {
            string extension = Path.GetExtension(Name);
            return extension.Length == 0 ? string.Empty : extension.ToLowerInvariant();
        }
    }

    public string DisplayName => IsDirectory ? Name + "\\" : Name;
}

/// <summary>The children of one folder plus the reason they could not all be read, if any.</summary>
internal sealed class SourceTreeListing
{
    public SourceTreeListing(List<SourceTreeEntry> entries, string? error)
    {
        Entries = entries;
        Error = error;
    }

    public List<SourceTreeEntry> Entries { get; }

    public string? Error { get; }

    public static SourceTreeListing Empty(string? error = null) => new SourceTreeListing(new List<SourceTreeEntry>(), error);
}

/// <summary>
/// Lists the source folder one level at a time so the picker can follow expansion instead of
/// walking a whole library before it shows anything.
/// </summary>
internal static class SourceTreeService
{
    public static SourceTreeListing GetChildren(string root, string relativePath)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return SourceTreeListing.Empty("The source folder does not exist.");
        }

        string folder = relativePath.Length == 0
            ? root
            : Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));

        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(folder);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException || exception is System.Security.SecurityException)
        {
            return SourceTreeListing.Empty(exception.Message);
        }

        List<SourceTreeEntry> children = new List<SourceTreeEntry>(entries.Length);
        foreach (string entryPath in entries)
        {
            string name = Path.GetFileName(entryPath);
            string childRelative = relativePath.Length == 0 ? name : relativePath + "/" + name;
            if (SelectionRuleMatcher.IsReserved(childRelative))
            {
                continue;
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(entryPath);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException)
            {
                continue;
            }

            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            bool isReparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;
            long length = 0;
            if (!isDirectory)
            {
                try
                {
                    length = new FileInfo(entryPath).Length;
                }
                catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException)
                {
                    length = 0;
                }
            }

            children.Add(new SourceTreeEntry(childRelative, name, isDirectory, isReparsePoint, length));
        }

        children.Sort(CompareEntries);
        return new SourceTreeListing(children, null);
    }

    private static int CompareEntries(SourceTreeEntry left, SourceTreeEntry right)
    {
        if (left.IsDirectory != right.IsDirectory)
        {
            return left.IsDirectory ? -1 : 1;
        }
        return string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase);
    }
}

/// <summary>What the current rules would copy, with the numbers per folder the picker displays.</summary>
internal sealed class SyncPreview
{
    public int SelectedFiles { get; set; }

    public long SelectedBytes { get; set; }

    public int TotalFiles { get; set; }

    public long TotalBytes { get; set; }

    /// <summary>Links and junctions the engine would stop on because no $ rule covers them.</summary>
    public List<string> UncoveredLinks { get; } = new List<string>();

    /// <summary>Folders the engine cannot read, reported instead of silently skipped.</summary>
    public List<string> Errors { get; } = new List<string>();

    /// <summary>Selected file count per folder path, so a folder row can show what it contributes.</summary>
    public Dictionary<string, int> FolderSelectedFiles { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, long> FolderSelectedBytes { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, bool> FolderHasSelection { get; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    public bool Cancelled { get; set; }
}

/// <summary>
/// Walks the source folder with the same rules the engine uses and totals what would be copied.
/// Runs on a worker thread; the caller cancels it when the rules change again.
/// </summary>
internal static class SyncPreviewService
{
    public static SyncPreview Build(string root, SelectionRuleMatcher matcher, CancellationToken cancellationToken)
    {
        SyncPreview preview = new SyncPreview();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            preview.Errors.Add("The source folder does not exist.");
            return preview;
        }

        Walk(root, string.Empty, matcher, preview, cancellationToken);
        return preview;
    }

    private static (int Files, long Bytes, bool Selected) Walk(string folder, string folderRelative, SelectionRuleMatcher matcher, SyncPreview preview, CancellationToken cancellationToken)
    {
        int files = 0;
        long bytes = 0;
        bool selected = false;

        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(folder);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException || exception is System.Security.SecurityException)
        {
            preview.Errors.Add(folderRelative.Length == 0 ? exception.Message : folderRelative + ": " + exception.Message);
            return (0, 0, false);
        }

        foreach (string entryPath in entries)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                preview.Cancelled = true;
                return (files, bytes, selected);
            }

            string name = Path.GetFileName(entryPath);
            string childRelative = folderRelative.Length == 0 ? name : folderRelative + "/" + name;
            if (SelectionRuleMatcher.IsReserved(childRelative))
            {
                continue;
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(entryPath);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException)
            {
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // The engine skips links a $ rule covers and stops on every other one, selected or not.
                if (!matcher.IsLinked(childRelative))
                {
                    preview.UncoveredLinks.Add(childRelative);
                }
                continue;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (matcher.IsLinked(childRelative))
                {
                    // A $ rule on the folder keeps the whole tree out of the comparison.
                    continue;
                }
                (int childFiles, long childBytes, bool childSelected) = Walk(entryPath, childRelative, matcher, preview, cancellationToken);
                preview.FolderSelectedFiles[childRelative] = childFiles;
                preview.FolderSelectedBytes[childRelative] = childBytes;
                preview.FolderHasSelection[childRelative] = childSelected;
                files += childFiles;
                bytes += childBytes;
                selected |= childSelected;
                continue;
            }

            long length = 0;
            try
            {
                length = new FileInfo(entryPath).Length;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException)
            {
                length = 0;
            }

            preview.TotalFiles++;
            preview.TotalBytes += length;
            if (matcher.IsSelected(childRelative))
            {
                preview.SelectedFiles++;
                preview.SelectedBytes += length;
                files++;
                bytes += length;
                selected = true;
            }
        }

        if (folderRelative.Length == 0)
        {
            preview.FolderSelectedFiles[folderRelative] = files;
            preview.FolderSelectedBytes[folderRelative] = bytes;
            preview.FolderHasSelection[folderRelative] = selected;
        }
        return (files, bytes, selected);
    }
}
