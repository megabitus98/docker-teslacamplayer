using System;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.JSInterop;
using MudBlazor;
using TeslaCamPlayer.BlazorHosted.Client.Components;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Client.Models;
using TeslaCamPlayer.BlazorHosted.Client.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using System.Collections.Generic;
using System.Threading;

namespace TeslaCamPlayer.BlazorHosted.Client.Pages;

public partial class Index : ComponentBase, IAsyncDisposable
{
    [Inject]
    private HttpClient HttpClient { get; set; }

    [Inject]
    private IJSRuntime JsRuntime { get; set; }

    [Inject]
    private StatusHubClient StatusHubClient { get; set; }

    [Inject]
    private ISnackbar Snackbar { get; set; }

    // Virtualize component reference for paginated loading
    private Virtualize<Clip> _virtualizer;

    // Cache of loaded clips for scroll position calculation and navigation
    private Dictionary<int, Clip> _loadedClips = new();

    private const string PhoneQuery = "(max-width: 599px), (min-width: 600px) and (max-width: 959px) and (max-height: 499px) and (pointer: coarse)"; // $phone in _phone.scss

    private MudDatePicker _datePicker; // null while the calendar is folded away
    private bool _isPhone;
    private bool _showCalendar = true;
    private bool _setDatePickerInitialDate;

    private System.Timers.Timer _scrollDebounceTimer;
    private System.Timers.Timer _refreshUiTimer;
    private DateTime _ignoreDatePicked;
    private Clip _activeClip;
    private int _activation;
    private bool _isChoosingEvent;

    private ClipViewer _clipViewer;
    private bool _showFilter;
    private bool _filterChanged;
    private EventFilterValues _eventFilter = new();
    private TeslaCamPlayer.BlazorHosted.Client.Models.CameraFilterValues _cameraFilter = new();

    private bool _enableDelete;
    private string _speedUnit = "kmh";
    private string _timeFormat = TimeFormats.DefaultTimeFormat;
    private string _dateFormat = TimeFormats.DefaultDateFormat;
    private int _uiBlurPx = 8;
    private UpdateCheckResult _updateCheck;
    private AppSettingsResponse _appSettings;

    private IDisposable _refreshStatusSubscription;
    private IDisposable _exportStatusSubscription;
    private readonly SemaphoreSlim _clipsReloadLock = new(1, 1);

    protected override async Task OnInitializedAsync()
    {
        // MudDrawer closes itself below its breakpoint, but only when the whole page is drawn, and then draws all of it again
        _isBrowserCollapsed = !JsRuntime.MatchesMedia("(max-width: 959.98px)");
        _isPhone = JsRuntime.MatchesMedia(PhoneQuery);
        _showCalendar = !_isPhone; // there it takes the room of the list, and half of the time that opening the drawer needs

        _scrollDebounceTimer = new(100);
        _scrollDebounceTimer.Elapsed += ScrollDebounceTimerTick;

        // Throttle UI renders for frequent refresh updates
        _refreshUiTimer = new(200);
        _refreshUiTimer.Elapsed += RefreshUiTimerTick;
        _refreshUiTimer.AutoReset = true;
        _refreshUiTimer.Enabled = false;

        _refreshStatusSubscription ??= StatusHubClient.RegisterRefreshHandler(HandleRefreshStatusAsync);
        _exportStatusSubscription ??= StatusHubClient.RegisterExportHandler(HandleExportStatusAsync);

        await LoadConfigAsync();
        await InitializeClipsAsync();

        // Last, because each of them costs a slow phone a part of a second, and an event can be watched without them
        _ = StatusHubClient.EnsureConnectedAsync();
        _ = CheckForUpdateAsync();
        await LoadAppSettingsAsync();
        // NeedsSetup alone also means "never saved here", which is how a working container with
        // environment variables looks. Only an unusable folder is worth a dialog that cannot be closed.
        if (_appSettings?.Settings.Any(item => item is { Key: "ClipsRootPath", IsValid: false }) == true)
        {
            await OpenSettingsDialogAsync(isRequiredSetup: true);
        }
    }

    private async Task LoadConfigAsync()
    {
        try
        {
            var config = await HttpClient.GetJsonAsync<AppConfig>("Api/GetConfig");
            _enableDelete = config?.EnableDelete ?? false;
            _speedUnit = config?.SpeedUnit ?? "kmh";
            _timeFormat = config?.TimeFormat ?? TimeFormats.DefaultTimeFormat;
            _dateFormat = config?.DateFormat ?? TimeFormats.DefaultDateFormat;
            _uiBlurPx = config?.UiBlurPx ?? 8;
        }
        catch
        {
            _enableDelete = false;
            _speedUnit = "kmh";
            _timeFormat = TimeFormats.DefaultTimeFormat;
            _dateFormat = TimeFormats.DefaultDateFormat;
            _uiBlurPx = 8;
        }
    }

    private async Task CheckForUpdateAsync()
    {
        try
        {
            _updateCheck = await HttpClient.GetJsonAsync<UpdateCheckResult>("Api/UpdateCheck");
            StateHasChanged();
        }
        catch
        {
            // Update info is best-effort; never block the app on it.
        }
    }

    private async Task LoadAppSettingsAsync()
    {
        try
        {
            _appSettings = await HttpClient.GetJsonAsync<AppSettingsResponse>("Api/GetAppSettings");
        }
        catch
        {
            _appSettings = null;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_setDatePickerInitialDate && _activeClip != null && _datePicker != null)
        {
            _setDatePickerInitialDate = true;
            _ignoreDatePicked = CalendarDay(_activeClip);
            await _datePicker.GoToDate(CalendarDay(_activeClip));
        }
    }

    private async Task OpenDeleteConfirmationDialog()
    {
        var clip = _activeClip; // the one the user is asked about, whatever is open when the answer comes
        if (string.IsNullOrEmpty(clip?.DirectoryPath))
            return;

        var options = new DialogOptions { CloseOnEscapeKey = true };
        var dialog = DialogService.Show<ConfirmDeleteDialog>("Confirm Delete", options);
        var result = await dialog.Result;

        if (!result.Cancelled)
        {
            await DeleteEventAsync(clip);
        }
    }

    private async Task OpenSettingsDialog()
        => await OpenSettingsDialogAsync(isRequiredSetup: false);

    private async Task OpenSettingsDialogAsync(bool isRequiredSetup)
    {
        await LoadAppSettingsAsync();
        if (_appSettings == null)
        {
            return;
        }

        var parameters = new DialogParameters
        {
            [nameof(SettingsDialog.Settings)] = _appSettings,
            [nameof(SettingsDialog.IsRequiredSetup)] = isRequiredSetup
        };

        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Small,
            FullWidth = true,
            CloseButton = !isRequiredSetup,
            DisableBackdropClick = isRequiredSetup,
            CloseOnEscapeKey = !isRequiredSetup
        };

        var dlg = DialogService.Show<SettingsDialog>("Settings", parameters, options);
        var result = await dlg.Result;
        if (result == null || result.Canceled || result.Data is not SaveAppSettingsResponse saveResult)
        {
            return;
        }

        _appSettings = saveResult.Settings;
        await LoadConfigAsync();

        if (saveResult.RequiresClipRefresh)
        {
            await RefreshEventsAsync(true);
        }
        else
        {
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task OpenMapDialogAsync()
    {
        var wasPlaying = _clipViewer.IsPlaying;
        var kinds = _eventFilter.SelectedKinds().ToArray(); // the query is empty for all of them, and for none
        await _clipViewer.SetPlayingAsync(false);

        var parameters = new DialogParameters
        {
            [nameof(EventMapDialog.Filter)] = _eventFilter,
            [nameof(EventMapDialog.DateTimePattern)] = EventDatePattern
        };
        var options = new DialogOptions { FullScreen = true, NoHeader = true, CloseOnEscapeKey = true, DisableBackdropClick = true };
        var result = await DialogService.Show<EventMapDialog>("Map", parameters, options).Result;

        await _clipViewer.SetPlayingAsync(wasPlaying);
        await OpenPickedEventAsync(result);
        if (!_eventFilter.SelectedKinds().SequenceEqual(kinds))
            await ApplyFilterAsync();
    }

    private async Task DeleteEventAsync(Clip clip)
    {
        string error;
        try
        {
            using var response = await HttpClient.DeleteAsync($"Api/DeleteEvent?path={Uri.EscapeDataString(clip.DirectoryPath)}");
            if (response.IsSuccessStatusCode)
            {
                await RefreshEventsAsync(true);
                return;
            }

            error = await response.ReadErrorAsync();
        }
        catch (HttpRequestException)
        {
            error = "The server cannot be reached.";
        }

        await DialogService.ShowMessageBox("The event was not deleted", error);
    }

    private async Task ToggleFilter()
    {
        _showFilter = !_showFilter;
        if (!_showFilter && _filterChanged)
            await ApplyFilterAsync();
    }

    private async Task ApplyFilterAsync()
    {
        _filterChanged = false;
        _unlockDeclined = false;
        await ReloadClipsAsync(waitForRunningReload: true);
        try
        {
            await ScrollListToActiveClip();
        }
        catch (HttpRequestException)
        {
            // Server not reachable: the list loads itself when it is back
        }
    }

    private void EventFilterValuesChanged(EventFilterValues values)
    {
        _eventFilter = values;
        _filterChanged = true;
    }

    private void CameraFilterValuesChanged(TeslaCamPlayer.BlazorHosted.Client.Models.CameraFilterValues values)
    {
        _cameraFilter = values;
        // No change to list; viewer parameters will update ClipViewer
    }

    private static string[] GetClipIcons(Clip clip)
        => clip?.Type is null or ClipType.Unknown
            ? new[] { Icons.Material.Filled.QuestionMark }
            : EventIcons.Of(EventKinds.Of(clip.Type, clip.Event?.Reason));

    /// <summary>Opens the event, unless another one is opened before this one is ready.</summary>
    private async Task SetActiveClip(Clip clip)
    {
        var activation = ++_activation;
        _isDecrypting = false; // for the event that is overtaken by this one
        if (clip is { IsEncrypted: true })
        {
            clip = await PrepareEncryptedClipAsync(clip);
            if (clip == null || activation != _activation)
                return; // needs connect / failed / overtaken: keep the current selection
        }

        _unlockDeclined = false;
        _isChoosingEvent = false; // it is chosen; loading it takes long on a slow disk
        _activeClip = clip;
        _ignoreDatePicked = CalendarDay(clip);
        if (_datePicker != null)
            _datePicker.Date = CalendarDay(clip); // renders the page before it returns, but only when the day changes
        StateHasChanged();
        if (activation == _activation)
        {
            await _clipViewer.SetClipAsync(clip);
        }
    }

    // The list is sorted newest first: older = higher index
    private Task PreviousButtonClicked()
        => OpenNeighbourAsync(1);

    private Task NextButtonClicked()
        => OpenNeighbourAsync(-1);

    private async Task OpenNeighbourAsync(int offset)
    {
        try
        {
            // Where an event was that is not in the list any more, there is now the first one that is not newer
            var index = _activeClip == null ? 0
                : await FindActiveIndexAsync() is { } active ? active + offset
                : await CountNewerEventsAsync() + Math.Min(0, offset);
            await OpenAndShowAsync(await GetRowAsync(index));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Server not reachable: stay on the current event
        }
    }

    private async Task OpenAndShowAsync(Clip clip)
    {
        if (clip == null)
            return;

        await SetActiveClip(clip);
        await ScrollListToActiveClip();
    }

    /// <summary>
    /// Opens the first event when none is open yet, and a neighbour when the open one was deleted or filtered out.
    /// Not a job for the list: that loads nothing while it cannot be seen, which on a phone is until the menu is opened.
    /// </summary>
    private async Task KeepEventOpenAsync()
    {
        if (_isInitialLoading || _isChoosingEvent || _unlockDeclined)
            return;

        _isChoosingEvent = true;
        try
        {
            if (_activeClip == null && await OpenLinkedEventAsync())
                return;

            var activation = _activation;
            var clip = _activeClip == null ? await GetRowAsync(0) : await FindReplacementAsync();
            if (activation == _activation) // or the user has opened another one meanwhile
                await OpenAndShowAsync(clip);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Opening an event failed: {ex.Message}");
            _ = ReloadAfterFailureAsync();
        }
        finally
        {
            _isChoosingEvent = false;
        }
    }

    /// <summary>The nearest event when the open one is not in the list any more, or else null.</summary>
    private async Task<Clip> FindReplacementAsync()
    {
        if (await FindActiveIndexAsync() != null)
            return null;

        var index = await CountNewerEventsAsync(); // in its place there is now the next older one
        return await GetRowAsync(index) ?? await GetRowAsync(index - 1);
    }

    /// <summary>Opens the event of an ?eventPath= link, which counts once. False when there is none in the library.</summary>
    private async Task<bool> OpenLinkedEventAsync()
    {
        var eventPath = System.Web.HttpUtility.ParseQueryString(new Uri(NavigationManager.Uri).Query)["eventPath"];
        if (string.IsNullOrWhiteSpace(eventPath))
            return false;

        var isInLibrary = await OpenEventAsync(eventPath);
        NavigationManager.NavigateTo("/", replace: true);
        return isInLibrary;
    }

    /// <summary>Opens the event in this folder, wherever it is in the list. False when it is not in the library.</summary>
    private async Task<bool> OpenEventAsync(string directoryPath)
    {
        using var response = await HttpClient.GetAsync($"Api/GetClip?path={Uri.EscapeDataString(directoryPath)}");
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            Snackbar.Add("This event is no longer in the library.", Severity.Warning);
            return false;
        }

        response.EnsureSuccessStatusCode();
        var clip = await response.ReadJsonAsync<Clip>();
        await SetActiveClip(clip);
        if (_activeClip?.DirectoryPath != clip.DirectoryPath)
            return true; // not unlocked

        if (await FindActiveIndexAsync() == null)
        {
            _eventFilter = new EventFilterValues(); // the filter hides the event
            await ReloadClipsAsync(waitForRunningReload: true);
        }
        else if (_totalClipCount == 0 && _virtualizer != null)
        {
            await _virtualizer.RefreshDataAsync(); // a list that is still empty cannot scroll
            StateHasChanged();
        }

        await ScrollListToActiveClip();
        return true;
    }

    private async Task<int?> FindActiveIndexAsync()
    {
        if (LoadedIndexOf(_activeClip) is { } loaded)
            return loaded;

        // Its row is not loaded, for example because a refresh dropped the loaded rows. Events that share the
        // last minute follow each other; the page is wide enough to hold them.
        await LoadPageAsync(Math.Max(0, await CountNewerEventsAsync() - 1), 6);
        return LoadedIndexOf(_activeClip);
    }

    // Events are sorted by the start of their last minute, so this is also the row number of the open event.
    private async Task<int> CountNewerEventsAsync()
        => (await LoadPageAsync(0, 1, fromDate: _activeClip.Segments[^1].StartDate.AddTicks(1))).TotalCount;

    public async ValueTask DisposeAsync()
    {
        try
        {
            _scrollDebounceTimer?.Dispose();
            _refreshUiTimer?.Dispose();
        }
        catch
        {
            // ignore disposal errors
        }

        _refreshStatusSubscription?.Dispose();
        _exportStatusSubscription?.Dispose();

        await StopExportMonitoringAsync(false);

        _clipsReloadLock.Dispose();
    }
}
