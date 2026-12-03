// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// Waits here are deliberately uncancellable (nothing armed) unless a test passes a token.
#pragma warning disable xUnit1051

using System.Reflection;

namespace LockFob.Tests;

public class StateDumpTests
{
    [Fact]
    public async Task AsyncLock_Describe_FreeHeldAndQueued()
    {
        var l = new AsyncLock();
        var free = l.Describe();
        Assert.Contains("holder=- queued=0", free.Text);
        Assert.False(free.HasGrantableWaiter);

        Assert.True(l.TryLock(out var r));
        var w1 = l.LockAsync();
        var w2 = l.LockAsync();
        var held = l.Describe();
        Assert.Contains("holder=#1 queued=2", held.Text);
        Assert.False(held.HasGrantableWaiter);

        r.Dispose();
        var handedOff = l.Describe();
        Assert.Contains("holder=#2 queued=1", handedOff.Text);
        Assert.False(handedOff.HasGrantableWaiter);

        (await w1).Dispose();
        (await w2).Dispose();
        Assert.Contains("holder=- queued=0", l.Describe().Text);
    }

    [Fact]
    public async Task AsyncKeyedLock_Describe_ListsEntriesWithoutCallingKeyMembers()
    {
        var l = new AsyncKeyedLock<ThrowingKey>(new IdentityComparer());
        var k = new ThrowingKey();
        Assert.Contains("Count=0", l.Describe().Text);

        Assert.True(l.TryLock(k, out var r));
        var waiting = l.LockAsync(k);
        var d = l.Describe();
        Assert.Contains("Count=1", d.Text);
        Assert.Contains("holder=#1 queued=1 refs=2", d.Text);
        Assert.False(d.HasGrantableWaiter);

        r.Dispose();
        (await waiting).Dispose();
        var after = l.Describe();
        Assert.Contains("Count=0", after.Text);
        Assert.False(after.HasGrantableWaiter);
    }

    [Fact]
    public async Task AsyncReaderWriterLock_Describe_HoldersQueueModesAndPendingUpgrade()
    {
        var l = new AsyncReaderWriterLock();
        Assert.True(l.TryReadLock(out var read));
        Assert.True(l.TryUpgradeableReadLock(out var upgradeable));
        var upgrade = upgradeable.UpgradeAsync();
        var queuedWrite = l.WriteLockAsync();
        var queuedRead = l.ReadLockAsync();

        var d = l.Describe();
        Assert.Contains("writer=- upgradeable=#2 pendingUpgrade=yes readers=1 [#1] queued=2 [W R]", d.Text);
        Assert.False(d.HasGrantableWaiter);

        read.Dispose();
        var upgraded = await upgrade;
        var d2 = l.Describe();
        Assert.Contains("writer=#3(upgraded) upgradeable=#2 pendingUpgrade=no readers=0 [] queued=2 [W R]", d2.Text);
        Assert.False(d2.HasGrantableWaiter);

        upgraded.Dispose();
        upgradeable.Dispose();
        (await queuedWrite).Dispose();
        (await queuedRead).Dispose();
        var quiet = l.Describe();
        Assert.Contains("writer=- upgradeable=- pendingUpgrade=no readers=0 [] queued=0 []", quiet.Text);
        Assert.False(quiet.HasGrantableWaiter);
    }

    [Fact]
    public async Task ReentrantAsyncLock_Describe_ShowsScopeChainAndFlags()
    {
        var l = new ReentrantAsyncLock();
        Assert.Contains("depth=0 root queued=0 (leaf)", l.Describe().Text);

        Assert.True(l.TryLock(out var outer));
        Assert.True(outer.TryLockNested(out var inner));
        var queuedChild = outer.LockNestedAsync();
        var queuedRoot = l.LockAsync();
        outer.Dispose(); // deferred: lent to inner, waiters queued

        var d = l.Describe();
        Assert.Contains("depth=0 root queued=1 (lent)", d.Text);
        Assert.Contains("queued=1 (lent) release-requested", d.Text);
        Assert.Contains("depth=2 scope", d.Text);
        Assert.False(d.HasGrantableWaiter);

        inner.Dispose();
        (await queuedChild).Dispose();
        (await queuedRoot).Dispose();
        var quiet = l.Describe();
        Assert.Contains("depth=0 root queued=0 (leaf)", quiet.Text);
        Assert.DoesNotContain("depth=1", quiet.Text);
        Assert.False(quiet.HasGrantableWaiter);
    }

    [Fact]
    public async Task AsyncKeyedLock_Describe_FlagsFreeEntryWithWaiters()
    {
        // White-box: corrupt the entry so it looks free while a waiter is queued, the state the stress watchdog
        // treats as a real (non-environmental) stall.
        var l = new AsyncKeyedLock<int>();
        Assert.True(l.TryLock(1, out var r));
        var waiting = l.LockAsync(1);
        var entry = TestUtil.PeekEntry(l, 1)!;
        ulong token;
        lock (entry.State.Sync)
        {
            token = entry.State.HolderToken;
            entry.State.HolderToken = 0;
        }

        var d = l.Describe();
        Assert.True(d.HasGrantableWaiter);
        Assert.Contains("GRANTABLE-WAITER-NOT-GRANTED", d.Text);

        lock (entry.State.Sync)
        {
            entry.State.HolderToken = token;
        }

        r.Dispose();
        (await waiting).Dispose();
        Assert.False(l.Describe().HasGrantableWaiter);
    }

    [Fact]
    public async Task AsyncReaderWriterLock_Describe_FlagsCompatibleHeadNotGranted()
    {
        // White-box: clear the writer token while a writer is queued; the head is now compatible but ungranted.
        var l = new AsyncReaderWriterLock();
        Assert.True(l.TryWriteLock(out var w));
        var queued = l.WriteLockAsync();
        var field = typeof(AsyncReaderWriterLock).GetField("_writeToken", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object token = field.GetValue(l)!;
        field.SetValue(l, 0UL);

        var d = l.Describe();
        Assert.True(d.HasGrantableWaiter);
        Assert.Contains("GRANTABLE-WAITER-NOT-GRANTED", d.Text);

        field.SetValue(l, token);
        Assert.False(l.Describe().HasGrantableWaiter);
        w.Dispose();
        (await queued).Dispose();
        Assert.False(l.Describe().HasGrantableWaiter);
    }

    [Fact]
    public async Task ReentrantAsyncLock_Describe_FlagsIdleRootWithWaiters()
    {
        var l = new ReentrantAsyncLock();
        var root = Root(l);
        Assert.True(l.TryLock(out var s));
        var queued = l.LockAsync();
        root.ActiveChild = null;

        var d = l.Describe();
        Assert.True(d.HasGrantableWaiter);
        Assert.Contains("depth=0 root queued=1 (leaf) GRANTABLE-WAITER-NOT-GRANTED", d.Text);

        root.ActiveChild = s;
        Assert.False(l.Describe().HasGrantableWaiter);
        s.Dispose();
        (await queued).Dispose();
        Assert.False(l.Describe().HasGrantableWaiter);
    }

    [Fact]
    public void ReentrantAsyncLock_Describe_FlagsIdleReleaseRequestedScope()
    {
        var l = new ReentrantAsyncLock();
        Assert.True(l.TryLock(out var s));
        s.ReleaseRequested = true; // idle, has a parent, no waiters: its lease should already have been returned

        var d = l.Describe();
        Assert.True(d.HasGrantableWaiter);
        Assert.Contains("release-requested GRANTABLE-WAITER-NOT-GRANTED", d.Text);

        s.ReleaseRequested = false;
        Assert.False(l.Describe().HasGrantableWaiter);
        s.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public void ReentrantAsyncLock_Describe_FlagsReleasedScopeStillLinked()
    {
        var l = new ReentrantAsyncLock();
        Assert.True(l.TryLock(out var s));
        s.Released = true; // released, yet the root still lends its lease to it

        var d = l.Describe();
        Assert.True(d.HasGrantableWaiter);
        Assert.Contains("RELEASED-BUT-LINKED GRANTABLE-WAITER-NOT-GRANTED", d.Text);

        s.Released = false;
        Assert.False(l.Describe().HasGrantableWaiter);
        s.Dispose();
        Assert.False(l.IsHeld);
    }

    private static ReentrantAsyncLock.Scope Root(ReentrantAsyncLock l) =>
        (ReentrantAsyncLock.Scope)typeof(ReentrantAsyncLock)
            .GetField("_root", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(l)!;

    /// <summary>A key whose own members throw: Describe must never call them.</summary>
    private sealed class ThrowingKey
    {
        public override bool Equals(object? obj) => throw new InvalidOperationException("Equals called");

        public override int GetHashCode() => throw new InvalidOperationException("GetHashCode called");

        public override string ToString() => throw new InvalidOperationException("ToString called");
    }

    private sealed class IdentityComparer : IEqualityComparer<ThrowingKey>
    {
        public bool Equals(ThrowingKey? x, ThrowingKey? y) => ReferenceEquals(x, y);

        public int GetHashCode(ThrowingKey obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
