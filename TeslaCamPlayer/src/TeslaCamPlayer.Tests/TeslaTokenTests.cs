using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>
/// The Tesla refresh token works once: every use replaces it, and losing the new one means that the user has
/// to log in again with a script. Tesla itself is a fake here, and as strict as it can be.
/// </summary>
public sealed class TeslaTokenTests
{
    private readonly FakeTesla _tesla = new();
    private readonly FakeSettingsFile _file = new();
    private TeslaAuthService _auth;

    public TeslaTokenTests()
    {
        _file.Settings.TeslaRefreshToken = _tesla.NewLogin();
        Restart();
    }

    private void Restart()
    {
        _file.Restart();
        _auth = new TeslaAuthService(_file, _tesla);
    }

    public enum Step
    {
        Use, // a request that needs a new access token
        UseTwice, // a second one arrives while Tesla has not answered yet
        UseAndLeave, // the page is closed while Tesla has not answered yet
        ServerError,
        RateLimit,
        LoginPageAsAnswer,
        NoNetwork,
        DiskFull,
        DiskHasRoom,
        DiskFullBeforeTheAnswer, // it fills up between the check and the answer
        NewLoginBeforeTheAnswer, // the user saves another token in the settings meanwhile
        Restart,
        PowerCut
    }

    [Fact]
    public async Task WhateverHappensInWhichOrder_TheNextStartStillHasAWorkingToken()
    {
        const int length = 3; // 4 and 5 were run by hand: the same result, after minutes
        var steps = Enum.GetValues<Step>();
        var failures = new List<string>();
        for (var number = 0; number < Math.Pow(steps.Length, length); number++)
        {
            var order = Enumerable.Range(0, length).Select(i => steps[number / (int)Math.Pow(steps.Length, i) % steps.Length]).ToArray();
            if (await new TeslaTokenTests().LosesTheTokenAsync(order) is { } loss)
                failures.Add($"{string.Join(", ", order)}: {loss}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} orders fail, for example:\n{string.Join('\n', failures.OrderBy(f => f.Length).Take(12))}");
    }

    [Fact]
    public async Task RequestsAtTheSameTime_RenewTheSessionOnce()
    {
        _tesla.ExpiresIn = 28800;
        var thinking = _tesla.Thinking = new TaskCompletionSource();
        var calls = Enumerable.Range(0, 6).Select(_ => _auth.GetAccessTokenAsync()).ToList();
        thinking.SetResult();

        Assert.All(await Task.WhenAll(calls), token => Assert.Equal("access1", token));
        Assert.Single(_tesla.Requests);
    }

    [Fact]
    public async Task WithoutRoomForTheNewToken_TheOldOneIsNotUsedUp()
    {
        _file.IsFull = true;

        var error = await Assert.ThrowsAsync<IOException>(() => _auth.GetAccessTokenAsync());

        Assert.Contains("No space left on device", error.Message);
        Assert.Empty(_tesla.Requests);
    }

    [Fact]
    public async Task ATokenThereWasNoRoomFor_IsStoredAsSoonAsThereIs()
    {
        _tesla.ExpiresIn = 28800;
        await WhileTeslaIsThinkingAsync(() => _file.IsFull = true);
        Assert.Equal("login1", _file.Stored);

        _file.IsFull = false;
        await _auth.GetAccessTokenAsync();

        Assert.Equal("login1-1", _file.Stored);
        Assert.Single(_tesla.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.OK, false)] // with a login page instead of a token
    public async Task OnlyARejectedToken_AsksTheUserToReconnect(HttpStatusCode answer, bool reconnect)
    {
        _tesla.Answer = _ => new HttpResponseMessage(answer) { Content = new StringContent("<html></html>") };

        var error = await Record.ExceptionAsync(() => _auth.GetAccessTokenAsync());

        Assert.Equal(reconnect, error is TeslaRefreshFailedException);
        Assert.Contains(reconnect ? "Reconnect your account" : "Try again later", error.Message);
        Assert.Equal(error.Message, (await _auth.ProbeAsync()).LastError);

        _tesla.Answer = null;
        Assert.True((await _auth.ProbeAsync()).Connected);
    }

    [Fact]
    public async Task ANetworkError_IsNotRemembered_WhileTheSessionStillWorks()
    {
        _tesla.ExpiresIn = 28800;
        await _auth.GetAccessTokenAsync();
        _tesla.Answer = _ => throw new HttpRequestException("Connection refused");
        await Assert.ThrowsAsync<HttpRequestException>(() => _auth.GetAccessTokenAsync(forceRefresh: true));

        var status = await _auth.ProbeAsync();

        Assert.Equal((true, null), (status.Connected, status.LastError));
    }

    [Fact]
    public async Task ARejectedLogin_EndsTheSession()
    {
        _tesla.ExpiresIn = 28800;
        await _auth.GetAccessTokenAsync();
        _tesla.Answer = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized); // the password was changed
        await Assert.ThrowsAsync<TeslaRefreshFailedException>(() => _auth.GetAccessTokenAsync(forceRefresh: true));

        Assert.False((await _auth.ProbeAsync()).Connected);
    }

    [Fact]
    public async Task ANewRefreshToken_IsKept_EvenWhenTheRestOfTheAnswerIsUnusable()
    {
        _tesla.Answer = _ => FakeTesla.Json("{\"access_token\":\"a\",\"expires_in\":\"soon\",\"refresh_token\":\"next\"}");

        await Assert.ThrowsAsync<HttpRequestException>(() => _auth.GetAccessTokenAsync());

        Assert.Equal("next", _file.Stored);
    }

    [Fact]
    public async Task ARemovedToken_EndsTheConnection_AndDoesNotComeBack()
    {
        _tesla.ExpiresIn = 28800;
        await _auth.GetAccessTokenAsync();
        _file.Settings.TeslaRefreshToken = null;

        Assert.False((await _auth.ProbeAsync()).HasToken);
        await Assert.ThrowsAsync<TeslaNotConnectedException>(() => _auth.GetAccessTokenAsync());
        await Assert.ThrowsAsync<TeslaNotConnectedException>(() => _auth.GetAccessTokenAsync(forceRefresh: true));
        _auth.Dispose();
        Assert.Equal((1, 1), (_tesla.Requests.Count, _file.Writes));
    }

    [Fact]
    public async Task ATokenRemovedDuringARefresh_IsNotWrittenBack()
    {
        var thinking = _tesla.Thinking = new TaskCompletionSource();
        var call = _auth.GetAccessTokenAsync();
        _file.Settings.TeslaRefreshToken = null;
        thinking.SetResult();
        await call;

        await Assert.ThrowsAsync<TeslaNotConnectedException>(() => _auth.GetAccessTokenAsync());
        Assert.Equal(0, _file.Writes);
    }

    [Fact]
    public async Task APastedAccessToken_IsUsedNextToADeadRefreshToken_AlsoAfterARestart()
    {
        _file.SetPersistedValue(nameof(Settings.TeslaRefreshToken), "dead");
        await Assert.ThrowsAsync<TeslaRefreshFailedException>(() => _auth.GetAccessTokenAsync());

        _file.Settings.TeslaAccessToken = "pasted";
        Assert.Equal("pasted", await _auth.GetAccessTokenAsync());

        Restart();
        Assert.Equal("pasted", await _auth.GetAccessTokenAsync());
        Assert.Single(_tesla.Requests);

        _file.Settings.TeslaAccessToken = null;
        await Assert.ThrowsAsync<TeslaRefreshFailedException>(() => _auth.GetAccessTokenAsync());
    }

    private async Task<string> LosesTheTokenAsync(Step[] order)
    {
        foreach (var step in order)
        {
            switch (step)
            {
                case Step.Use:
                    await UseAsync();
                    break;
                case Step.UseTwice:
                    await WhileTeslaIsThinkingAsync(() => { });
                    break;
                case Step.UseAndLeave:
                    using (var page = new CancellationTokenSource())
                        await WhileTeslaIsThinkingAsync(page.Cancel, page.Token);
                    break;
                case Step.ServerError:
                    await UseAsync(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
                    break;
                case Step.RateLimit:
                    await UseAsync(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                    break;
                case Step.LoginPageAsAnswer:
                    await UseAsync(_ => new HttpResponseMessage { Content = new StringContent("<html>Access denied</html>") });
                    break;
                case Step.NoNetwork:
                    await UseAsync(_ => throw new HttpRequestException("Connection refused"));
                    break;
                case Step.DiskFull:
                    _file.IsFull = true;
                    break;
                case Step.DiskHasRoom:
                    _file.IsFull = false;
                    break;
                case Step.DiskFullBeforeTheAnswer:
                    await WhileTeslaIsThinkingAsync(() => _file.IsFull = true);
                    break;
                case Step.NewLoginBeforeTheAnswer when !_file.IsFull:
                    await WhileTeslaIsThinkingAsync(() => _file.SetPersistedValue(nameof(Settings.TeslaRefreshToken), _tesla.NewLogin()));
                    break;
                case Step.Restart:
                case Step.PowerCut:
                    if (step == Step.Restart)
                        _auth.Dispose();
                    // The one loss nobody can prevent: no room for the answer, and no time to wait for it
                    if (order.Contains(Step.DiskFullBeforeTheAnswer) && (_file.IsFull || step == Step.PowerCut) && !_tesla.IsValid(_file.Stored))
                        return null;
                    Restart();
                    break;
            }
        }

        _file.IsFull = false;
        await UseAsync();
        if (!_tesla.IsValid(_file.Stored))
            return $"the file has {_file.Stored ?? "nothing"}";

        Restart();
        var status = await _auth.ProbeAsync();
        return !status.Connected ? $"not connected after the restart: {status.LastError}"
            : _tesla.Reused.Count > 0 ? "sent again: " + string.Join(", ", _tesla.Reused)
            : _file.Stored.StartsWith(_tesla.LastLogin) ? null : "not the token the user saved last";
    }

    private async Task UseAsync(Func<string, HttpResponseMessage> answer = null)
    {
        _tesla.Answer = answer;
        await IgnoreErrorsAsync(_auth.GetAccessTokenAsync());
        _tesla.Answer = null;
    }

    private async Task WhileTeslaIsThinkingAsync(Action action, CancellationToken cancellationToken = default)
    {
        var thinking = _tesla.Thinking = new TaskCompletionSource();
        var first = _auth.GetAccessTokenAsync(cancellationToken: cancellationToken);
        var second = _auth.GetAccessTokenAsync();
        action();
        _tesla.Thinking = null;
        thinking.SetResult();
        await IgnoreErrorsAsync(first);
        await IgnoreErrorsAsync(second);
    }

    private static async Task IgnoreErrorsAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // the user sees a message and tries again
        }
    }

    /// <summary>The settings as TeslaAuthService knows them, and what a restart finds in the file.</summary>
    internal sealed class FakeSettingsFile : ISettingsProvider
    {
        public Settings Settings { get; private set; } = new();

        public string Stored { get; private set; }

        public bool IsFull { get; set; }

        public int Writes { get; private set; }

        public void Restart()
        {
            Stored ??= Settings.TeslaRefreshToken;
            Settings.TeslaRefreshToken = Stored;
        }

        public void SetPersistedValue(string key, string value)
        {
            Assert.Equal(nameof(Settings.TeslaRefreshToken), key);
            CheckThatItCanBeSaved();
            Writes++;
            Settings = Settings.Clone();
            Settings.TeslaRefreshToken = Stored = value;
        }

        public void CheckThatItCanBeSaved()
        {
            if (IsFull)
                throw new IOException("No space left on device");
        }

        public AppSettingsResponse GetAppSettings() => throw new NotSupportedException();

        public SaveAppSettingsResponse SaveAppSettings(SaveAppSettingsRequest request) => throw new NotSupportedException();
    }
}

/// <summary>Tesla's login and key servers. A refresh token is used up the moment the request arrives.</summary>
internal sealed class FakeTesla : HttpMessageHandler, IHttpClientFactory
{
    private readonly HashSet<string> _valid = [];
    private readonly HashSet<string> _used = [];
    private int _logins;
    private int _issued;

    public List<string> Requests { get; } = [];
    public List<string> Reused { get; } = [];
    public string LastLogin => $"login{_logins}";

    /// <summary>How long an access token lasts; anything below two minutes is renewed with every use.</summary>
    public int ExpiresIn { get; set; } = 60;

    /// <summary>Replaces the answer; the token of the request stays valid.</summary>
    public Func<string, HttpResponseMessage> Answer { get; set; }

    public Func<HttpRequestMessage, Task<HttpResponseMessage>> KeyServer { get; set; }

    /// <summary>Holds the answers back until it is completed.</summary>
    public TaskCompletionSource Thinking { get; set; }

    public string NewLogin()
    {
        _logins++;
        _valid.Add(LastLogin);
        return LastLogin;
    }

    public bool IsValid(string refreshToken) => refreshToken != null && _valid.Contains(refreshToken);

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.Host != "auth.tesla.com")
            return await KeyServer(request);

        var token = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(CancellationToken.None))["refresh_token"];
        Requests.Add(token);
        if (Answer?.Invoke(token) is { } answer)
            return answer;

        if (!_valid.Remove(token))
        {
            if (_used.Contains(token))
                Reused.Add(token);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":\"login_required\"}") };
        }

        _used.Add(token);
        var next = $"{token.Split('-')[0]}-{++_issued}";
        _valid.Add(next);
        if (Thinking != null)
            await Thinking.Task.WaitAsync(cancellationToken);

        return Json($"{{\"access_token\":\"access{_issued}\",\"expires_in\":{ExpiresIn},\"refresh_token\":\"{next}\"}}");
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
