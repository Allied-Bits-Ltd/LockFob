// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;

namespace LockFob.Tests;

internal static class TestUtil
{
    /// <summary>
    /// Returns true if <paramref name="task"/> completes (in any state) within <paramref name="timeout"/>.
    /// Built on <see cref="Task.WhenAny(Task[])"/> because <c>Task.WaitAsync</c> is absent on net481.
    /// </summary>
    internal static async Task<bool> CompletesWithin(Task task, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource();
        var delay = Task.Delay(timeout, cts.Token);
        var winner = await Task.WhenAny(task, delay).ConfigureAwait(false);
        cts.Cancel();
        return winner == task;
    }

    /// <summary>
    /// Polls <paramref name="condition"/> until it holds or <paramref name="timeout"/> elapses; returns whether it held.
    /// </summary>
    internal static async Task<bool> BecomesTrueWithin(Func<bool> condition, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > timeout)
            {
                return false;
            }

            await Task.Delay(1).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Reads the map entry for <paramref name="key"/> of a keyed lock (white-box: the map is private).
    /// </summary>
    internal static AsyncKeyedLock<TKey>.Entry? PeekEntry<TKey>(AsyncKeyedLock<TKey> l, TKey key)
        where TKey : notnull
    {
        var field = typeof(AsyncKeyedLock<TKey>).GetField("_map", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var map = (ConcurrentDictionary<TKey, AsyncKeyedLock<TKey>.Entry>)field.GetValue(l)!;
        return map.TryGetValue(key, out var entry) ? entry : null;
    }
}
