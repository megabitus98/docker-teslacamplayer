using System;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using TeslaCamPlayer.BlazorHosted.Client.Components;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>Rendering the viewer costs about as much as drawing the map: only do it when something changed.</summary>
public sealed class ClipViewerRenderTests : IAsyncLifetime
{
    private readonly BunitContext _context = new();

    public ClipViewerRenderTests()
    {
        _context.Services.AddMudServices();
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _context.DisposeAsync();

    [Fact]
    public async Task AReportedPosition_IsRenderedOnce()
    {
        var viewer = await OpenAsync();
        var renders = viewer.RenderCount;

        for (var i = 1; i <= 5; i++)
            await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(i, 0, true, false));

        Assert.Equal(5, viewer.RenderCount - renders);
    }

    [Fact]
    public async Task MovingTheMouseOverTheTimeline_ReachesTheViewerOnlyWhileAnExportMarkerIsDragged()
    {
        var viewer = await OpenAsync();
        viewer.Render(parameters => parameters.Add(v => v.IsExportMode, true));
        const string timeline = ".slider-container";

        Assert.Throws<MissingEventHandlerException>(() => viewer.Find(timeline).PointerMove(new PointerEventArgs()));

        await viewer.Find(".export-start-marker").TriggerEventAsync("onpointerdown", new PointerEventArgs { Buttons = 1 });
        await viewer.Find(timeline).TriggerEventAsync("onpointermove", new PointerEventArgs { Buttons = 1 });
        await viewer.Find(timeline).TriggerEventAsync("onpointerup", new PointerEventArgs());

        viewer.WaitForAssertion(() => Assert.Throws<MissingEventHandlerException>(() => viewer.Find(timeline).PointerMove(new PointerEventArgs())));
    }

    private async Task<IRenderedComponent<ClipViewer>> OpenAsync()
    {
        var start = new DateTime(2026, 7, 26, 10, 0, 0);
        var viewer = _context.Render<ClipViewer>();
        await viewer.InvokeAsync(() => viewer.Instance.SetClipAsync(new Clip(ClipType.Saved,
        [
            new ClipVideoSegment { StartDate = start, EndDate = start.AddMinutes(1), CameraFront = new VideoFile { Url = "/front.mp4" } }
        ])
        { DirectoryPath = "/clips/event" }));
        return viewer;
    }
}
