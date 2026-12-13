using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BackupSyncGui.Services;

/// <summary>
/// One reading of the progress file the engine writes while it works: how many files and bytes of the whole
/// run are behind us, and how far the file being copied right now has got.
/// </summary>
internal sealed class SyncProgress
{
    public string Kind { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public int Percent { get; init; }

    public int Files { get; init; }

    public int FileCount { get; init; }

    public long Bytes { get; init; }

    public long TotalBytes { get; init; }

    public string Current { get; init; } = string.Empty;

    public int FilePercent { get; init; }

    public long FileBytes { get; init; }

    public long FileTotalBytes { get; init; }

    public bool HasCurrentFile => !string.IsNullOrEmpty(Current) && FileTotalBytes > 0;
}

/// <summary>
/// Reads the progress file that <c>-ProgressFile</c> makes the engine keep up to date. The sync keeps its own
/// console, so this is the only way a window can show what the console is showing.
/// </summary>
internal static class SyncProgressReader
{
    private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Marks a line of text for the current file: name, then how much of it is copied.</summary>
    public static string DescribeCurrentFile(SyncProgress progress)
    {
        if (!progress.HasCurrentFile)
        {
            return string.Empty;
        }
        return progress.Current + " — " + progress.FilePercent.ToString(CultureInfo.CurrentCulture) + "% of " +
               DescribeSize(progress.FileTotalBytes);
    }

    public static string DescribeSize(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
        {
            return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.0", CultureInfo.CurrentCulture) + " GB";
        }
        if (bytes >= 1024L * 1024L)
        {
            return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.CurrentCulture) + " MB";
        }
        if (bytes >= 1024L)
        {
            return (bytes / 1024.0).ToString("0", CultureInfo.CurrentCulture) + " KB";
        }
        return bytes.ToString(CultureInfo.CurrentCulture) + " B";
    }

    /// <summary>A fresh path per run in the application's own folder, never in the synced tree.</summary>
    public static string CreatePath()
    {
        Directory.CreateDirectory(ApplicationPaths.DataDirectory);
        return Path.Combine(
            ApplicationPaths.DataDirectory,
            "progress-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" +
            Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
    }

    /// <summary>Null when the file is missing, still being written, or from an older engine.</summary>
    public static SyncProgress? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new StreamReader(stream);
            string json = reader.ReadToEnd();
            if (json.Length == 0)
            {
                return null;
            }
            return JsonSerializer.Deserialize<SyncProgress>(json, Options);
        }
        catch (Exception)
        {
            // Half a line, or a lock the engine has not released yet: the next tick tries again.
            return null;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // A leftover file in the application's own folder is harmless.
        }
    }
}
