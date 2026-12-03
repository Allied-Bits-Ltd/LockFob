# ReentrantAsyncLock

<xref:LockFob.ReentrantAsyncLock> is a FIFO mutex whose reentrancy is explicit and hierarchical. Acquiring returns a
<xref:LockFob.ReentrantAsyncLock.Scope>; reentering means acquiring *through a scope you already hold*. Ownership is
the scope object, not the thread or the async flow.

```csharp
var reentrant = new ReentrantAsyncLock();

using (var outer = await reentrant.LockAsync(cancellationToken))
{
    // reenter through the scope you hold, never by calling reentrant.LockAsync() again
    using (await outer.LockNestedAsync(cancellationToken))
    {
        // nested critical section
    }
}
```

A method that needs the lock while its caller already holds it takes the caller's scope as a parameter and acquires
through it:

```csharp
async Task AppendAsync(ReentrantAsyncLock.Scope scope, List<string> log, string entry, CancellationToken cancellationToken)
{
    using (await scope.LockNestedAsync(cancellationToken))
    {
        log.Add(entry);
    }
}
```

## Nested acquisitions borrow the parent's lease

This is the contract to read before using the lock. While a child scope is active, its parent has lent its lease to
the child: until the child is disposed, the parent's own code must not touch the protected state. Mutual exclusion
is guaranteed among all *leaf* holders and against callers of `ReentrantAsyncLock.LockAsync`, but it is not enforced
against an ancestor's own code. <xref:LockFob.ReentrantAsyncLock.Scope.IsActive> and
<xref:LockFob.ReentrantAsyncLock.Scope.EnsureActive> can detect a parent touching state while its lease is lent; they
cannot prevent it. See [Semantics: Nested acquisitions borrow the parent's lease](../semantics.md#nested-acquisitions-borrow-the-parents-lease)
for a worked example.

## Structure and disposal

* Held scopes always form a single chain from the lock to one leaf. `ReentrantAsyncLock.LockAsync` acquires at the
  root and waits until the whole chain is released. Every caller of it is a stranger, including code that already
  holds a scope of the same lock, so calling it while holding a scope never completes.
* Children acquiring through the same scope are serialized in FIFO order.
* Disposing a scope that still has an active child or queued nested waiters only *requests* the release; the scope is
  released when its last child and waiter are done. From the moment `Dispose` is called, new acquisitions through that
  scope throw `ObjectDisposedException`.
* <xref:LockFob.ReentrantAsyncLock.IsHeld> is `true` while any scope is held.

The full contract is in [Semantics: ReentrantAsyncLock](../semantics.md#reentrantasynclock), and the reentrancy
deadlocks are listed in [Deadlocks and misuse](../semantics.md#deadlocks-and-misuse).
