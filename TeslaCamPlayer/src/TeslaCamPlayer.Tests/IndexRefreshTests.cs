using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using TeslaCamPlayer.BlazorHosted.Client.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;
using Index = TeslaCamPlayer.BlazorHosted.Client.Pages.Index;

namespace TeslaCamPlayer.Tests;

public sealed class IndexRefreshTests : IAsyncLifetime
{
    private const string ReloadRequest = "GET /Api/GetAvailableDates";

    private readonly BunitContext _context = new();
    private readonly RecordingHandler _server = new();

    public IndexRefreshTests()
    {
        _context.Services.AddMudServices();
        _context.Services.AddSingleton<StatusHubClient>();
        _context.Services.AddSingleton(new HttpClient(_server) { BaseAddress = new Uri("http://localhost/") });
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _context.DisposeAsync();

    [Fact]
    public async Task RefreshButton_OnlyStartsTheRefresh()
    {
        await InvokeAsync("RefreshEventsAsync", true);

        Assert.Contains("POST /Api/StartRefresh", _server.Requests);
        Assert.DoesNotContain("GET /Api/GetClips", _server.Requests); // reads the whole library
    }

    [Fact]
    public async Task IdleStatusOnConnect_DoesNotReloadTheList()
    {
        await InvokeAsync("HandleRefreshStatusAsync", new RefreshStatus { Processed = 0 });

        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task RunningRefresh_ReloadsTheListAtAModestRateAndOnceAtTheEnd()
    {
        for (var processed = 0; processed < 4; processed++)
        {
            await InvokeAsync("HandleRefreshStatusAsync", new RefreshStatus { IsRefreshing = true, Processed = processed, Total = 4 });
            await Task.Delay(250); // the rate at which the server reports progress
        }

        Assert.Equal(1, _server.Requests.Count(request => request == ReloadRequest));

        await InvokeAsync("HandleRefreshStatusAsync", new RefreshStatus { Processed = 4, Total = 4 });

        Assert.Equal(2, _server.Requests.Count(request => request == ReloadRequest));
    }

    // The reload that is running when the refresh ends may have read the list before the last batch.
    [Fact]
    public async Task EndOfRefresh_ReloadsEvenWhenAReloadIsStillRunning()
    {
        _server.Gate = new SemaphoreSlim(0);
        await InvokeAsync("HandleRefreshStatusAsync", new RefreshStatus { IsRefreshing = true, Processed = 1, Total = 2 });
        await InvokeAsync("HandleRefreshStatusAsync", new RefreshStatus { Processed = 2, Total = 2 });

        _server.Gate.Release(2);

        for (var attempt = 0; attempt < 1000 && _server.Requests.Count < 2; attempt++)
            await Task.Delay(20);
        Assert.Equal(2, _server.Requests.Count(request => request == ReloadRequest));
    }

    private IRenderedComponent<HeadlessIndex> _page;

    private async Task InvokeAsync(string method, object argument)
    {
        _page ??= _context.Render<HeadlessIndex>();
        var target = typeof(Index).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
        await _page.InvokeAsync(() => (Task)target!.Invoke(_page.Instance, new[] { argument }));
    }

    // The page without its markup and without the hub connection it opens on start.
    private sealed class HeadlessIndex : Index
    {
        protected override Task OnInitializedAsync() => Task.CompletedTask;
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly List<string> _requests = new();

        public SemaphoreSlim Gate { get; set; }

        public List<string> Requests
        {
            get { lock (_requests) return _requests.ToList(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_requests) _requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (Gate != null)
                await Gate.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        }
    }
}
