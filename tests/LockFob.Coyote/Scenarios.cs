// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Time.Testing;

namespace LockFob.Coyote;

internal static class Scenarios
{
    public static async Task MutexForkJoin()
    {
        var gate = new AsyncLock(new FakeTimeProvider());
        int inside = 0, total = 0;
        var tasks = new Task[3];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                using var h = await gate.LockAsync();
                if (++inside != 1) throw new InvalidOperationException("overlap");
                await Task.Yield();
                total++;
                inside--;
            });
        }
        await Task.WhenAll(tasks);
        if (total != tasks.Length || gate.IsHeld) throw new InvalidOperationException("lost work or still held");
    }

    public static async Task BrokenMutexForkJoin()
    {
        // Test double: the "lock" is skipped for one worker, so overlap must be reachable.
        var gate = new AsyncLock(new FakeTimeProvider());
        int inside = 0;
        var tasks = new Task[3];
        for (int i = 0; i < tasks.Length; i++)
        {
            bool skip = i == 0;
            tasks[i] = Task.Run(async () =>
            {
                AsyncLock.Releaser h = default;
                if (!skip) h = await gate.LockAsync();
                try
                {
                    if (++inside != 1) throw new InvalidOperationException("overlap");
                    await Task.Yield();
                    inside--;
                }
                finally { h.Dispose(); }
            });
        }
        await Task.WhenAll(tasks);
    }

    public static async Task KeyedCancelVsGrant()
    {
        var keyed = new AsyncKeyedLock<string>(null, new FakeTimeProvider());
        var holder = await keyed.LockAsync("k");
        using var cts = new CancellationTokenSource();
        var waiter = Task.Run(async () =>
        {
            try
            {
                using var h = await keyed.LockAsync("k", cts.Token);
                return true;
            }
            catch (OperationCanceledException) { return false; }
        });
        var canceller = Task.Run(() => cts.Cancel());
        var releaser = Task.Run(() => holder.Dispose());
        await Task.WhenAll(new[] { canceller, releaser });
        await waiter;
        if (keyed.Count != 0 || keyed.IsHeld("k")) throw new InvalidOperationException("leaked entry");
        using var again = await keyed.LockAsync("k"); // must be acquirable
    }

    /// <summary>
    /// Timer path: a timed waiter races a release and a (fake) clock advance. FakeTimeProvider runs timer
    /// callbacks synchronously inside Advance, i.e. on a Coyote-controlled task.
    /// </summary>
    public static async Task Timeout_VsGrant()
    {
        var time = new FakeTimeProvider();
        var gate = new AsyncLock(time);
        var holder = await gate.LockAsync();
        var waiter = Task.Run(async () =>
        {
            using var h = await gate.TryLockAsync(TimeSpan.FromSeconds(1));
            return h.IsAcquired;
        });
        var releaser = Task.Run(() => holder.Dispose());
        var clock = Task.Run(() => time.Advance(TimeSpan.FromSeconds(2)));
        await Task.WhenAll(new[] { releaser, clock });
        await waiter;
        if (gate.IsHeld) throw new InvalidOperationException("still held");
        using var again = await gate.LockAsync();
    }
}
