using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class HudRendererServiceTests
{
    [Theory]
    [InlineData(0.8f, 0.8)] // Tesla writes percent, in steps of 0.4
    [InlineData(1.2f, 1.2)]
    [InlineData(53.2f, 53.2)]
    [InlineData(130f, 100)]
    public void PedalPosition_IsAlreadyInPercent(float recorded, double expected)
    {
        var frame = Serialize(new SeiMetadata { AcceleratorPedalPosition = recorded });

        Assert.Equal(expected, frame.GetProperty("throttlePct").GetDouble(), 3);
    }

    [Fact]
    public void Reverse_IsDrawnWithTheSpeedOfTheCar()
    {
        var frame = Serialize(new SeiMetadata { VehicleSpeedMps = -2f, GearState = SeiMetadata.Types.Gear.Reverse });

        Assert.Equal(2, frame.GetProperty("vehicleSpeedMps").GetDouble(), 3);
        Assert.Equal("Reverse", frame.GetProperty("gearState").GetString());
    }

    private static JsonElement Serialize(SeiMetadata telemetry)
    {
        var method = typeof(HudRendererService).GetMethod(
            "SerializeSeiMessages",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var json = (string)method.Invoke(
            new HudRendererService(),
            new object[] { new List<HudTelemetryFrame> { new(telemetry) } });
        return JsonDocument.Parse(json).RootElement[0];
    }
}
