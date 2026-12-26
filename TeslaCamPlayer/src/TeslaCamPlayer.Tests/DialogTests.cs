using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Newtonsoft.Json;
using TeslaCamPlayer.BlazorHosted.Client.Components;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Client.Models;
using TeslaCamPlayer.BlazorHosted.Client.Pages;
using TeslaCamPlayer.BlazorHosted.Client.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>Dialogs, filter boxes and the /exports page by themselves. There is no status hub to connect to.</summary>
public sealed class DialogTests : IAsyncLifetime
{
    private readonly BunitContext _context = new();
    private readonly Dictionary<string, Func<Task<object>>> _answers = new();
    private int _listRequests;
    private string _sentBody;

    public DialogTests()
    {
        BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(20); // a busy machine
        _context.Services.AddMudServices();
        _context.Services.AddSingleton<StatusHubClient>();
        _context.Services.AddSingleton(new HttpClient(new Server(this)) { BaseAddress = new Uri("http://localhost/") });
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
        _answers["/Api/ListExports"] = () =>
        {
            Interlocked.Increment(ref _listRequests);
            return Task.FromResult<object>(new[]
            {
                new ExportItem { FileName = "drive.mp4", JobId = "job", Url = "/drive.mp4", Status = new ExportStatus { State = ExportState.Completed } }
            });
        };
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _context.DisposeAsync();

    // The question to Tesla's servers can take a minute.
    [Fact]
    public async Task Settings_AreShownAndKept_WhileTheTeslaStatusIsUnknown()
    {
        var status = new TaskCompletionSource<object>();
        _answers["/Api/TeslaStatus"] = () => status.Task;
        var dialogs = await ShowAsync<SettingsDialog>(new DialogParameters
        {
            [nameof(SettingsDialog.Settings)] = new AppSettingsResponse
            {
                Settings = [new AppSettingItem { Key = "ExportRetentionHours", Label = "Retention", InputType = "integer", EffectiveValue = "24", IsValid = true }]
            }
        });

        Assert.Equal("24", dialogs.Find("input").GetAttribute("value"));
        Assert.Equal("numeric", dialogs.Find("input").GetAttribute("inputmode")); // digits on a phone, not letters

        await dialogs.Find("input").InputAsync("72");
        status.SetResult(new TeslaConnectionStatus { Connected = true });
        dialogs.WaitForAssertion(() => Assert.DoesNotContain("Checking", dialogs.Markup));

        Assert.Equal("72", dialogs.FindComponent<MudTextField<string>>().Instance.Value);
    }

    // Another tab may have stored a token since the dialog was opened, and an empty field means "remove it".
    [Fact]
    public async Task ATokenThatWasNotTouched_IsNotSent()
    {
        _answers["/Api/TeslaStatus"] = () => Task.FromResult<object>(new TeslaConnectionStatus());
        _answers["/Api/SaveAppSettings"] = () => Task.FromResult<object>(new SaveAppSettingsResponse { Success = true });
        var dialogs = await ShowAsync<SettingsDialog>(new DialogParameters
        {
            [nameof(SettingsDialog.Settings)] = new AppSettingsResponse
            {
                Settings =
                [
                    new AppSettingItem { Key = "TeslaRefreshToken", Label = "Refresh", InputType = "password", IsSecret = true, EffectiveValue = "", IsValid = true },
                    new AppSettingItem { Key = "TeslaAccessToken", Label = "Access", InputType = "password", IsSecret = true, EffectiveValue = "", IsValid = true }
                ]
            }
        });
        await dialogs.FindAll("input")[1].InputAsync("new token");

        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Save").ClickAsync(new MouseEventArgs());

        var sent = JsonConvert.DeserializeObject<SaveAppSettingsRequest>(_sentBody);
        Assert.Equal("TeslaAccessToken", Assert.Single(sent.Values).Key);
    }

    // After a restart the server calls every job that it does not know failed.
    [Fact]
    public async Task ACancelledExport_StaysCancelled()
    {
        var dialogs = await ShowAsync<ExportProgressDialog>(new DialogParameters { [nameof(ExportProgressDialog.JobId)] = "job" });
        var handler = typeof(ExportProgressDialog).GetMethod("HandleExportStatusAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        foreach (var status in new[]
                 {
                     new ExportStatus { JobId = "job", State = ExportState.Canceled },
                     new ExportStatus { JobId = "job", State = ExportState.Failed, ErrorMessage = "The server was restarted" }
                 })
            await dialogs.InvokeAsync(() => (Task)handler!.Invoke(dialogs.FindComponent<ExportProgressDialog>().Instance, [status]));

        Assert.DoesNotContain("The server was restarted", dialogs.Markup);
    }

    [Fact]
    public async Task ExportHistory_IsShown_WithoutTheStatusHub()
    {
        var dialogs = await ShowAsync<ExportHistoryDialog>();

        dialogs.WaitForAssertion(() => Assert.Contains("drive.mp4", dialogs.Markup));
    }

    // A phone hides the head of the table, and the first answer can take seconds there.
    [Fact]
    public async Task AnEmptyExportHistory_SaysSo_OnlyWhenTheServerHasAnswered()
    {
        var answer = new TaskCompletionSource<object>();
        _answers["/Api/ListExports"] = () => answer.Task;
        var dialogs = await ShowAsync<ExportHistoryDialog>();
        var page = _context.Render<ExportHistory>();
        await Task.Delay(1500); // the dialog waits a second for the status hub before it asks
        Assert.DoesNotContain("No exports yet", dialogs.Markup + page.Markup);

        answer.SetResult(Array.Empty<ExportItem>());
        dialogs.WaitForAssertion(() => Assert.Contains("No exports yet", dialogs.Markup));
        page.WaitForAssertion(() => Assert.Contains("No exports yet", page.Markup));
    }

    [Fact]
    public async Task AnExportThatCannotBeDeleted_IsReported()
    {
        _answers["/Api/DeleteExport"] = () => throw new InvalidOperationException("Error deleting export");
        var dialogs = await ShowAsync<ExportHistoryDialog>();
        dialogs.WaitForAssertion(() => Assert.Contains("drive.mp4", dialogs.Markup));

        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Delete").Click();

        dialogs.WaitForAssertion(() =>
            Assert.Contains("Error deleting export", Assert.Single(_context.Services.GetRequiredService<ISnackbar>().ShownSnackbars).Message));
    }

    // With many exports an answer takes longer than the second between two of them.
    [Fact]
    public async Task ExportsPage_AsksOneAtATime_AndStopsWhenItIsLeft()
    {
        var answer = new TaskCompletionSource<object>();
        _answers["/Api/ListExports"] = () =>
        {
            Interlocked.Increment(ref _listRequests);
            return answer.Task;
        };
        _context.Render<ExportHistory>();
        await Task.Delay(2500);
        Assert.Equal(1, _listRequests);

        answer.SetResult(Array.Empty<ExportItem>());
        for (var i = 0; i < 100 && _listRequests < 2; i++)
            await Task.Delay(100);
        Assert.True(_listRequests >= 2);

        await _context.DisposeComponentsAsync();
        var requests = _listRequests;
        await Task.Delay(2500);
        Assert.Equal(requests, _listRequests);
    }

    [Theory]
    [InlineData("/Api/ExportFile?path=drive.mp4", "/Api/ExportFile?path=drive.mp4&watch=true")]
    [InlineData("/exports/drive.mp4", "/exports/drive.mp4?watch=true")] // the default folder is served as it is
    public void WatchingAnExport_IsAnotherLinkThanItsDownload(string url, string expected)
        => Assert.Equal(expected, ExportLinks.Watch(url));

    // The boxes are drawn anew with every opening of the filter.
    [Fact]
    public void AnUntickedGroup_IsTickedWithOneClick()
    {
        var events = new EventFilterValues { DashcamHonk = false, DashcamSaved = false, DashcamOther = false };
        _context.Render<EventFilter>(parameters => parameters.Add(f => f.Values, events)).FindAll("input[type=checkbox]")[0].Change(true);
        Assert.True(events is { DashcamHonk: true, DashcamSaved: true, DashcamOther: true });

        var cameras = new CameraFilterValues { ShowFront = false, ShowBack = false, ShowLeftPillar = false, ShowLeftRepeater = false, ShowRightPillar = false, ShowRightRepeater = false };
        _context.Render<CameraFilter>(parameters => parameters.Add(f => f.Values, cameras)).FindAll("input[type=checkbox]")[0].Change(true);
        Assert.Equal(new CameraFilterValues(), cameras);
    }

    [Fact]
    public void TheStatusHub_IsAskedAgain_ForAsLongAsThePageIsOpen()
    {
        var policy = (IRetryPolicy)Activator.CreateInstance(typeof(StatusHubClient).GetNestedType("KeepTrying", BindingFlags.NonPublic)!);

        Assert.Equal(TimeSpan.Zero, policy!.NextRetryDelay(new RetryContext()));
        Assert.All(new[] { 1, 4, 100, 100_000 }, count =>
            Assert.InRange(policy.NextRetryDelay(new RetryContext { PreviousRetryCount = count, ElapsedTime = TimeSpan.FromDays(count) })!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10)));
    }

    private async Task<IRenderedComponent<MudDialogProvider>> ShowAsync<TDialog>(DialogParameters parameters = null)
        where TDialog : Microsoft.AspNetCore.Components.ComponentBase
    {
        var dialogs = _context.Render<MudDialogProvider>();
        await dialogs.InvokeAsync(() => _context.Services.GetRequiredService<IDialogService>().Show<TDialog>("Dialog", parameters ?? new DialogParameters()));
        dialogs.WaitForAssertion(() => Assert.NotEmpty(dialogs.FindAll(".mud-dialog-content")));
        return dialogs;
    }

    private sealed class Server(DialogTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!test._answers.TryGetValue(request.RequestUri!.AbsolutePath, out var answer))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            try
            {
                test._sentBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(await answer())) };
            }
            catch (InvalidOperationException ex)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(ex.Message) };
            }
        }
    }
}
