using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Bunit;
using Bunit.JSInterop;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using TeslaCamPlayer.BlazorHosted.Client.Components;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class ClipViewerPlaybackSpeedTests : IAsyncLifetime
{
    private const double SelectedPlaybackSpeed = 2.0;
    private readonly BunitContext _context = new();

    public ClipViewerPlaybackSpeedTests()
    {
        _context.Services.AddMudServices();
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public async Task VideoEnded_ReappliesSelectedPlaybackSpeedBeforeResuming()
    {
        var cut = _context.Render<ClipViewer>();
        await LoadClipAsync(cut, CreateClip(), "/segment-1.mp4");
        SetPrivateField(cut.Instance, "_playbackSpeed", SelectedPlaybackSpeed);
        var firstNewInvocation = _context.JSInterop.Invocations.Count;

        var transition = cut.InvokeAsync(
            () => ActiveVideo(cut, "/segment-1.mp4").TriggerEventAsync("onended", EventArgs.Empty));

        CompleteVideoLoad(cut, "/segment-2.mp4");
        await transition;

        var transitionInvocations = _context.JSInterop.Invocations
            .Skip(firstNewInvocation)
            .ToList();
        var playbackRateIndex = transitionInvocations.FindIndex(IsSelectedPlaybackRateWrite);
        var playIndex = transitionInvocations.FindIndex(
            invocation => invocation.Identifier == "HTMLVideoElement.prototype.play.call");

        Assert.True(playbackRateIndex >= 0, "The replacement video never received the selected playback rate.");
        Assert.True(playIndex > playbackRateIndex, "Playback resumed before the selected playback rate was restored.");
    }

    [Fact]
    public async Task SeekAcrossSegments_ReappliesSelectedPlaybackSpeed()
    {
        var cut = _context.Render<ClipViewer>();
        await LoadClipAsync(cut, CreateClip(), "/segment-1.mp4");
        SetPrivateField(cut.Instance, "_playbackSpeed", SelectedPlaybackSpeed);
        var firstNewInvocation = _context.JSInterop.Invocations.Count;

        var transition = cut.InvokeAsync(
            () => InvokePrivateTaskAsync(cut.Instance, "SeekToTimelineSecondsAsync", 61d));

        CompleteVideoLoad(cut, "/segment-2.mp4");
        await transition;

        Assert.Contains(
            _context.JSInterop.Invocations.Skip(firstNewInvocation),
            IsSelectedPlaybackRateWrite);
    }

    public Task InitializeAsync()
        => Task.CompletedTask;

    public async Task DisposeAsync()
        => await _context.DisposeAsync();

    private static async Task LoadClipAsync(
        IRenderedComponent<ClipViewer> cut,
        Clip clip,
        string expectedSource)
    {
        var load = cut.InvokeAsync(() => cut.Instance.SetClipAsync(clip));
        CompleteVideoLoad(cut, expectedSource);
        await load;
    }

    private static void CompleteVideoLoad(
        IRenderedComponent<ClipViewer> cut,
        string expectedSource)
    {
        cut.WaitForAssertion(() => Assert.Equal(expectedSource, ActiveVideo(cut, expectedSource).GetAttribute("src")));
        ActiveVideo(cut, expectedSource).TriggerEvent("onloadeddata", EventArgs.Empty);
    }

    private static AngleSharp.Dom.IElement ActiveVideo(
        IRenderedComponent<ClipViewer> cut,
        string expectedSource)
        => cut.FindAll("video")
            .Single(video => video.GetAttribute("src") == expectedSource);

    private static bool IsSelectedPlaybackRateWrite(JSRuntimeInvocation invocation)
        => invocation.Identifier == "setProperty"
           && invocation.Arguments.Count == 3
           && Equals(invocation.Arguments[1], "playbackRate")
           && Equals(invocation.Arguments[2], SelectedPlaybackSpeed);

    private static void SetPrivateField<T>(ClipViewer viewer, string fieldName, T value)
    {
        var field = typeof(ClipViewer).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewer, value);
    }

    private static async Task InvokePrivateTaskAsync(
        ClipViewer viewer,
        string methodName,
        params object[] arguments)
    {
        var method = typeof(ClipViewer).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = Assert.IsAssignableFrom<Task>(method.Invoke(viewer, arguments));
        await task;
    }

    private static Clip CreateClip()
    {
        var start = new DateTime(2026, 7, 26, 10, 0, 0, DateTimeKind.Utc);
        return new Clip(ClipType.Saved,
        [
            new ClipVideoSegment
            {
                StartDate = start,
                EndDate = start.AddMinutes(1),
                CameraFront = new VideoFile { Url = "/segment-1.mp4" }
            },
            new ClipVideoSegment
            {
                StartDate = start.AddMinutes(1),
                EndDate = start.AddMinutes(2),
                CameraFront = new VideoFile { Url = "/segment-2.mp4" }
            }
        ]);
    }
}
