using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>The real server, started from a folder that is not its own, as a service or a shortcut does.</summary>
public sealed class WebServerTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "web-server-" + Guid.NewGuid().ToString("N"));
    private readonly BlockingCollection<string> _output = [];
    private readonly HttpClient _client = new();
    private Process _server;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "TeslaCamPlayer.BlazorHosted.Server.dll"), "--urls", "http://127.0.0.1:0" },
            WorkingDirectory = _folder,
            RedirectStandardOutput = true,
            Environment =
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development", // the page is in the client project, not next to the test
                ["ClipsRootPath"] = _folder,
                ["CACHE_DATABASE_PATH"] = Path.Combine(_folder, "clips.db"),
                ["EXPORT_ROOT_PATH"] = Path.Combine(_folder, "exports"),
                ["UPDATE_CHECK"] = "false"
            }
        };
        _server = Process.Start(start)!;
        _server.OutputDataReceived += (_, line) => _output.Add(line.Data ?? "");
        _server.BeginOutputReadLine();
        _client.BaseAddress = new Uri(await Task.Run(() => LogValue("Now listening on: ")));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        _server.Kill(true);
        await _server.WaitForExitAsync();
        _server.Dispose();
        Directory.Delete(_folder, true);
    }

    private string LogValue(string label)
    {
        while (_output.TryTake(out var line, TimeSpan.FromSeconds(30)))
        {
            if (line.IndexOf(label, StringComparison.Ordinal) is var at and >= 0)
                return line[(at + label.Length)..];
        }

        throw new TimeoutException($"The server did not say '{label}'.");
    }

    [Fact]
    public async Task BrowsersAskForThePageAndItsFilesEachTime_SoThatAnUpgradeReachesThem()
    {
        foreach (var address in new[] { "/", "/?eventPath=x", "/exports", "/js/site.js", "/js/dashcam/minimap-core.mjs", "/_content/MudBlazor/MudBlazor.min.css" })
        {
            using var response = await _client.GetAsync(address);

            Assert.Equal((address, HttpStatusCode.OK, "no-cache"), (address, response.StatusCode, response.Headers.CacheControl?.ToString()));
        }
    }

    [Fact]
    public async Task AnotherWebsiteInTheSameBrowser_CanNeitherChangeAnythingNorFollowTheExports()
    {
        // What a browser sends for a foreign page: it names the page, and it lets it add no header without asking.
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Post, "/Api/CancelExport?jobId=x", "http://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Post, "/Api/StartRefresh", "null"));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Post, "/hubs/status/negotiate?negotiateVersion=1", "http://evil.example"));
        using (var socket = new ClientWebSocket())
        {
            socket.Options.SetRequestHeader("Origin", "http://evil.example");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                socket.ConnectAsync(new UriBuilder(_client.BaseAddress!) { Scheme = "ws", Path = "/hubs/status" }.Uri, default));
        }

        using var question = new HttpRequestMessage(HttpMethod.Options, "/Api/CancelExport?jobId=x");
        question.Headers.Add("Origin", "http://evil.example");
        question.Headers.Add("Access-Control-Request-Method", "POST");
        question.Headers.Add("Access-Control-Request-Headers", "x-requested-with");
        using var answer = await _client.SendAsync(question);
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Origin"));

        // Our own page, also behind a proxy that changes the address, and a script without a browser
        Assert.NotEqual(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Post, "/Api/CancelExport?jobId=x", "https://cam.example", "XMLHttpRequest"));
        Assert.NotEqual(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Post, "/Api/CancelExport?jobId=x"));
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(_client.BaseAddress!, "/hubs/status")).Build();
        await hub.StartAsync();
        Assert.Equal(HubConnectionState.Connected, hub.State);
    }

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string address, string origin = null, string requestedWith = null)
    {
        using var request = new HttpRequestMessage(method, address);
        if (origin != null)
            request.Headers.Add("Origin", origin);
        if (requestedWith != null)
            request.Headers.Add("X-Requested-With", requestedWith);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task TheClient_LooksForAnOldCachedPageBeforeItStarts()
    {
        // Blazor finds this file by its name; what it does is tested in Client/tests/upgrade.test.mjs.
        // Newer SDKs put a hash into the name, and the page must load it under that one.
        var name = Regex.Match(await _client.GetStringAsync("_framework/blazor.boot.json"), @"TeslaCamPlayer\.BlazorHosted\.Client\.(\w+\.)?lib\.module\.js");
        Assert.True(name.Success);
        Assert.Contains("beforeStart", await _client.GetStringAsync(name.Value));
    }

    [Fact]
    public async Task ThePage_SaysThatItIsLoadingBeforeTheClientRuns()
    {
        // An iPhone with iOS 27 needs many seconds to start the client over http://, and the page was white until then.
        Assert.Matches("(?s)<div id=\"app\">\\s*<div class=\"loading-screen\" role=\"status\">.*Loading", await _client.GetStringAsync("/"));
    }

    [Fact]
    public void ThePageAndTheSettings_AreFoundNextToTheProgram()
    {
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Path.TrimEndingDirectorySeparator(LogValue("Content root path: ")));
    }
}
