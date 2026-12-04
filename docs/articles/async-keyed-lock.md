# AsyncKeyedLock

<xref:LockFob.AsyncKeyedLock`1> is a set of FIFO mutexes, one per key. For each key the semantics are exactly those
of <xref:LockFob.AsyncLock>; different keys never wait for each other.

```csharp
var keyed = new AsyncKeyedLock<string>();

using (await keyed.LockAsync("customer-42", cancellationToken))
{
    // one holder per key; other keys proceed independently
}
```

The acquisition methods are those of `AsyncLock` with the key as the first argument: `LockAsync(key, token)`,
`LockAsync(key, timeout, token)`, `TryLockAsync(key, timeout, token)` and `TryLock(key, out releaser)`.

## Key equality

All key comparisons go through the `IEqualityComparer<TKey>` passed to the constructor, or
`EqualityComparer<TKey>.Default` when none (or `null`) is passed. For example, to treat file names that differ only
in case as the same key:

```csharp
var files = new AsyncKeyedLock<string>(StringComparer.OrdinalIgnoreCase);

using (await files.LockAsync("report.txt", cancellationToken))
{
    // a caller that locks "REPORT.TXT" waits for this holder
}
```

If the comparer throws, the exception propagates from the acquisition call that needed it and leaves nothing behind.
On release, cancellation and timeout paths, which must not fail, the exception is swallowed; see
[Semantics: AsyncKeyedLock](../semantics.md#asynckeyedlock) for what happens to the entry in that case.

## Things to know

* **Memory.** Per-key state exists only while the key is held or waited on; keys are referenced only for that long.
  An idle keyed lock holds no keys.
* **<xref:LockFob.AsyncKeyedLock`1.Count>** is the number of keys currently held or waited on, and
  <xref:LockFob.AsyncKeyedLock`1.IsHeld(`0)> tells whether one key is held. Both are snapshots.
* **Null keys** throw `ArgumentNullException` before any other check.
* **Not reentrant per key.** A holder that acquires the same key again waits for itself. Acquiring a *different* key
  while holding one is allowed, but two callers that take the same two keys in opposite orders can deadlock, as with
  any pair of locks; take multiple keys in a consistent order.
