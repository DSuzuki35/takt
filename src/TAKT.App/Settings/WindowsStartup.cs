using Microsoft.Win32;

namespace TAKT.App.Settings;

/// <summary>
/// Clears the HKCU Run registration that older TAKT builds wrote for the removed
/// "Start with Windows" toggle.
/// </summary>
/// <remarks>
/// The toggle is gone, so a user who had enabled it would otherwise keep launching TAKT at
/// sign-in with no UI left to turn it off. Removing the value on every startup costs one
/// registry probe and makes the removal self-healing on upgrade.
/// </remarks>
public static class WindowsStartup
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TAKT";

    /// <summary>
    /// Deletes the legacy startup registration if one is present.
    /// </summary>
    public static void RemoveLegacyRegistration()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
            // A locked-down or policy-managed Run key is not worth failing startup over.
        }
    }
}
