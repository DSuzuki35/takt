using System;
using System.Collections.Generic;

using TAKT.App.Audio;

namespace TAKT.App.Settings;

/// <summary>
/// Outcome of reconciling persisted device settings against the endpoints Windows
/// currently reports.
/// </summary>
public sealed class DeviceReconciliationResult
{
    /// <summary>Friendly names of devices whose endpoint ID changed and was migrated.</summary>
    public List<string> Rematched { get; } = new();

    /// <summary>Friendly names of enabled devices that are not currently connected.</summary>
    public List<string> Missing { get; } = new();

    /// <summary>
    /// Count of enabled entries that are not connected and have no recorded name, because
    /// they were saved before names were tracked.
    /// </summary>
    public int UnnamedMissing { get; set; }

    /// <summary>Gets whether anything was migrated or is missing.</summary>
    public bool HasNotice => Rematched.Count > 0 || Missing.Count > 0 || UnnamedMissing > 0;

    /// <summary>
    /// Builds a one-line summary for the UI, or <see langword="null"/> when nothing needs saying.
    /// </summary>
    /// <returns>The notice text, or <see langword="null"/>.</returns>
    public string? BuildNotice()
    {
        if (!HasNotice)
        {
            return null;
        }

        var parts = new List<string>(3);
        if (Rematched.Count > 0)
        {
            parts.Add("Reconnected settings for " + string.Join(", ", Rematched) + " after Windows changed its device ID.");
        }

        if (Missing.Count > 0)
        {
            parts.Add("Saved but not connected: " + string.Join(", ", Missing) + ".");
        }

        if (UnnamedMissing > 0)
        {
            // Naming them is impossible: these entries predate name tracking, and repeating
            // "(unknown device)" once per entry reads like a fault rather than a leftover.
            parts.Add(UnnamedMissing == 1
                ? "1 saved device is not connected (saved before TAKT recorded device names)."
                : $"{UnnamedMissing} saved devices are not connected (saved before TAKT recorded device names).");
        }

        return string.Join("  ", parts);
    }
}

/// <summary>
/// Keeps persisted device settings attached to their hardware across endpoint-ID changes.
/// </summary>
/// <remarks>
/// Every persisted device key is a Windows endpoint ID, which is not the stable identifier
/// it appears to be: driver updates, a different USB port, and GPU audio re-enumeration all
/// mint a new one. When that happens the device silently reverts to disabled with its
/// channel names, gains, and buffer size orphaned under the dead ID, and nothing tells the
/// user why their shakers went quiet. Recording the friendly name alongside the ID lets the
/// settings be re-attached on sight.
/// </remarks>
public static class DeviceIdentityReconciler
{
    /// <summary>
    /// Re-attaches settings whose endpoint ID changed, and reports enabled devices that are
    /// not currently present.
    /// </summary>
    /// <remarks>
    /// Deliberately never deletes an unresolved entry. Absence is not proof of obsolescence
    /// — an amplifier that is switched off, or a headset that is unplugged for the evening,
    /// looks exactly like a device that is gone forever — and discarding a user's channel
    /// names and gains for a device they are about to plug back in is a far worse failure
    /// than leaving a stale key in a JSON file. Unresolved entries are reported instead.
    /// </remarks>
    /// <param name="settings">Settings to reconcile in place.</param>
    /// <param name="presentDevices">Endpoints Windows currently reports.</param>
    /// <returns>What was migrated and what is missing.</returns>
    public static DeviceReconciliationResult Reconcile(AppSettings settings, IReadOnlyList<AudioDeviceInfo> presentDevices)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(presentDevices);

        var result = new DeviceReconciliationResult();

        var presentById = new Dictionary<string, AudioDeviceInfo>(StringComparer.Ordinal);
        foreach (AudioDeviceInfo device in presentDevices)
        {
            presentById[device.Id] = device;
        }

        var claimedIds = new HashSet<string>(settings.DeviceNames.Keys, StringComparer.Ordinal);
        claimedIds.UnionWith(settings.EnabledDeviceIds);
        claimedIds.UnionWith(settings.FullVolumeDeviceIds);

        foreach (string enabledId in new List<string>(settings.EnabledDeviceIds))
        {
            if (presentById.ContainsKey(enabledId))
            {
                continue;
            }

            if (!settings.DeviceNames.TryGetValue(enabledId, out string? rememberedName))
            {
                // Written before names were recorded, so there is nothing to match on.
                result.UnnamedMissing++;
                continue;
            }

            AudioDeviceInfo? replacement = FindUnclaimedByName(presentDevices, claimedIds, rememberedName);
            if (replacement == null)
            {
                result.Missing.Add(rememberedName);
                continue;
            }

            MigrateDeviceId(settings, claimedIds, enabledId, replacement.Id);
            result.Rematched.Add(rememberedName);
        }

        // Preferences can be set on a device that is not enabled, and those keys churn too.
        // Migrated silently: an absent disabled device is not worth a notice, and reporting
        // it as "missing" alongside the enabled ones would make an inert preference look like
        // something the user has to act on.
        foreach (string heldId in new List<string>(settings.FullVolumeDeviceIds))
        {
            if (presentById.ContainsKey(heldId) || settings.EnabledDeviceIds.Contains(heldId))
            {
                // Present, or already resolved (or reported) by the enabled pass above.
                continue;
            }

            if (!settings.DeviceNames.TryGetValue(heldId, out string? heldName))
            {
                continue;
            }

            // Match against every persisted identity claim: without that, two stale entries
            // sharing a name with a single connected device could both migrate onto it — the
            // second preference would be lost rather than merely unresolved, the one outcome
            // this reconciler never allows.
            AudioDeviceInfo? heldReplacement =
                FindUnclaimedByName(presentDevices, claimedIds, heldName);
            if (heldReplacement == null)
            {
                continue;
            }

            MigrateDeviceId(settings, claimedIds, heldId, heldReplacement.Id);
        }

        // Record current names last, so a migration in this same pass is remembered under
        // the new ID rather than the one it just replaced.
        foreach (AudioDeviceInfo device in presentDevices)
        {
            settings.DeviceNames[device.Id] = device.Name;
        }

        return result;
    }

    /// <summary>
    /// Finds a connected device with the given friendly name that no other settings entry
    /// already claims.
    /// </summary>
    /// <param name="presentDevices">Endpoints Windows currently reports.</param>
    /// <param name="claimedIds">
    /// IDs already accounted for by persisted settings. Filtering happens here rather than
    /// at the call site because a claimed endpoint
    /// must not even count toward ambiguity: with two same-named endpoints present, one
    /// already claimed and one genuinely free, rejecting the match afterwards would return
    /// "ambiguous" and strand a preference that had exactly one valid home.
    /// </param>
    /// <param name="name">Friendly name to match.</param>
    /// <returns>The replacement endpoint, or <see langword="null"/> when there is no safe match.</returns>
    private static AudioDeviceInfo? FindUnclaimedByName(
        IReadOnlyList<AudioDeviceInfo> presentDevices,
        HashSet<string> claimedIds,
        string name)
    {
        AudioDeviceInfo? match = null;
        foreach (AudioDeviceInfo device in presentDevices)
        {
            if (!string.Equals(device.Name, name, StringComparison.Ordinal))
            {
                continue;
            }

            // Already claimed under its own ID: it is a different physical output that
            // happens to share a name, not the one that moved.
            if (claimedIds.Contains(device.Id))
            {
                continue;
            }

            if (match != null)
            {
                // Two identically named candidates: any pick would be a guess, and guessing
                // wrong routes haptics to the wrong hardware.
                return null;
            }

            match = device;
        }

        return match;
    }

    /// <summary>
    /// Rewrites every persisted key that embeds a device ID.
    /// </summary>
    /// <param name="settings">Settings to update in place.</param>
    /// <param name="oldId">The dead endpoint ID.</param>
    /// <param name="newId">The endpoint ID that replaced it.</param>
    private static void MigrateDeviceId(AppSettings settings, HashSet<string> claimedIds, string oldId, string newId)
    {
        for (int index = 0; index < settings.EnabledDeviceIds.Count; index++)
        {
            if (string.Equals(settings.EnabledDeviceIds[index], oldId, StringComparison.Ordinal))
            {
                settings.EnabledDeviceIds[index] = newId;
            }
        }

        for (int index = 0; index < settings.FullVolumeDeviceIds.Count; index++)
        {
            if (string.Equals(settings.FullVolumeDeviceIds[index], oldId, StringComparison.Ordinal))
            {
                settings.FullVolumeDeviceIds[index] = newId;
            }
        }

        if (settings.BufferSizes.TryGetValue(oldId, out int buffer))
        {
            settings.BufferSizes.Remove(oldId);
            settings.BufferSizes[newId] = buffer;
        }

        settings.DeviceNames.Remove(oldId);
        claimedIds.Remove(oldId);
        claimedIds.Add(newId);

        // Channel keys embed the device ID as "<id>:<localChannelIndex>".
        MigrateChannelKeys(settings.ChannelDisplayNames, oldId, newId);
        MigrateChannelKeys(settings.ChannelGains, oldId, newId);
    }

    /// <summary>
    /// Re-keys one channel-keyed dictionary from the old device ID to the new one.
    /// </summary>
    /// <typeparam name="TValue">The dictionary's value type.</typeparam>
    /// <param name="values">The dictionary to re-key in place.</param>
    /// <param name="oldId">The dead endpoint ID.</param>
    /// <param name="newId">The endpoint ID that replaced it.</param>
    private static void MigrateChannelKeys<TValue>(Dictionary<string, TValue> values, string oldId, string newId)
    {
        string oldPrefix = oldId + ":";
        var moved = new List<KeyValuePair<string, TValue>>();
        foreach (KeyValuePair<string, TValue> entry in values)
        {
            if (entry.Key.StartsWith(oldPrefix, StringComparison.Ordinal))
            {
                moved.Add(entry);
            }
        }

        foreach (KeyValuePair<string, TValue> entry in moved)
        {
            values.Remove(entry.Key);
            values[newId + entry.Key.Substring(oldId.Length)] = entry.Value;
        }
    }
}
