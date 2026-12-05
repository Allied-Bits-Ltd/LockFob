# Semantics

This document is the behaviour contract of LockFob 1.0. It restates what the XML documentation on the public types
says, in one place, so that it can be read from top to bottom. If this document and the XML documentation ever
disagree, that is a bug in one of them; please report it.

Contents: [Common rules](#common-rules) | [AsyncLock](#asynclock) | [AsyncKeyedLock](#asynckeyedlock) |
[AsyncReaderWriterLock](#asyncreaderwriterlock) | [ReentrantAsyncLock](#reentrantasynclock) |
[Deadlocks and misuse](#deadlocks-and-misuse) | [Abandoning an acquisition](#abandoning-an-acquisition) |
[Lifetime and disposal](#lifetime-and-disposal)

Code blocks in this document assume `using LockFob;` and the variables named in the surrounding text
(`mutex`, `rw`, `cancellationToken`). They are compiled by the test suite.

## Common rules

These rules hold for all four primitives. Method names are given for `AsyncLock`; every primitive has the same
family under its own names.

### Acquisition methods

| Shape | Behaviour |
| --- | --- |
| `LockAsync(token)` | Waits as long as necessary. |
| `LockAsync(timeout, token)` | Waits up to `timeout`; fails with `TimeoutException` if it elapses first. |
| `TryLockAsync(timeout, token)` | Waits up to `timeout`; if it elapses first, completes normally with a handle whose `IsAcquired` is `false` (a `null` scope for `ReentrantAsyncLock`). |
| `TryLock(out handle)` | Never waits. Succeeds only if the request could be granted right now and nobody is queued. |

All asynchronous methods return `ValueTask<T>`; await each result once. A call that can be granted immediately
completes synchronously.

### Value tasks and allocation

On .NET (the `net10.0` and `net11.0` builds), a request that has to wait is backed by a reusable waiter, not a `Task`: each lock
keeps up to 16 idle waiters per waiter type and reuses them, so contended waits allocate nothing in steady state.
(The `netstandard2.0` build completes a `TaskCompletionSource` per wait, as before.) A waiter is reused only after the
awaiting code has read its result and the lock has finished with it. A wait with a timeout allocates its timer and
its waiter is never reused, nor is one whose cancellation callback was still running, or one waited on by blocking.
For callers this means:

* Await each returned `ValueTask` once. Reading the result through an earlier copy of it, or a second time, throws
  `InvalidOperationException`; it never returns another acquisition's handle.
* `.Result` or `GetAwaiter().GetResult()` on a pending request still blocks until it completes (not recommended).
* `IsCompleted` and the other status properties of the `ValueTask` change at the moment of the grant, cancellation or
  timeout. A `Task` made from a pending request with `AsTask()` completes shortly after that, one thread-pool hop
  later, because the waiter never runs continuations inline on the releasing thread.
* Cancellation still faults the wait with `TaskCanceledException` carrying the token.

### Timeout values

`timeout` is `Timeout.InfiniteTimeSpan` (wait forever), `TimeSpan.Zero` (try once, never queue), or any positive value
up to 4294967294 milliseconds. Anything else, including other negative values, `TimeSpan.MinValue`,
`TimeSpan.MaxValue` and 4294967295 milliseconds, throws `ArgumentOutOfRangeException`. Timeouts are measured with the
`TimeProvider` passed to the constructor (`TimeProvider.System` by default).

### Order of checks

Every acquisition performs its checks in this order and stops at the first that applies:

1. Argument validation: `ArgumentNullException` for a null key, then `ArgumentOutOfRangeException` for an invalid
   timeout. Thrown synchronously from the call, before any state is touched.
2. Misuse checks: `ObjectDisposedException` for a disposed `ReentrantAsyncLock.Scope`, `InvalidOperationException`
   for a stale or default upgrade handle. Thrown synchronously.
3. A token that is already cancelled: the returned task is cancelled, even if the lock is free.
4. The fast path: if the request can be granted now (free, nobody queued), it is, and the task is already complete.
5. A zero timeout: fails (`TimeoutException`, delivered through the returned task, not thrown synchronously) or
   returns an unacquired handle immediately, without queueing and without creating a timer.
6. Otherwise the request is queued and, if it has a cancellable token or a finite timeout, armed. The timeout timer
   is created through the `TimeProvider` before the call returns. If the provider throws (for example from
   `CreateTimer`), the exception propagates synchronously from the call, not through the returned task, and the
   request is withdrawn: nothing is left queued.

### FIFO order

Requests are queued in the order in which their calls entered the lock. When a holder releases, ownership is handed
directly to the oldest queued request: the lock never becomes free in between, so a newcomer cannot slip ahead.
Consequently `TryLock` fails while anyone is queued, even if the lock looks free for a moment. A request that is
cancelled or times out leaves the queue without changing the relative order of the others.
`AsyncReaderWriterLock` and `ReentrantAsyncLock` apply the same rule with the refinements described in their
sections.

### Cancellation and timeout versus grant

A queued request can end in one of three ways: granted, cancelled, or timed out (a pending upgrade has a fourth:
it fails with `ObjectDisposedException` if its upgradeable handle is disposed first). Whoever removes the request from
the queue first wins, and the other outcomes then do nothing. Two consequences:

- If the lock is handed to a request at the same moment its token is cancelled or its timeout elapses, either the
  task completes with an acquired handle (the caller now owns the lock and must release it) or the task is
  cancelled / failed / unacquired (the caller never held it). There is no third outcome and no leak.
- A caller can therefore own the lock even though its token is already cancelled. Code that checks the token after
  the `await` must still dispose the handle it received.

Cancellation surfaces as a cancelled task (`OperationCanceledException` when awaited). Timeout surfaces as described
in the table above.

### Handles

Acquisitions return a handle (`AsyncLock.Releaser`, `AsyncReaderWriterLock.ReadReleaser`, and so on; a
`ReentrantAsyncLock.Scope` for the reentrant lock). Rules:

- Disposing a handle releases the acquisition it represents. Each acquisition has its own token, so disposing a
  handle, or a copy of it, a second time does nothing, and never releases a later owner.
- Disposing a default handle does nothing.
- A handle may be disposed on any thread and in any execution context, regardless of where it was acquired.
- Release never throws. If a custom `TimeProvider`'s timer throws from `Dispose` while a granted request is being
  disarmed, the exception is swallowed so that the lock is not left wedged.
- A handle is not a lock: it does not make code thread-safe by itself, and nothing ties ownership to a thread or an
  async flow (except the explicit scope hierarchy of `ReentrantAsyncLock`).

### Continuations

Continuations of granted waits always run asynchronously: they never run inline on the thread that releases the lock,
and each runs in the execution context captured by the code that awaited it, not in the releaser's (so an
`AsyncLocal` value set by the releasing code is not visible to the granted waiter).

### Snapshots

`IsHeld`, `Count`, `CurrentReadCount` and the other state properties are snapshots (taken under the lock, except
`AsyncKeyedLock.Count`, which reads the key map's count without it). They may be
stale the moment they are returned and are meant for diagnostics and assertions in tests, not for decisions.

### Exception contract

| Exception | When |
| --- | --- |
| `ArgumentNullException` | Null `timeProvider` in a constructor; null key in a keyed-lock method. |
| `ArgumentOutOfRangeException` | Invalid timeout. |
| `OperationCanceledException` | The token was cancelled before the lock was granted (including on entry). Surfaces as a cancelled task. |
| `TimeoutException` | A throwing overload's timeout elapsed first. |
| `ObjectDisposedException` | A `ReentrantAsyncLock.Scope` that has been disposed was used to acquire; or an upgrade was pending when its upgradeable handle was disposed. |
| `InvalidOperationException` | Misuse of an upgrade or downgrade handle (stale, default, already upgrading, or downgrading an upgraded write handle); `Scope.EnsureActive` on a scope whose lease is lent. |
| Exceptions from a `TimeProvider` | Propagate synchronously from the call that needed the timer. |
| Exceptions from a key comparer | Propagate from acquisition calls; swallowed on release, cancellation and timeout paths (see the keyed lock). |

Release (`Dispose`) never throws.

## AsyncLock

A non-reentrant FIFO mutex. There is no owner: any thread may release, and nothing recognises a caller that already
holds it.

```csharp
using var attempt = await mutex.TryLockAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
if (!attempt.IsAcquired)
{
    return;
}
```

`IsHeld` is a snapshot. A caller that acquires and then calls `LockAsync` again waits for itself forever (see
[Deadlocks and misuse](#deadlocks-and-misuse)).

## AsyncKeyedLock

One FIFO mutex per key, with the semantics of `AsyncLock` for each key. Different keys never wait for each other.

- **Key equality.** All key comparisons, including every internal lookup, go through the `IEqualityComparer<TKey>`
  passed to the constructor, or `EqualityComparer<TKey>.Default` when it is `null`. The lock never compares keys
  itself.
- **Comparer failures.** An exception from the comparer's `Equals` or `GetHashCode` propagates from the acquisition
  call that needed it, and leaves no entry, reference count or waiter behind. On release, cancellation and timeout
  paths, which must not fail, a comparer exception is swallowed; an entry that could not be removed on such a path is
  already retired (it can no longer be joined) and is cleaned up by the next acquisition of that key, which either
  removes it or surfaces the comparer's exception itself.
- **Null keys** throw `ArgumentNullException` before any other check, including timeout validation.
- **Per-key state** exists only while the key is held or waited on, and keys are referenced only for that long.
- **`Count`** is the number of keys currently held or waited on, a snapshot that may transiently include a key
  whose last holder or waiter is just leaving. Once every handle has been disposed and every acquisition task has
  completed, `Count` is 0, with one exception: if the comparer threw while a release, cancellation or timeout was
  removing a retired entry, that entry stays in the map (so `Count` stays above 0) until the next acquisition of its
  key cleans it up. **`IsHeld(key)`** is a snapshot for one key.
- The lock is not reentrant per key: a holder that acquires the same key again waits for itself.

## AsyncReaderWriterLock

A reader/writer lock with three modes: read (R), upgradeable read (U) and write (W).

### Compatibility

| Current holders | Requests that are compatible |
| --- | --- |
| none | R, U, W |
| R only | R, U |
| U (with or without R) | R |
| W (including an upgraded U) | none |

### Fairness: FIFO with head batching

All modes share one FIFO queue. Whenever the lock is released, or a queued request leaves (cancellation or
timeout), the oldest queued requests are granted for as long as each is compatible with the holders, stopping at the
first one that is not; nothing behind that request is granted. So:

- A run of readers at the head of the queue enters together.
- A reader never overtakes a queued writer, and writers cannot be starved by a stream of readers (nor readers by
  writers).
- A U request at the head that has to wait for the current U holder blocks everything behind it.
- `TryReadLock`, `TryWriteLock` and `TryUpgradeableReadLock` succeed only if the request is compatible with the
  holders and nobody is queued.

### Upgrade

Only the upgradeable read holder can upgrade, using its `UpgradeableReadReleaser`: `UpgradeAsync(token)`,
`UpgradeAsync(timeout, token)`, `TryUpgradeAsync(timeout, token)` and `TryUpgrade(out writer)`.

- The upgrade is atomic: the holder keeps its read access while it waits, so no writer can get in between its read
  and its write.
- A pending upgrade ranks ahead of everything queued, and while it is pending every new request is queued even if it
  would be compatible (so `Try*Lock` fails too). It is granted as soon as the holder is the only reader.
- At most one upgrade per acquisition can be pending or granted. Starting another throws
  `InvalidOperationException` synchronously, as does using a default or released handle. The state is unchanged.
- Cancelling or timing out a pending upgrade leaves the holder in upgradeable read mode. `UpgradeAsync(Zero)` throws
  `TimeoutException` if the upgrade is not immediately possible; `TryUpgradeAsync(Zero)` returns an unacquired
  handle.
- Disposing the write handle that an upgrade returned puts the holder back in upgradeable read mode; it may upgrade
  again.
- Disposing the upgradeable handle while an upgrade is **pending** fails the upgrade with `ObjectDisposedException`.
  Disposing it while an upgrade is **granted** releases both: the write access is released with it and the write
  handle becomes stale.
- `WriteReleaser.DowngradeToRead()` on a write handle obtained by upgrading throws `InvalidOperationException`;
  dispose it instead to return to upgradeable read mode.

### Counting

`CurrentReadCount` is the number of active read acquisitions. The upgradeable holder counts as exactly one reader,
except while its upgrade is granted: the lock is then write-held and `CurrentReadCount` is 0 (and `IsWriteHeld` is
`true`). `IsReadHeld` is `true` when `CurrentReadCount > 0`; `IsUpgradeableReadHeld` is `true` whether or not the
holder has upgraded.

### Downgrade

`WriteReleaser.DowngradeToRead()` converts a write acquisition into a read acquisition atomically. Queued readers at
the head of the queue are granted together with it, as is a queued upgradeable read request at the head (it is
compatible with readers); a queued writer, and everything behind it, keeps waiting. The
old write handle (and copies) become stale: disposing them does nothing and downgrading again throws
`InvalidOperationException`. Requests granted by the downgrade are completed before the method returns, and their
continuations run asynchronously.

```csharp
using (var writer = await rw.WriteLockAsync(cancellationToken))
{
    // update the shared state

    using (writer.DowngradeToRead())
    {
        // keep reading; no other writer could have run in between
    }
}
```

### No recursion

The lock has no owner. A holder that requests the lock again simply makes an ordinary new request, with the
deadlocks listed in [Deadlocks and misuse](#deadlocks-and-misuse).

## ReentrantAsyncLock

A FIFO mutex whose reentrancy is explicit and hierarchical. Acquiring returns a `Scope`; reentering means acquiring
through a scope you already hold (`Scope.LockNestedAsync`, `TryLockNestedAsync`, `TryLockNested`). Ownership is the
`Scope` object, not the thread or async flow.

### Nested acquisitions borrow the parent's lease

While a child scope is active, its parent has lent its lease to the child. Until the child is disposed, the
parent's own code must not touch the protected state; normally it only awaits its children. Mutual exclusion is
guaranteed among all *leaf* holders and against strangers (callers of `ReentrantAsyncLock.LockAsync`), but it is
**not** enforced against an ancestor's own code. `Scope.IsActive` (true only for the current leaf that has not been
disposed) and `Scope.EnsureActive()` (throws `ObjectDisposedException` for a disposed scope and
`InvalidOperationException` for a scope whose lease is lent) can detect a parent touching state while its lease is
lent; they cannot prevent it, and nothing calls them for you.

```csharp
async Task ParentAsync(ReentrantAsyncLock.Scope parent, List<string> log, CancellationToken cancellationToken)
{
    log.Add("parent: before");          // fine: the parent is the leaf

    using (var child = await parent.LockNestedAsync(cancellationToken))
    {
        log.Add("child");               // fine: the child holds the lease
        // log.Add("parent: during") here would be a bug the lock cannot prevent. Calling
        // parent.EnsureActive() first would throw InvalidOperationException instead of letting it through.
    }

    parent.EnsureActive();              // the lease is back with the parent
    log.Add("parent: after");
}
```

### Structure

Held scopes always form a single chain from the lock to one leaf.

- `ReentrantAsyncLock.LockAsync` acquires at the root and is granted only when no scope is held and no earlier caller
  waits there. Strangers therefore wait until the whole chain is released. Every caller of it is a stranger,
  including code that already holds a scope of the same lock.
- Acquiring through a scope that has no active child and no queued nested waiter enters immediately (sequential
  recursion). Otherwise the request queues on that scope in FIFO order, so concurrent children acquiring through one
  scope are serialised.
- `IsHeld` on the lock is `true` while any scope is held.

### Disposal: deferred release and cascade

`Scope.Dispose` is idempotent, never throws and may be called on any thread.

- Disposing a scope that has no active child and no queued nested waiters releases it at once: the lease passes to
  the next waiter queued on its parent (or at the root).
- Disposing a scope that still has an active child or queued nested waiters returns immediately and only *requests*
  the release. Waiters that were queued before the call are still granted, in FIFO order. The scope is released when
  it has neither an active child nor a queued waiter; then its parent, if its release was also requested, is
  re-examined the same way. A chain disposed outermost-first is therefore released level by level when its leaf is
  disposed. Strangers stay excluded until then.
- From the moment `Dispose` is called, `IsActive` is `false`, `EnsureActive` throws `ObjectDisposedException`, and any
  new acquisition through that scope (`LockNestedAsync`, `TryLockNestedAsync`, `TryLockNested`) throws
  `ObjectDisposedException`, even though its release may still be deferred. For the asynchronous methods this is
  thrown synchronously, after argument validation and before the cancellation check.

## Deadlocks and misuse

None of these can be detected by the library; each waits forever. The documentation lists them so that they are
recognised in code review. (Callers that follow the rules get the documented behaviour; callers that do not, hang.)

| Pattern | Why it never completes |
| --- | --- |
| `AsyncLock` / `AsyncKeyedLock` (same key): a holder acquires again and awaits. | The new request queues behind the caller's own hold. |
| `AsyncReaderWriterLock`: a reader requests another read lock while a writer is queued. | The new read queues behind the writer, which waits for the first read lock. |
| `AsyncReaderWriterLock`: a holder of any mode requests write access other than by upgrading. | It waits for its own hold to end. |
| `AsyncReaderWriterLock`: an upgradeable holder that also holds a plain read lock upgrades. | The upgrade waits for every plain reader to leave, including the holder's own. |
| `AsyncReaderWriterLock`: an upgradeable holder requests upgradeable read again. | Only one U holder at a time. |
| `ReentrantAsyncLock`: a scope holder calls `lock.LockAsync()` (rather than `scope.LockNestedAsync()`). | `LockAsync` is a root acquisition and waits for the whole chain, including the caller. |
| `ReentrantAsyncLock`: code running under a scope (or any descendant) acquires through one of that scope's ancestors. | The request queues behind the descendant that is running. |
| `ReentrantAsyncLock`: a child awaits something that needs a nested acquisition through a scope its sibling holds. | Siblings through one parent are serialised. |
| `ReentrantAsyncLock`: a scope is never disposed (a leaked scope). | The chain stays held; strangers wait forever. |
| Any primitive: a handle that is never disposed. | The lock is never released. |

## Abandoning an acquisition

The native `timeout` and `cancellationToken` parameters are the supported way to stop waiting. Racing the
acquisition task against something else with `Task.WhenAny`, `Task.WaitAsync` or a continuation, and then walking
away from it, abandons a request that is still queued: if it is later granted, nobody holds the handle, and the lock
is never released.

```csharp
Task<AsyncLock.Releaser> pending = mutex.LockAsync().AsTask();
if (await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1))) != pending)
{
    return; // wrong: the request is still queued and may be granted later, with no one to release it
}

(await pending).Dispose();
```

Use `TryLockAsync(timeout, token)` or cancel through a token instead. A cancelled or timed-out request is removed
from the queue by the library.

## Lifetime and disposal

- The primitives are not `IDisposable`, and there is no way to "close" a lock. Complete or cancel your waits
  and dispose your handles; a handle that is never disposed keeps the lock held for as long as the lock lives.
- A `using` statement is not atomic with respect to asynchronous exceptions such as `ThreadAbortException` on .NET
  Framework (.NET Core and .NET 5+ have no thread aborts): an exception that arrives between the acquisition
  completing and the protected `try` block being entered can leave the lock held. LockFob cannot close that window;
  if it matters, do not abort threads that may hold locks.
- Nothing is retained by a lock beyond the wait: queue nodes, cancellation registrations and timers are released when
  a request is granted, cancelled or times out, and keyed entries are removed with their last reference.
