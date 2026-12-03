# Changelog

All notable changes to this project are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project follows
[Semantic Versioning](https://semver.org/).

## [Unreleased]

### 1.0.0 (not yet released)

First release of `AlliedBits.LockFob`, targeting `net10.0` and `netstandard2.0`.

#### Added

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
- Strong-named assemblies; Native AOT smoke application with no trim or AOT warnings.
- Host-application tests: the shared scenarios run inside real console, Native AOT, worker, ASP.NET Core, Blazor
  WebAssembly, WinForms, WPF, classic ASP.NET and MAUI (Windows and Mac Catalyst) applications (`build/test-hosts.ps1`,
  `tests/LockFob.Tests.Hosts`), locally, on ssh hosts (`build/test-remote.ps1 -Hosts`) and in CI on Windows,
  Linux and macOS (Mac Catalyst is skipped on CI until the hosted runner has a new enough Xcode). Results are in
  `docs/platform-results.md`.
