using System;
using System.IO;
using System.Text.Json;

namespace TAKT.App.Settings;

/// <summary>
/// Reads and writes app settings beneath the current user's application-data directory.
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Environment variable that relocates the settings file.
    /// </summary>
    /// <remarks>
    /// Needed because <see cref="Environment.GetFolderPath"/> resolves the known folder
    /// through the shell rather than reading %APPDATA%, so redirecting that variable does
    /// not move the profile. An explicit override lets a second profile — the startup smoke
    /// test's, in particular — run without touching the real one or colliding with the
    /// single-instance claim, which is scoped by this path.
    /// </remarks>
    public const string SettingsPathVariable = "TAKT_SETTINGS_PATH";

    /// <summary>
    /// Default settings path beneath the current user's TAKT application-data directory.
    /// </summary>
    internal static string DefaultSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TAKT",
        "settings.json");

    /// <summary>
    /// Creates a settings store using the default app-data path or an explicit file path.
    /// </summary>
    /// <param name="settingsPath">Optional override, primarily useful for isolated tests.</param>
    public SettingsStore(string? settingsPath = null)
    {
        string? configuredPath = Environment.GetEnvironmentVariable(SettingsPathVariable);
        SettingsPath = settingsPath
            ?? (string.IsNullOrWhiteSpace(configuredPath) ? null : configuredPath)
            ?? DefaultSettingsPath;
    }

    /// <summary>
    /// Full path of the persisted JSON file.
    /// </summary>
    public string SettingsPath { get; }

    /// <summary>
    /// Path of the previous good copy kept beside the settings file.
    /// </summary>
    public string BackupPath => SettingsPath + ".bak";

    /// <summary>
    /// Describes anything unusual about the most recent <see cref="Load"/>, or
    /// <see langword="null"/> when it was clean.
    /// </summary>
    /// <remarks>
    /// Losing every device selection, channel name, and gain is far too destructive to do
    /// silently, which is what a bare "fall back to defaults" amounted to. Callers surface
    /// this so the user learns their settings were recovered or reset, and from where.
    /// </remarks>
    public string? LastLoadNotice { get; private set; }

    /// <summary>
    /// Loads settings, falling back to the backup copy and then to defaults.
    /// </summary>
    /// <returns>Deserialized settings.</returns>
    public AppSettings Load()
    {
        LastLoadNotice = null;

        if (!File.Exists(SettingsPath))
        {
            // A missing file on a machine that has a backup means the primary was lost
            // (interrupted write, disk cleanup); recovering beats starting blank.
            if (TryRead(BackupPath, out AppSettings? recovered) && recovered != null)
            {
                LastLoadNotice = "Settings file was missing; recovered the previous copy.";
                return recovered;
            }

            return new AppSettings();
        }

        if (TryRead(SettingsPath, out AppSettings? settings) && settings != null)
        {
            return settings;
        }

        if (TryRead(BackupPath, out AppSettings? backup) && backup != null)
        {
            LastLoadNotice = "Settings file was damaged; recovered the previous copy.";
            return backup;
        }

        LastLoadNotice = "Settings file was damaged and could not be recovered; defaults restored.";
        return new AppSettings();
    }

    /// <summary>
    /// Persists settings as indented UTF-8 JSON, creating the parent directory when needed.
    /// </summary>
    /// <remarks>
    /// Serialized to a temporary file and swapped into place so an interrupted write — a
    /// crash, a power loss, or a second app instance writing concurrently — can never leave
    /// a half-written settings file behind. The displaced copy is retained as the backup
    /// <see cref="Load"/> falls back to.
    /// </remarks>
    /// <param name="settings">Settings to persist.</param>
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? directory = Path.GetDirectoryName(SettingsPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        string temporaryPath = SettingsPath + ".tmp";
        File.WriteAllText(temporaryPath, json);

        if (File.Exists(SettingsPath))
        {
            // Replace keeps the displaced file as the backup in one atomic step.
            File.Replace(temporaryPath, SettingsPath, BackupPath, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temporaryPath, SettingsPath);
        }
    }

    /// <summary>
    /// Attempts to read and deserialize one settings file.
    /// </summary>
    /// <param name="path">File to read.</param>
    /// <param name="settings">The deserialized settings on success.</param>
    /// <returns><see langword="true"/> when the file produced usable settings.</returns>
    private static bool TryRead(string path, out AppSettings? settings)
    {
        settings = null;
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), SerializerOptions);
            return settings != null && IsUsable(settings);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks that deserialization produced every settings member callers require.
    /// </summary>
    /// <param name="settings">The deserialized settings to validate.</param>
    /// <returns><see langword="true"/> when all required members are usable.</returns>
    private static bool IsUsable(AppSettings settings)
    {
        return settings.EnabledDeviceIds != null
            && settings.BufferSizes != null
            && settings.FullVolumeDeviceIds != null
            && settings.DeviceNames != null
            && settings.ChannelDisplayNames != null
            && settings.ChannelGains != null
            && settings.WindowPosition != null;
    }
}
