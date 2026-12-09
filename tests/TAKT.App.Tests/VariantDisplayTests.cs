using System.Globalization;

using TAKT.App.Latency;
using TAKT.App.UI;
using Xunit;

namespace TAKT.App.Tests;

public class VariantDisplayTests
{
    [Fact]
    public void MapsVariantAToPuls()
    {
        Assert.Equal("PULS", VariantDisplay.Name(Variant.A));
    }

    [Fact]
    public void MapsVariantBToSimHubNative()
    {
        Assert.Equal("SimHub native", VariantDisplay.Name(Variant.B));
    }

    [Fact]
    public void ConverterMapsVariantToDisplayName()
    {
        var converter = new VariantDisplayNameConverter();
        object result = converter.Convert(Variant.A, typeof(string), parameter: null!, CultureInfo.InvariantCulture);
        Assert.Equal("PULS", result);
    }

    [Fact]
    public void ConverterReturnsEmptyForNonVariant()
    {
        var converter = new VariantDisplayNameConverter();
        object result = converter.Convert("not a variant", typeof(string), parameter: null!, CultureInfo.InvariantCulture);
        Assert.Equal(string.Empty, result);
    }
}
