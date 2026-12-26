using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using TeslaCamPlayer.BlazorHosted.Client.Components;
using TeslaCamPlayer.BlazorHosted.Client.Models;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>The commands the viewer sends to event-player.js, and what it shows of the state it gets back.</summary>
public sealed class ClipViewerPlayerTests : IAsyncLifetime
{
    private readonly BunitContext _context = new();
    private readonly BunitJSModuleInterop _player;

    public ClipViewerPlayerTests()
    {
        _context.Services.AddMudServices();
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
        var module = _context.JSInterop.SetupModule("./js/dashcam/event-player.js?v=0.7.1");
        _player = module.SetupModule("createEventPlayer", _ => true);
        _player.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public async Task OpeningAClip_LoadsTheWholeEventOnce()
    {
        var viewer = await OpenAsync();

        Assert.Equal(["/clips/event"], Calls("load").Select(arguments => arguments[0]));
        Assert.Contains("is-hidden", Tile(viewer, "back").ClassList); // no such camera in this event
        Assert.DoesNotContain("is-hidden", Tile(viewer, "front").ClassList);
    }

    [Fact]
    public async Task OpeningTwoClipsAtOnce_LoadsOnlyTheOneThatIsShown()
    {
        var viewer = _context.Render<ClipViewer>();

        // Quick clicks in the list: the second event is opened while the first call still waits for the player.
        var slowCall = _player.SetupVoid("setVisible", _ => true);
        var opened = viewer.InvokeAsync(() => Task.WhenAll(
            viewer.Instance.SetClipAsync(CreateClip("/clips/first")),
            viewer.Instance.SetClipAsync(CreateClip("/clips/second"))));
        slowCall.SetVoidResult();
        await opened;

        Assert.Equal(["/clips/second"], Calls("load").Select(arguments => arguments[0]));
    }

    // The back camera has no file for the first minute, which is where the playhead stands.
    [Fact]
    public async Task AnExport_TakesTheCamerasOfTheSelection_NotOfTheMinuteThatIsShown()
    {
        var start = new DateTime(2026, 7, 26, 10, 0, 0);
        var viewer = _context.Render<ClipViewer>(parameters => parameters.Add(v => v.IsExportMode, true));
        await viewer.InvokeAsync(() => viewer.Instance.SetClipAsync(new Clip(ClipType.Saved,
        [
            new ClipVideoSegment { StartDate = start, EndDate = start.AddMinutes(1), CameraFront = new VideoFile { Url = "/front1.mp4" } },
            new ClipVideoSegment { StartDate = start.AddMinutes(1), EndDate = start.AddSeconds(120.5), CameraFront = new VideoFile { Url = "/front2.mp4" }, CameraBack = new VideoFile { Url = "/back2.mp4" } }
        ])
        { DirectoryPath = "/clips/event" }));

        Assert.Equal([Cameras.Front, Cameras.Back], viewer.Instance.GetVisibleCamerasAndColumns().OrderedCameras);
        Assert.Contains("00:02:00", viewer.Find(".timeline-info-bar").TextContent);
        Assert.DoesNotContain("00:02:00.", viewer.Find(".timeline-info-bar").TextContent);

        await SelectAsync(viewer, 0, 30);
        Assert.Equal([Cameras.Front], viewer.Instance.GetVisibleCamerasAndColumns().OrderedCameras);

        await SelectAsync(viewer, 60, 90);
        viewer.Render(parameters => parameters.Add(v => v.CameraFilter, new CameraFilterValues { ShowFront = false }));
        Assert.Equal([Cameras.Back], viewer.Instance.GetVisibleCamerasAndColumns().OrderedCameras);
    }

    private static Task SelectAsync(IRenderedComponent<ClipViewer> viewer, double from, double to)
        => viewer.InvokeAsync(() => typeof(ClipViewer).GetField("_exportRange", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(viewer.Instance, (from, to)));

    [Fact]
    public async Task ReportedPositions_MoveTheSlider_WithoutSeekingBack()
    {
        var viewer = await OpenAsync();

        for (var i = 1; i <= 5; i++)
            await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(i * 10.123, 0, true, false));

        Assert.Equal(50.615, viewer.FindComponent<MudSlider<double>>().Instance.Value, 3);
        Assert.Empty(Calls("seek"));
    }

    // A touch screen reports the end of the touch before the click: a menu that closes on the touch never gets the click.
    [Fact]
    public async Task TheSpeedMenu_AlsoWorksOnATouchScreen()
    {
        var popovers = _context.Render<MudPopoverProvider>();
        var viewer = await OpenAsync();
        await viewer.Find(".playback-speed-badge .mud-menu button").ClickAsync(new MouseEventArgs());

        await Speed().TriggerEventAsync("ontouchend", new TouchEventArgs());
        await Speed().ClickAsync(new MouseEventArgs());

        Assert.Equal(1.5, Calls("setRate").Single()[0]);
        Assert.Empty(popovers.FindAll(".mud-popover-open"));

        AngleSharp.Dom.IElement Speed() => popovers.FindAll(".mud-list-item").Single(item => item.TextContent.Trim() == "1.5x");
    }

    [Fact]
    public async Task MovingTheSlider_Seeks_AndPlaybackContinuesOnRelease()
    {
        var viewer = await OpenAsync();
        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(5, 0, true, false));
        var slider = viewer.Find(".slider-container input");

        await slider.TriggerEventAsync("onpointerdown", new PointerEventArgs());
        await viewer.InvokeAsync(() => viewer.FindComponent<MudSlider<double>>().Instance.ValueChanged.InvokeAsync(42));
        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(5.2, 0, false, false)); // a late report
        Assert.Equal(42, viewer.FindComponent<MudSlider<double>>().Instance.Value);
        await slider.TriggerEventAsync("onpointerup", new PointerEventArgs());

        Assert.Equal(["pause", "seek", "play"], Names().Where(n => n is "pause" or "seek" or "play"));
        Assert.Equal(42d, Calls("seek").Single()[0]);
    }

    [Fact]
    public async Task DraggingTheSliderToTheEnd_StopsThere()
    {
        var viewer = await OpenAsync();
        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(5, 0, true, false));
        var slider = viewer.Find(".slider-container input");

        await slider.TriggerEventAsync("onpointerdown", new PointerEventArgs());
        await viewer.InvokeAsync(() => viewer.FindComponent<MudSlider<double>>().Instance.ValueChanged.InvokeAsync(121));
        await slider.TriggerEventAsync("onpointerup", new PointerEventArgs());

        Assert.Equal(["pause", "seek"], Names().Where(n => n is "pause" or "seek" or "play")); // play starts over
    }

    [Fact]
    public async Task ACameraMissingInTheNextMinute_IsHiddenOnlyThere()
    {
        var viewer = await OpenAsync();

        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(70, 61, true, false));
        Assert.Contains("is-hidden", Tile(viewer, "left-repeater").ClassList);

        await viewer.InvokeAsync(() => viewer.Instance.OnPlayerState(10, 0, true, false));
        Assert.DoesNotContain("is-hidden", Tile(viewer, "left-repeater").ClassList);
    }

    [Fact]
    public async Task HiddenCameras_AreNotPlayed_AndFullscreenPlaysOnlyOne()
    {
        var viewer = await OpenAsync();
        await Tile(viewer, "front").ClickAsync(new MouseEventArgs());
        Assert.Equal(["front"], Assert.IsType<string[]>(Calls("setVisible").Last()[0]));

        await Tile(viewer, "front").ClickAsync(new MouseEventArgs());
        Assert.Equal(6, Assert.IsType<string[]>(Calls("setVisible").Last()[0]).Length);

        viewer.Render(parameters => parameters.Add(v => v.CameraFilter, new CameraFilterValues { ShowBack = false }));
        Assert.DoesNotContain("back", Assert.IsType<string[]>(Calls("setVisible").Last()[0]));
    }

    [Fact]
    public async Task LeavingFullscreenDuringTheEnterAnimation_PlaysAllCamerasAgain()
    {
        var viewer = await OpenAsync();
        var enter = _context.JSInterop.Setup<bool>("clipViewer.animateFullscreenEnter", _ => true);
        var exit = _context.JSInterop.Setup<bool>("clipViewer.animateFullscreenExit", _ => true);

        var entering = Tile(viewer, "front").ClickAsync(new MouseEventArgs());
        var leaving = viewer.InvokeAsync(viewer.Instance.ExitFullscreenFromJs);
        enter.SetResult(true);
        await entering;
        exit.SetResult(true);
        await leaving;

        Assert.Equal(6, Assert.IsType<string[]>(Calls("setVisible").Last()[0]).Length);
    }

    [Fact]
    public async Task OpeningAnEventWithoutTheFullscreenCamera_LeavesFullscreen()
    {
        var viewer = await OpenAsync();
        await Tile(viewer, "left-repeater").ClickAsync(new MouseEventArgs());
        Assert.Equal(["left-repeater"], Assert.IsType<string[]>(Calls("setVisible").Last()[0]));

        var clip = CreateClip("/clips/other");
        await viewer.InvokeAsync(() => viewer.Instance.SetClipAsync(new Clip(ClipType.Saved, [clip.Segments[1]]) { DirectoryPath = "/clips/other" }));

        Assert.Equal(6, Assert.IsType<string[]>(Calls("setVisible").Last()[0]).Length);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _context.DisposeAsync();

    private async Task<IRenderedComponent<ClipViewer>> OpenAsync()
    {
        var viewer = _context.Render<ClipViewer>();
        await viewer.InvokeAsync(() => viewer.Instance.SetClipAsync(CreateClip()));
        return viewer;
    }

    private static AngleSharp.Dom.IElement Tile(IRenderedComponent<ClipViewer> viewer, string camera)
        => viewer.Find($".grid-tile[data-camera='{camera}']");

    private IEnumerable<string> Names() => _player.Invocations.Select(i => i.Identifier);

    private List<IReadOnlyList<object>> Calls(string method)
        => _player.Invocations.Where(i => i.Identifier == method).Select(i => i.Arguments).ToList();

    private static Clip CreateClip(string directory = "/clips/event")
    {
        var start = new DateTime(2026, 7, 26, 10, 0, 0);
        return new Clip(ClipType.Saved,
        [
            new ClipVideoSegment
            {
                StartDate = start,
                EndDate = start.AddMinutes(1),
                CameraFront = new VideoFile { Url = "/front-1.mp4" },
                CameraLeftRepeater = new VideoFile { Url = "/left-1.mp4" }
            },
            new ClipVideoSegment
            {
                StartDate = start.AddSeconds(61),
                EndDate = start.AddSeconds(121),
                CameraFront = new VideoFile { Url = "/front-2.mp4" }
            }
        ])
        { DirectoryPath = directory };
    }
}
