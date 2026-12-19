namespace Badlook.Sync.Tests;

public sealed class BackgroundSyncWorkerTests
{
    private static readonly MailSyncResult Ok = new([], 0, false, 0);

    [Fact]
    public async Task SyncNow_RunsSyncAndRaisesEvents()
    {
        var events = new List<string>();
        await using var worker = new BackgroundSyncWorker(_ => Task.FromResult(Ok), interval: null);
        worker.SyncStarted += () => events.Add("started");
        worker.SyncCompleted += (result, error) => events.Add(result == Ok && error == null ? "completed" : "wrong");

        var result = await worker.SyncNowAsync();

        Assert.Same(Ok, result);
        Assert.Equal(["started", "completed"], events);
    }

    [Fact]
    public async Task ConcurrentRequests_NeverOverlap()
    {
        var running = 0;
        var maxRunning = 0;
        var runs = 0;
        await using var worker = new BackgroundSyncWorker(async _ =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxRunning, now);
            await Task.Delay(30);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref runs);
            return Ok;
        }, interval: null);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => worker.SyncNowAsync()));

        Assert.Equal(1, maxRunning);
        Assert.Equal(4, runs);
    }

    [Fact]
    public async Task Interval_SyncsRepeatedlyUntilDisposed()
    {
        var runs = 0;
        var worker = new BackgroundSyncWorker(_ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(Ok);
        }, TimeSpan.FromMilliseconds(40));

        worker.Start(syncNow: true);
        await WaitUntilAsync(() => Volatile.Read(ref runs) >= 3);
        await worker.DisposeAsync();

        var afterStop = Volatile.Read(ref runs);
        await Task.Delay(150);

        Assert.Equal(afterStop, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task FailingSync_IsReportedAndLoopKeepsGoing()
    {
        var runs = 0;
        Exception? reported = null;
        await using var worker = new BackgroundSyncWorker(_ =>
        {
            if (Interlocked.Increment(ref runs) == 1)
                throw new IOException("Network unreachable");

            return Task.FromResult(Ok);
        }, TimeSpan.FromMilliseconds(40));
        worker.SyncCompleted += (_, error) => reported ??= error;

        worker.Start(syncNow: true);
        await WaitUntilAsync(() => Volatile.Read(ref runs) >= 2);

        Assert.IsType<IOException>(reported);
    }

    [Fact]
    public async Task ChangeInterval_TurnsAutomaticSyncOn()
    {
        var runs = 0;
        await using var worker = new BackgroundSyncWorker(_ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(Ok);
        }, interval: null);

        worker.Start(syncNow: false);
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref runs));

        worker.ChangeInterval(TimeSpan.FromMilliseconds(40));
        await WaitUntilAsync(() => Volatile.Read(ref runs) >= 2);
    }

    [Fact]
    public async Task ChangeInterval_ToNull_StopsAutomaticSyncButNotRequests()
    {
        var runs = 0;
        await using var worker = new BackgroundSyncWorker(_ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(Ok);
        }, TimeSpan.FromMilliseconds(40));

        worker.Start(syncNow: false);
        await WaitUntilAsync(() => Volatile.Read(ref runs) >= 2);

        worker.ChangeInterval(null);
        await Task.Delay(50);
        var afterChange = Volatile.Read(ref runs);
        await Task.Delay(200);
        Assert.Equal(afterChange, Volatile.Read(ref runs));

        await worker.SyncNowAsync();
        Assert.Equal(afterChange + 1, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task ChangeInterval_DoesNotInterruptARunningSync()
    {
        var release = new TaskCompletionSource();
        var cancelled = false;
        await using var worker = new BackgroundSyncWorker(async cancellationToken =>
        {
            await release.Task;
            cancelled = cancellationToken.IsCancellationRequested;
            return Ok;
        }, TimeSpan.FromMinutes(5));

        var sync = worker.SyncNowAsync();
        worker.ChangeInterval(TimeSpan.FromMinutes(1));
        release.SetResult();

        Assert.Same(Ok, await sync);
        Assert.False(cancelled);
    }

    [Fact]
    public async Task ChangeInterval_RejectsNonPositiveIntervals()
    {
        await using var worker = new BackgroundSyncWorker(_ => Task.FromResult(Ok), interval: null);

        Assert.Throws<ArgumentOutOfRangeException>(() => worker.ChangeInterval(TimeSpan.Zero));
    }

    [Fact]
    public async Task OnlyARequestThatAsksRetriesPausedChanges()
    {
        var asked = new List<bool>();
        await using var worker = new BackgroundSyncWorker((_, _, retryPaused) =>
        {
            asked.Add(retryPaused);
            return Task.FromResult(Ok);
        }, interval: null);

        await worker.SyncNowAsync();
        await worker.SyncNowAsync(retryPaused: true);

        Assert.Equal([false, true], asked);
    }

    [Fact]
    public async Task ACancellationFromElsewhere_IsReportedAndSyncingGoesOn()
    {
        var runs = 0;
        Exception? reported = null;
        var worker = new BackgroundSyncWorker(_ =>
        {
            if (Interlocked.Increment(ref runs) == 1)
                throw new TaskCanceledException("A timeout, not a stop");
            return Task.FromResult(Ok);
        }, TimeSpan.FromMilliseconds(40));
        worker.SyncCompleted += (_, error) => reported ??= error;

        worker.Start(syncNow: true);
        await WaitUntilAsync(() => Volatile.Read(ref runs) >= 2);
        await worker.DisposeAsync();

        Assert.IsType<TaskCanceledException>(reported);
    }

    [Fact]
    public async Task Dispose_WaitsForARequestedSync()
    {
        var started = new TaskCompletionSource();
        var finished = false;
        var worker = new BackgroundSyncWorker(async token =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                await Task.Delay(50, CancellationToken.None);
                finished = true;
            }
            return Ok;
        }, interval: null);

        var request = worker.SyncNowAsync();
        await started.Task;
        await worker.DisposeAsync();

        Assert.True(finished);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the worker");
            await Task.Delay(10);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
