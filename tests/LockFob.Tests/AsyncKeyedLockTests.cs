// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// These tests deliberately call LockAsync(key) without a token: an uncancellable wait takes a different
// path (nothing is armed) from a cancellable one, and passing TestContext's token would change that.
#pragma warning disable xUnit1051

using System.Collections.Concurrent;
using System.Reflection;

namespace LockFob.Tests;

public class AsyncKeyedLockTests
{
    private static readonly TimeSpan s_generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task SameKey_IsExclusive_DifferentKeys_Independent()
    {
        var l = new AsyncKeyedLock<string>();

        var a = l.LockAsync("a");
        Assert.True(a.IsCompletedSuccessfully);
        using var ra = await a;
        Assert.True(ra.IsAcquired);

        var a2 = l.LockAsync("a").AsTask();
        Assert.False(a2.IsCompleted);
        Assert.False(l.TryLock("a", out var failed));
        Assert.False(failed.IsAcquired);

        var b = l.LockAsync("b");
        Assert.True(b.IsCompletedSuccessfully);
        (await b).Dispose();

        ra.Dispose();
        Assert.True(await TestUtil.CompletesWithin(a2, s_generous));
        (await a2).Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task SameKey_FifoOrder()
    {
        var l = new AsyncKeyedLock<string>();
        var order = new List<int>();
        var holder = await l.LockAsync("k");

        var tasks = new List<Task>();
        for (int i = 0; i < 50; i++)
        {
            tasks.Add(AcquireAndRecord(i));
        }

        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(tasks), s_generous));
        Assert.Equal(Enumerable.Range(0, 50), order);
        Assert.Equal(0, l.Count);

        async Task AcquireAndRecord(int i)
        {
            var t = l.LockAsync("k");
            using (await t.ConfigureAwait(false))
            {
                order.Add(i);
            }
        }
    }

    [Fact]
    public async Task Count_IsZero_AfterAllReleased()
    {
        var l = new AsyncKeyedLock<int>();
        Assert.Equal(0, l.Count);

        var r1 = await l.LockAsync(1);
        var r2 = await l.LockAsync(2);
        var w1 = l.LockAsync(1).AsTask();
        Assert.Equal(2, l.Count);

        r1.Dispose();
        (await w1).Dispose();
        Assert.Equal(1, l.Count);
        r2.Dispose();
        Assert.Equal(0, l.Count);

        Assert.True(l.TryLock(3, out var r3));
        Assert.Equal(1, l.Count);
        r3.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task IsHeld_ReflectsState()
    {
        var l = new AsyncKeyedLock<string>();
        Assert.False(l.IsHeld("x"));
        Assert.Equal(0, l.Count);

        var r = await l.LockAsync("x");
        Assert.True(l.IsHeld("x"));
        Assert.False(l.IsHeld("y"));

        r.Dispose();
        Assert.False(l.IsHeld("x"));
        Assert.Throws<ArgumentNullException>(() => l.IsHeld(null!));
    }

    [Fact]
    public async Task K2_CustomComparer_CaseInsensitive()
    {
        var l = new AsyncKeyedLock<string>(StringComparer.OrdinalIgnoreCase);
        var holder = await l.LockAsync("a");

        Assert.True(l.IsHeld("A"));
        Assert.False(l.TryLock("A", out _));
        var upper = l.LockAsync("A").AsTask();
        Assert.False(upper.IsCompleted);
        Assert.Equal(1, l.Count);

        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(upper, TimeSpan.FromSeconds(1)));
        (await upper).Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task K2_ConstantHashComparer_Works()
    {
        var l = new AsyncKeyedLock<int>(new ConstantHashComparer());
        const int keys = 100;
        var inside = new int[keys];
        int violations = 0;

        var tasks = new List<Task>();
        for (int t = 0; t < 4; t++)
        {
            tasks.Add(Task.Run(async () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    for (int k = 0; k < keys; k++)
                    {
                        using (await l.LockAsync(k).ConfigureAwait(false))
                        {
                            if (Interlocked.Increment(ref inside[k]) != 1)
                            {
                                Interlocked.Increment(ref violations);
                            }

                            if ((i + k) % 7 == 0)
                            {
                                await Task.Yield();
                            }

                            Interlocked.Decrement(ref inside[k]);
                        }
                    }
                }
            }));
        }

        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(tasks), s_generous));
        await Task.WhenAll(tasks);
        Assert.Equal(0, violations);
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task K4_StaleDispose_DoesNotAffectRecreatedEntry()
    {
        var l = new AsyncKeyedLock<string>();
        var old = await l.LockAsync("k");
        var copy = old;
        old.Dispose();
        Assert.Equal(0, l.Count);

        var current = await l.LockAsync("k");
        old.Dispose();
        old.Dispose();
        copy.Dispose();

        Assert.True(l.IsHeld("k"));
        Assert.Equal(1, l.Count);
        Assert.False(l.TryLock("k", out _));

        current.Dispose();
        Assert.False(l.IsHeld("k"));
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task H4_StructKeys_Exclude()
    {
        var ints = new AsyncKeyedLock<int>();
        var ri = await ints.LockAsync(42);
        Assert.False(ints.TryLock(42, out _));
        var wi = ints.LockAsync(42).AsTask();
        Assert.False(wi.IsCompleted);
        ri.Dispose();
        Assert.True(await TestUtil.CompletesWithin(wi, s_generous));
        (await wi).Dispose();
        Assert.Equal(0, ints.Count);

        var points = new AsyncKeyedLock<Point>();
        var rp = await points.LockAsync(new Point(1, 2));
        Assert.False(points.TryLock(new Point(1, 2), out _));
        Assert.True(points.TryLock(new Point(2, 1), out var other));
        other.Dispose();
        var wp = points.LockAsync(new Point(1, 2)).AsTask();
        Assert.False(wp.IsCompleted);
        rp.Dispose();
        Assert.True(await TestUtil.CompletesWithin(wp, s_generous));
        (await wp).Dispose();
        Assert.Equal(0, points.Count);
    }

    [Fact]
    public void NullKey_Throws()
    {
        var l = new AsyncKeyedLock<string>();

        Assert.Throws<ArgumentNullException>(() => { _ = l.LockAsync(null!).AsTask(); });
        Assert.Throws<ArgumentNullException>(() => l.TryLock(null!, out _));
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task ComparerThrows_PropagatesAndLeavesNoEntry()
    {
        var l = new AsyncKeyedLock<string>(new ThrowingComparer());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await l.LockAsync("boom"));
        Assert.Throws<InvalidOperationException>(() => l.TryLock("boom", out _));
        Assert.Throws<InvalidOperationException>(() => l.IsHeld("boom"));
        Assert.Equal(0, l.Count);

        var r = await l.LockAsync("fine");
        Assert.True(l.IsHeld("fine"));
        Assert.Equal(1, l.Count);
        var w = l.LockAsync("fine").AsTask();
        Assert.False(w.IsCompleted);
        r.Dispose();
        Assert.True(await TestUtil.CompletesWithin(w, s_generous));
        (await w).Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task ComparerEqualsThrows_OnBucketCollision_PropagatesAndLeavesState()
    {
        var l = new AsyncKeyedLock<string>(new CollidingThrowingEqualsComparer());
        var fine = await l.LockAsync("fine");
        Assert.Equal(1, l.Count);

        // Every key hashes alike, so looking up "boom" must compare it with "fine", and Equals throws.
        Assert.Throws<InvalidOperationException>(() => { _ = l.LockAsync("boom").AsTask(); });
        Assert.Equal(1, l.Count);

        Assert.True(l.IsHeld("fine"));
        var w = l.LockAsync("fine").AsTask();
        Assert.False(w.IsCompleted);
        fine.Dispose();
        Assert.True(await TestUtil.CompletesWithin(w, s_generous));
        (await w).Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task ComparerThrowsDuringReleaseRemoval_Swallowed_RetiredEntryNotJoinable()
    {
        var comparer = new ArmedThrowingComparer();
        var l = new AsyncKeyedLock<string>(comparer);
        var r = await l.LockAsync("k");
        var original = PeekEntry(l, "k");
        Assert.NotNull(original);

        // The release retires the entry; removing it from the map calls the comparer, which throws. The
        // release path must swallow that (ruling R10) and leave the retired entry behind.
        comparer.ThrowOnNextCall = true;
        r.Dispose();
        Assert.False(comparer.ThrowOnNextCall);
        Assert.Equal(1, l.Count);
        Assert.Same(original, PeekEntry(l, "k"));
        Assert.True(original!.Retired);
        Assert.False(l.IsHeld("k"));

        // The next acquisition must not join the retired entry: it removes it and creates a fresh one.
        var t = l.LockAsync("k");
        Assert.True(t.IsCompletedSuccessfully);
        var again = await t;
        Assert.Equal(1, l.Count);
        var fresh = PeekEntry(l, "k");
        Assert.NotNull(fresh);
        Assert.NotSame(original, fresh);
        Assert.False(fresh!.Retired);
        Assert.True(l.IsHeld("k"));

        again.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task LockAsync_PreCanceled_ThrowsWithoutCreatingEntry()
    {
        var l = new AsyncKeyedLock<string>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var t = l.LockAsync("k", cts.Token);

        Assert.True(t.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await t);
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task LockAsync_CanceledWhileQueued_ExitsReference()
    {
        var l = new AsyncKeyedLock<string>();
        using var cts = new CancellationTokenSource();
        var holder = await l.LockAsync("k");
        var canceled = l.LockAsync("k", cts.Token).AsTask();
        var next = l.LockAsync("k").AsTask();

        cts.Cancel();
        var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(cts.Token, oce.CancellationToken);

        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(next, s_generous));
        (await next).Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task LockAsync_Cancellable_GrantedNormally()
    {
        var l = new AsyncKeyedLock<string>();
        using var cts = new CancellationTokenSource();
        var holder = await l.LockAsync("k", cts.Token);
        var waiter = l.LockAsync("k", cts.Token).AsTask();

        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        var r = await waiter;
        cts.Cancel();
        Assert.True(l.IsHeld("k"));
        r.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task K5_HotKeyRapidRelease_MakesProgress()
    {
        var l = new AsyncKeyedLock<string>();
        var tasks = new Task[8];
        for (int t = 0; t < tasks.Length; t++)
        {
            tasks[t] = Task.Run(async () =>
            {
                for (int i = 0; i < 50_000; i++)
                {
                    using (await l.LockAsync("hot").ConfigureAwait(false))
                    {
                    }
                }
            });
        }

        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(tasks), s_generous));
        await Task.WhenAll(tasks);
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task K1_Churn_ExclusionOracle()
    {
        var l = new AsyncKeyedLock<int>();
        const int keySpace = 64;
        var inside = new int[keySpace];
        int violations = 0;

        var tasks = new Task[8];
        for (int t = 0; t < tasks.Length; t++)
        {
            int seed = t;
            tasks[t] = Task.Run(async () =>
            {
                var rng = new Random(seed);
                for (int i = 0; i < 20_000; i++)
                {
                    int k = rng.Next(keySpace);
                    if ((i & 3) == 0)
                    {
                        if (!l.TryLock(k, out var tr))
                        {
                            continue;
                        }

                        using (tr)
                        {
                            Enter(k);
                        }

                        continue;
                    }

                    using (await l.LockAsync(k).ConfigureAwait(false))
                    {
                        Enter(k);
                    }
                }
            });
        }

        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(tasks), TimeSpan.FromSeconds(60)));
        await Task.WhenAll(tasks);
        Assert.Equal(0, violations);
        Assert.Equal(0, l.Count);

        void Enter(int k)
        {
            if (Interlocked.Increment(ref inside[k]) != 1)
            {
                Interlocked.Increment(ref violations);
            }

            Thread.SpinWait(20);
            Interlocked.Decrement(ref inside[k]);
        }
    }

    private record struct Point(int X, int Y);

    private sealed class ConstantHashComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x == y;

        public int GetHashCode(int obj) => 0;
    }

    /// <summary>Reads the map entry for <paramref name="key"/> (white-box; the map is private).</summary>
    private static AsyncKeyedLock<string>.Entry? PeekEntry(AsyncKeyedLock<string> l, string key)
    {
        var field = typeof(AsyncKeyedLock<string>).GetField("_map", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var map = (ConcurrentDictionary<string, AsyncKeyedLock<string>.Entry>)field.GetValue(l)!;
        return map.TryGetValue(key, out var entry) ? entry : null;
    }

    private sealed class CollidingThrowingEqualsComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y)
        {
            if (x == "boom" || y == "boom")
            {
                throw new InvalidOperationException("Equals boom");
            }

            return string.Equals(x, y, StringComparison.Ordinal);
        }

        public int GetHashCode(string obj) => 0;
    }

    /// <summary>Ordinal comparer that throws from the first call (of either method) after being armed.</summary>
    private sealed class ArmedThrowingComparer : IEqualityComparer<string>
    {
        private int _throwOnNextCall;

        public bool ThrowOnNextCall
        {
            get => Volatile.Read(ref _throwOnNextCall) != 0;
            set => Volatile.Write(ref _throwOnNextCall, value ? 1 : 0);
        }

        public bool Equals(string? x, string? y)
        {
            ThrowIfArmed();
            return string.Equals(x, y, StringComparison.Ordinal);
        }

        public int GetHashCode(string obj)
        {
            ThrowIfArmed();
            return StringComparer.Ordinal.GetHashCode(obj);
        }

        private void ThrowIfArmed()
        {
            if (Interlocked.Exchange(ref _throwOnNextCall, 0) != 0)
            {
                throw new InvalidOperationException("armed comparer");
            }
        }
    }

    private sealed class ThrowingComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y)
        {
            if (x == "boom" || y == "boom")
            {
                throw new InvalidOperationException("Equals boom");
            }

            return string.Equals(x, y, StringComparison.Ordinal);
        }

        public int GetHashCode(string obj) =>
            obj == "boom" ? throw new InvalidOperationException("GetHashCode boom") : StringComparer.Ordinal.GetHashCode(obj);
    }
}
