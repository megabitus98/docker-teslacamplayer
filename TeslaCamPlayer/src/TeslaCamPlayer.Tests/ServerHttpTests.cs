using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TeslaCamPlayer.BlazorHosted.Server.Controllers;
using TeslaCamPlayer.BlazorHosted.Server.Hubs;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>What only shows over real HTTP: how paths in a URL arrive, and the status hub.</summary>
public sealed class ServerHttpTests : IAsyncLifetime
{
    // Everything a double decoding would change
    private const string OddName = "Model3+Y %41 100% #1 é";

    private readonly TempDirectory _directory = new();
    private readonly Settings _settings;
    private readonly string _eventFolder;
    private readonly string _video;
    private WebApplication _app;
    private HttpClient _http;
    private int _clipLookups;
    private Action _onLookup = () => { };

    public ServerHttpTests()
    {
        _settings = new Settings
        {
            ClipsRootPath = Path.Combine(_directory.FullPath, OddName),
            ExportRootPath = Path.Combine(_directory.FullPath, "exports " + OddName),
            DecryptedCachePath = Path.Combine(_directory.FullPath, "decrypted")
        };
        _eventFolder = Path.Combine(_settings.ClipsRootPath, "SavedClips", "2026-12-08_14-38-11");
        _video = Path.Combine(_eventFolder, "2026-12-08_14-30-00-front.mp4");
        foreach (var folder in new[] { _eventFolder, _settings.ExportRootPath, _settings.DecryptedCachePath })
            Directory.CreateDirectory(folder);
        File.WriteAllBytes(_video, SyntheticMp4.Build([new byte[1000], new byte[1000]]));
        File.WriteAllBytes(Path.Combine(_eventFolder, "thumb.png"), [1]);
        File.WriteAllBytes(Path.Combine(_settings.ExportRootPath, OddName + ".mp4"), [1]);
        File.WriteAllBytes(Path.Combine(_directory.FullPath, "outside.mp4"), [1]);
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(ApiController).Assembly).AddNewtonsoftJson();
        builder.Services.AddSignalR();
        builder.Services.AddMemoryCache(options => options.SizeLimit = 64);
        builder.Services.AddSingleton<ISettingsProvider>(new FakeSettingsProvider(_settings));
        builder.Services.AddSingleton<IEventVideoService, EventVideoService>();
        builder.Services.AddSingleton<ISeiParserService, SeiParserService>();
        builder.Services.AddSingleton<IClipDecryptionService>(new ClipDecryptionService(new FakeSettingsProvider(_settings), null));
        builder.Services.AddSingleton(Fake.Of<IMinimapRouteService>((_, _) => Task.FromResult(new MinimapRouteResponse())));
        builder.Services.AddSingleton(Fake.Of<IRefreshProgressService>((_, _) => new RefreshStatus()));
        builder.Services.AddSingleton(Fake.Of<IExportService>((_, _) => null));
        builder.Services.AddSingleton(Fake.Of<ITeslaAuthService>((_, _) => null));
        builder.Services.AddSingleton(Fake.Of<IUpdateCheckService>((_, _) => null));
        builder.Services.AddSingleton(Fake.Of<IClipsService>((_, arguments) =>
        {
            _clipLookups++;
            _onLookup();
            return Task.FromResult((string)arguments[0] == _eventFolder ? EventWith(_video) : null);
        }));

        _app = builder.Build();
        _app.MapControllers();
        _app.MapHub<StatusHub>("/hubs/status");
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(string.Join("", _app.Urls)) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        _directory.Dispose();
    }

    [Fact]
    public async Task PlusAndPercentInAFolderName_ReachEveryEndpointAsTheyAre()
    {
        var folder = Uri.EscapeDataString(_eventFolder);
        foreach (var url in new[]
                 {
                     VideoFile.BuildApiUrl(_video),
                     $"/Api/SeiData/{Uri.EscapeDataString(_video)}",
                     $"/Api/Thumbnail/{Uri.EscapeDataString(Path.Combine(_eventFolder, "thumb.png"))}",
                     $"/Api/EventTimeline?path={folder}",
                     $"/Api/EventVideo?path={folder}&camera=front",
                     $"/Api/MinimapRoute?clipDirectoryPath={folder}",
                     $"/Api/ExportFile?path={Uri.EscapeDataString(Path.Combine(_settings.ExportRootPath, OddName + ".mp4"))}"
                 })
        {
            using var response = await _http.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {url}");
        }

        using var prepared = await _http.PostAsync($"/Api/PrepareEvent?path={folder}", null);
        Assert.Equal(HttpStatusCode.OK, prepared.StatusCode);
    }

    [Theory]
    [InlineData("", "application/octet-stream", "attachment")]
    [InlineData("&watch=true", "video/mp4", null)]
    public async Task AnExport_IsAFileToKeep_OrAVideoToWatch(string parameter, string contentType, string disposition)
    {
        using var response = await _http.GetAsync($"/Api/ExportFile?path={Uri.EscapeDataString(Path.Combine(_settings.ExportRootPath, OddName + ".mp4"))}{parameter}");

        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(disposition, response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("bytes", response.Headers.AcceptRanges); // Safari plays nothing without
    }

    [Fact]
    public async Task APathOutOfTheFolder_IsRefused_HoweverItIsWritten()
    {
        var outside = Path.Combine(_settings.ClipsRootPath, "..", "outside.mp4");
        var escaped = Uri.EscapeDataString(outside);
        foreach (var url in new[]
                 {
                     $"/Api/Video/{escaped}",
                     $"/Api/Video/{escaped.Replace("..", "%2e%2e")}",
                     $"/Api/SeiData/{escaped}",
                     $"/Api/EventTimeline?path={Uri.EscapeDataString(Path.GetDirectoryName(outside)!)}",
                     $"/Api/ExportFile?path={Uri.EscapeDataString(Path.Combine(_settings.ExportRootPath, "..", "outside.mp4"))}"
                 })
        {
            using var response = await _http.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {url}");
        }
    }

    [Fact]
    public async Task AVideoWhoseFilesAreGone_IsNotFound_AndPlaysAgainWhenTheyAreBack()
    {
        Assert.Equal(HttpStatusCode.PartialContent, await GetVideoPartAsync());
        File.Move(_video, _video + ".away");

        Assert.Equal(HttpStatusCode.NotFound, await GetVideoPartAsync());

        File.Move(_video + ".away", _video);
        Assert.Equal(HttpStatusCode.PartialContent, await GetVideoPartAsync());
        Assert.Equal(1, _clipLookups); // asking the index and reading all files again for every retry would be a flood
    }

    [Fact]
    public async Task ADecryptedFileThatTheCacheCleanupTookAway_IsDecryptedAgain()
    {
        var decrypted = Path.Combine(_settings.DecryptedCachePath, "front.mp4");
        var content = await File.ReadAllBytesAsync(_video);
        _onLookup = () => File.WriteAllBytes(decrypted, content); // what preparing the event does
        _app.Services.GetRequiredService<IMemoryCache>().Set(
            $"event-clip:{_eventFolder}", EventWith(decrypted), new MemoryCacheEntryOptions { Size = 1 });
        File.WriteAllBytes(decrypted, content);
        Assert.Equal(HttpStatusCode.PartialContent, await GetVideoPartAsync());
        Assert.Equal(0, _clipLookups);

        File.Delete(decrypted);

        Assert.Equal(HttpStatusCode.PartialContent, await GetVideoPartAsync());
        Assert.Equal(1, _clipLookups);
    }

    [Fact]
    public async Task AnExportTheServerDoesNotKnow_IsReportedAsFailed_SoThatThePageStopsWaiting()
    {
        await using var connection = new HubConnectionBuilder().WithUrl(new Uri(_http.BaseAddress!, "/hubs/status")).Build();
        var received = new TaskCompletionSource<ExportStatus>();
        connection.On<ExportStatus>("ExportStatusUpdated", received.SetResult);
        await connection.StartAsync();

        await connection.InvokeAsync("SubscribeToExport", "0123");

        var status = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("0123", ExportState.Failed), (status.JobId, status.State));
        Assert.Contains("restarted", status.ErrorMessage);
    }

    private async Task<HttpStatusCode> GetVideoPartAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/Api/EventVideo?path={Uri.EscapeDataString(_eventFolder)}&camera=front");
        request.Headers.Range = new RangeHeaderValue(0, 1500); // the header of the video and a part of the file
        using var response = await _http.SendAsync(request);
        return response.StatusCode;
    }

    private Clip EventWith(string file) => new(ClipType.Saved,
    [
        new ClipVideoSegment
        {
            StartDate = DateTime.UnixEpoch,
            EndDate = DateTime.UnixEpoch.AddMinutes(1),
            CameraFront = new VideoFile { FilePath = file, Url = VideoFile.BuildApiUrl(file), Duration = TimeSpan.FromSeconds(0.06) }
        }
    ])
    { DirectoryPath = _eventFolder };
}
