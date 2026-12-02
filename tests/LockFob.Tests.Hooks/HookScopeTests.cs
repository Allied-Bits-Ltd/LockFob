// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

// The waits here are deliberately uncancellable: passing TestContext's token would arm them.
#pragma warning disable xUnit1051

namespace LockFob.Tests.Hooks;

/// <summary>Behavior of the <see cref="HookScope"/> test infrastructure itself.</summary>
[Collection(NonParallelHookTests.Name)]
public class HookScopeTests
{
    [Fact]
    public async Task ActionThrows_LibraryCompletesOperation_ExceptionRethrownFromDispose()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var waiter = l.LockAsync().AsTask();

        var hook = HookScope.On(HookPoint.BeforeComplete, _ => true, () => throw new InvalidOperationException("from hook"));
        AsyncLock.Releaser releaser;
        try
        {
            // The throwing action must not escape into the release (which would leave the waiter dequeued but
            // never completed); the hand-off completes normally.
            holder.Dispose();
            Assert.True(hook.Fired);
            releaser = await waiter;
            Assert.True(releaser.IsAcquired);

            var ex = Assert.Throws<InvalidOperationException>(hook.Dispose);
            Assert.Equal("from hook", ex.Message);
            hook.Dispose(); // already rethrown once: no second throw
            Assert.Null(TestHooks.Handler);
        }
        finally
        {
            // Never leak the process-wide handler into later tests, whatever failed above.
            TestHooks.Handler = null;
        }

        releaser.Dispose();
        Assert.False(l.IsHeld);
    }
}
