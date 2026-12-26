using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using TeslaCamPlayer.BlazorHosted.Server.Controllers;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>Opening an encrypted event, from the files to the answer the page gets. Only Tesla and ffprobe are fakes.</summary>
public sealed class EncryptedEventTests : IDisposable
{
    private const string EventName = "2026-07-01_10-10-00";

    private readonly TempDirectory _directory = new();
    private readonly Settings _settings;
    private readonly FakeTesla _tesla = new();
    private readonly FakeAuth _auth = new();
    private readonly List<int> _keyRequests = [];
    private readonly SqliteClipIndexRepository _repository;
    private readonly ClipsService _clips;
    private readonly ApiController _controller;

    public EncryptedEventTests()
    {
        _settings = new Settings
        {
            ClipsRootPath = Path.Combine(_directory.FullPath, "media"),
            CacheDatabasePath = Path.Combine(_directory.FullPath, "clips.db"),
            DecryptedCachePath = Path.Combine(_directory.FullPath, "decrypted")
        };
        Directory.CreateDirectory(EventFolder);
        _tesla.KeyServer = request => AnswerAsync(request);

        var settings = new FakeSettingsProvider(_settings);
        var decryption = new ClipDecryptionService(settings, new TeslaKeyService(_auth, _tesla));
        _repository = new SqliteClipIndexRepository(settings);
        _clips = new ClipsService(settings, new FakeProbe(), null, _repository, decryption, new MinimapRouteStore(settings));
        _controller = new ApiController(settings, _clips, null, null, null, decryption, null, null, null, null, null);
    }

    private string EventFolder => Path.Combine(_settings.ClipsRootPath, "EncryptedClips", "SavedClips", EventName);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Dispose();
    }

    [Fact]
    public async Task ARefusedKey_IsReported_AndTheOtherCamerasPlay()
    {
        WriteCameras("front", "back");
        _tesla.KeyServer = request => AnswerAsync(request, refuse: id => id.Contains("front"));

        var answer = await PrepareAsync();

        Assert.True(answer.Success);
        Assert.Equal("1 video file of this event could not be decrypted: key not found", answer.ErrorMessage);
        var segment = Assert.Single(answer.Clip.Segments);
        Assert.Null(segment.CameraFront);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(segment.CameraBack.FilePath));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "answered 429")]
    [InlineData(HttpStatusCode.InternalServerError, "answered 500")]
    [InlineData(HttpStatusCode.Forbidden, "answered 403")]
    [InlineData(HttpStatusCode.OK, "unreadable answer")] // a page instead of keys
    [InlineData(null, "Connection refused")]
    public async Task AnOutageOfTheKeyServer_IsNotCalledALockedClip(HttpStatusCode? status, string reason)
    {
        WriteCameras("front", "back");
        _tesla.KeyServer = _ => status == null
            ? throw new HttpRequestException("Connection refused")
            : Task.FromResult(new HttpResponseMessage(status.Value) { Content = new StringContent("<html></html>") });

        var answer = await PrepareAsync();

        Assert.Equal((false, "DecryptFailed"), (answer.Success, answer.ErrorCode));
        Assert.StartsWith("2 video files of this event could not be decrypted: ", answer.ErrorMessage);
        Assert.Contains(reason, answer.ErrorMessage);
        Assert.Contains("Try again later", answer.ErrorMessage);
    }

    [Fact]
    public async Task ATemporaryLoginProblem_IsReportedAsSuch()
    {
        WriteCameras("front");
        _auth.Error = new HttpRequestException("Tesla's login server answered 500. Try again later.");

        var answer = await PrepareAsync();

        Assert.Equal("DecryptFailed", answer.ErrorCode);
        Assert.EndsWith(_auth.Error.Message, answer.ErrorMessage);
    }

    [Fact]
    public async Task ClipsWithoutAnAccountKey_AreForTheVehicleOnly()
    {
        Write("front", FakeKeys.Encrypt([1, 2, 3], cloudKey: false));

        var answer = await PrepareAsync();

        Assert.Equal((false, "DecryptFailed"), (answer.Success, answer.ErrorCode));
        Assert.Contains("inside the vehicle", answer.ErrorMessage);
        Assert.Empty(_keyRequests);

        WriteCameras("back");
        answer = await PrepareAsync();
        Assert.True(answer.Success);
        Assert.Matches("^1 video file .* inside the vehicle", answer.ErrorMessage);
    }

    [Fact]
    public async Task AFolderThatCannotBeWritten_IsNamed()
    {
        WriteCameras("front");
        _directory.Write("decrypted", [1]); // a file where the folder should be

        var answer = await PrepareAsync();

        Assert.Equal("DecryptFailed", answer.ErrorCode);
        Assert.Contains(_settings.DecryptedCachePath, answer.ErrorMessage);
    }

    [Theory]
    [InlineData(5000)] // cut off in the header
    [InlineData(8192 + 100)] // cut off in the video, which FakeProbe refuses as ffprobe does
    public async Task ADamagedFile_IsReported(int length)
    {
        WriteCameras("back");
        Write("front", FakeKeys.Encrypt(new byte[4096])[..length]);

        var answer = await PrepareAsync();

        Assert.True(answer.Success);
        Assert.StartsWith("1 video file ", answer.ErrorMessage);
        Assert.Null(answer.Clip.Segments[0].CameraFront);
    }

    [Fact]
    public async Task AnAccount_IsNeededOnlyForWhatIsNotDecryptedYet()
    {
        WriteCameras("front");
        Assert.True((await PrepareAsync()).Success);

        _auth.Error = new TeslaNotConnectedException("not connected");
        var answer = await PrepareAsync();
        Assert.Equal((true, null), (answer.Success, answer.ErrorMessage));

        WriteCameras("back");
        Assert.Equal("NotConnected", (await PrepareAsync()).ErrorCode);
        _auth.Error = new TeslaRefreshFailedException("rejected");
        Assert.Equal("RefreshFailed", (await PrepareAsync()).ErrorCode);
    }

    [Fact]
    public async Task ARateLimitInTheMiddle_KeepsTheKeysReceivedSoFar()
    {
        for (var minute = 0; minute < 11; minute++)
            WriteCameras(minute, "front", "back", "left_repeater", "right_repeater", "left_pillar", "right_pillar");
        _tesla.KeyServer = request => _keyRequests.Count < 2
            ? AnswerAsync(request)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var answer = await PrepareAsync();
        Assert.True(answer.Success);
        Assert.StartsWith("6 video files ", answer.ErrorMessage);

        _tesla.KeyServer = request => AnswerAsync(request);
        answer = await PrepareAsync();
        Assert.Equal((true, null), (answer.Success, answer.ErrorMessage));
        Assert.Equal([30, 30, 6], _keyRequests);
    }

    [Fact]
    public async Task AnEventDecryptedByHand_LosesItsLock_WhenItIsOpened()
    {
        WriteCameras("front", "back");
        await _repository.UpsertVideoFilesAsync(new[] { Cameras.Front, Cameras.Back }.Select(camera => new VideoFile
        {
            FilePath = FilePath(camera.ToString().ToLowerInvariant()),
            EventFolderName = EventName,
            ClipType = ClipType.Saved,
            StartDate = new DateTime(2026, 7, 1, 10, 0, 0),
            Camera = camera,
            IsEncrypted = true
        }));
        Assert.True(Assert.Single((await _clips.GetClipsPagedAsync(0, 10)).Items).IsEncrypted);

        _auth.Error = new TeslaNotConnectedException("not connected");
        Write("front", [1, 2, 3]);
        Write("back", [1, 2, 3]);
        File.WriteAllText(Path.Combine(EventFolder, "event.json"), """{"city":"Cluj"}""");
        File.WriteAllBytes(Path.Combine(EventFolder, "thumb.png"), [1]);

        var answer = await PrepareAsync();
        var listed = Assert.Single((await _clips.GetClipsPagedAsync(0, 10)).Items);

        Assert.Equal((true, null), (answer.Success, answer.ErrorMessage));
        foreach (var clip in new[] { answer.Clip, listed })
        {
            Assert.False(clip.IsEncrypted);
            Assert.Equal("Cluj", clip.Event?.City);
            Assert.Contains("thumb.png", clip.ThumbnailUrl);
            Assert.Equal(TimeSpan.FromMinutes(1), clip.EndDate - clip.StartDate);
        }
    }

    [Fact]
    public async Task ADecryptedEvent_StaysEncryptedInTheIndex()
    {
        WriteCameras("front");
        await PrepareAsync();
        Assert.Empty(await _repository.LoadVideoFilesAsync());
    }

    private async Task<PrepareEventResponse> PrepareAsync()
        => Assert.IsType<PrepareEventResponse>(Assert.IsType<OkObjectResult>(await _controller.PrepareEvent(EventFolder, CancellationToken.None)).Value);

    private string FilePath(string camera, int minute = 0) => Path.Combine(EventFolder, $"2026-07-01_10-{minute:00}-00-{camera}.mp4");

    private void Write(string camera, byte[] content) => File.WriteAllBytes(FilePath(camera), content);

    private void WriteCameras(params string[] cameras) => WriteCameras(0, cameras);

    private void WriteCameras(int minute, params string[] cameras)
    {
        foreach (var camera in cameras)
            File.WriteAllBytes(FilePath(camera, minute), FakeKeys.Encrypt([1, 2, 3]));
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, Func<string, bool> refuse = null)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("items").EnumerateArray().ToList();
        _keyRequests.Add(items.Count);
        return FakeTesla.Json(JsonSerializer.Serialize(new
        {
            results = items.Select(item => item.GetProperty("id").GetString()).Zip(items, (id, item) => refuse?.Invoke(id) == true
                ? (object)new { id, error = "key not found" }
                : new { id, key = Convert.ToBase64String(item.GetProperty("wrapped_key").GetBytesFromBase64()[12..28]) })
        }));
    }

    private sealed class FakeAuth : ITeslaAuthService
    {
        public Exception Error { get; set; }

        public bool IsConfigured => true;

        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Error == null ? Task.FromResult("access") : Task.FromException<string>(Error);

        public Task<TeslaConnectionStatus> ProbeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeProbe : IFfProbeService
    {
        public Task<TimeSpan?> GetVideoFileDurationAsync(string videoFilePath)
            => Task.FromResult<TimeSpan?>(File.ReadAllBytes(videoFilePath) is [1, 2, 3] ? TimeSpan.FromMinutes(1) : null);
    }
}
