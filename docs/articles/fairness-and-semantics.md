# Fairness and Semantics

LockFob documents its behaviour as a contract. This page summarises the rules that matter most in practice;
[Semantics](../semantics.md) states the complete contract, and the XML documentation of each member (in the
[API Reference](xref:LockFob)) states its own part of it. If the two ever disagree, that is a bug; please report it.

## FIFO order and direct hand-off

Requests are queued in the order in which their calls entered the lock. When a holder releases, ownership is handed
directly to the oldest queued request: the lock never becomes free in between, so a newcomer cannot slip ahead. This
is why the non-waiting `TryLock` methods fail while anyone is queued, even if the lock looks free for a moment. A
request that is cancelled or times out leaves the queue without changing the order of the others.

The refinements per primitive:

* <xref:LockFob.AsyncKeyedLock`1> keeps one FIFO queue per key.
* <xref:LockFob.AsyncReaderWriterLock> keeps one queue for all modes and grants the oldest requests for as long as
  each is compatible with the holders ("head batching"). A pending upgrade ranks ahead of the queue. See
  [Semantics: Fairness](../semantics.md#fairness-fifo-with-head-batching).
* <xref:LockFob.ReentrantAsyncLock> keeps one queue at the root and one on each scope for nested acquisitions. See
  [Semantics: Structure](../semantics.md#structure).

## Continuations

Continuations of granted waits always run asynchronously: they never run inline on the thread that releases the
lock. Each runs in the execution context captured by the code that awaited it, so an `AsyncLocal` value set by the
releasing code is not visible to the granted waiter. A waiter that awaited on a UI thread resumes on that UI thread
(through its `SynchronizationContext`), whichever thread released the lock.

## Handles

* Disposing a handle releases the acquisition it represents; disposing it, or a copy of it, again does nothing.
* Disposing a default handle does nothing.
* A handle may be disposed on any thread.
* Release never throws.
* A handle does not make code thread-safe by itself, and nothing ties ownership to a thread or an async flow, except
  the explicit scope hierarchy of `ReentrantAsyncLock`.

## Snapshots

`IsHeld`, `Count`, `CurrentReadCount` and the other state properties are snapshots. They may be stale the moment they
are returned; use them for diagnostics and assertions in tests, not for decisions.

## What the library cannot detect

Some call patterns wait forever by construction, for example acquiring a non-reentrant lock you already hold, a
reader requesting another read lock while a writer is queued, or calling `ReentrantAsyncLock.LockAsync` while
holding one of its scopes. The library does not detect them. They are listed in
[Semantics: Deadlocks and misuse](../semantics.md#deadlocks-and-misuse) so that they can be recognised in code
review. The primitives are not `IDisposable`; see [Lifetime and disposal](../semantics.md#lifetime-and-disposal).
