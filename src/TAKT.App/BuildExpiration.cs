using System;
using System.Globalization;
using System.Reflection;

namespace TAKT.App;

/// <summary>
/// Time-limited build expiry gate. Each TAKT build stops running after a fixed date
/// (build date + a 90-day window). This is a courtesy expiry for users, not a security measure — it is not
/// tamper-proof and is not meant to be.
/// </summary>
public static class BuildExpiration
{
    /// <summary>
    /// The public version string for this build, read from the assembly so
    /// Directory.Build.props stays the single version source (a hardcoded copy
    /// here shipped a v0.6.2 build whose title bar said v0.6.1).
    /// </summary>
    public static readonly string Version = GetDisplayVersion();

    /// <summary>
    /// The date this build was compiled, stamped in by Directory.Build.props.
    /// </summary>
    /// <remarks>
    /// Read from the assembly rather than held as a constant here, for the same reason
    /// <see cref="Version" /> is: the constant had to be bumped by hand at every release and
    /// the bump was missed for v0.6.6, which handed testers 12 days while the manual and the
    /// title bar both promised 14. A date nobody has to remember to update cannot drift.
    /// </remarks>
    public static readonly DateTime BuiltOn = GetBuildDate();

    /// <summary>The length of the build window from the build date.</summary>
    public const int TrialDays = 90;

    /// <summary>The local date after which the build refuses to start.</summary>
    public static DateTime ExpiresOn => BuiltOn.AddDays(TrialDays);

    /// <summary>Gets whether today is past the expiry date.</summary>
    public static bool IsExpired => IsExpiredOn(DateTime.Now);

    /// <summary>Gets whether <paramref name="now" /> is past the expiry date (test seam).</summary>
    public static bool IsExpiredOn(DateTime now) => now.Date > ExpiresOn.Date;

    /// <summary>Gets the whole days left in the build window (0 on the last day, negative once past).</summary>
    public static int DaysRemaining => DaysRemainingOn(DateTime.Now);

    /// <summary>Gets the whole days left relative to <paramref name="now" /> (test seam).</summary>
    public static int DaysRemainingOn(DateTime now) => (ExpiresOn.Date - now.Date).Days;

    /// <summary>Gets the expiry date formatted for display (e.g. "04 Aug 2026").</summary>
    public static string ExpiresOnDisplay => ExpiresOn.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>Gets the message shown when an expired build is launched.</summary>
    public static string ExpiredMessage =>
        "This TAKT build expired on " + ExpiresOnDisplay + "." + Environment.NewLine + Environment.NewLine +
        "Install a current release to resume audio and SimHub integration.";

    /// <summary>Gets the short one-line status shown in the title bar.</summary>
    public static string ShortHint => DaysRemaining <= 0
        ? "v" + Version + " · expires today"
        : "v" + Version + " · expires " + ExpiresOnDisplay + " · " + DaysRemaining
            + (DaysRemaining == 1 ? " day left" : " days left");

    /// <summary>
    /// Reads the compile date stamped into the assembly by Directory.Build.props.
    /// </summary>
    /// <returns>The build date, or today's date when the stamp is missing or unreadable.</returns>
    private static DateTime GetBuildDate()
    {
        foreach (AssemblyMetadataAttribute attribute in typeof(BuildExpiration).Assembly
                     .GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, "BuildDate", StringComparison.Ordinal)
                && DateTime.TryParseExact(
                    attribute.Value,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime stamped))
            {
                return stamped;
            }
        }

        // Fails open. This is a courtesy gate, and a user whose app refuses to start
        // because a build stamp went missing is a far worse outcome than one whose
        // build window runs long.
        return DateTime.Today;
    }

    private static string GetDisplayVersion()
    {
        // InformationalVersion is "x.y.z+<commit-hash>"; show just x.y.z.
        string? informational = typeof(BuildExpiration).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return "0.0.0";
        }

        int metadataStart = informational.IndexOf('+');
        return metadataStart > 0 ? informational.Substring(0, metadataStart) : informational;
    }
}
