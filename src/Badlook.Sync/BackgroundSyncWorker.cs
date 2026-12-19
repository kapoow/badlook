namespace Badlook.Sync;

/// <summary>
/// Runs mail sync on an interval while the app is open, and on request.
/// Only one sync runs at a time: a request made during a sync waits for it and then
/// runs a fresh one, so changes made meanwhile are not missed.
/// </summary>
public sealed class BackgroundSyncWorker : IAsyncDisposable
{
    private readonly Func<CancellationToken, bool, bool, Task<MailSyncResult>> _sync;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _intervalLock = new();
    private TimeSpan? _interval;
    private CancellationTokenSource? _currentWait;
    private Task? _loop;

    /// <param name="interval">Time between automatic syncs, or null to only sync on request.</param>
    public BackgroundSyncWorker(MailSyncService syncService, TimeSpan? interval)
        : this(syncService.SyncAllAccountsAsync, interval)
    {
    }

    public BackgroundSyncWorker(Func<CancellationToken, Task<MailSyncResult>> sync, TimeSpan? interval)
        : this((token, _, _) => sync(token), interval)
    {
    }

    /// <param name="sync">Takes the stop token, whether to include older mail, and whether to retry paused changes.</param>
    internal BackgroundSyncWorker(Func<CancellationToken, bool, bool, Task<MailSyncResult>> sync, TimeSpan? interval)
    {
        ValidateInterval(interval);

        _sync = sync;
        _interval = interval;
    }

    /// <summary>
    /// Raised on a thread-pool thread when a sync starts.
    /// </summary>
    public event Action? SyncStarted;

    /// <summary>
    /// Raised on a thread-pool thread after every sync, automatic or requested.
    /// An exception escaping the sync itself is reported as a failure for no specific account.
    /// </summary>
    public event Action<MailSyncResult?, Exception?>? SyncCompleted;

    public bool IsSyncing => _syncLock.CurrentCount == 0;

    /// <summary>
    /// Starts the automatic loop. With <paramref name="syncNow"/> the first sync runs immediately.
    /// </summary>
    public void Start(bool syncNow)
    {
        if (_loop != null)
            throw new InvalidOperationException("Already started.");

        _loop = Task.Run(() => RunLoopAsync(syncNow, _stopping.Token));
    }

    /// <summary>
    /// Syncs now. If a sync is already running, waits for it and then syncs again.
    /// </summary>
    /// <param name="retryPaused">Also retry changes paused after repeated failures: only when the user asked
    /// for a sync, not for a refresh after sending or an account change.</param>
    public Task<MailSyncResult?> SyncNowAsync(bool includeHistory = false, bool retryPaused = false)
    {
        return RunSyncAsync(_stopping.Token, includeHistory, retryPaused);
    }

    /// <summary>
    /// Changes the time between automatic syncs (null: only on request). The wait for the next
    /// sync starts over with the new interval; a sync already running is not interrupted.
    /// </summary>
    public void ChangeInterval(TimeSpan? interval)
    {
        ValidateInterval(interval);

        lock (_intervalLock)
        {
            _interval = interval;
            _currentWait?.Cancel();
        }
    }

    private async Task RunLoopAsync(bool syncNow, CancellationToken cancellationToken)
    {
        try
        {
            if (syncNow)
            {
                await RunSyncAsync(cancellationToken);
            }

            while (true)
            {
                if (await WaitForIntervalAsync(cancellationToken))
                {
                    await RunSyncAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Waits one interval (forever when automatic sync is off). Returns false when the interval
    /// was changed meanwhile, so the caller starts a fresh wait instead of syncing.
    /// </summary>
    private async Task<bool> WaitForIntervalAsync(CancellationToken cancellationToken)
    {
        var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TimeSpan? interval;
        lock (_intervalLock)
        {
            interval = _interval;
            _currentWait = wait;
        }

        try
        {
            await Task.Delay(interval ?? Timeout.InfiniteTimeSpan, wait.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            lock (_intervalLock)
            {
                _currentWait = null;
            }

            wait.Dispose();
        }
    }

    private async Task<MailSyncResult?> RunSyncAsync(CancellationToken cancellationToken, bool includeHistory = false, bool retryPaused = false)
    {
        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            SyncStarted?.Invoke();

            MailSyncResult? result = null;
            Exception? error = null;
            try
            {
                result = await _sync(cancellationToken, includeHistory, retryPaused);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Including a cancellation from elsewhere (e.g. a timeout): only stopping the worker ends the loop
                Console.WriteLine($"Sync error: {ex.GetType().Name}");
                error = ex;
            }

            SyncCompleted?.Invoke(result, error);
            return result;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        if (_loop != null)
        {
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        // A requested sync isn't part of the loop: wait for it to see the stop too
        await _syncLock.WaitAsync();
        _syncLock.Release();
        _stopping.Dispose();
    }

    private static void ValidateInterval(TimeSpan? interval)
    {
        if (interval is { } value && value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), "Interval must be positive.");
    }
}
