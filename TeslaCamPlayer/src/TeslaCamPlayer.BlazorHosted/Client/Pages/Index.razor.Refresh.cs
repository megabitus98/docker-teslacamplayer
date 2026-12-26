using System;
using System.Timers;
using MudBlazor;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Pages;

public partial class Index
{
    // Each reload fetches and deserializes a full page on the UI thread, next to the playing videos.
    private static readonly TimeSpan RefreshReloadInterval = TimeSpan.FromSeconds(2);

    private RefreshStatus _refreshStatus = new();

    private int _lastRefreshProcessed = -1;
    private DateTime _lastClipsReloadUtc = DateTime.MinValue;
    private bool _seenActiveRefresh;
    private bool _refreshUiRenderPending;
    private bool _reloadPending;

    private async Task RefreshEventsAsync(bool refreshCache)
    {
        _unlockDeclined = false;

        if (refreshCache)
        {
            _refreshStatus = new RefreshStatus { IsRefreshing = true };
            _lastRefreshProcessed = -1;
            _lastClipsReloadUtc = DateTime.MinValue;
            _seenActiveRefresh = false;

            // Starts background indexing; progress arrives through the status hub
            _ = StatusHubClient.EnsureConnectedAsync();
            _ = StartRefreshAsync();
        }

        await ReloadClipsAsync(waitForRunningReload: true);
    }

    private async Task StartRefreshAsync()
    {
        try
        {
            (await HttpClient.PostAsync("Api/StartRefresh", null)).EnsureSuccessStatusCode();
        }
        catch (HttpRequestException)
        {
            _refreshStatus = new RefreshStatus(); // nothing is being indexed
            Snackbar.Add("The library could not be refreshed.", Severity.Error);
            await InvokeAsync(StateHasChanged);
        }
    }

    // The list and the calendar ask only once: without this they stay empty after a short network failure.
    private async Task ReloadAfterFailureAsync()
    {
        if (_reloadPending)
            return;

        _reloadPending = true;
        await Task.Delay(RefreshReloadInterval);
        _reloadPending = false;

        _ = StatusHubClient.EnsureConnectedAsync(); // has probably failed as well
        await ReloadClipsAsync(waitForRunningReload: true);
    }

    private async Task HandleRefreshStatusAsync(RefreshStatus status)
    {
        status ??= new RefreshStatus();

        var now = DateTime.UtcNow;
        var shouldReloadClips = false;

        if (status.IsRefreshing)
        {
            _seenActiveRefresh = true;
        }

        // The status sent on connect is idle: the page has just loaded its list by itself.
        if (status.IsRefreshing && status.Processed != _lastRefreshProcessed)
        {
            if (now - _lastClipsReloadUtc >= RefreshReloadInterval)
            {
                shouldReloadClips = true;
                _lastClipsReloadUtc = now;
            }

            _lastRefreshProcessed = status.Processed;
        }

        var wasRefreshing = _refreshStatus.IsRefreshing;
        _refreshStatus = status;
        _refreshUiRenderPending = true;

        if (status.IsRefreshing)
        {
            // Ensure periodic UI updates while indexing
            if (_refreshUiTimer != null && !_refreshUiTimer.Enabled)
            {
                _refreshUiTimer.Enabled = true;
            }
        }

        if (shouldReloadClips)
        {
            _ = ReloadClipsAsync();
        }

        // Without a running refresh this is the status sent on connect. An empty list is loaded again then: the
        // first indexing can have ended after it was loaded and before the hub was connected.
        if (!status.IsRefreshing && (_seenActiveRefresh || _listWasEmpty))
        {
            _seenActiveRefresh = false;
            // A reload that is still running may have read the list before the last batch was stored.
            _ = ReloadClipsAsync(waitForRunningReload: true);
        }

        if (!status.IsRefreshing)
        {
            // Stop throttling and force a final render to show the last values immediately
            if (_refreshUiTimer != null)
            {
                _refreshUiTimer.Enabled = false;
            }
            if (wasRefreshing)
                await InvokeAsync(StateHasChanged);
        }
    }

    private async void RefreshUiTimerTick(object _, ElapsedEventArgs __)
    {
        if (!_refreshUiRenderPending)
        {
            return;
        }

        _refreshUiRenderPending = false;
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Every change of the list goes through here: a refresh, a deleted event, another filter, a failed request.
    /// The open event stays open. It is replaced only when it is not in the list any more, and never while the
    /// library is being indexed.
    /// </summary>
    private async Task ReloadClipsAsync(bool waitForRunningReload = false)
    {
        if (!await _clipsReloadLock.WaitAsync(waitForRunningReload ? Timeout.Infinite : 0))
        {
            return;
        }

        try
        {
            _listWasEmpty = false;

            // Reload available dates
            await LoadAvailableDatesAsync();

            // Refresh the virtualized list to pick up new data
            if (_virtualizer != null)
            {
                _loadedClips.Clear();
                await _virtualizer.RefreshDataAsync();
            }

            await InvokeAsync(StateHasChanged);
        }
        catch
        {
            // Transient failures are ignored; subsequent updates will resync
        }
        finally
        {
            _clipsReloadLock.Release();
        }

        if (waitForRunningReload || _activeClip == null)
        {
            await InvokeAsync(KeepEventOpenAsync);
        }
    }
}
