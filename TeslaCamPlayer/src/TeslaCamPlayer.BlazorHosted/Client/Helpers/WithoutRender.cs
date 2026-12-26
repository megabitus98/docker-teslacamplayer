using Microsoft.AspNetCore.Components;

namespace TeslaCamPlayer.BlazorHosted.Client.Helpers;

/// <summary>
/// Blazor renders a component again after each of its event handlers. Handlers wrapped in this are called
/// without it: for events that arrive many times a second and change nothing on the page by themselves.
/// </summary>
public sealed class WithoutRender : IHandleEvent
{
    private static readonly WithoutRender Receiver = new();

    public static EventCallback Handle(Action handler)
        => new(Receiver, handler);

    public static EventCallback<T> Handle<T>(Func<T, Task> handler)
        => new(Receiver, handler);

    Task IHandleEvent.HandleEventAsync(EventCallbackWorkItem item, object arg)
        => item.InvokeAsync(arg);
}
