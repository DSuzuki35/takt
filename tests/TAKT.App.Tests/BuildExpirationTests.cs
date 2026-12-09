using System;

using TAKT.App;
using Xunit;

namespace TAKT.App.Tests;

public class BuildExpirationTests
{
    [Fact]
    public void VersionComesFromTheSharedReleaseVersion()
    {
        Assert.Equal("1.0.2", BuildExpiration.Version);
    }

    [Fact]
    public void NotExpiredBeforeExpiryDate()
    {
        DateTime dayBefore = BuildExpiration.ExpiresOn.AddDays(-1);
        Assert.False(BuildExpiration.IsExpiredOn(dayBefore));
    }

    [Fact]
    public void NotExpiredOnExpiryDayItself()
    {
        // The build runs through the whole of its final day.
        DateTime lastMoment = BuildExpiration.ExpiresOn.Date.AddHours(23).AddMinutes(59);
        Assert.False(BuildExpiration.IsExpiredOn(lastMoment));
    }

    [Fact]
    public void ExpiredTheDayAfterExpiry()
    {
        DateTime dayAfter = BuildExpiration.ExpiresOn.AddDays(1);
        Assert.True(BuildExpiration.IsExpiredOn(dayAfter));
    }

    [Fact]
    public void TrialWindowIsNinetyDaysFromBuild()
    {
        Assert.Equal(90, DateExpiryDelta());
        Assert.Equal(90, BuildExpiration.TrialDays);
    }

    [Fact]
    public void DaysRemainingCountsDownToZeroOnExpiryDay()
    {
        Assert.Equal(90, BuildExpiration.DaysRemainingOn(BuildExpiration.BuiltOn));
        Assert.Equal(1, BuildExpiration.DaysRemainingOn(BuildExpiration.ExpiresOn.AddDays(-1)));
        Assert.Equal(0, BuildExpiration.DaysRemainingOn(BuildExpiration.ExpiresOn));
    }

    [Fact]
    public void BuildDateComesFromTheBuild_NotAHandMaintainedConstant()
    {
        // The constant this replaced was bumped by hand at each release and the bump was
        // missed for v0.6.6, which handed testers 12 days while promising 14. A stamp that
        // has gone stale by weeks is the failure this guards.
        Assert.NotEqual(default, BuildExpiration.BuiltOn);
        Assert.True(
            BuildExpiration.BuiltOn.Date <= DateTime.Today.AddDays(1),
            $"Build date {BuildExpiration.BuiltOn:yyyy-MM-dd} is in the future.");
        Assert.True(
            BuildExpiration.BuiltOn.Date >= DateTime.Today.AddDays(-7),
            $"Build date {BuildExpiration.BuiltOn:yyyy-MM-dd} is stale — the stamp is not tracking the build.");
    }

    private static int DateExpiryDelta()
    {
        return (BuildExpiration.ExpiresOn.Date - BuildExpiration.BuiltOn.Date).Days;
    }
}
