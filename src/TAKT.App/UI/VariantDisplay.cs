using System;
using System.Globalization;
using System.Windows.Data;

using TAKT.App.Latency;

namespace TAKT.App.UI;

/// <summary>
/// Maps the internal <see cref="Variant" /> enum to its user-facing path name.
/// The enum stays A/B everywhere in the benchmark; only the UI reads these labels.
/// </summary>
public static class VariantDisplay
{
    /// <summary>Gets the display name for a measurement path.</summary>
    public static string Name(Variant variant) => variant switch
    {
        Variant.A => "PULS",
        Variant.B => "SimHub native",
        _ => variant.ToString(),
    };
}

/// <summary>
/// Binds a <see cref="Variant" /> value to its <see cref="VariantDisplay" /> label
/// so the path selector shows "PULS" / "SimHub native" instead of the raw enum.
/// </summary>
public sealed class VariantDisplayNameConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is Variant variant ? VariantDisplay.Name(variant) : string.Empty;
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
