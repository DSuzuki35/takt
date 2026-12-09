using TAKT.App.Audio;
using TAKT.App.Settings;

using Xunit;

namespace TAKT.App.Tests;

public sealed class RenderEngineDynamicsTests
{
    [Fact]
    public void LiveDynamicsUpdatesAreImmediatelyAppliedToTheCurrentSynthesizer()
    {
        using var engine = new RenderEngine(new AudioDeviceInfo("test-device", "Test device", 2));

        engine.SetMixHeadroomDecibels(9f);
        engine.SetLimiterKneePercent(92f);

        Assert.Equal(9f, engine.GetMixHeadroomDecibels());
        Assert.Equal(92f, engine.GetLimiterKneePercent());
        Assert.Equal(9f, engine.Synthesizer.GetMixHeadroomDecibels());
        Assert.Equal(92f, engine.Synthesizer.GetLimiterKneePercent());
    }

    [Fact]
    public void ControllerSanitizesAndResetsItsPersistedLiveDynamicsSnapshot()
    {
        using var controller = new AudioEngineController(new AppSettings());

        controller.UpdateMixHeadroomDecibels(99f);
        controller.UpdateLimiterKneePercent(1f);
        Assert.Equal(12f, controller.Settings.MixHeadroomDecibels);
        Assert.Equal(70f, controller.Settings.LimiterKneePercent);

        controller.ResetMixDynamicsRecommended();
        Assert.Equal(6f, controller.Settings.MixHeadroomDecibels);
        Assert.Equal(85f, controller.Settings.LimiterKneePercent);
    }

    [Fact]
    public void RebuildingTheSynthesizerReappliesConfiguredGainsAndDynamics()
    {
        using var engine = new RenderEngine(new AudioDeviceInfo("test-device", "Test device", 2));

        engine.SetChannelGain(1, 1.5f);
        engine.SetMixHeadroomDecibels(8f);
        engine.SetLimiterKneePercent(90f);
        VoiceSynthesizer previousSynthesizer = engine.Synthesizer;
        engine.RebuildSynthesizer(44100, 2);

        Assert.NotSame(previousSynthesizer, engine.Synthesizer);
        Assert.Equal(44100, engine.Synthesizer.SampleRate);
        Assert.Equal(1.5f, engine.Synthesizer.GetChannelGain(1));
        Assert.Equal(8f, engine.Synthesizer.GetMixHeadroomDecibels());
        Assert.Equal(90f, engine.Synthesizer.GetLimiterKneePercent());
    }

    [Fact]
    public void ControllerDynamicsFanoutUpdatesEveryEngine()
    {
        using var firstEngine = new RenderEngine(new AudioDeviceInfo("first", "First", 2));
        using var secondEngine = new RenderEngine(new AudioDeviceInfo("second", "Second", 2));
        var engines = new[] { firstEngine, secondEngine };

        AudioEngineController.ApplyMixHeadroomToEngines(engines, 9f);
        AudioEngineController.ApplyLimiterKneeToEngines(engines, 91f);

        Assert.All(engines, engine =>
        {
            Assert.Equal(9f, engine.Synthesizer.GetMixHeadroomDecibels());
            Assert.Equal(91f, engine.Synthesizer.GetLimiterKneePercent());
        });
    }
}
