using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using TeslaCamPlayer.BlazorHosted.Server.Controllers;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>What a browser gets for the joined video of a camera: parts, lengths and cache headers.</summary>
public sealed class EventVideoEndpointTests : IDisposable
{
    private const string Chrome = "Mozilla/5.0 (Macintosh) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36";
    private const string Safari = "Mozilla/5.0 (Macintosh) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.1 Safari/605.1.15";
    private const int PartSize = 2 * 1024 * 1024;

    private readonly TempDirectory _directory = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 16 });
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();

    public EventVideoEndpointTests()
    {
        var path = _directory.Write("front.mp4", SyntheticMp4.Build([new byte[PartSize], new byte[PartSize]]));
        var clip = new Clip(ClipType.Saved,
        [
            new ClipVideoSegment
            {
                StartDate = DateTime.UnixEpoch,
                EndDate = DateTime.UnixEpoch.AddMinutes(1),
                CameraFront = new VideoFile { FilePath = path, Url = path, Duration = TimeSpan.FromSeconds(0.06) }
            }
        ])
        { DirectoryPath = _directory.FullPath };
        _cache.Set($"event-clip:{_directory.FullPath}", clip, new MemoryCacheEntryOptions { Size = 1 });
    }

    public void Dispose()
    {
        _cache.Dispose();
        _services.Dispose();
        _directory.Dispose();
    }

    [Fact]
    public async Task OpenEndedRange_IsAnsweredInParts_SoThatTheConnectionIsFreeInBetween()
    {
        var first = await GetAsync(Chrome, "bytes=0-");
        var next = await GetAsync(Chrome, $"bytes={PartSize}-");

        Assert.Equal((206, PartSize), (first.StatusCode, first.ContentLength));
        Assert.StartsWith($"bytes 0-{PartSize - 1}/", first.Headers.ContentRange.ToString());
        Assert.Equal((206, PartSize), (next.StatusCode, next.ContentLength));
        Assert.Equal("no-store", first.Headers.CacheControl.ToString());
        Assert.NotEmpty(first.Headers.ETag.ToString());
    }

    [Fact]
    public async Task ALongRangeWithAnEnd_IsAnsweredInPartsToo()
    {
        var first = await GetAsync(Safari, $"bytes=0-{3 * PartSize / 2}"); // Safari names the last byte of the file
        var probe = await GetAsync(Safari, "bytes=0-1");

        Assert.Equal((206, PartSize), (first.StatusCode, first.ContentLength));
        Assert.StartsWith($"bytes 0-{PartSize - 1}/", first.Headers.ContentRange.ToString());
        Assert.Equal(2, probe.ContentLength);
    }

    [Theory]
    [InlineData(Safari, "bytes=0-", 206)] // it takes the end of a part for the end of the video
    [InlineData(Chrome, null, 200)]
    public async Task OtherRequests_GetAllTheyAskFor(string userAgent, string range, int status)
    {
        var response = await GetAsync(userAgent, range);

        Assert.Equal(status, response.StatusCode);
        Assert.True(response.ContentLength > 2 * PartSize);
    }

    [Theory]
    [InlineData("bytes=9223372036854775807-")]
    [InlineData("bytes=99999999-")]
    public async Task ARangeBehindTheEnd_IsRefused(string range)
        => Assert.Equal(416, (await GetAsync(Chrome, range)).StatusCode);

    [Fact]
    public async Task ACameraTheEventDoesNotHave_IsNotFound()
        => Assert.Equal(404, (await GetAsync(Chrome, null, "back")).StatusCode);

    [Theory]
    [InlineData("/etc")]
    [InlineData("%2e%2e")]
    [InlineData("")]
    public async Task AFolderOutsideTheLibrary_IsRefused(string path)
    {
        Assert.IsType<BadRequestObjectResult>(await Controller().EventVideo(path, "front", CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().EventTimeline(path, CancellationToken.None));
    }

    private async Task<HttpResponse> GetAsync(string userAgent, string range, string camera = "front")
    {
        var controller = Controller();
        controller.Request.Method = "GET";
        controller.Request.Headers.UserAgent = userAgent;
        controller.Request.Headers.Range = range;
        var result = await controller.EventVideo(_directory.FullPath, camera, CancellationToken.None);
        await result.ExecuteResultAsync(controller.ControllerContext);
        return controller.Response;
    }

    private ApiController Controller()
    {
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Response.Body = new MemoryStream();
        var settings = new FakeSettingsProvider { Settings = { ClipsRootPath = _directory.FullPath } };
        return new ApiController(settings, null, null, null, null, new NoDecryption(), null, null, null, new EventVideoService(_cache), _cache)
        {
            ControllerContext = new ControllerContext(new ActionContext(context, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor()))
        };
    }
}
