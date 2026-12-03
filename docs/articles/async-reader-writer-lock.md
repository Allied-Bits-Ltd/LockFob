# AsyncReaderWriterLock

<xref:LockFob.AsyncReaderWriterLock> lets any number of readers hold the lock together, while a writer holds it
exclusively. It has three modes:

| Mode | Acquire with | Holders at a time |
| --- | --- | --- |
| Read (R) | `ReadLockAsync`, `TryReadLockAsync`, `TryReadLock` | Any number |
| Upgradeable read (U) | `UpgradeableReadLockAsync`, `TryUpgradeableReadLockAsync`, `TryUpgradeableReadLock` | One, alongside any number of readers |
| Write (W) | `WriteLockAsync`, `TryWriteLockAsync`, `TryWriteLock` | One, alone |

Each mode returns its own handle: <xref:LockFob.AsyncReaderWriterLock.ReadReleaser>,
<xref:LockFob.AsyncReaderWriterLock.UpgradeableReadReleaser> and <xref:LockFob.AsyncReaderWriterLock.WriteReleaser>.

```csharp
var rw = new AsyncReaderWriterLock();

using (await rw.ReadLockAsync(cancellationToken))
{
    // any number of readers at once
}

using (var upgradeable = await rw.UpgradeableReadLockAsync(cancellationToken))
{
    // read first, then upgrade atomically if a change is needed
    using (await upgradeable.UpgradeAsync(cancellationToken))
    {
        // exclusive access
    }
}
```

## Fairness

All modes share one FIFO queue. When the lock is released, the oldest queued requests are granted for as long as each
is compatible with the holders, stopping at the first one that is not. A run of readers at the head of the queue
enters together, a reader never overtakes a queued writer, and neither readers nor writers can be starved by a
stream of the other kind. The price of this policy is that a new reader waits behind a queued writer even while
other readers hold the lock. See [Fairness and Semantics](fairness-and-semantics.md).

## Upgrade

Only the upgradeable read holder can upgrade, through its handle. The upgrade is atomic: the holder keeps read access
while it waits for the other readers to leave, so no writer can get in between its read and its write. A pending
upgrade ranks ahead of everything queued. The upgrade methods follow the usual pattern: `UpgradeAsync(token)`,
`UpgradeAsync(timeout, token)`, `TryUpgradeAsync(timeout, token)` and `TryUpgrade(out writer)`. When an upgrade is not
granted in time, the holder keeps upgradeable read access:

```csharp
using (var upgradeable = await rw.UpgradeableReadLockAsync(cancellationToken))
{
    using var writer = await upgradeable.TryUpgradeAsync(TimeSpan.FromSeconds(1), cancellationToken);
    if (!writer.IsAcquired)
    {
        // still in upgradeable read mode: the other readers did not leave in time
        return;
    }

    // exclusive access
}
```

Disposing the write handle returned by an upgrade returns the holder to upgradeable read mode; it may upgrade again.
At most one upgrade per acquisition can be pending or granted at a time.

## Downgrade

<xref:LockFob.AsyncReaderWriterLock.WriteReleaser.DowngradeToRead> converts a write acquisition into a read
acquisition atomically, and grants the readers queued at the head of the queue together with it:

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

A write handle obtained by upgrading cannot be downgraded; dispose it to return to upgradeable read mode instead.

## Things to know

* **No recursion.** A holder that requests the lock again makes an ordinary new request. A reader that requests
  another read lock while a writer is queued waits behind that writer forever, and so does an upgradeable holder
  that also holds a plain read lock and then upgrades.
* **Counting.** <xref:LockFob.AsyncReaderWriterLock.CurrentReadCount> counts the upgradeable holder as one reader
  (except while its upgrade is granted). <xref:LockFob.AsyncReaderWriterLock.IsReadHeld>,
  <xref:LockFob.AsyncReaderWriterLock.IsUpgradeableReadHeld> and <xref:LockFob.AsyncReaderWriterLock.IsWriteHeld>
  are snapshots.

The full contract, including the compatibility table and every upgrade and disposal rule, is in
[Semantics: AsyncReaderWriterLock](../semantics.md#asyncreaderwriterlock).
