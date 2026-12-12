# Changelog

All notable changes to this project are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project follows
[Semantic Versioning](https://semver.org/).

## [Unreleased]

### Changed

- The package has an icon (the LockFob logo), and the README's logo is linked by full URL, so it shows on nuget.org
  (which displays the packed README without the repository's files). `build/verify-package.ps1` now rejects a packed
  README with relative links or images, and a package without the icon.

## [1.1.0] - 2026-12-06

### Added

- A `net11.0` assembly: the package now targets `net11.0`, `net10.0` and `netstandard2.0`. The `net11.0` build has no
  dependencies and is trimmable and Native AOT-compatible, like the `net10.0` one. The unit tests run on both.

### Changed

- On .NET (`net10.0` and `net11.0`), waits that have to queue reuse pooled waiters (`IValueTaskSource`) instead of allocating a
  `TaskCompletionSource` and its `Task` each time: a contended acquisition allocated about 168 bytes, now none in
  steady state. Each lock keeps up to 16 idle waiters per waiter type. Waits with a timeout (their timer), blocking
  waits, and waits whose cancellation callback was still running are never reused. `netstandard2.0` is unchanged.
- `AsyncReaderWriterLock` reuses the list that carries a release's grants out of its lock instead of allocating one
  per release (all target frameworks). With pooled waiters, contended reader/writer acquisitions now allocate about
  0.5 bytes instead of about 150.
- Observable differences on .NET, all for patterns outside the `ValueTask` rules or relying on timing: reading a
  result twice, or through an earlier copy of the `ValueTask`, now throws `InvalidOperationException` (it used to
  return the same handle again); a `Task` made with `AsTask()` from a pending request completes one thread-pool hop
  after the grant instead of at the grant (the `ValueTask` itself still completes at the grant). Blocking with
  `.Result` on a pending request still works, and cancellation still faults with `TaskCanceledException`.
- `AsyncLock` acquires and releases an uncontended lock lock-free (one compare-and-swap each): uncontended
  lock/unlock is about a third faster (44.8 ns to 29.4 ns on Apple M1). Waiting, hand-off and FIFO order are unchanged.
- The assembly version stays 1.0.0.0; the package version is 1.1.0. See `docs/semantics.md`, "Value tasks and
  allocation".

## [1.0.0] - 2026-12-04

First release of `AlliedBits.LockFob`, targeting `net10.0` and `netstandard2.0`.

### Added

- `AsyncLock`: non-reentrant FIFO asynchronous mutex.
- `AsyncKeyedLock<TKey>`: one FIFO mutex per key, with a configurable key comparer; per-key state exists only while
  a key is held or waited on.
- `AsyncReaderWriterLock`: FIFO reader/writer lock with head batching, upgradeable read mode with atomic upgrade, and
  write-to-read downgrade.
- `ReentrantAsyncLock`: FIFO lock with explicit hierarchical reentrancy through `Scope` handles (nested
  acquisitions borrow the parent's lease), deferred release and cascade on disposal.
- Every waiting call has native cancellation and timeout (`LockAsync` throws `TimeoutException`, `TryLockAsync`
  returns an unacquired handle), plus non-waiting `TryLock` methods. Timeouts use an injectable `TimeProvider`.
- Documented check order, one winner when cancellation or timeout races a grant, token-checked handles that are safe
  to dispose twice or on another thread, release that never throws, and continuations that never run inline on the
  releasing thread.
- Documentation: `docs/semantics.md`, `docs/testing.md`, `docs/building.md`, `benchmarks/README.md`.
- Documentation site built with docfx (`docs/docfx.json`, `docs/build.ps1`): articles in `docs/articles`, the
  existing documents above, and an API reference generated from the XML documentation, whose examples are compiled
  by `DocExamplesTests`.
- Strong-named assemblies (public key token `305c608f6303f46f`); the public half of the key is in the repository and
  ordinary builds public-sign with it, release builds (`build/release.ps1`) sign with the private key. Native AOT smoke
  application with no trim or AOT warnings.
- Release scripts: `build/release.ps1` (clean-tree check, signed build, verification, code signing, package checks,
  local release branch and tag) and `build/publish.ps1` (signature check, confirmation, push to nuget.org).
- Host-application tests: the shared scenarios run inside real console, Native AOT, worker, ASP.NET Core, Blazor
  WebAssembly, WinForms, WPF, classic ASP.NET and MAUI (Windows, Mac Catalyst, iOS Simulator and Android emulator) applications (`build/test-hosts.ps1`,
  `tests/LockFob.Tests.Hosts`), locally, on ssh hosts (`build/test-remote.ps1 -Hosts`) and in CI on Windows,
  Linux and macOS (Mac Catalyst and iOS are skipped on CI until the hosted runner has a new enough Xcode, and Android because the hosted
  runner cannot run the emulator). Results are in
  `docs/platform-results.md`.

[Unreleased]: https://github.com/Allied-Bits-Ltd/LockFob/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/Allied-Bits-Ltd/LockFob/releases/tag/v1.0.0
