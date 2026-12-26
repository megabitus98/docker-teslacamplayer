using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using TeslaCamPlayer.BlazorHosted.Server.Controllers;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class SeiDataEndpointTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task Body_KeepsTheShapeTheHudReads()
    {
        var path = _directory.Write("front.mp4", [1]);
        var parser = new CountingParser
        {
            Telemetry = new SeiTelemetry(
                [new SeiMetadata { FrameSeqNo = 7, LatitudeDeg = double.NaN }, new SeiMetadata { GearState = SeiMetadata.Types.Gear.Drive }, null],
                new Mp4FrameTimeline { FrameStartsMs = [0, 27.5, 60] })
        };

        var driving = await ReadBodyAsync(await GetSeiDataAsync(parser, path));
        Assert.Equal([0, 27.5, 60], driving["frameStartsMs"].ToObject<double[]>());
        Assert.Equal(3, ((JArray)driving["frames"]).Count);
        Assert.Equal(JTokenType.Null, driving["frames"][2].Type);
        Assert.Equal("7", (string)driving["frames"][0]["frameSeqNo"]);
        Assert.Equal("NaN", (string)driving["frames"][0]["latitudeDeg"]);
        Assert.Equal(0, (double)driving["frames"][1]["vehicleSpeedMps"]);
        Assert.Equal("GEAR_DRIVE", (string)driving["frames"][1]["gearState"]);

        parser.Telemetry = new SeiTelemetry([], null);
        var parked = await ReadBodyAsync(await GetSeiDataAsync(parser, path));
        Assert.Equal("""{"frameStartsMs":null,"frames":[]}""", parked.ToString(Newtonsoft.Json.Formatting.None));
    }

    [Fact]
    public async Task UnchangedFile_IsAnsweredWithoutReadingIt()
    {
        var path = _directory.Write("front.mp4", [1]);
        var parser = new CountingParser();

        var first = await GetSeiDataAsync(parser, path);
        var etag = first.Headers.ETag.ToString();
        Assert.Equal(StatusCodes.Status200OK, first.StatusCode);
        Assert.NotEmpty(etag);

        var repeated = await GetSeiDataAsync(parser, path, etag);
        Assert.Equal(StatusCodes.Status304NotModified, repeated.StatusCode);
        Assert.Equal(1, parser.ReadCount);

        _directory.Write("front.mp4", [1, 2]);
        var changed = await GetSeiDataAsync(parser, path, etag);
        Assert.Equal(StatusCodes.Status200OK, changed.StatusCode);
        Assert.NotEqual(etag, changed.Headers.ETag.ToString());
        Assert.Equal(2, parser.ReadCount);
    }

    private async Task<HttpResponse> GetSeiDataAsync(ISeiParserService parser, string path, string ifNoneMatch = null)
    {
        var settings = new FakeSettingsProvider { Settings = { ClipsRootPath = _directory.FullPath } };
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Headers.IfNoneMatch = ifNoneMatch;
        var controller = new ApiController(settings, null, null, null, null, null, parser, null, null, null, null)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var result = await controller.SeiData(Uri.EscapeDataString(path[..^".mp4".Length]), CancellationToken.None);
        if (result is StatusCodeResult status)
        {
            context.Response.StatusCode = status.StatusCode;
        }

        return context.Response;
    }

    private static async Task<JObject> ReadBodyAsync(HttpResponse response)
    {
        response.Body.Position = 0;
        return JObject.Parse(await new StreamReader(response.Body).ReadToEndAsync());
    }

    private sealed class CountingParser : ISeiParserService
    {
        public int ReadCount { get; private set; }

        public SeiTelemetry Telemetry { get; set; } = new([], null);

        public Task<SeiTelemetry> ReadTelemetryAsync(string videoFilePath, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return Task.FromResult(Telemetry);
        }
    }
}
