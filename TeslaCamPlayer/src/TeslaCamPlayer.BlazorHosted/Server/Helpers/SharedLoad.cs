namespace TeslaCamPlayer.BlazorHosted.Server.Helpers;

/// <summary>
/// Keeps the result of an expensive load in memory and shares one running load between all concurrent
/// callers. <see cref="Invalidate"/> drops the load itself, so one that is still running can never put
/// outdated data back. A failed load is not kept: the next caller tries again.
/// </summary>
internal sealed class SharedLoad<T>
{
    private readonly object _gate = new();
    private readonly Func<Task<T>> _load;
    private Task<T> _current;

    public SharedLoad(Func<Task<T>> load) => _load = load;

    public Task<T> GetAsync()
    {
        lock (_gate)
        {
            if (_current == null || _current.IsFaulted)
                _current = Task.Run(_load);

            return _current;
        }
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _current = null;
        }
    }
}
