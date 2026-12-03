# AsyncLock

<xref:LockFob.AsyncLock> is a non-reentrant, first-in-first-out asynchronous mutual-exclusion lock. At most one
caller holds it at a time; waiters are granted the lock strictly in the order in which they called.

```csharp
var mutex = new AsyncLock();

using (await mutex.LockAsync(cancellationToken))
{
    // critical section: one holder at a time, waiters are granted in arrival order
}
```

## Acquisition methods

| Method | Waits | If not acquired |
| --- | --- | --- |
| <xref:LockFob.AsyncLock.LockAsync(System.Threading.CancellationToken)> | As long as necessary | Cancelled task if the token is cancelled |
| <xref:LockFob.AsyncLock.LockAsync(System.TimeSpan,System.Threading.CancellationToken)> | Up to the timeout | `TimeoutException` |
| <xref:LockFob.AsyncLock.TryLockAsync(System.TimeSpan,System.Threading.CancellationToken)> | Up to the timeout | A handle whose `IsAcquired` is `false` |
| <xref:LockFob.AsyncLock.TryLock(LockFob.AsyncLock.Releaser@)> | Never | Returns `false` |

The non-throwing form is convenient when giving up is a normal outcome:

```csharp
using var attempt = await mutex.TryLockAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
if (!attempt.IsAcquired)
{
    return;
}
```

`TryLock` never waits. It succeeds only if the lock is free and nobody is queued:

```csharp
if (mutex.TryLock(out AsyncLock.Releaser releaser))
{
    using (releaser)
    {
        // acquired without waiting
    }
}
```

The throwing form reports a timeout as `TimeoutException`; the request has already left the queue when the exception
is observed:

```csharp
try
{
    using (await mutex.LockAsync(TimeSpan.FromSeconds(5), cancellationToken))
    {
        // acquired within five seconds
    }
}
catch (TimeoutException)
{
    // not acquired; nothing is left queued
}
```

## Things to know

* **No owner, no reentrancy.** The lock does not know which thread or flow holds it. A holder that calls `LockAsync`
  again waits for itself and never completes. Use <xref:LockFob.ReentrantAsyncLock> if you need reentrancy.
* **Any thread may release.** The handle (<xref:LockFob.AsyncLock.Releaser>) may be disposed on any thread. Disposing
  it, or a copy of it, more than once does nothing and never releases a later owner.
* **Direct hand-off.** On release, the lock passes straight to the oldest waiter; it is never free in between, so
  `TryLock` fails while anyone is queued.
* **<xref:LockFob.AsyncLock.IsHeld>** is a snapshot for diagnostics and test assertions, not for decisions.
* **Timeouts** are measured with the `TimeProvider` passed to the constructor (`TimeProvider.System` by default); see
  [Cancellation, Timeouts and TimeProvider](cancellation-and-timeouts.md).

The full contract is in [Semantics: AsyncLock](../semantics.md#asynclock) and the
[common rules](../semantics.md#common-rules) that apply to all primitives.
