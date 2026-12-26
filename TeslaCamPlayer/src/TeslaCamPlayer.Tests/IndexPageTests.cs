using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;
using Newtonsoft.Json;
using TeslaCamPlayer.BlazorHosted.Client.Components;
using TeslaCamPlayer.BlazorHosted.Client.Models;
using TeslaCamPlayer.BlazorHosted.Client.Pages;
using TeslaCamPlayer.BlazorHosted.Client.Services;
using TeslaCamPlayer.BlazorHosted.Client.Shared;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;
using Index = TeslaCamPlayer.BlazorHosted.Client.Pages.Index;

namespace TeslaCamPlayer.Tests;

/// <summary>The whole page against a fake library of 1000 events. There is no status hub to connect to.</summary>
public sealed class IndexPageTests : IAsyncLifetime
{
    private const int PageSize = 40;
    private const string LockBadge = "[style*='rgba(0,0,0,0.45)']";

    private readonly BunitContext _context = new();
    private readonly LibraryServer _server = new();
    private readonly BunitJSModuleInterop _player;
    private readonly BunitJSModuleInterop _map;
    private readonly TaskCompletionSource _firstPage = new();

    public IndexPageTests()
    {
        BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(20); // a busy machine
        _context.Services.AddMudServices();
        _context.Services.AddSingleton<StatusHubClient>();
        _context.Services.AddSingleton(new HttpClient(_server) { BaseAddress = new Uri("http://localhost/") });
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
        _context.JSInterop.Setup<MudBlazor.Interop.BoundingClientRect>("mudElementRef.getBoundingClientRect", _ => true)
            .SetResult(new MudBlazor.Interop.BoundingClientRect { Height = 600 });
        _player = _context.JSInterop.SetupModule("./js/dashcam/event-player.js?v=1.0.0").SetupModule("createEventPlayer", _ => true);
        _player.Mode = JSRuntimeMode.Loose;
        _map = _context.JSInterop.SetupModule("./js/event-map.mjs?v=1.0.0").SetupModule("createEventMap", _ => true);
        _map.Mode = JSRuntimeMode.Loose;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _context.DisposeAsync();

    [Fact]
    public void List_IsShown_WithoutTheStatusHub()
    {
        var page = _context.Render<Index>();

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
    }

    [Fact]
    public void List_DoesNotWaitForTheCalendarOrTheSettings()
    {
        _server.Dates = new TaskCompletionSource();
        _server.Settings = new TaskCompletionSource();
        var page = _context.Render<Index>();

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));

        _server.Dates.SetResult();
        page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-picker-calendar-day"), day => day.HasAttribute("disabled")));
    }

    // Drawing what is in the drawer takes over a second without a JIT compiler, and on a phone it is closed
    [Fact]
    public async Task OnAPhone_TheEventIsOpened_BeforeTheClosedDrawerIsDrawn()
    {
        OnAPhone();
        _server.Held["/Api/GetClipsPaged"] = _firstPage.Task;
        var page = _context.Render<Index>();
        await EventuallyAsync(() => Assert.Contains("/Api/GetClipsPaged", _server.Requests));
        Assert.Empty(page.FindComponents<MudDatePicker>());

        _firstPage.SetResult();
        await EventuallyAsync(() => Assert.Equal([LibraryServer.PathOf(0)], OpenedPaths()));
        Assert.Empty(page.FindComponents<MudDatePicker>());

        page.WaitForAssertion(() => Assert.Equal(LibraryServer.ClipAt(0).StartDate.Date, page.FindComponent<MudDatePicker>().Instance.Date));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
    }

    [Fact]
    public async Task OnAPhone_TheDrawerIsDrawnAtOnce_WhenItIsOpenedEarly()
    {
        OnAPhone();
        _server.Held["/Api/GetClipsPaged"] = _firstPage.Task;
        var page = _context.Render<Index>();
        await EventuallyAsync(() => Assert.Contains("/Api/GetClipsPaged", _server.Requests));

        page.Find(".mud-appbar button").Click();

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindComponents<MudDatePicker>())); // the click waits for a render that is still running
        _firstPage.SetResult();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event--active .date")));
    }

    [Fact]
    public void List_DoesNotWaitForTheFirstEventToOpen()
    {
        _player.SetupVoid("load", _ => true); // never answers, like a disk that is busy
        var page = _context.Render<Index>();

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
        page.WaitForAssertion(() => Assert.Equal([LibraryServer.PathOf(0)], OpenedPaths()));
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(700, 700)] // not among the first rows
    [InlineData(5000, 0)] // not in the library any more
    public async Task LinkedEvent_IsTheOnlyOneThatIsOpened(int linked, int expected)
    {
        var navigation = _context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/?eventPath={Uri.EscapeDataString(LibraryServer.PathOf(linked))}");
        var page = await RenderAsync();

        Assert.Equal([LibraryServer.PathOf(expected)], OpenedPaths());
        Assert.Equal(LibraryServer.PathOf(expected), ActivePath(page));
        Assert.Equal("http://localhost/", navigation.Uri);
        Assert.Equal(LibraryServer.ClipAt(expected).StartDate.Date, page.FindComponent<MudDatePicker>().Instance.Date);
    }

    // The page's own version is only right when it was built with a version, as the released images are.
    [Fact]
    public async Task TheVersionOfTheServer_IsShown()
    {
        var page = await RenderAsync();

        page.WaitForAssertion(() => Assert.Contains("7.8.9", page.Find(".mud-appbar").TextContent));
    }

    [Fact]
    public async Task LinkedEvent_IsOpened_WhenTheServerIsBack()
    {
        _server.Fail("/Api/GetClip", 1);
        _context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/?eventPath={Uri.EscapeDataString(LibraryServer.PathOf(700))}");
        await RenderAsync();

        Assert.Equal([LibraryServer.PathOf(700)], OpenedPaths());
    }

    [Fact]
    public async Task AnEventPickedWhileAnotherOneIsDecrypted_StaysOpen()
    {
        var page = await RenderAsync();
        var encrypted = _server.Clip(7, encrypted: true);
        _server.Decrypted = new TaskCompletionSource<Clip>();
        var slow = page.InvokeAsync(() => CallAsync(page, "SetActiveClip", encrypted));
        page.WaitForAssertion(() => Assert.Contains("/Api/PrepareEvent", _server.Requests));

        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(3)));
        Assert.DoesNotContain("Decrypting clips", page.Markup);
        _server.Decrypted.SetResult(_server.Clip(7));
        await slow;

        Assert.Equal([LibraryServer.PathOf(0), LibraryServer.PathOf(3)], OpenedPaths());
        Assert.Equal(LibraryServer.PathOf(3), ActivePath(page));
        Assert.Equal(LibraryServer.ClipAt(3).StartDate.Date, page.FindComponent<MudDatePicker>().Instance.Date);
    }

    // Setting the date renders the page at once, and anything that runs then can open another event.
    [Fact]
    public async Task AnEventOpenedWhileTheCalendarMoves_StaysOpen()
    {
        var page = await RenderAsync();
        var calendar = page.FindComponent<MudDatePicker>();
        var dateChanged = calendar.Instance.DateChanged;
        Task nested = null;
        await calendar.InvokeAsync(() => calendar.Instance.DateChanged = EventCallback.Factory.Create<DateTime?>(this, async (DateTime? date) =>
        {
            await dateChanged.InvokeAsync(date);
            nested ??= CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(30));
        }));

        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(20)));
        await nested;

        Assert.Equal(LibraryServer.PathOf(30), ActivePath(page));
        Assert.Equal([LibraryServer.PathOf(0), LibraryServer.PathOf(30)], OpenedPaths());
    }

    [Theory]
    [InlineData("PreviousButtonClicked", 570, 571)]
    [InlineData("NextButtonClicked", 570, 569)]
    [InlineData("PreviousButtonClicked", 39, 40)] // the last row that is loaded
    [InlineData("PreviousButtonClicked", 3, 4)]
    [InlineData("NextButtonClicked", 0, 0)]
    [InlineData("PreviousButtonClicked", 999, 999)]
    public async Task PreviousAndNext_OpenTheNeighbour_AlsoWhenItsRowIsNotLoaded(string button, int open, int expected)
    {
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(open)));

        await page.InvokeAsync(() => CallAsync(page, button));

        Assert.Equal(LibraryServer.PathOf(expected), ActivePath(page));
    }

    // Two events can end with the same minute: a sentry event, and the same moment saved by hand.
    [Fact]
    public async Task Previous_TellsEventsWithTheSameLastMinuteApart()
    {
        _server.SameTime = (700, 701);
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", _server.Clip(701)));

        await page.InvokeAsync(() => CallAsync(page, "PreviousButtonClicked"));

        Assert.Equal(LibraryServer.PathOf(702), ActivePath(page));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(570)] // its row is not loaded
    public async Task Refresh_KeepsTheOpenEvent(int open)
    {
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(open)));

        await page.InvokeAsync(() => CallAsync(page, "RefreshEventsAsync", true));

        Assert.Equal([LibraryServer.PathOf(0), LibraryServer.PathOf(open)], OpenedPaths());
        await page.InvokeAsync(() => CallAsync(page, "PreviousButtonClicked"));
        Assert.Equal(LibraryServer.PathOf(open + 1), ActivePath(page));
    }

    // The calendar follows the scrolled list, away from the open event.
    [Fact]
    public async Task Refresh_KeepsTheOpenEvent_WhenTheListWasScrolledAway()
    {
        var page = await RenderAsync();
        var open = Enumerable.Range(560, 20).First(row => LibraryServer.DayOf(row) == LibraryServer.DayOf(row - 1));
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(open)));
        var shown = LibraryServer.DayOf(100);
        typeof(Index).GetField("_ignoreDatePicked", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page.Instance, shown);
        await page.InvokeAsync(() => page.FindComponent<MudDatePicker>().Instance.GoToDate(shown));

        await page.InvokeAsync(() => CallAsync(page, "RefreshEventsAsync", true));
        await Task.Delay(300);

        Assert.Equal(LibraryServer.PathOf(open), ActivePath(page));
    }

    [Theory]
    [InlineData(3, 4)]
    [InlineData(570, 571)]
    [InlineData(999, 998)] // the oldest
    public async Task AnEventThatIsGoneAfterARefresh_GivesWayToItsNeighbour(int open, int expected)
    {
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(open)));
        await page.InvokeAsync(() => CallAsync(page, "HandleRefreshStatusAsync", new RefreshStatus { IsRefreshing = true, Processed = 1, Total = 2 }));
        _server.Deleted.Add(open);

        await page.InvokeAsync(() => CallAsync(page, "HandleRefreshStatusAsync", new RefreshStatus()));

        await EventuallyAsync(() => Assert.Equal(LibraryServer.PathOf(expected), OpenedPaths().Last()));
        Assert.Equal(LibraryServer.PathOf(expected), ActivePath(page));
    }

    // Deleted by somebody else, and nobody has pressed Refresh yet
    [Theory]
    [InlineData("PreviousButtonClicked", 571)]
    [InlineData("NextButtonClicked", 569)]
    public async Task PreviousAndNext_WorkWhenTheOpenEventIsGone(string button, int expected)
    {
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(570)));
        _server.Deleted.Add(570);

        await page.InvokeAsync(() => CallAsync(page, button));

        Assert.Equal(LibraryServer.PathOf(expected), ActivePath(page));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(570, 571)]
    [InlineData(999, 998)] // the oldest
    public async Task Delete_OpensTheNeighbour(int open, int expected)
    {
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(open)));

        var answer = page.InvokeAsync(() => CallAsync(page, "OpenDeleteConfirmationDialog"));
        ClickDelete(dialogs);
        await answer;

        Assert.Equal(LibraryServer.PathOf(expected), ActivePath(page));
        Assert.Equal(LibraryServer.PathOf(expected), OpenedPaths().Last());
    }

    // Its timeline is still being read from a slow disk
    [Fact]
    public async Task Delete_OpensTheNeighbour_WhileTheFirstEventIsStillLoading()
    {
        _player.SetupVoid("load", _ => true); // never answers
        var page = await RenderAsync();

        await page.InvokeAsync(() => { _ = CallAsync(page, "DeleteEventAsync", LibraryServer.ClipAt(0)); });

        await EventuallyAsync(() => Assert.Equal([LibraryServer.PathOf(0), LibraryServer.PathOf(1)], OpenedPaths()));
    }

    [Fact]
    public async Task Delete_AsksOnce_WhenBothNeighboursAreEncrypted()
    {
        _server.Encrypted.UnionWith([2, 4]);
        _server.Prepared = new PrepareEventResponse { ErrorCode = "NotConnected", ErrorMessage = "No account" };
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(3)));

        var deleted = page.InvokeAsync(() => CallAsync(page, "DeleteEventAsync", LibraryServer.ClipAt(3)));
        dialogs.WaitForAssertion(() => Assert.Contains("Connect your Tesla account", dialogs.Markup));
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Not now").Click();
        await deleted.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Single(_server.Requests, path => path == "/Api/PrepareEvent");
    }

    // Enter presses the trash icon again: two dialogs, and the second answer must not hit the next event.
    [Fact]
    public async Task TwoDeleteDialogs_AskForTheSameEvent()
    {
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(3)));
        _ = page.InvokeAsync(() => CallAsync(page, "OpenDeleteConfirmationDialog"));
        _ = page.InvokeAsync(() => CallAsync(page, "OpenDeleteConfirmationDialog"));

        for (var i = 1; i <= 2; i++)
        {
            ClickDelete(dialogs);
            page.WaitForAssertion(() => Assert.Equal(i, _server.Requests.Count(path => path == "/Api/DeleteEvent")));
            await Task.Delay(300);
        }

        Assert.Equal([3], _server.Deleted);
    }

    [Fact]
    public async Task ADeleteThatIsRefused_IsReported()
    {
        _server.Refusals["/Api/DeleteEvent"] = "Error deleting directory";
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();

        _ = page.InvokeAsync(() => CallAsync(page, "OpenDeleteConfirmationDialog"));
        ClickDelete(dialogs);

        dialogs.WaitForAssertion(() => Assert.Contains("Error deleting directory", dialogs.Markup));
        Assert.Equal(LibraryServer.PathOf(0), ActivePath(page));
    }

    // Their files share one folder, and the server cannot delete a single drive
    [Fact]
    public async Task RecentClips_CannotBeDeleted()
    {
        var page = await RenderAsync();
        var recent = new Clip(ClipType.Recent, LibraryServer.ClipAt(3).Segments) { DirectoryPath = "/clips/RecentClips/recent_2026-12-10_08-00-00" };

        Assert.False(page.FindAll(".mud-toolbar.py-2 button")[1].HasAttribute("disabled"));

        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", recent));

        Assert.True(page.FindAll(".mud-toolbar.py-2 button")[1].HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(4, 4)] // still in the list
    [InlineData(3, 4)]
    [InlineData(571, 572)]
    public async Task AFilter_KeepsTheOpenEvent_OrOpensItsNeighbour(int open, int expected)
    {
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(open)));

        await FilterAsync(page, new EventFilterValues { SentryAccelerationDetection = false }); // the odd rows

        Assert.Equal(LibraryServer.PathOf(expected), ActivePath(page));
        Assert.Contains("kinds=SentryObjectDetection", _server.LastPageQuery);
        Assert.DoesNotContain("kinds=SentryAcceleration", _server.LastPageQuery);
    }

    // "Open Event" in the export history, for an event that the list does not show
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // nothing is ticked
    public async Task OpeningAnEventThatTheFilterHides_ShowsAllEventsAgain(bool evenRows)
    {
        var page = await RenderAsync();
        await FilterAsync(page, new EventFilterValues
        {
            DashcamHonk = false, DashcamSaved = false, DashcamOther = false,
            SentryObjectDetection = evenRows, SentryAccelerationDetection = false, SentryOther = false, Recent = false
        });

        await page.InvokeAsync(() => CallAsync(page, "OpenEventAsync", LibraryServer.PathOf(701)));
        await page.InvokeAsync(() => CallAsync(page, "RefreshEventsAsync", true));

        Assert.Equal(LibraryServer.PathOf(701), ActivePath(page));
        await page.InvokeAsync(() => CallAsync(page, "PreviousButtonClicked"));
        Assert.Equal(LibraryServer.PathOf(702), ActivePath(page));
    }

    [Fact]
    public async Task WithNothingTicked_TheListIsEmpty()
    {
        var page = await RenderAsync();

        await FilterAsync(page, new EventFilterValues
        {
            DashcamHonk = false, DashcamSaved = false, DashcamOther = false,
            SentryObjectDetection = false, SentryAccelerationDetection = false, SentryOther = false, Recent = false
        });

        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".event")));
        Assert.All(page.FindAll(".mud-picker-calendar-day"), day => Assert.True(day.HasAttribute("disabled")));
        Assert.Equal(LibraryServer.PathOf(0), ActivePath(page));

        await FilterAsync(page, new EventFilterValues());
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
    }

    [Theory]
    [InlineData(2)] // loaded
    [InlineData(60)] // not loaded
    public async Task APickedDay_OpensItsNewestEvent(int daysAgo)
    {
        var page = await RenderAsync();
        var day = LibraryServer.DayOf(0).AddDays(-daysAgo);

        await page.InvokeAsync(() => CallAsync(page, "DatePicked", (DateTime?)day));

        Assert.Equal(LibraryServer.PathOf(Enumerable.Range(0, 1000).First(row => LibraryServer.DayOf(row) == day)), ActivePath(page));
    }

    [Theory]
    [InlineData(0)] // the day that is open
    [InlineData(2)]
    public async Task OnAPhone_TheCalendarIsFoldedAway_UntilItIsWanted(int daysAgo)
    {
        _context.JSInterop.Setup<bool>("matchesMedia", call => call.Arguments[0]!.ToString()!.Contains("max-width: 599px")).SetResult(true);
        var page = await RenderAsync();
        Assert.Empty(page.FindAll(".browser-date-picker"));

        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(3)));
        page.Find("button[aria-label='Calendar']").Click();
        page.WaitForAssertion(() => Assert.Equal(LibraryServer.DayOf(3), page.FindComponent<MudDatePicker>().Instance.Date));
        Assert.Equal(LibraryServer.PathOf(3), ActivePath(page)); // showing its day opens nothing

        var day = LibraryServer.DayOf(3).AddDays(-daysAgo);
        await page.InvokeAsync(() => page.FindAll(".mud-picker-calendar-day:not(.mud-hidden)").Single(button => button.TextContent.Trim() == day.Day.ToString()).Click());

        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".browser-date-picker")));
        await EventuallyAsync(() => Assert.Equal(day, LibraryServer.DayOf(Enumerable.Range(0, 1000).First(row => LibraryServer.PathOf(row) == ActivePath(page)))));
    }

    [Theory]
    [InlineData(440, "mud-drawer--closed")]
    [InlineData(1600, "mud-drawer--open")]
    public async Task APickedEvent_ClosesTheDrawer_OnlyWhereItCoversThePlayer(int width, string expected)
    {
        _context.JSInterop.Setup<BrowserWindowSize>("mudResizeListener.getBrowserWindowSize").SetResult(new BrowserWindowSize { Width = width, Height = 800 });
        var page = await RenderAsync();
        if (width == 440)
            page.Find("button[aria-label='Events']").Click();
        Assert.Contains("mud-drawer--open", page.Find(".mud-drawer").ClassName);

        page.FindAll(".event")[2].Click();

        page.WaitForAssertion(() => Assert.Contains(expected, page.Find(".mud-drawer").ClassName));
        await EventuallyAsync(() => Assert.Equal(LibraryServer.PathOf(2), OpenedPaths().Last()));
    }

    // The first render of a phone without a just-in-time compiler is on the screen for seconds.
    [Fact]
    public void TheFirstRender_IsAlreadyDark_WhenTheSystemIs()
    {
        _context.JSInterop.Setup<bool>("matchesMedia", "(prefers-color-scheme: dark)").SetResult(true);

        var layout = _context.Render<MainLayout>();

        Assert.True(layout.FindComponent<MudThemeProvider>().Instance.IsDarkMode);
        Assert.Equal(1, layout.RenderCount);
    }

    // It is listed by its last minute, so the calendar goes by that as well.
    [Fact]
    public async Task AnEventAcrossMidnight_BelongsToTheLaterDay()
    {
        var midnight = LibraryServer.ClipAt(7);
        Assert.NotEqual(midnight.StartDate.Date, LibraryServer.DayOf(7));
        var page = await RenderAsync();

        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", midnight));
        Assert.Equal(LibraryServer.DayOf(7), page.FindComponent<MudDatePicker>().Instance.Date);

        await page.InvokeAsync(() => CallAsync(page, "DatePicked", (DateTime?)midnight.StartDate.Date));
        Assert.Equal(LibraryServer.PathOf(8), ActivePath(page));
    }

    [Fact]
    public async Task List_FillsItself_WhenTheServerIsBack()
    {
        _server.Fail("/Api/GetClipsPaged", 3);
        var page = _context.Render<Index>();

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
        await EventuallyAsync(() => Assert.Equal([LibraryServer.PathOf(0)], OpenedPaths()));
    }

    // The hub can be faster than the configuration, and the page is not drawn before that.
    [Fact]
    public async Task TheFirstEvent_WaitsForThePage()
    {
        var config = new TaskCompletionSource();
        _server.Held["/Api/GetConfig"] = config.Task;
        var page = _context.Render<Index>();

        await page.InvokeAsync(() => CallAsync(page, "ReloadClipsAsync", true));
        config.SetResult();

        await EventuallyAsync(() => Assert.Equal([LibraryServer.PathOf(0)], OpenedPaths()));
    }

    [Fact]
    public async Task AnEventPickedWhileTheFirstOneIsRequested_StaysOpen()
    {
        var list = new TaskCompletionSource();
        _server.Held["/Api/GetClipsPaged"] = list.Task;
        var page = _context.Render<Index>();
        page.WaitForAssertion(() => Assert.Contains("/Api/GetClipsPaged", _server.Requests));

        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(3)));
        list.SetResult();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
        await Task.Delay(300);

        Assert.Equal([LibraryServer.PathOf(3)], OpenedPaths());
    }

    // The first indexing ends after the page has asked for its list and before it is told about the progress.
    [Fact]
    public async Task AnEmptyList_IsLoadedAgain_WhenTheHubConnects()
    {
        _server.IsEmpty = true;
        var page = _context.Render<Index>();
        page.WaitForAssertion(() => Assert.Contains("/Api/GetAvailableDates", _server.Requests));
        await Task.Delay(300);
        _server.IsEmpty = false;

        await page.InvokeAsync(() => CallAsync(page, "HandleRefreshStatusAsync", new RefreshStatus()));

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
        await EventuallyAsync(() => Assert.Equal([LibraryServer.PathOf(0)], OpenedPaths()));
    }

    [Fact]
    public void Calendar_DisablesNoDay_WhileItDoesNotKnowTheDays()
    {
        _server.Fail("/Api/GetAvailableDates", 1);
        var page = _context.Render<Index>();

        page.WaitForAssertion(() => Assert.Contains("/Api/GetAvailableDates", _server.Requests));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
        Assert.DoesNotContain(page.FindAll(".mud-picker-calendar-day"), day => day.HasAttribute("disabled"));

        page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-picker-calendar-day"), day => day.HasAttribute("disabled")));
    }

    [Fact]
    public async Task ARefreshThatCannotBeStarted_IsReported_AndDoesNotShowProgressForever()
    {
        _server.Refusals["/Api/StartRefresh"] = "SQLite Error 26";
        var page = await RenderAsync();

        await page.InvokeAsync(() => CallAsync(page, "RefreshEventsAsync", true));

        page.WaitForAssertion(() => Assert.Single(_context.Services.GetRequiredService<ISnackbar>().ShownSnackbars));
        page.WaitForAssertion(() => Assert.DoesNotContain("Indexing events", page.Markup));
    }

    [Fact]
    public async Task TheListIsShown_WhileTheFirstEventAsksForAnAccount_AndItAsksOnce()
    {
        _server.Encrypted.Add(0);
        _server.Prepared = new PrepareEventResponse { ErrorCode = "NotConnected", ErrorMessage = "No account" };
        var dialogs = _context.Render<MudDialogProvider>();
        var page = _context.Render<Index>();

        dialogs.WaitForAssertion(() => Assert.Contains("Connect your Tesla account", dialogs.Markup));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Not now").Click();
        dialogs.WaitForAssertion(() => Assert.DoesNotContain("Connect your Tesla account", dialogs.Markup));
        Assert.Single(page.Find(".event").QuerySelectorAll(LockBadge));

        // Every two seconds while the library is indexed
        for (var i = 0; i < 3; i++)
            await page.InvokeAsync(() => CallAsync(page, "ReloadClipsAsync", false)).WaitAsync(TimeSpan.FromSeconds(20)); // or it asks again

        Assert.Single(_server.Requests, path => path == "/Api/PrepareEvent");
        Assert.Empty(OpenedPaths());

        await page.InvokeAsync(() => CallAsync(page, "SetActiveClip", LibraryServer.ClipAt(3)));
        Assert.Equal([LibraryServer.PathOf(3)], OpenedPaths());
    }

    // "Open Settings" in the question, and another clips folder was chosen there
    [Fact]
    public async Task ARefreshDuringTheQuestion_OpensAnEvent()
    {
        _server.Encrypted.Add(0);
        _server.Prepared = new PrepareEventResponse { ErrorCode = "NotConnected", ErrorMessage = "No account" };
        var dialogs = _context.Render<MudDialogProvider>();
        var page = _context.Render<Index>();
        dialogs.WaitForAssertion(() => Assert.Contains("Connect your Tesla account", dialogs.Markup));

        await page.InvokeAsync(() => CallAsync(page, "RefreshEventsAsync", true));
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Not now").Click();
        dialogs.WaitForAssertion(() => Assert.DoesNotContain("Connect your Tesla account", dialogs.Markup));
        _server.Encrypted.Clear();
        await page.InvokeAsync(() => CallAsync(page, "HandleRefreshStatusAsync", new RefreshStatus { IsRefreshing = true }));
        await page.InvokeAsync(() => CallAsync(page, "HandleRefreshStatusAsync", new RefreshStatus()));

        await EventuallyAsync(() => Assert.Equal([LibraryServer.PathOf(0)], OpenedPaths()));
    }

    // Decrypted before, and the account has expired since: only the server knows whether it needs a key.
    [Fact]
    public async Task AnEncryptedEvent_OpensWithoutAnAccount_WhenTheServerCanPlayIt()
    {
        _server.Encrypted.Add(0);
        _server.Prepared = new PrepareEventResponse { Success = true, Clip = _server.Clip(0), ErrorMessage = "2 of 8 files could not be decrypted" };
        var page = await RenderAsync();

        Assert.Equal([LibraryServer.PathOf(0)], OpenedPaths());
        Assert.DoesNotContain("/Api/TeslaStatus", _server.Requests);
        Assert.Contains("2 of 8 files", Assert.Single(_context.Services.GetRequiredService<ISnackbar>().ShownSnackbars).Message);
        Assert.Empty(page.Find(".event").QuerySelectorAll(LockBadge));
    }

    [Fact]
    public async Task AnExportThatIsRefused_IsReported()
    {
        _server.Refusals["/Api/StartExport"] = "Too many intervals selected (max 20).";
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();

        _ = page.InvokeAsync(() => CallAsync(page, "StartExport"));

        dialogs.WaitForAssertion(() => Assert.Contains("Too many intervals selected (max 20).", dialogs.Markup));
    }

    [Fact]
    public async Task ExportVideo_ShowsTheExportThatIsRunning()
    {
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();
        await page.InvokeAsync(() => CallAsync(page, "ToggleExportMode"));
        _ = page.InvokeAsync(() => CallAsync(page, "StartExport"));
        dialogs.WaitForAssertion(() => Assert.Contains("Export Progress", dialogs.Markup));
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Close").Click();
        dialogs.WaitForAssertion(() => Assert.DoesNotContain("Export Progress", dialogs.Markup));

        _ = page.InvokeAsync(() => CallAsync(page, "OpenExportDialog"));

        dialogs.WaitForAssertion(() => Assert.Contains("Export Progress", dialogs.Markup));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheMap_PausesTheVideos_AsLongAsItIsOpen(bool isPlaying)
    {
        var (page, dialogs) = await OpenMapAsync(isPlaying);
        Assert.Equal(["pause"], PlayAndPause());

        dialogs.Find("button[aria-label=Close]").Click();

        await EventuallyAsync(() => Assert.Equal(isPlaying ? ["pause", "play"] : ["pause", "pause"], PlayAndPause()));
        page.WaitForAssertion(() => Assert.Empty(dialogs.FindAll(".event-map")));
        Assert.Contains(_map.Invocations, call => call.Identifier == "dispose");
        Assert.Equal(LibraryServer.PathOf(0), ActivePath(page));
    }

    // Esc closes a dialog only while the focus is inside, and Tab would go on in the page behind it
    [Fact]
    public async Task TheMap_TakesTheFocus()
    {
        await OpenMapAsync();

        await EventuallyAsync(() => _context.JSInterop.VerifyFocusAsyncInvoke());
    }

    [Fact]
    public async Task AnEventThatIsPickedOnTheMap_IsOpened()
    {
        var (page, dialogs) = await OpenMapAsync();
        await CallMapAsync(dialogs, "ShowStatus", 1000, 7, Array.Empty<string>());
        dialogs.WaitForAssertion(() => Assert.Contains("1,000 events · 7 without a location", dialogs.Find("header").TextContent));

        await CallMapAsync(dialogs, "ShowEvents", Locations(701, 702), 2);
        dialogs.WaitForAssertion(() => Assert.Equal(2, dialogs.FindAll("button.event").Count));
        var row = dialogs.Find("button.event");
        Assert.Contains(LibraryServer.ClipAt(701).Event.Timestamp.ToString("dd MMM yy h:mm tt"), row.TextContent);
        Assert.Equal("/Api/Thumbnail/%2Fclips%2Fevent-701%2Fthumb.png", row.QuerySelector("img")!.GetAttribute("src"));
        row.Click();

        await EventuallyAsync(() => Assert.Equal([LibraryServer.PathOf(0), LibraryServer.PathOf(701)], OpenedPaths()));
        Assert.Equal(LibraryServer.PathOf(701), ActivePath(page));
    }

    // Thousands of events can have happened at one place
    [Fact]
    public async Task TheMap_SaysThatItListsOnlyTheNewestEventsOfAPlace()
    {
        var (_, dialogs) = await OpenMapAsync();

        await CallMapAsync(dialogs, "ShowEvents", Locations(Enumerable.Range(0, 500).ToArray()), 3978);

        dialogs.WaitForAssertion(() => Assert.Contains("3,978 events", dialogs.Find(".event-map__panel").TextContent));
        Assert.Contains("Newest 500 shown", dialogs.Find(".event-map__panel").TextContent);

        dialogs.Find(".event-map__panel button").Click();
        dialogs.WaitForAssertion(() => Assert.Empty(dialogs.FindAll(".event-map__panel")));
        dialogs.Find("button[aria-label='Show all events']").Click();
        Assert.Equal(["clearMark", "showAll"], _map.Invocations.Select(call => call.Identifier));
    }

    // On a slow connection. What arrives late must neither crash the page nor stay in the browser's memory.
    [Theory]
    [InlineData("import", "released")]
    [InlineData("createEventMap", "released dispose released released")]
    [InlineData(null, "dispose released released")]
    public async Task TheMap_CanBeClosedAtAnyTime(string late, string expectedCalls)
    {
        var script = new LateMapScript(_context.JSInterop.JSRuntime, late);
        _context.Services.AddSingleton<IJSRuntime>(script);
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();
        page.Find("button[aria-label='Map of all events']").Click();
        dialogs.WaitForAssertion(() => Assert.NotEmpty(dialogs.FindAll(".event-map")));
        await EventuallyAsync(() => Assert.Equal(late ?? "createEventMap", script.LastCall));

        dialogs.Find("button[aria-label=Close]").Click();
        dialogs.WaitForAssertion(() => Assert.Empty(dialogs.FindAll(".event-map")));
        await dialogs.InvokeAsync(script.Arrive);

        await EventuallyAsync(() => Assert.Equal(expectedCalls, string.Join(' ', script.CallsAtTheEnd)));
        Assert.False(_context.Renderer.UnhandledException.IsCompleted);
    }

    [Fact]
    public async Task TheFilterOfTheMap_IsTheFilterOfTheList()
    {
        var (page, dialogs) = await OpenMapAsync();
        Assert.Equal("", MapQueries().Single());
        await CallMapAsync(dialogs, "ShowEvents", Locations(1), 1);

        dialogs.Find("button[aria-label='Filter events']").Click();
        await TickAsync(dialogs, "Acceleration detection", false); // the odd rows
        dialogs.WaitForAssertion(() => Assert.Empty(dialogs.FindAll(".event-map__panel"))); // it can list an event that is filtered out
        Assert.Contains("&kinds=SentryObjectDetection", (string)MapQueries().Last());
        Assert.DoesNotContain("kinds=SentryAcceleration", (string)MapQueries().Last());
        dialogs.Find("button[aria-label=Close]").Click();

        await EventuallyAsync(() => Assert.Contains("kinds=SentryObjectDetection", _server.LastPageQuery));
        Assert.DoesNotContain("kinds=SentryAcceleration", _server.LastPageQuery);
        await page.InvokeAsync(() => CallAsync(page, "PreviousButtonClicked"));
        Assert.Equal(LibraryServer.PathOf(2), ActivePath(page));
    }

    // Without any kind the server answers with all of them
    [Fact]
    public async Task WithNothingTicked_TheMapIsEmpty()
    {
        var (page, dialogs) = await OpenMapAsync();
        dialogs.Find("button[aria-label='Filter events']").Click();

        foreach (var kind in new[] { "Dashcam", "Sentry", "Recent" })
            await TickAsync(dialogs, kind, false);

        Assert.Null(MapQueries().Last());
        dialogs.Find("button[aria-label=Close]").Click();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".events-list .event"))); // as when the list's own filter has nothing ticked
    }

    [Fact]
    public async Task RowsThatWereScrolledPast_AreNotRequested()
    {
        var page = await RenderAsync();
        var requests = _server.PageRequests;
        using var passed = new CancellationTokenSource();

        var load = page.InvokeAsync(async () => await (ValueTask<ItemsProviderResult<Clip>>)
            Method("LoadClipsAsync").Invoke(page.Instance, [new ItemsProviderRequest(400, 20, passed.Token)])!);
        await passed.CancelAsync();
        await load;

        Assert.Equal(requests, _server.PageRequests);
    }

    [Fact]
    public async Task Scrolling_DoesNotRenderThePage()
    {
        var page = await RenderAsync();
        var renders = page.RenderCount;

        for (var i = 0; i < 20; i++)
            await page.Find(".events-list").TriggerEventAsync("onscroll", EventArgs.Empty);

        Assert.Equal(renders, page.RenderCount);
    }

    [Fact]
    public async Task OneFlickOverTheCalendar_TurnsOneMonth()
    {
        var page = await RenderAsync();
        var calendar = page.FindComponent<MudDatePicker>();
        var month = calendar.Instance.PickerMonth!.Value;

        for (var i = 0; i < 30; i++)
            await page.InvokeAsync(() => CallAsync(page, "DatePickerOnMouseWheel", new WheelEventArgs { DeltaY = 8 }));

        Assert.Equal(month.AddMonths(-1).Month, calendar.Instance.PickerMonth!.Value.Month);
        Assert.Equal(LibraryServer.DayOf(0), calendar.Instance.Date); // turned, but no day was picked
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)] // configured with environment variables: works, so nobody has to confirm it
    public async Task SettingsDialog_OpensByItself_OnlyWhenTheClipsFolderCannotBeUsed(bool folderIsValid, bool opens)
    {
        _server.ClipsFolderIsValid = folderIsValid;
        var dialogs = _context.Render<MudDialogProvider>();
        await RenderAsync();

        if (opens)
            dialogs.WaitForAssertion(() => Assert.Contains("The clips folder is missing", dialogs.Markup));
        else
            Assert.DoesNotContain("mud-dialog-content", dialogs.Markup);
    }

    private void OnAPhone()
        => _context.JSInterop.Setup<bool>("matchesMedia", "(max-width: 959.98px)").SetResult(true);

    private async Task<IRenderedComponent<Index>> RenderAsync()
    {
        var page = _context.Render<Index>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".event .date")));
        page.WaitForAssertion(() => Assert.Contains("/Api/GetAvailableDates", _server.Requests));
        await EventuallyAsync(() => Assert.NotEmpty(OpenedPaths()));
        await Task.Delay(100); // the first event opens, and the calendar follows it
        return page;
    }

    private async Task<(IRenderedComponent<Index> Page, IRenderedComponent<MudDialogProvider> Dialogs)> OpenMapAsync(bool isPlaying = false)
    {
        var dialogs = _context.Render<MudDialogProvider>();
        var page = await RenderAsync();
        await page.InvokeAsync(() => page.FindComponent<ClipViewer>().Instance.OnPlayerState(1, 0, isPlaying, false));
        page.Find("button[aria-label='Map of all events']").Click();
        dialogs.WaitForAssertion(() => Assert.NotEmpty(dialogs.FindAll(".event-map")));
        await EventuallyAsync(() => Assert.NotEmpty(MapQueries()));
        return (page, dialogs);
    }

    // What event-map.mjs calls
    private static async Task CallMapAsync(IRenderedComponent<MudDialogProvider> dialogs, string method, params object[] arguments)
    {
        var map = dialogs.FindComponent<EventMapDialog>().Instance;
        await dialogs.InvokeAsync(() => map.GetType().GetMethod(method)!.Invoke(map, arguments));
    }

    private static async Task TickAsync(IRenderedComponent<MudDialogProvider> dialogs, string kind, bool isTicked)
    {
        dialogs.WaitForAssertion(() => Assert.NotEmpty(dialogs.FindAll("label.mud-checkbox")));
        await dialogs.FindAll("label.mud-checkbox").First(label => label.TextContent.Trim() == kind).QuerySelector("input")!.ChangeAsync(isTicked);
    }

    /// <summary>The filter that the map was created with, and what it was changed to.</summary>
    private List<object> MapQueries()
        => _context.JSInterop.Invocations.Where(call => call.Identifier == "createEventMap").Select(call => call.Arguments[2])
            .Concat(_map.Invocations.Where(call => call.Identifier == "setQuery").Select(call => call.Arguments[0])).ToList();

    private List<string> PlayAndPause()
        => _player.Invocations.Select(call => call.Identifier).Where(name => name is "play" or "pause").ToList();

    private static EventLocation[] Locations(params int[] rows)
        => rows.Select(row => new EventLocation { Path = LibraryServer.PathOf(row), Date = LibraryServer.ClipAt(row).Event.Timestamp, Kind = EventKind.SentryAcceleration }).ToArray();

    /// <summary>The browser with a script of the map (which is also its module and its map) that can be late.</summary>
    private sealed class LateMapScript(IJSRuntime others, string late) : IJSRuntime, IJSObjectReference
    {
        private readonly TaskCompletionSource _arrival = new();

        public string LastCall { get; private set; }
        public List<string> CallsAtTheEnd { get; } = new();

        public void Arrive() => _arrival.SetResult();

        public async ValueTask<T> InvokeAsync<T>(string identifier, object[] args)
        {
            if (identifier == "dispose")
                CallsAtTheEnd.Add(identifier);
            else if (identifier == "createEventMap")
                _ = ((DotNetObjectReference<EventMapDialog>)args[1]).Value; // throws when it is disposed, as in the browser
            else if (identifier != "import" || !((string)args[0]).Contains("event-map"))
                return await others.InvokeAsync<T>(identifier, args);

            LastCall = identifier;
            if (identifier == late)
                await _arrival.Task;
            return identifier == "dispose" ? default : (T)(object)this;
        }

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object[] args) => InvokeAsync<T>(identifier, args);

        public ValueTask DisposeAsync()
        {
            CallsAtTheEnd.Add("released");
            return ValueTask.CompletedTask;
        }
    }

    // WaitForAssertion looks again only when something is rendered, and opening an event ends with a call to the player
    private static async Task EventuallyAsync(Action assertion)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            try
            {
                assertion();
                return;
            }
            catch (Xunit.Sdk.XunitException)
            {
                await Task.Delay(50);
            }
        }

        assertion();
    }

    private static void ClickDelete(IRenderedComponent<MudDialogProvider> dialogs)
    {
        dialogs.WaitForAssertion(() => Assert.Contains(dialogs.FindAll("button"), b => b.TextContent.Trim() == "Delete"));
        dialogs.FindAll("button").Last(b => b.TextContent.Trim() == "Delete").Click();
    }

    // Opens the filter, changes it and closes it again
    private static async Task FilterAsync(IRenderedComponent<Index> page, EventFilterValues values)
    {
        await page.InvokeAsync(() => CallAsync(page, "ToggleFilter"));
        await page.InvokeAsync(() => Method("EventFilterValuesChanged").Invoke(page.Instance, [values]));
        await page.InvokeAsync(() => CallAsync(page, "ToggleFilter"));
    }

    private List<object> OpenedPaths()
        => _player.Invocations.Where(i => i.Identifier == "load").Select(i => i.Arguments[0]).ToList();

    private static MethodInfo Method(string name)
        => typeof(Index).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);

    private static Task CallAsync(IRenderedComponent<Index> page, string method, params object[] arguments)
        => (Task)Method(method).Invoke(page.Instance, arguments);

    private static string ActivePath(IRenderedComponent<Index> page)
        => ((Clip)typeof(Index).GetField("_activeClip", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page.Instance)).DirectoryPath;

    private sealed class LibraryServer : HttpMessageHandler
    {
        private const int EventCount = 1000;
        private static readonly DateTime Newest = new(2026, 12, 10, 21, 0, 0); // so that every eighth event crosses midnight
        private readonly List<string> _requests = new();

        public TaskCompletionSource Dates { get; set; }
        public TaskCompletionSource Settings { get; set; }
        public TaskCompletionSource<Clip> Decrypted { get; set; }
        public (int First, int Second)? SameTime { get; set; }
        public bool ClipsFolderIsValid { get; set; } = true;
        public bool IsEmpty { get; set; }
        public HashSet<int> Deleted { get; } = new();
        public HashSet<int> Encrypted { get; } = new();
        public Dictionary<string, Task> Held { get; } = new();
        public PrepareEventResponse Prepared { get; set; }
        public Dictionary<string, string> Refusals { get; } = new();
        public string LastPageQuery { get; private set; }
        private readonly Dictionary<string, int> _failures = new();
        public int PageRequests => Requests.Count(path => path == "/Api/GetClipsPaged");

        public List<string> Requests
        {
            get { lock (_requests) return _requests.ToList(); }
        }

        /// <summary>The next requests to this address do not reach the server.</summary>
        public void Fail(string path, int count) => _failures[path] = count;

        public static string PathOf(int row) => $"/clips/event-{row}";

        public static DateTime DayOf(int row) => ClipAt(row).Segments[^1].StartDate.Date;

        public static Clip ClipAt(int row) => new LibraryServer().Clip(row);

        // One event every three hours, newest first
        public Clip Clip(int row, bool encrypted = false)
        {
            var start = Newest.AddHours(-3 * (row == SameTime?.Second ? SameTime.Value.First : row));
            return new Clip(ClipType.Sentry,
            [
                Minute(start.AddMinutes(-1), encrypted),
                Minute(start, encrypted)
            ])
            { DirectoryPath = PathOf(row), Event = new Event { Timestamp = start } };
        }

        private static ClipVideoSegment Minute(DateTime start, bool encrypted)
            => new() { StartDate = start, EndDate = start.AddMinutes(1), CameraFront = new VideoFile { Url = "/front.mp4", IsEncrypted = encrypted } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            lock (_requests)
            {
                _requests.Add(path);
                if (_failures.TryGetValue(path, out var failures) && failures > 0)
                {
                    _failures[path] = failures - 1;
                    throw new HttpRequestException("The server is away");
                }
            }

            if (Held.TryGetValue(path, out var held))
                await held.WaitAsync(cancellationToken);

            if (Refusals.TryGetValue(path, out var refusal))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(refusal) };

            if (path == "/Api/DeleteEvent")
            {
                var isThere = Deleted.Add(int.Parse(query["path"]!.Split('-')[1]));
                return new HttpResponseMessage(isThere ? HttpStatusCode.OK : HttpStatusCode.NotFound) { Content = new StringContent(isThere ? "" : "Directory not found") };
            }

            object answer = path switch
            {
                "/Api/GetConfig" => new AppConfig { EnableDelete = true },
                "/Api/GetAppSettings" => new AppSettingsResponse
                {
                    NeedsSetup = true, // until the settings were saved once, whatever they are
                    SetupReason = ClipsFolderIsValid ? "Review the settings" : "The clips folder is missing",
                    Settings = [new AppSettingItem { Key = "ClipsRootPath", IsValid = ClipsFolderIsValid }]
                },
                "/Api/GetClipsPaged" => Page(int.Parse(query["skip"]!), int.Parse(query["take"]!), query["fromDate"], query.GetValues("kinds")),
                "/Api/GetClipIndexByDate" => Rows.Count(row => DayOf(row) > DateTime.Parse(query["date"]!)),
                "/Api/GetClip" => Rows.Where(row => PathOf(row) == query["path"]).Select(row => Clip(row)).FirstOrDefault(),
                "/Api/StartRefresh" => "",
                "/Api/UpdateCheck" => new UpdateCheckResult { Current = "7.8.9" },
                "/Api/StartExport" => new { jobId = "job" },
                "/Api/TeslaStatus" => new TeslaConnectionStatus { Connected = Prepared == null },
                "/Api/PrepareEvent" => Prepared ?? new PrepareEventResponse { Success = true, Clip = await Decrypted.Task },
                _ => null
            };

            if (path == "/Api/GetClipsPaged")
                LastPageQuery = request.RequestUri.Query;

            if (path == "/Api/GetAvailableDates")
            {
                if (Dates != null)
                    await Dates.Task.WaitAsync(cancellationToken);
                answer = Enumerable.Range(0, EventCount).Select(DayOf).Distinct();
            }

            if (path == "/Api/GetAppSettings" && Settings != null)
                await Settings.Task.WaitAsync(cancellationToken);

            return answer == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(answer), Encoding.UTF8, "application/json")
                };
        }

        private IEnumerable<int> Rows => Enumerable.Range(0, EventCount).Where(row => !IsEmpty && !Deleted.Contains(row));

        // As the real one: filtered by the start of the recorded minutes, ordered by the last of them
        private ClipPagedResponse Page(int skip, int take, string fromDate, string[] kinds)
        {
            var from = fromDate == null ? DateTime.MinValue : DateTime.Parse(fromDate);
            var matches = Rows
                .Where(row => Clip(row).Segments[^1].StartDate >= from)
                .Where(row => kinds?.Contains(row % 2 == 0 ? "SentryObjectDetection" : "SentryAcceleration") != false)
                .ToList();
            return new ClipPagedResponse
            {
                Items = matches.Skip(skip).Take(Math.Min(take, PageSize)).Select(row => Clip(row, Encrypted.Contains(row))).ToArray(),
                TotalCount = matches.Count
            };
        }
    }
}
