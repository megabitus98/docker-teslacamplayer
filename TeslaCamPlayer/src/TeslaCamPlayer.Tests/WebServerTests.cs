using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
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
    public async Task TheClient_LooksForAnOldCachedPageBeforeItStarts()
    {
        // Blazor finds this file by its name; what it does is tested in Client/tests/upgrade.test.mjs.
        Assert.Contains("TeslaCamPlayer.BlazorHosted.Client.lib.module.js", await _client.GetStringAsync("_framework/blazor.boot.json"));
    }

    [Fact]
    public void ThePageAndTheSettings_AreFoundNextToTheProgram()
    {
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Path.TrimEndingDirectorySeparator(LogValue("Content root path: ")));
    }
}
