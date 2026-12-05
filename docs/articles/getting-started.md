# Getting Started

## Installation

LockFob is published as the `AlliedBits.LockFob` package. Add it to your project:

```
dotnet add package AlliedBits.LockFob
```

The package contains builds for `net11.0`, `net10.0` and `netstandard2.0`, so it can be used from .NET 10 and later and from any platform
that implements .NET Standard 2.0, such as .NET Framework (the test suite runs the `netstandard2.0` build on .NET
Framework 4.8.1; see [Testing and Platform Support](testing-and-platforms.md)). On `net11.0` and `net10.0` it has no dependencies. On
`netstandard2.0` it depends on `System.Threading.Tasks.Extensions` (for `ValueTask<T>`) and
`Microsoft.Bcl.TimeProvider` (for `TimeProvider`). All types are in the `LockFob` namespace.

## Protecting a critical section

Create one lock per piece of shared state, keep it for as long as the state lives, and acquire it with a `using`
statement so that the handle is disposed (and the lock released) on every path, including exceptions:

```csharp
public sealed class Counter
{
    private readonly AsyncLock _mutex = new();
    private int _value;

    public async Task<int> IncrementAsync(CancellationToken cancellationToken)
    {
        using (await _mutex.LockAsync(cancellationToken))
        {
            await Task.Yield(); // awaiting while the lock is held is allowed
            return ++_value;
        }
    }
}
```

`LockAsync` returns a `ValueTask` of a small handle (here <xref:LockFob.AsyncLock.Releaser>). Disposing the handle
releases the lock and hands it to the oldest waiter, if there is one. Disposing it again does nothing, and it may be
disposed on any thread.

## Choosing a primitive

* One piece of state, one holder at a time: <xref:LockFob.AsyncLock> ([details](async-lock.md)).
* Many independent items (a customer, a file, a cache entry), one holder per item: <xref:LockFob.AsyncKeyedLock`1>
  ([details](async-keyed-lock.md)).
* State that is read far more often than it is written: <xref:LockFob.AsyncReaderWriterLock>
  ([details](async-reader-writer-lock.md)).
* Code that must call into other code that takes the same lock: <xref:LockFob.ReentrantAsyncLock>
  ([details](reentrant-async-lock.md)). Read its contract before using it: a nested acquisition borrows its
  parent's lease.

## Rules to follow from the start

* Always dispose the handle. A handle that is never disposed keeps the lock held for as long as the lock lives.
* Do not acquire a lock you already hold (except through a <xref:LockFob.ReentrantAsyncLock.Scope>): the locks have no
  owner, so the second request waits for the first one and never completes.
* To stop waiting, pass a timeout or a cancellation token; do not race the returned task against another task and
  walk away from it. See [Cancellation, Timeouts and TimeProvider](cancellation-and-timeouts.md).
* Await each returned `ValueTask` once. On .NET, waiters are reused, so reading a result twice, or through an
  earlier copy of the `ValueTask`, throws `InvalidOperationException` (see
  [Semantics: Value tasks and allocation](../semantics.md#value-tasks-and-allocation)).

The complete list of patterns that can never complete is in
[Semantics: Deadlocks and misuse](../semantics.md#deadlocks-and-misuse).
