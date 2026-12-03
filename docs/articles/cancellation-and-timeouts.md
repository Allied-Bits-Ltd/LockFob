# Cancellation, Timeouts and TimeProvider

Every waiting call of every primitive accepts a `CancellationToken`, and every primitive has overloads that take a
timeout. These are the supported ways to stop waiting: a cancelled or timed-out request is removed from the queue by
the library.

## Cancellation

A cancelled wait surfaces as a cancelled task, so awaiting it throws `OperationCanceledException`:

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
try
{
    using (await mutex.LockAsync(cts.Token))
    {
        // acquired
    }
}
catch (OperationCanceledException)
{
    // not acquired; nothing is left queued
}
```

A token that is already cancelled on entry cancels the call even if the lock is free.

## Timeouts

| Overload | When the timeout elapses first |
| --- | --- |
| `LockAsync(timeout, token)` (and `ReadLockAsync`, `UpgradeAsync`, ...) | The task fails with `TimeoutException`. |
| `TryLockAsync(timeout, token)` (and `TryReadLockAsync`, `TryUpgradeAsync`, ...) | The task completes with a handle whose `IsAcquired` is `false` (a `null` scope for `ReentrantAsyncLock`). |

Valid timeouts are `Timeout.InfiniteTimeSpan` (wait forever), `TimeSpan.Zero` (try once, never queue) and any
positive value up to 4294967294 milliseconds. Anything else throws `ArgumentOutOfRangeException` synchronously, before
any other check.

## When cancellation or a timeout races a grant

If the lock is handed to a request at the same moment its token is cancelled or its timeout elapses, exactly one
outcome wins: either the task completes with an acquired handle, or it is cancelled, fails or returns an unacquired
handle. There is no third outcome and no leak. A consequence is that a caller can own the lock even though its token
is already cancelled; code that checks the token after the `await` must still dispose the handle it received.

## Do not abandon a pending acquisition

Racing the acquisition task against another task (`Task.WhenAny`, `Task.WaitAsync`) and walking away from it leaves
the request queued; if it is granted later, nobody holds the handle and the lock is never released. Use a timeout or a
token instead. [Semantics: Abandoning an acquisition](../semantics.md#abandoning-an-acquisition) shows the pattern to
avoid.

## TimeProvider

Timeouts are measured with the `TimeProvider` passed to the constructor of each primitive, `TimeProvider.System` by
default. Passing a fake provider makes timeout behaviour testable without waiting for real time. With
`FakeTimeProvider` from the `Microsoft.Extensions.TimeProvider.Testing` package:

```csharp
var time = new FakeTimeProvider();
var mutex = new AsyncLock(time);

using var holder = await mutex.LockAsync();
ValueTask<AsyncLock.Releaser> waiting = mutex.LockAsync(TimeSpan.FromSeconds(30));

time.Advance(TimeSpan.FromSeconds(30));
await Assert.ThrowsAsync<TimeoutException>(async () => await waiting);
```

A waiting call that has a finite timeout creates its timer through the provider before it returns. If the provider
throws (for example from `CreateTimer`), the exception propagates synchronously from the call, and nothing is left
queued. On `netstandard2.0`, `TimeProvider` comes from the `Microsoft.Bcl.TimeProvider` package.

The complete rules, including the order in which an acquisition performs its checks, are in
[Semantics: Common rules](../semantics.md#common-rules).
