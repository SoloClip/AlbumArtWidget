using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace AlbumArtWidget;

/// <summary>User settings, stored as JSON in %APPDATA%\AlbumArtWidget\settings.json.</summary>
internal sealed class WidgetSettings
{
    /// <summary>False = sit just left of the system tray. True = use the position the user dragged to.</summary>
    public bool ManualPosition { get; set; }

    /// <summary>Manual position is measured from the right (or bottom) end of the taskbar instead of the left (or top).</summary>
    public bool ManualFromEnd { get; set; } = true;

    /// <summary>Distance (DIP) from that end of the taskbar to the album art.</summary>
    public double ManualOffset { get; set; }

    /// <summary>How long the widget stays expanded after playback starts or the track changes.</summary>
    public double ExpandSeconds { get; set; } = 4;

    /// <summary>Hide after being paused this many seconds (0 = right away). Negative = keep showing while paused.</summary>
    public double PausedHideSeconds { get; set; } = 180;

    /// <summary>Old on/off option from version 1.0; only read so an existing settings file keeps its meaning.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HideWhenPaused { get; set; }

    /// <summary>
    /// True = live inside the taskbar as a child window (stays visible while Start/Search is open).
    /// False = a separate always-on-top window floating over the taskbar.
    /// </summary>
    public bool EmbedInTaskbar { get; set; } = true;

    /// <summary>Show playback progress as a ring around the album art.</summary>
    public bool ShowProgressRing { get; set; } = true;

    /// <summary>AppUserModelID of the player to follow; null = automatic (whatever is playing).</summary>
    public string? PlayerAppId { get; set; }

    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AlbumArtWidget");

    static string FilePath => Path.Combine(DataDir, "settings.json");
    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static WidgetSettings Load()
    {
        var settings = new WidgetSettings();
        try
        {
            if (File.Exists(FilePath))
                settings = JsonSerializer.Deserialize<WidgetSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new WidgetSettings();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        settings.ExpandSeconds = double.IsFinite(settings.ExpandSeconds) ? Math.Clamp(settings.ExpandSeconds, 1, 30) : 4;
        settings.ManualOffset = double.IsFinite(settings.ManualOffset) ? Math.Max(0, settings.ManualOffset) : 0;
        if (settings.HideWhenPaused == true) settings.PausedHideSeconds = 0;
        settings.HideWhenPaused = null;
        settings.PausedHideSeconds = double.IsFinite(settings.PausedHideSeconds) ? Math.Min(settings.PausedHideSeconds, 86400) : 180;
        if (string.IsNullOrWhiteSpace(settings.PlayerAppId)) settings.PlayerAppId = null;
        return settings;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }
}

/// <summary>"Start with Windows" via HKCU\...\Run.</summary>
internal static class Autostart
{
    const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "AlbumArtWidget";

    static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (enabled) key.SetValue(ValueName, Command);
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    /// <summary>If the exe was moved after autostart was turned on, point the entry at the new location.</summary>
    public static void RefreshPathIfEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(ValueName) is string value && value.Length > 0
                && !string.Equals(value, Command, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(ValueName, Command);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }
}
