# Changelog

All notable changes to this project are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project follows
[Semantic Versioning](https://semver.org/).

## [Unreleased]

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
