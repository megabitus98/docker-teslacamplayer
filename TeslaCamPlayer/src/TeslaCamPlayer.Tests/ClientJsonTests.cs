using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>The server writes JSON with Newtonsoft, the page reads it with code that is generated for the types it lists.</summary>
public sealed class ClientJsonTests
{
    // As ASP.NET's AddNewtonsoftJson
    private static readonly Newtonsoft.Json.JsonSerializer Server = Newtonsoft.Json.JsonSerializer.Create(new()
    {
        ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() }
    });

    private static readonly Clip Event = new(ClipType.Sentry,
    [
        new ClipVideoSegment
        {
            StartDate = new DateTime(2026, 7, 26, 10, 0, 0),
            EndDate = new DateTime(2026, 7, 26, 10, 0, 59).AddTicks(1234567),
            CameraFront = new VideoFile
            {
                FilePath = "/clips/ă/front.mp4", Url = "/Api/Video/x", EventFolderName = "e", ClipType = ClipType.Sentry, Camera = Cameras.Front,
                StartDate = new DateTime(2026, 7, 26, 10, 0, 0), Duration = TimeSpan.FromSeconds(59.5), IsEncrypted = true
            }
        }
    ])
    {
        DirectoryPath = "/clips/ă", ThumbnailUrl = "/Api/Thumbnail/x",
        Event = new Event
        {
            Timestamp = new DateTime(2026, 7, 26, 10, 0, 30), City = "Iași", Street = "Strada \"1\"", EstLat = "47.15", EstLon = "27.58",
            Reason = "sentry_aware_object_detection", Camera = Cameras.RightRepeater
        }
    };

    private static readonly AppSettingsResponse Settings = new()
    {
        NeedsSetup = true, SetupReason = "why",
        Settings = [new AppSettingItem { Key = "TimeFormat", Options = ["12h", "24h"], EffectiveValue = "24h", IsSecret = true, IsValid = false }]
    };

    public static TheoryData<object> Answers => new()
    {
        new AppConfig { EnableDelete = true, SpeedUnit = "mph", TimeFormat = "24h", DateFormat = "yyyy-MM-dd", UiBlurPx = 3 },
        Settings,
        Event,
        new ClipPagedResponse { Items = [Event, new Clip(ClipType.Recent, Event.Segments)], TotalCount = 1000 },
        new[] { new DateTime(2026, 7, 26), new DateTime(2026, 7, 25) },
        new Dictionary<string, string> { ["jobId"] = "1" },
        42,
        new List<ExportItem>
        {
            new()
            {
                FileName = "a.mp4", SizeBytes = 5_000_000_000, CreatedUtc = new DateTime(2026, 7, 26, 10, 0, 0, DateTimeKind.Utc),
                Status = new ExportStatus { JobId = "1", State = ExportState.Running, Percent = 12.5, Eta = TimeSpan.FromSeconds(90.25) }
            },
            new()
        },
        new PrepareEventResponse { Success = true, ErrorMessage = "some", Clip = Event },
        new SaveAppSettingsResponse { Success = false, Settings = Settings, Errors = new() { ["ClipsRootPath"] = "is missing" } },
        new TeslaConnectionStatus { HasToken = true, HasXEnc = true, LastError = "no" },
        new UpdateCheckResult { Current = "1.0.0", Latest = "1.0.1", Url = "https://example.com", UpdateAvailable = true }
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task WhatTheServerSends_ArrivesCompletely(object sent)
    {
        var json = JToken.FromObject(sent, Server);
        var read = await (Task<object>)GetType().GetMethod(nameof(GetAsync))!.MakeGenericMethod(sent.GetType()).Invoke(null, [json.ToString()])!;

        Assert.Equal(json.ToString(), JToken.FromObject(read, Server).ToString());
    }

    [Fact]
    public async Task NoAnswerAtAll_IsNull()
        => Assert.Null(await GetAsync<Clip>(""));

    [Fact]
    public async Task WhatThePageSends_ArrivesCompletely()
    {
        var export = new ExportRequest
        {
            ClipDirectoryPath = "/clips/ă", StartTimeUtc = new DateTime(2026, 7, 26, 10, 0, 0).AddTicks(1234567), EndTimeUtc = new DateTime(2026, 7, 26, 10, 1, 0),
            Intervals = [new ExportInterval { StartTimeUtc = new DateTime(2026, 7, 26, 10, 0, 0) }], OrderedCameras = [Cameras.Back, Cameras.Front], Width = 1280
        };
        var settings = new SaveAppSettingsRequest { Values = { ["TimeFormat"] = "24h", ["SpeedUnit"] = null }, ResetKeys = ["SpeedUnit"] };

        Assert.Equal(JToken.FromObject(export), JToken.FromObject(await PostAsync(export)), JToken.EqualityComparer);
        Assert.Equal(JToken.FromObject(settings), JToken.FromObject(await PostAsync(settings)), JToken.EqualityComparer);
    }

    // Preparing the 30 interfaces of a number took a good part of the start without a JIT compiler
    [Fact]
    public void ArgumentsForJavaScript_AreWrittenAsBefore_WithoutLookingAtTheInterfacesOfNumbers()
    {
        object[] arguments =
        [
            1, 2.5, 3L, true, "text", null, Guid.Empty, new DateTime(2026, 7, 26), DayOfWeek.Friday, new[] { "a" }, new List<int> { 1 },
            new Dictionary<string, List<string>> { ["Key"] = ["a"] }, new { Name = "x", Items = (IReadOnlyList<int>)[1] }, DotNetObjectReference.Create(this)
        ];
        var (before, after) = (new Browser(), new Browser());
        InteropJson.Apply(after);

        Assert.Equal(JsonSerializer.Serialize(arguments[..^1], before.Options), JsonSerializer.Serialize(arguments[..^1], after.Options));
        Assert.Equal("""{"__dotNetObject":1}""", JsonSerializer.Serialize(arguments[^1], after.Options));
        Assert.NotNull(before.Options.TypeInfoResolver!.GetTypeInfo(typeof(INumber<int>), before.Options));
        Assert.Null(after.Options.TypeInfoResolver!.GetTypeInfo(typeof(INumber<int>), after.Options));
    }

    public static async Task<object> GetAsync<T>(string json)
        => await new HttpClient(new Answer(json)) { BaseAddress = new Uri("http://localhost/") }.GetJsonAsync<T>("Api/Any");

    private static async Task<T> PostAsync<T>(T value)
    {
        var server = new Answer("");
        await new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }.PostJsonAsync("Api/Any", value);
        Assert.Equal("application/json", server.ReceivedType);
        return Newtonsoft.Json.JsonConvert.DeserializeObject<T>(server.Received);
    }

    private sealed class Answer(string json) : HttpMessageHandler
    {
        public string Received { get; private set; }
        public string ReceivedType { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
                (Received, ReceivedType) = (await request.Content.ReadAsStringAsync(cancellationToken), request.Content.Headers.ContentType!.MediaType);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Browser : JSRuntime
    {
        public JsonSerializerOptions Options => JsonSerializerOptions;

        protected override void BeginInvokeJS(long taskId, string identifier, string argsJson, JSCallResultType resultType, long targetInstanceId) { }

        protected override void EndInvokeDotNet(DotNetInvocationInfo invocationInfo, in DotNetInvocationResult invocationResult) { }
    }
}
