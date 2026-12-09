namespace TAKT.App.UI;

/// <summary>
/// Sizes the WIN VOLUME column from what its rows actually contain.
/// </summary>
/// <remarks>
/// A pure function rather than an expression in the view model, because the column now has
/// three states rather than two and the header grid and the item rows size themselves from
/// the same number — a wrong value there is a silent layout fault (a dead gutter, or clipped
/// device names) that no other test in the suite would catch.
/// </remarks>
public static class VolumeColumnLayout
{
    /// <summary>Width holding a meter, its percentage readout, and the hold toggle.</summary>
    public const double MeterWidth = 186;

    /// <summary>Width holding the hold toggle alone.</summary>
    public const double ToggleOnlyWidth = 104;

    /// <summary>Width when no endpoint has anything to put in the column.</summary>
    public const double CollapsedWidth = 0;

    /// <summary>
    /// Resolves the column width for the current device rows.
    /// </summary>
    /// <param name="anyMeter">Whether any endpoint's volume reaches its output, so a meter is drawn.</param>
    /// <param name="anyToggle">Whether any endpoint reports a volume at all, so a toggle is offered.</param>
    /// <returns>The column width in device-independent pixels.</returns>
    public static double ResolveWidth(bool anyMeter, bool anyToggle)
    {
        if (anyMeter)
        {
            return MeterWidth;
        }

        // Reserving meter space for a column that only carries the toggle steals it from the
        // device-name column, which is the one that gets clipped.
        return anyToggle ? ToggleOnlyWidth : CollapsedWidth;
    }
}
