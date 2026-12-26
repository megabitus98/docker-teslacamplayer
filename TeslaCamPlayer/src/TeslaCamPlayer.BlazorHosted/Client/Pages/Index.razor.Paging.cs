using System;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.JSInterop;
using MudBlazor;
using System.Timers;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using System.Collections.Generic;

namespace TeslaCamPlayer.BlazorHosted.Client.Pages;

public partial class Index
{
    // 72px thumbnail + 5px padding x2 + 3px transparent border x2 (the hover-highlight gap)
    private const int EventItemHeight = 88;

    private int _totalClipCount;
    private bool _listWasEmpty; // for any of the requests since the last reload
    private bool _isInitialLoading = true;
    private bool _hasShownRows;

    // Null until it is loaded: then no day is disabled yet
    private HashSet<DateTime> _eventDates;
    private DateTime _lastMonthTurnUtc;
    private bool _calendarBehindList;

    private ElementReference _eventsList;

    private async ValueTask<ItemsProviderResult<Clip>> LoadClipsAsync(ItemsProviderRequest request)
    {
        try
        {
            if (_loadedClips.Count > 0)
            {
                // Dragging the scrollbar passes hundreds of rows. Only those where it stops are worth a
                // request; the others are cancelled in the meantime.
                await Task.Delay(80, request.CancellationToken);
            }

            var response = await LoadPageAsync(request.StartIndex, request.Count, request.CancellationToken);
            _totalClipCount = response.TotalCount;

            // Resync _activeClip to the new instance if it appears in this batch,
            // so that reference-equality code (scroll, navigation) stays correct after a refresh.
            if (_activeClip != null)
            {
                var refreshed = Array.Find(response.Items, c => c.DirectoryPath == _activeClip.DirectoryPath);
                if (refreshed != null)
                    _activeClip = refreshed;
            }

            if (_calendarBehindList)
            {
                _calendarBehindList = false;
                EventListScrolled();
            }

            if (!_hasShownRows && request.Count > 0)
            {
                _hasShownRows = true;
                _ = ShowActiveRowAsync();
            }

            return new ItemsProviderResult<Clip>(response.Items, response.TotalCount);
        }
        catch (OperationCanceledException)
        {
            return new ItemsProviderResult<Clip>(Array.Empty<Clip>(), _totalClipCount);
        }
        catch
        {
            _ = ReloadAfterFailureAsync();
            return new ItemsProviderResult<Clip>(Array.Empty<Clip>(), _totalClipCount);
        }
    }

    private async Task<ClipPagedResponse> LoadPageAsync(
        int skip,
        int take,
        CancellationToken cancellationToken = default,
        DateTime? fromDate = null)
    {
        if (!_eventFilter.SelectedKinds().Any())
            return new ClipPagedResponse(); // nothing is ticked, and a request without kinds means all of them

        var url = $"Api/GetClipsPaged?skip={skip}&take={take}{FilterQuery()}";
        if (fromDate.HasValue)
        {
            url += $"&fromDate={fromDate:O}";
        }

        var response = await HttpClient.GetFromNewtonsoftJsonAsync<ClipPagedResponse>(url, cancellationToken) ?? new ClipPagedResponse();

        // Row numbers of the whole list, for the scroll position and Previous/Next
        for (var i = 0; i < response.Items.Length && fromDate == null; i++)
        {
            _loadedClips[skip + i] = response.Items[i];
        }

        if (fromDate == null)
            _listWasEmpty |= response.TotalCount == 0;

        return response;
    }

    private int? LoadedIndexOf(Clip clip)
    {
        foreach (var (index, loaded) in _loadedClips)
        {
            if (loaded.DirectoryPath == clip.DirectoryPath)
                return index;
        }

        return null;
    }

    /// <summary>The row with this number, from the server when it is not loaded. Null when the list has none.</summary>
    private async Task<Clip> GetRowAsync(int index)
    {
        if (index >= 0 && !_loadedClips.ContainsKey(index))
            await LoadPageAsync(index, 1);

        return _loadedClips.GetValueOrDefault(index);
    }

    /// <summary>"&amp;kinds=..." for each ticked box, or nothing when all of them are ticked.</summary>
    private string FilterQuery()
    {
        var kinds = _eventFilter.SelectedKinds().ToArray();
        return kinds.Length == Enum.GetValues<EventKind>().Length ? "" : string.Concat(kinds.Select(kind => $"&kinds={kind}"));
    }

    private async Task InitializeClipsAsync()
    {
        // Shows the list, which loads itself, and the calendar. The dates only say which days to disable.
        _isInitialLoading = false;
        StateHasChanged();

        await Task.Yield(); // opening an event needs the rendered page
        _ = KeepEventOpenAsync(); // may ask the user something, or take minutes for an encrypted event
        await LoadAvailableDatesAsync();
        StateHasChanged();
    }

    private async Task LoadAvailableDatesAsync()
    {
        try
        {
            var dates = _eventFilter.SelectedKinds().Any()
                ? await HttpClient.GetFromNewtonsoftJsonAsync<DateTime[]>("Api/GetAvailableDates?" + FilterQuery().TrimStart('&'))
                : null;
            _eventDates = dates?.ToHashSet() ?? new HashSet<DateTime>();
        }
        catch
        {
            _ = ReloadAfterFailureAsync(); // until then the days stay as they were known
        }
    }

    /// <summary>The day an event is listed under. The list goes by its last minute, which can be after midnight.</summary>
    private static DateTime CalendarDay(Clip clip)
        => clip.Segments[^1].StartDate.Date;

    private bool IsDateDisabledFunc(DateTime date)
        => _eventDates?.Contains(date) == false;

    private class ScrollToOptions
    {
        public int? Left { get; set; }

        public int? Top { get; set; }

        public string Behavior { get; set; }
    }

    private async Task DatePicked(DateTime? pickedDate)
    {
        if (!pickedDate.HasValue || _ignoreDatePicked == pickedDate)
            return;

        try
        {
            // The row of the newest event that is not after this day
            var index = await HttpClient.GetFromNewtonsoftJsonAsync<int>($"Api/GetClipIndexByDate?date={pickedDate.Value:yyyy-MM-dd}{FilterQuery()}");
            if (await GetRowAsync(index) is { } clip && CalendarDay(clip) == pickedDate)
                await OpenAndShowAsync(clip);
        }
        catch (HttpRequestException)
        {
            // Server not reachable: stay on the current event
        }
    }

    // On a phone the list is loaded when the menu is opened for the first time, and could not scroll before.
    private async Task ShowActiveRowAsync()
    {
        await Task.Delay(100); // until the rows are drawn
        try
        {
            await ScrollListToActiveClip();
        }
        catch (HttpRequestException)
        {
            // Server not reachable: the list stays at its beginning
        }
    }

    private async Task ScrollListToActiveClip()
    {
        if (_activeClip == null || await FindActiveIndexAsync() is not { } index)
            return;

        var listBoundingRect = await _eventsList.MudGetBoundingClientRectAsync();
        var top = (int)(index * EventItemHeight - listBoundingRect.Height / 2 + EventItemHeight / 2);

        await JsRuntime.InvokeVoidAsync("HTMLElement.prototype.scrollTo.call", _eventsList, new ScrollToOptions
        {
            Behavior = "smooth",
            Top = top
        });
    }

    private void EventListScrolled()
    {
        if (!_scrollDebounceTimer.Enabled)
            _scrollDebounceTimer.Enabled = true;
    }

    private async void ScrollDebounceTimerTick(object _, ElapsedEventArgs __)
    {
        try
        {
            var scrollTop = await JsRuntime.InvokeAsync<double>("getProperty", _eventsList, "scrollTop");
            var listBoundingRect = await _eventsList.MudGetBoundingClientRectAsync();
            var centerScrollPosition = scrollTop + listBoundingRect.Height / 2;
            var itemIndex = (int)(centerScrollPosition / EventItemHeight);

            // Try to find the clip at this index from loaded clips
            if (_loadedClips.TryGetValue(Math.Min(_totalClipCount - 1, itemIndex), out var atClip))
            {
                _ignoreDatePicked = CalendarDay(atClip);
                await _datePicker.GoToDate(CalendarDay(atClip));
            }
            else
            {
                _calendarBehindList = true; // until these rows are loaded
            }
        }
        catch
        {
            // Ignore errors during debounce
        }
        finally
        {
            _scrollDebounceTimer.Enabled = false;
        }
    }

    private Task DatePickerOnMouseWheel(WheelEventArgs e)
    {
        if (e.DeltaY == 0 && e.DeltaX == 0 || !_datePicker.PickerMonth.HasValue)
            return Task.CompletedTask;

        // A mouse sends one event per notch, but a trackpad dozens for a single flick
        if (DateTime.UtcNow - _lastMonthTurnUtc < TimeSpan.FromMilliseconds(200))
            return Task.CompletedTask;

        var goToNextMonth = e.DeltaY + e.DeltaX * -1 < 0;
        var targetDate = _datePicker.PickerMonth.Value.AddMonths(goToNextMonth ? 1 : -1);
        var endOfMonth = targetDate.AddMonths(1);

        // Check if there are dates in the target month range using available dates
        var hasClipsInOrAfterTargetMonth = _eventDates?.Any(d => d >= targetDate) != false;
        var hasClipsInOrBeforeTargetMonth = _eventDates?.Any(d => d <= endOfMonth) != false;

        if (goToNextMonth && !hasClipsInOrAfterTargetMonth)
            return Task.CompletedTask;

        if (!goToNextMonth && !hasClipsInOrBeforeTargetMonth)
            return Task.CompletedTask;

        _lastMonthTurnUtc = DateTime.UtcNow;
        _datePicker.PickerMonth = targetDate; // GoToDate would also pick the 1st
        return Task.CompletedTask;
    }
}
