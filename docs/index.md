---
title: LockFob
description: LockFob is a small .NET library of asynchronous locks with FIFO fairness, cancellation, timeouts and TimeProvider support.
---
# Welcome to LockFob!

LockFob is a small .NET library of asynchronous locks: a mutual-exclusion lock, a per-key lock, a reader/writer lock
with upgrade, and a lock with hierarchical reentrancy. It targets `net11.0`, `net10.0` and `netstandard2.0` and is licensed under
the Apache License 2.0.

To get started, please visit the [Getting Started](articles/getting-started.md) page.

## Why LockFob

LockFob is built around explicit, documented semantics. Every primitive states who is granted the lock and when, what
happens when a wait is cancelled or times out at the same moment the lock is handed over, which calls throw and in
what order the checks run, and which call patterns can never complete. Where the behaviour is a trade-off, the
documentation says so rather than leaving it to be discovered.

## Features

* Four primitives: <xref:LockFob.AsyncLock>, <xref:LockFob.AsyncKeyedLock`1>, <xref:LockFob.AsyncReaderWriterLock>
  and <xref:LockFob.ReentrantAsyncLock>.
* Strict first-in-first-out granting; ownership is handed directly to the oldest waiter on release.
* Cancellation and timeouts are native to every waiting call, with exactly one winner when they race a grant.
* Timeouts are measured with an injectable `TimeProvider`, so tests can use a fake clock.
* Continuations never run inline on the thread that releases a lock.
* Acquisitions return small `IDisposable` handles; releasing twice, or from another thread, is safe.
* Upgradeable read mode with atomic upgrade, and write-to-read downgrade.
* No dependencies on `net11.0` and `net10.0`; trimming- and Native AOT-compatible there. On `netstandard2.0` the package depends on
  `System.Threading.Tasks.Extensions` and `Microsoft.Bcl.TimeProvider`.

## Downloads

* [AlliedBits.LockFob on NuGet.org](https://www.nuget.org/packages/AlliedBits.LockFob) (from the 1.0 release on;
  see the [Changelog](../CHANGELOG.md))
* [LockFob source code on GitHub](https://github.com/Allied-Bits-Ltd/LockFob)

## Help and Support

If you need help with an issue or want to report a bug, please
[open an issue](https://github.com/Allied-Bits-Ltd/LockFob/issues/new) and include the details needed to reproduce
the problem. Behaviour that differs from [Semantics](semantics.md) is a bug either in the code or in the
documentation; please report it.
