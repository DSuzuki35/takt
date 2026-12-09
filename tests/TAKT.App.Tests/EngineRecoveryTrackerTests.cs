using TAKT.App.Audio;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers when a stopped-by-surprise engine is reopened, and when TAKT stops trying.
/// </summary>
/// <remarks>
/// The reported symptom this exists for: some interfaces hold an exclusive stream fine for
/// several minutes and then drop it, and before v0.7.1 the engine stayed dead until the user
/// restarted the app. The two failure modes to guard are opposite — never reopening (the bug)
/// and reopening forever (a device that is genuinely gone, retried at 4 Hz for the rest of the
/// session). Both are decided here, so both are tested here rather than against hardware.
/// </remarks>
public sealed class EngineRecoveryTrackerTests
{
    private const string DeviceId = "{0.0.0.00000000}.{a}";

    /// <summary>A hand-driven clock, so backoff is exercised without waiting for it.</summary>
    private sealed class TestClock
    {
        public long Milliseconds { get; set; }

        public long Read() => Milliseconds;
    }

    [Fact]
    public void ShouldRestart_IsFalse_ForAHealthyEngine()
    {
        var tracker = new EngineRecoveryTracker();

        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Running));
    }

    [Theory]
    [InlineData(AudioEngineState.Stopped)]
    [InlineData(AudioEngineState.Disabled)]
    [InlineData(AudioEngineState.Starting)]
    public void ShouldRestart_IsFalse_ForDeliberateOrInFlightStates(AudioEngineState state)
    {
        // Stop() is how the user and shutdown take a device out of service. Reopening behind
        // them would not be a recovery, it would be TAKT overriding an explicit instruction.
        var tracker = new EngineRecoveryTracker();

        Assert.False(tracker.ShouldRestart(DeviceId, state));
    }

    [Theory]
    [InlineData(AudioEngineState.Failed)]
    [InlineData(AudioEngineState.Invalidated)]
    public void ShouldRestart_IsImmediate_OnTheFirstUnexpectedStop(AudioEngineState state)
    {
        var tracker = new EngineRecoveryTracker();

        Assert.True(tracker.ShouldRestart(DeviceId, state));
    }

    [Fact]
    public void ShouldRestart_WaitsForBackoff_AfterAFailedAttempt()
    {
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        Assert.True(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
        tracker.RecordAttempt(DeviceId);

        // Second attempt is held off for a second; the 4 Hz poll would otherwise hammer a
        // device that just refused to open, four times a second, indefinitely.
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));

        clock.Milliseconds += 999;
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));

        clock.Milliseconds += 1;
        Assert.True(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
    }

    [Fact]
    public void ShouldRestart_GivesUp_AfterTheAttemptBudgetIsSpent()
    {
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        for (int attempt = 0; attempt < EngineRecoveryTracker.MaxConsecutiveAttempts; attempt++)
        {
            clock.Milliseconds += 60_000;
            Assert.True(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
            tracker.RecordAttempt(DeviceId);
        }

        clock.Milliseconds += 60_000;
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
        Assert.True(tracker.HasGivenUp(DeviceId));
    }

    [Fact]
    public void ShouldRestart_ReturnsTheBudget_AfterTheEngineRunsCleanly()
    {
        // The reported symptom is a drop every ten minutes or so. A lifetime attempt cap would
        // burn through five of those over an hour and then leave the device dead for good,
        // which is the bug wearing a different hat.
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        Assert.True(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
        tracker.RecordAttempt(DeviceId);
        Assert.Equal(1, tracker.GetAttempts(DeviceId));

        // Running, but not yet long enough to have proven anything.
        clock.Milliseconds += EngineRecoveryTracker.StabilityWindowMilliseconds - 1;
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Running));
        Assert.Equal(1, tracker.GetAttempts(DeviceId));

        clock.Milliseconds += 1;
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Running));
        Assert.Equal(0, tracker.GetAttempts(DeviceId));

        // And so the next drop is recovered immediately, as if it were the first.
        Assert.True(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
    }

    [Fact]
    public void ShouldRestart_DoesNotReturnTheBudget_ToAnEngineThatKeepsCollapsing()
    {
        // Reopen, die, reopen, die: every attempt is recorded and none of them survive the
        // stability window, so the budget runs out as it should.
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        for (int attempt = 0; attempt < EngineRecoveryTracker.MaxConsecutiveAttempts; attempt++)
        {
            clock.Milliseconds += 20_000;
            Assert.True(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
            tracker.RecordAttempt(DeviceId);

            // It came up, briefly — not for long enough to earn anything back.
            clock.Milliseconds += 1_000;
            Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Running));
        }

        clock.Milliseconds += 20_000;
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
    }

    [Fact]
    public void Forget_RestoresTheBudget_SoChangingTheBufferIsAnswered()
    {
        // Changing a device's buffer rebuilds its engine, and that change is exactly how a
        // user responds to a device TAKT gave up on. Meeting it with the old give-up would
        // make the setting look broken.
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        for (int attempt = 0; attempt < EngineRecoveryTracker.MaxConsecutiveAttempts; attempt++)
        {
            clock.Milliseconds += 60_000;
            tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated);
            tracker.RecordAttempt(DeviceId);
        }

        Assert.True(tracker.HasGivenUp(DeviceId));

        tracker.Forget(DeviceId);

        Assert.False(tracker.HasGivenUp(DeviceId));
        Assert.True(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
    }

    [Fact]
    public void Retain_DropsDevicesThatAreNoLongerConfigured()
    {
        var tracker = new EngineRecoveryTracker();
        tracker.RecordAttempt(DeviceId);
        tracker.RecordAttempt("other");
        Assert.Equal(1, tracker.GetAttempts(DeviceId));

        tracker.Retain(new[] { "other" });

        Assert.Equal(0, tracker.GetAttempts(DeviceId));
        Assert.Equal(1, tracker.GetAttempts("other"));
    }

    [Fact]
    public void TryReportGivenUp_FiresOnce_AndOnlyOnceTheBudgetIsSpent()
    {
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        Assert.False(tracker.TryReportGivenUp(DeviceId));

        for (int attempt = 0; attempt < EngineRecoveryTracker.MaxConsecutiveAttempts - 1; attempt++)
        {
            clock.Milliseconds += 60_000;
            tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated);
            tracker.RecordAttempt(DeviceId);

            // Still trying: claiming otherwise would tell the user TAKT had stopped.
            Assert.False(tracker.TryReportGivenUp(DeviceId));
        }

        clock.Milliseconds += 60_000;
        tracker.RecordAttempt(DeviceId);

        Assert.True(tracker.TryReportGivenUp(DeviceId));

        // The refusal path runs at 4 Hz forever, so without the latch the give-up notice
        // would be rewritten and re-logged four times a second for the rest of the session.
        Assert.False(tracker.TryReportGivenUp(DeviceId));
        Assert.False(tracker.TryReportGivenUp(DeviceId));
    }

    [Fact]
    public void TryReportGivenUp_StillFires_WhenTheLastAttemptOpenedAndThenCollapsed()
    {
        // The hole this closes. RecordAttempt spends the budget whether or not the reopen
        // succeeded, so a fifth attempt that opens cleanly and dies inside the stability
        // window exhausts the budget without any attempt ever failing. The caller's failed
        // reopen path never runs, and before this the device was abandoned in silence.
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        for (int attempt = 0; attempt < EngineRecoveryTracker.MaxConsecutiveAttempts; attempt++)
        {
            clock.Milliseconds += 60_000;
            tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated);
            tracker.RecordAttempt(DeviceId);
        }

        // The reopen worked, so the engine ran — briefly, and not for the stability window.
        clock.Milliseconds += 5_000;
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Running));

        // Then it collapsed again. No further attempt will be made.
        Assert.False(tracker.ShouldRestart(DeviceId, AudioEngineState.Invalidated));
        Assert.True(tracker.TryReportGivenUp(DeviceId));
    }

    [Fact]
    public void TryReportGivenUp_ArmsAgain_AfterForget()
    {
        var clock = new TestClock();
        var tracker = new EngineRecoveryTracker(clock.Read);

        for (int attempt = 0; attempt < EngineRecoveryTracker.MaxConsecutiveAttempts; attempt++)
        {
            clock.Milliseconds += 60_000;
            tracker.RecordAttempt(DeviceId);
        }

        Assert.True(tracker.TryReportGivenUp(DeviceId));

        // Changing the buffer rebuilds the engine and deserves a fresh notice if it fails again.
        tracker.Forget(DeviceId);
        for (int attempt = 0; attempt < EngineRecoveryTracker.MaxConsecutiveAttempts; attempt++)
        {
            clock.Milliseconds += 60_000;
            tracker.RecordAttempt(DeviceId);
        }

        Assert.True(tracker.TryReportGivenUp(DeviceId));
    }

    [Fact]
    public void Backoff_Grows_AndThenHolds()
    {
        Assert.Equal(0, EngineRecoveryTracker.GetBackoffMilliseconds(0));
        Assert.True(EngineRecoveryTracker.GetBackoffMilliseconds(1) < EngineRecoveryTracker.GetBackoffMilliseconds(2));
        Assert.True(EngineRecoveryTracker.GetBackoffMilliseconds(3) < EngineRecoveryTracker.GetBackoffMilliseconds(4));

        // Past the table, the last step is reused rather than growing without bound.
        Assert.Equal(
            EngineRecoveryTracker.GetBackoffMilliseconds(EngineRecoveryTracker.MaxConsecutiveAttempts),
            EngineRecoveryTracker.GetBackoffMilliseconds(99));
    }
}
