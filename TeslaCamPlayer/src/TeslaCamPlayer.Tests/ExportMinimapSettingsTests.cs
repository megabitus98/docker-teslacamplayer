using System.Collections.Generic;
using System.Reflection;
using TeslaCamPlayer.BlazorHosted.Client.Pages;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class ExportMinimapSettingsTests
{
    [Fact]
    public void CoordinateSetting_DefaultsOffAtEveryPublicBoundary()
    {
        Assert.False(new ExportRequest().IncludeMinimapCoordinates);
        Assert.False(new ExportSettingsDialog().IncludeMinimapCoordinates);
        Assert.False(new HudRenderRequest().ShowMinimapCoordinates);
    }

    [Fact]
    public void PythonArguments_IncludeCoordinateFlagOnlyWhenRequested()
    {
        var method = typeof(HudRendererService).GetMethod(
            "BuildPythonArgumentList",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var renderer = new HudRendererService();

        var disabled = Assert.IsAssignableFrom<IReadOnlyList<string>>(
            method.Invoke(renderer, new object[] { Request(showCoordinates: false) }));
        var enabled = Assert.IsAssignableFrom<IReadOnlyList<string>>(
            method.Invoke(renderer, new object[] { Request(showCoordinates: true) }));

        Assert.DoesNotContain("--show-minimap-coordinates", disabled);
        Assert.Contains("--show-minimap-coordinates", enabled);
    }

    private static HudRenderRequest Request(bool showCoordinates)
        => new()
        {
            SeiJsonPath = "/tmp/sei.json",
            OutputDirectory = "/tmp/frames",
            Width = 1280,
            Height = 720,
            FrameRate = 30,
            RenderMinimap = true,
            ShowMinimapCoordinates = showCoordinates
        };
}
