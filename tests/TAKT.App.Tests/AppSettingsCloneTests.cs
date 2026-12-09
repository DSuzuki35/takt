using System.Collections;
using System.Linq;
using System.Reflection;

using TAKT.App.Settings;

using Xunit;

namespace TAKT.App.Tests;

/// <summary>
/// Covers that copying settings copies all of them.
/// </summary>
/// <remarks>
/// The audio controller used to keep its own copy routine that reproduced five of twelve
/// properties and silently dropped the rest — harmless only because nothing read them back,
/// and a trap for whoever first did. The reflection test is the point: a property added later
/// and forgotten in <see cref="AppSettings.Clone" /> fails here rather than in the field.
/// </remarks>
public sealed class AppSettingsCloneTests
{
    [Fact]
    public void Clone_CopiesEveryPublicProperty()
    {
        AppSettings original = Populated();
        AppSettings copy = original.Clone();

        foreach (PropertyInfo property in typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            object? left = property.GetValue(original);
            object? right = property.GetValue(copy);

            if (left is IEnumerable leftItems and not string)
            {
                Assert.Equal(
                    leftItems.Cast<object>().Select(item => item.ToString()),
                    ((IEnumerable)right!).Cast<object>().Select(item => item.ToString()));
                continue;
            }

            if (property.PropertyType == typeof(WindowPosition))
            {
                var leftPosition = (WindowPosition)left!;
                var rightPosition = (WindowPosition)right!;
                Assert.Equal(leftPosition.Left, rightPosition.Left);
                Assert.Equal(leftPosition.Top, rightPosition.Top);
                Assert.Equal(leftPosition.Width, rightPosition.Width);
                Assert.Equal(leftPosition.Height, rightPosition.Height);
                continue;
            }

            Assert.Equal(left, right);
        }
    }

    [Fact]
    public void Clone_SharesNoMutableStateWithTheOriginal()
    {
        AppSettings original = Populated();
        AppSettings copy = original.Clone();

        copy.EnabledDeviceIds.Add("added");
        copy.FullVolumeDeviceIds.Add("added");
        copy.BufferSizes["added"] = 3;
        copy.ChannelGains["added"] = 2f;
        copy.ChannelDisplayNames["added"] = "added";
        copy.DeviceNames["added"] = "added";
        copy.WindowPosition.Left = 999;

        Assert.DoesNotContain("added", original.EnabledDeviceIds);
        Assert.DoesNotContain("added", original.FullVolumeDeviceIds);
        Assert.DoesNotContain("added", original.BufferSizes.Keys);
        Assert.DoesNotContain("added", original.ChannelGains.Keys);
        Assert.DoesNotContain("added", original.ChannelDisplayNames.Keys);
        Assert.DoesNotContain("added", original.DeviceNames.Keys);
        Assert.Equal(10, original.WindowPosition.Left);
    }

    private static AppSettings Populated()
    {
        var settings = new AppSettings
        {
            MixHeadroomDecibels = 8f,
            LimiterKneePercent = 90f,
            StartWithSimHub = true,
            CloseWithSimHub = false,
            StartMinimized = true,
            AppExecutablePath = @"C:\takt\TAKT.exe",
            TrayHintShown = true,
            WindowPosition = new WindowPosition { Left = 10, Top = 20, Width = 30, Height = 40 },
        };

        settings.EnabledDeviceIds.Add("device-a");
        settings.FullVolumeDeviceIds.Add("device-a");
        settings.DeviceNames["device-a"] = "ButtKicker";
        settings.BufferSizes["device-a"] = 5;
        settings.ChannelDisplayNames["device-a:0"] = "Seat";
        settings.ChannelGains["device-a:0"] = 1.5f;
        return settings;
    }
}
