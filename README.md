![LockFob](https://raw.githubusercontent.com/Allied-Bits-Ltd/LockFob/main/LockFob.png "LockFob")

# LockFob

![Made in Europe](https://img.shields.io/badge/Made%20in-Europe-blue?style=flat&logo=european-union&logoColor=yellow)

[![GitHub Actions Workflow Status](https://img.shields.io/github/actions/workflow/status/Allied-Bits-Ltd/LockFob/ci.yml "GitHub Actions Workflow Status")](https://github.com/Allied-Bits-Ltd/LockFob/actions/workflows/ci.yml)

[![NuGet](https://img.shields.io/nuget/v/AlliedBits.LockFob.svg)](https://www.nuget.org/packages/AlliedBits.LockFob) [![downloads](https://img.shields.io/nuget/dt/AlliedBits.LockFob)](https://www.nuget.org/packages/AlliedBits.LockFob)

LockFob is a small .NET library of asynchronous locks: a mutual-exclusion lock, a per-key lock, a reader/writer
lock with upgrade, and a lock with hierarchical reentrancy. It is published as the `AlliedBits.LockFob` package
and is licensed under Apache-2.0.

## Why LockFob

The library is built around explicit, documented semantics. Every primitive states, in its XML documentation and in
[docs/semantics.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/semantics.md), who is granted the lock and when, what happens when a wait is cancelled or
times out at the same moment the lock is handed over, which calls throw and in what order the checks run, and which
call patterns can never complete. Where the behaviour is a trade-off (for example, a reader that waits behind a
queued writer), the documentation says so rather than leaving it to be discovered.

## Features

The features of LockFob include:

* `AsyncLock`: a non-reentrant asynchronous mutex.
* `AsyncKeyedLock<TKey>`: one mutex per key, with a configurable key comparer; the state of a key exists only while
  the key is held or waited on.
* `AsyncReaderWriterLock`: a reader/writer lock with an upgradeable read mode, atomic upgrade, and write-to-read
  downgrade.
* `ReentrantAsyncLock`: a lock with explicit, hierarchical reentrancy through the scope handles that it returns.
* Strict first-in-first-out granting; ownership is handed directly to the oldest waiter on release.
* Cancellation and timeouts are native to every waiting call, with exactly one winner when they race a grant.
  Timeouts use an injectable `TimeProvider`, and non-waiting `TryLock` methods are available.
* Continuations never run inline on the thread that releases a lock.
* Acquisitions return small `IDisposable` handles; releasing twice, or from another thread, is safe.

## Packages

LockFob is distributed as a single package, [AlliedBits.LockFob](https://www.nuget.org/packages/AlliedBits.LockFob):

```
dotnet add package AlliedBits.LockFob
```

On `net11.0` and `net10.0` the package has no dependencies. On `netstandard2.0` it depends on `System.Threading.Tasks.Extensions`
and `Microsoft.Bcl.TimeProvider`.

## Supported platforms and frameworks

The package supports:

* .NET 11.0 and .NET 10.0 (a dedicated assembly for each)
* Anything that loads .NET Standard 2.0 assemblies, such as .NET Framework

...on any operating system capable of running them.

## Testing

LockFob is tested in layers: unit and regression tests on `net11.0`, `net10.0` and `net481`, hooked deterministic interleavings,
model-based property tests, Coyote systematic testing, a stress runner with a watchdog, and a Native AOT smoke app.
Host-application tests also run shared scenarios inside real applications: console (including server GC and a
restricted thread pool), Native AOT, worker, ASP.NET Core, Blazor WebAssembly in a headless browser, WinForms and WPF
on .NET 10 and .NET Framework 4.8.1, classic ASP.NET, and MAUI. They check, for example, that a waiter released from
a thread-pool thread resumes on its UI or request context. The Native AOT host has passed on Windows x64, Linux
x64 and arm64, and macOS arm64. The MAUI host has passed on Windows and, as Mac Catalyst, in the iOS Simulator and on an
Android emulator, on a macOS arm64 machine (not yet on CI: the hosted runner's Xcode is too old, and it cannot run the
Android emulator). See [docs/testing.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/testing.md) for
what each layer covers, and [docs/platform-results.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/platform-results.md) for the
results per machine.

## Documentation

- [Getting Started](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/articles/getting-started.md) and the other articles in
  [docs/articles](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/articles): the use of each primitive, cancellation and timeouts, fairness, and platform
  support.
- [docs/semantics.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/semantics.md): the behaviour contract of every primitive, including the documented
  deadlocks and misuse patterns.
- [docs/testing.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/testing.md): the test layers, what each one covers and what it does not.
- [docs/building.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/building.md): building, strong-name signing and packing.
- [benchmarks/README.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/benchmarks/README.md): the benchmark suite and how it validates before it measures.
- [CHANGELOG.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/CHANGELOG.md)

## Help and support

If you need help with issues or want to report a bug, [please open an issue](https://github.com/Allied-Bits-Ltd/LockFob/issues/new/choose)
and include the necessary details (the versions of LockFob and .NET, the target framework, and code that reproduces
the problem) to help us better understand the problem.

## Getting started

The examples below show the basic use of each primitive. For a fuller introduction, see the
[Getting Started](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/articles/getting-started.md) article.

Every example below is compiled by the test suite (`tests/LockFob.Tests/DocExamplesTests.cs`), which also fails if
a C# block in this file or in `docs/semantics.md` differs from the tested code.

### AsyncLock

```csharp
var mutex = new AsyncLock();

using (await mutex.LockAsync(cancellationToken))
{
    // critical section: one holder at a time, waiters are granted in arrival order
}
```

### AsyncKeyedLock

```csharp
var keyed = new AsyncKeyedLock<string>();

using (await keyed.LockAsync("customer-42", cancellationToken))
{
    // one holder per key; other keys proceed independently
}
```

### AsyncReaderWriterLock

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

### ReentrantAsyncLock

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

Reentrancy here is explicit and hierarchical, and it comes with a contract you must read before using it: a nested
acquisition borrows its parent's lease. See [docs/semantics.md](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/docs/semantics.md#reentrantasynclock).

## License

Apache License 2.0. Copyright (c) Allied Bits Ltd. See [LICENSE](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/LICENSE) and [NOTICE](https://github.com/Allied-Bits-Ltd/LockFob/blob/main/NOTICE).
