using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace BackupSyncGui.Services;

internal sealed class AppSettings
{
    public int Version { get; set; } = 1;

    public string? PowerShellFolder { get; set; }

    /// <summary>Starts BackupSync when Windows logs on, so the configurations marked "sync when
    /// BackupSync starts" are synced without anybody clicking anything.</summary>
    public bool RunSyncAtLogon { get; set; }

    /// <summary>Launch without a window: the app lives in the notification area from the start.</summary>
    public bool StartInTray { get; set; }

    /// <summary>The window's close button hides it instead of ending the process.</summary>
    public bool CloseToTray { get; set; }

    /// <summary>
    /// Source folders that are synced as soon as the program starts. This is a property of the machine
    /// that runs the sync, not of the pair, so it lives here and never inside backup_setup.txt — a folder
    /// carried to another PC keeps its own decision there.
    /// </summary>
    public List<string> SyncOnStartSources { get; set; } = new List<string>();
}

/// <summary>
/// Per-user application settings kept beside the configuration registry.
/// </summary>
internal sealed class AppSettingsService
{
    private readonly string _filePath;

    public AppSettings Settings { get; private set; }

    public AppSettingsService()
    {
        Directory.CreateDirectory(ApplicationPaths.DataDirectory);
        _filePath = Path.Combine(ApplicationPaths.DataDirectory, "settings.json");
        Settings = Load();
    }

    public void SetPowerShellFolder(string folder)
    {
        Settings.PowerShellFolder = folder;
        Save();
    }

    public void SetRunSyncAtLogon(bool enabled)
    {
        Settings.RunSyncAtLogon = enabled;
        Save();
    }

    public void SetTrayOptions(bool startInTray, bool closeToTray)
    {
        Settings.StartInTray = startInTray;
        Settings.CloseToTray = closeToTray;
        Save();
    }

    /// <summary>True when the folder is synced whenever BackupSync starts on this machine.</summary>
    public bool IsSyncOnStart(string sourcePath)
    {
        string normalized = ConfigurationFileService.NormalizePath(sourcePath);
        foreach (string entry in Settings.SyncOnStartSources)
        {
            if (string.Equals(entry, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public void SetSyncOnStart(string sourcePath, bool enabled)
    {
        string normalized = ConfigurationFileService.NormalizePath(sourcePath);
        int existing = IndexOfSyncOnStart(normalized);
        if (enabled)
        {
            if (existing < 0)
            {
                Settings.SyncOnStartSources.Add(normalized);
                Save();
            }
            return;
        }
        if (existing >= 0)
        {
            Settings.SyncOnStartSources.RemoveAt(existing);
            Save();
        }
    }

    private int IndexOfSyncOnStart(string normalizedPath)
    {
        for (int index = 0; index < Settings.SyncOnStartSources.Count; index++)
        {
            if (string.Equals(Settings.SyncOnStartSources[index], normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }
        return -1;
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new AppSettings();
            }
            string json = File.ReadAllText(_filePath);
            AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(json);
            if (parsed is null)
            {
                return new AppSettings();
            }
            // A hand-edited file can carry a null list; the rest of the app assumes it is never null.
            parsed.SyncOnStartSources ??= new List<string>();
            return parsed;
        }
        catch (Exception)
        {
            // A corrupt settings file must never block startup; defaults are safe.
            return new AppSettings();
        }
    }

    private void Save()
    {
        JsonSerializerOptions options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(_filePath, JsonSerializer.Serialize(Settings, options));
    }
}

internal static class ApplicationPaths
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BackupSyncGui");
}
