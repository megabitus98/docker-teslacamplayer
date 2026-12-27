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

    /// <summary>
    /// Changes what is in memory instead of loading it again. A load that is still running goes on, and is changed when
    /// it is done: it may have read the old state or the new one, so the change has to fit both.
    /// </summary>
    public void Change(Func<T, T> change)
    {
        lock (_gate)
        {
            if (_current != null)
                _current = ChangeAsync(_current);
        }

        async Task<T> ChangeAsync(Task<T> load) => change(await load);
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _current = null;
        }
    }
}
