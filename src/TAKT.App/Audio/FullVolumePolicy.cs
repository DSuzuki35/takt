namespace TAKT.App.Audio;

/// <summary>
/// Decides when TAKT should drive an endpoint's Windows volume back to full scale.
/// </summary>
/// <remarks>
/// Split out from the view model so the rule is testable without a window: the enforcement
/// it governs runs on the operational poll path, which has no UI to assert against.
/// </remarks>
public static class FullVolumePolicy
{
    /// <summary>
    /// Slider positions at or above this count as full scale. A scalar round-trips through
    /// the driver, so an exact 1.0 comparison would re-issue the write forever on hardware
    /// that reports back a hair under what was set.
    /// </summary>
    public const float FullScaleThreshold = 0.999f;

    /// <summary>
    /// How far below the pre-open level a reading must sit to count as a drop.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="FullScaleThreshold" />, which answers a different question.
    /// A level that round-trips a hair under what it was before the stream opened has not
    /// moved; treating that as a drop would correct an endpoint nothing had touched.
    /// </remarks>
    public const float DropTolerance = 0.01f;

    /// <summary>
    /// Gets whether one endpoint needs a corrective write this tick.
    /// </summary>
    /// <param name="holdFullVolume">Whether the user opted this endpoint in.</param>
    /// <param name="isEnabled">Whether TAKT is driving the endpoint.</param>
    /// <param name="state">The monitor's cached reading, when the endpoint has one.</param>
    /// <param name="isArmed">Whether the endpoint's post-open correction window is open.</param>
    /// <param name="preOpenScalar">The level captured before the stream opened, when known.</param>
    /// <returns><see langword="true" /> when the endpoint should be driven to 100%.</returns>
    public static bool ShouldEnforce(
        bool holdFullVolume,
        bool isEnabled,
        EndpointVolumeState? state,
        bool isArmed,
        float? preOpenScalar)
    {
        // Not driving it means not touching it: pinning the volume of an endpoint TAKT has
        // no engine on would be reaching into a device the user did not hand over.
        if (!holdFullVolume || !isEnabled)
        {
            return false;
        }

        // Outside the window TAKT has no claim on the level. v0.6.6 corrected unconditionally
        // and so reverted deliberate adjustments within 250 ms, which is the "volume jumps,
        // sets itself" the field reported: the hold was the thing moving it. The narrower
        // scope gives up correcting a reset that happens mid-session with no stream reopen —
        // accepted deliberately, because acting only where TAKT has evidence of having caused
        // the drop is worth more than acting everywhere and being wrong about the user.
        if (!isArmed)
        {
            return false;
        }

        if (state is not { } volume || volume.Scalar >= FullScaleThreshold)
        {
            return false;
        }

        // No pre-open reading means no evidence the level moved, so there is nothing to
        // attribute to the open. Near-unreachable in practice — an endpoint with no cached
        // reading before the open has none after either, which the check above already
        // catches — but the alternative is correcting a level TAKT cannot reason about.
        if (preOpenScalar is not { } preOpen)
        {
            return false;
        }

        // Deliberately NOT gated on VolumeReachesOutput. An earlier revision required it, on
        // the reasoning that holding a software-volume endpoint at 100% cannot change the
        // haptics and only leaves ordinary system audio loud. The field report that prompted
        // this feature reframed it: the reported pain is the level resetting itself — "I
        // slide it to 100 and it goes back to 50, I have to do it twice" — which is real
        // whether or not the slider reaches the exclusive stream. Whether the endpoint
        // attenuates in hardware still governs the volume *readout*, which is a diagnostic and
        // would mislead; this is an instruction, and is obeyed.
        return volume.Scalar < preOpen - DropTolerance;
    }
}
