using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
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
        var slider = viewer.FindComponent<MudSlider<double>>();
        var renders = slider.RenderCount;

        for (var i = 1; i <= 5; i++)
            await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(i, 0, true, false));

        Assert.Equal(5, slider.RenderCount - renders);
    }

    // The player reports five times a second
    [Fact]
    public async Task APositionThatMoves_DrawsOnlyTheSlider()
    {
        var viewer = await OpenAsync();
        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(1, 0, true, false));
        var buttons = viewer.FindComponents<MudIconButton>();
        int Renders() => buttons.Sum(button => button.RenderCount);
        var before = Renders();

        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(2, 0, true, false));
        Assert.Equal(before, Renders());
        Assert.Equal("2", viewer.Find("input[type=range]").GetAttribute("value"));
        Assert.Equal("10:00:02", viewer.Find(".playhead-time").TextContent[..8]); // below the timeline of a phone

        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(3, 0, false, false));
        Assert.True(Renders() > before, "the button shows that the video stands still");

        viewer.Render(parameters => parameters.Add(v => v.IsExportMode, true));
        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(4, 0, false, false));
        Assert.Contains("10:00:04", viewer.Find(".timeline-info-bar").TextContent);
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

    // What the @container rules in _viewer.scss place the cameras by when the viewer is higher than wide, as on a phone
    [Theory]
    [InlineData("front", "front 1 / span 6")]
    [InlineData("front back", "front 1 / span 6, back 1 / span 6")]
    [InlineData("front left-repeater right-repeater", "front 1 / span 6, left-repeater 1 / span 3, right-repeater 4 / span 3")]
    [InlineData("front left-repeater right-repeater back", "front 1 / span 6, left-repeater 1 / span 3, right-repeater 4 / span 3, back 4 / span 3")]
    [InlineData("left-pillar right-pillar left-repeater right-repeater back", "left-pillar 1 / span 6, right-pillar 1 / span 3, left-repeater 4 / span 3, right-repeater 1 / span 3, back 4 / span 3")]
    [InlineData("front left-pillar right-pillar left-repeater right-repeater back", "front 1 / span 6, left-pillar 1 / span 3, right-pillar 4 / span 3, left-repeater 1 / span 2, back 3 / span 2, right-repeater 5 / span 2")]
    public async Task OnAPhone_TheFirstCameraIsWide_AndTheOthersFillTheRowsBelow(string cameras, string expected)
    {
        var viewer = await OpenAsync(cameras.Split(' '));

        var placed = viewer.FindAll(".grid-tile:not(.is-hidden)")
            .Select(tile => (Camera: tile.GetAttribute("data-camera"), Style: Regex.Match(tile.GetAttribute("style")!, "--portrait-column: ([^;]+); --portrait-order: (\\d);")))
            .OrderBy(tile => int.Parse(tile.Style.Groups[2].Value))
            .Select(tile => $"{tile.Camera} {tile.Style.Groups[1].Value}");

        Assert.Equal(expected, string.Join(", ", placed));
        // What the rules for a phone held sideways, and for the cell that four cameras leave free, go by
        Assert.Contains($"cameras-{cameras.Split(' ').Length}", viewer.Find(".viewer").ClassList);
        Assert.Equal(cameras.Split(' ') is [var first, .., var last] ? $"{first} {last}" : cameras,
            string.Join(" ", viewer.FindAll(".is-first").Concat(viewer.FindAll(".is-last")).Select(tile => tile.GetAttribute("data-camera"))));
    }

    private async Task<IRenderedComponent<ClipViewer>> OpenAsync(params string[] cameras)
    {
        VideoFile Video(string camera) => cameras.Length == 0 && camera == "front" || cameras.Contains(camera) ? new VideoFile { Url = $"/{camera}.mp4" } : null;
        var start = new DateTime(2026, 7, 26, 10, 0, 0);
        var viewer = _context.Render<ClipViewer>();
        await viewer.InvokeAsync(() => viewer.Instance.SetClipAsync(new Clip(ClipType.Saved,
        [
            new ClipVideoSegment
            {
                StartDate = start, EndDate = start.AddMinutes(1),
                CameraFront = Video("front"), CameraBack = Video("back"),
                CameraLeftRepeater = Video("left-repeater"), CameraRightRepeater = Video("right-repeater"),
                CameraLeftBPillar = Video("left-pillar"), CameraRightBPillar = Video("right-pillar")
            }
        ])
        { DirectoryPath = "/clips/event" }));
        return viewer;
    }
}
