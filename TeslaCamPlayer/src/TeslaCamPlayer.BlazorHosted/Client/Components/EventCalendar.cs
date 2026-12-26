using System;
using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

/// <summary>MudBlazor's calendar reports a click on a day only when it is another day than before.</summary>
public class EventCalendar : MudDatePicker
{
    [Parameter]
    public EventCallback<DateTime> DayClicked { get; set; }

    protected override async void OnDayClicked(DateTime dateTime)
    {
        base.OnDayClicked(dateTime);
        await DayClicked.InvokeAsync(dateTime);
    }
}
