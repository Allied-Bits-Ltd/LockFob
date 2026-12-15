# CLAUDE.md

Guidance for Claude (and other coding agents) working in this repository. It records the rules, conventions and
hard-won lessons of the project so far. Private, machine-specific notes (test machines, signing setup) are in
`CLAUDE.local.md`, which is git-ignored; read it too if it exists.

## The project

LockFob is a .NET library of asynchronous locks: `AsyncLock`, `AsyncKeyedLock<TKey>`, `AsyncReaderWriterLock` and
`ReentrantAsyncLock`, with FIFO fairness, native cancellation and timeouts, and `TimeProvider` support.

- NuGet package `AlliedBits.LockFob`, root namespace `LockFob`, copyright "Allied Bits Ltd.", Apache-2.0.
- Repository `github.com/Allied-Bits-Ltd/LockFob` is **public**; `main` is the default branch.
- Target frameworks: see `src/LockFob/LockFob.csproj` (.NET targets plus `netstandard2.0`). The SDK is pinned in
  `global.json`.
- Released versions and their dates are in `CHANGELOG.md` (Keep a Changelog format: `## [x.y.z] - YYYY-MM-DD`).
- The authoritative description of behaviour is `docs/semantics.md`; testing is described in `docs/testing.md`,
  building, signing and releasing in `docs/building.md`, measured results per machine in `docs/platform-results.md`.

## Non-negotiable rules

These come from the project's original brief and the owner's decisions. Do not reopen them without the owner.

- Do not copy source code, tests, comments, documentation or other implementation material from the synchronization
  libraries that were studied (Nito.AsyncEx, DotNext, AsyncKeyedLock, NeoSmart, Microsoft.VisualStudio.Threading).
- Do not add a runtime dependency on any of them. The library has no dependencies on .NET; on `netstandard2.0` only
  `System.Threading.Tasks.Extensions` and `Microsoft.Bcl.TimeProvider`. Third-party libraries are referenced only by
  `benchmarks/` as baselines.
- Do not silently weaken mutual exclusion to provide convenient reentrancy (`ReentrantAsyncLock` uses explicit,
  hierarchical scopes; there is no ambient reentrancy).
- Do not claim the library is free of concurrency bugs or formally verified. Documentation states what each test
  layer covers and what it does not.
- If a platform or runtime could not be tested, say so explicitly (see "not run" sections in
  `docs/platform-results.md`).
- Do not invent project names, package identifiers, copyright holders or ownership information.
- Stability first: performance work must never weaken a documented guarantee (FIFO, no barging, exactly-one outcome
  when cancellation races a grant, safe double/stale release, release never throws, continuations never run inline on
  the releasing thread).

## Owner workflow rules

- **Never push, open a pull request, merge, tag or publish without the owner's explicit OK** for that specific
  action. Work on a branch off `main`; the owner decides when it goes to GitHub.
- Merge PRs with a merge commit (`gh pr merge <n> --merge`), only when CI is green and the owner asked for it.
  CI runs automatically only for PRs into `main`; a PR stacked on another branch needs a manual
  `gh workflow run ci.yml --ref <branch>`.
- Commit messages: a conventional prefix (`feat:`, `fix:`, `perf:`, `test:`, `docs:`, `build:`, `ci:`, `bench:`),
  a body that explains why, and the co-author trailer the session asks for.
- Never commit: `research/`, `docs/superpowers/`, `.superpowers/`, `artifacts/`, `BenchmarkDotNet.Artifacts/`,
  `graphify-out/`, private keys (`build/*.snk` except `build/LockFob.public.snk`), `CLAUDE.local.md`, or anything
  containing passwords, tokens or API keys.
- **Privacy:** never write the owner's machine host names, user names, e-mail address or other personal details into
  committed files, commit messages, PR descriptions or issues. Refer to machines generically ("Linux x64 host",
  "Linux arm64 host", "macOS host"). Before every push, scan the outgoing tree for such names.
- Do not type passwords or handle credentials. Installs that need `sudo` on the test machines are done by the owner;
  hand them the exact commands.
- Accepting licenses (for example Android SDK licenses) and downloading toolchains are the owner's decisions.

## Repository map

| Path | What |
| --- | --- |
| `src/LockFob` | The library. `Internal/` holds the shared machinery (waiters, wait arming, queues, state). |
| `src/LockFob.Hooked` | Same sources with `LOCKFOB_TEST_HOOKS` defined: `TestHooks.Hit` call sites survive for interleaving tests. Never shipped. |
| `src/LockFob.CoyoteBuild` | Same sources with `LOCKFOB_MONITOR_SYNC`: the internal lock is a `Monitor` so Coyote can control it. Never shipped. |
| `tests/LockFob.Tests` | Unit, regression, property (CsCheck model-based), resource and pooling tests. |
| `tests/LockFob.Tests.Hooks` | Deterministic interleavings through test hooks (against the hooked build). |
| `tests/LockFob.Coyote` | Coyote systematic testing of a few scenarios (rewritten copy of the Coyote build). |
| `tests/LockFob.Stress` | Stress runner with a progress watchdog and exclusion oracles. |
| `tests/LockFob.HostScenarios`, `tests/hosts/*`, `tests/LockFob.Tests.Hosts` | Host-application tests: the same scenarios inside real console, Native AOT, worker, ASP.NET Core, Blazor WebAssembly, WinForms, WPF, classic ASP.NET and MAUI apps, driven by an xUnit orchestrator. |
| `tests/LockFob.AotSmoke` | Native AOT smoke app (no trim/AOT warnings allowed). |
| `benchmarks/LockFob.Benchmarks` | BenchmarkDotNet comparison with other libraries; validates every body before timing it. |
| `build/` | Scripts: host tests, remote runs, keys, signing, release, publish, site packaging. |
| `docs/` | docfx site sources and the reference documents. |

## Commands

```
dotnet build LockFob.slnx -c Release
dotnet test --project tests/LockFob.Tests -c Release            # Microsoft.Testing.Platform; on Windows also net481
dotnet test --project tests/LockFob.Tests -c Release --no-build --filter-class '*PoolingTests'
dotnet test --project tests/LockFob.Tests.Hooks -c Release
tests/LockFob.Coyote/bin/Release/net10.0/LockFob.Coyote.exe -showLiveOutput   # after building; prints explored schedules
dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds 60 [--context none|single|scheduler] [--starve]
pwsh build/test-hosts.ps1 [-Only <Host>] [-KeepResults]         # host-application tests on this machine
pwsh build/test-remote.ps1 -Host <ssh-alias> [-Hosts] -Label <label>   # same on a remote machine (from git archive HEAD)
dotnet run -c Release --project benchmarks/LockFob.Benchmarks -- --filter '*' [--job short]
pwsh docs/build.ps1 [-Serve]                                    # docfx site, warnings are errors
pwsh build/build-site.ps1                                       # site packaged as artifacts/site/lockfob_site.zip
pwsh build/release.ps1 [-NoSign] [-Dirty]                       # release package (owner runs the real one)
pwsh build/publish.ps1                                          # push to nuget.org (owner only)
pwsh build/push-release.ps1 [-DryRun]                           # push tag v<version> and release/v<version> (owner only)
```

Notes:

- The test projects use xUnit v3 on Microsoft.Testing.Platform: `dotnet test --project <dir>`; filters are
  `--filter-class` / `--filter-method`; exit code 8 means "no tests ran" (for example a filter that matches only one
  target framework).
- `build/test-remote.ps1` ships `git archive HEAD`: commit before a remote run, or the remote tests old code.
- Host builds are stamped with a hash of their sources; after any change to `src/LockFob`, `tests/hosts`,
  `tests/LockFob.HostScenarios`, `Directory.Build.*` or `build/test-hosts.ps1`, re-run `build/test-hosts.ps1`
  (rows of older builds fail as "stale").
- `LOCKFOB_BENCH_LIBS=LockFob` times only LockFob's rows (for comparing LockFob versions). BenchmarkDotNet refuses to
  run while another checkout of the repository exists under the repository folder (for example a worktree in
  `.claude/worktrees`): it finds two benchmark projects. Run from a checkout outside the repository folder instead.

## Code conventions

- Warnings are errors; analyzers at `latest-recommended`; code style is enforced in the build. Every source file
  starts with the two-line copyright/license header. Format numbers and strings with `CultureInfo.InvariantCulture`.
- The public API is tracked by `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` (PublicApiAnalyzers). Every public
  member has XML documentation; code examples in XML docs and the code blocks of the docs are compiled by
  `tests/LockFob.Tests/DocExamplesTests.cs`, which also checks that every documentation code block appears there
  verbatim (keep `#pragma` lines outside such blocks).
- `SyncLock` (`src/LockFob/Internal/SyncLock.cs`) is `System.Threading.Lock` on .NET 9+ and `object` elsewhere (and in
  the Coyote build). Use `lock (x)` with it.
- No `lock` block contains an `await`. Waiters are completed after leaving the lock; then disarmed (complete first,
  then disarm); release never throws.
- `TestHooks.Hit(...)` call sites exist only in the hooked build; `build/verify-package.ps1` checks that none ships.
- Strong naming: ordinary builds public-sign with the committed public key; only `build/release.ps1` signs with the
  private key (passed by path). Classic ASP.NET verifies strong names, so its test site is built with a throwaway key.

## Concurrency design (read `docs/semantics.md` first)

- Strict FIFO hand-off: a release hands ownership directly to the oldest compatible waiter; no barging. Every
  acquisition has a token; disposing a stale or repeated handle is a no-op.
- Waiters (`src/LockFob/Internal/Waiter.cs`) are `IValueTaskSource<T>` on .NET and pooled (up to 16 idle per lock and
  waiter type); `netstandard2.0` uses `TaskCompletionSource`. A waiter returns to its pool only when both the consumer
  (`GetResult`) and the completer (`CompleterDone`, after disarming) are done. Never reused: waits with a timer, waits
  whose cancellation callback was still running on another thread, failed arming, blocking waits. Per-use references
  (keyed entry, parent scope) are cleared in `ResetForReuse`.
- `AsyncLock` keeps its state in one 64-bit word (held bit, waiters bit, holder token): lock-free acquire of a free
  lock with no waiters and lock-free release when nobody waits; everything involving waiters runs under the lock.
- Keyed-lock entries exist only while a key is held or waited on and are never pooled or reused (by design).
- The reader/writer lock tracks readers by token (stale `ReadReleaser.Dispose` is harmless); reentrant scopes form a
  tree under one lock. Do not make these lock-free: that would weaken their guarantees.

## Testing expectations

- A change to library behaviour or internals is done only when these pass: unit tests (all target frameworks),
  hooks tests, Coyote, the stress runner on the `none`, `single` and `scheduler` contexts, and the host-application
  suite (locally; on the remote machines for changes that could depend on the OS or the UI context).
- New tests must be shown to fail on a deliberately broken implementation (mutation check), then pass.
- In tests, observe pending acquisitions with `.Observe()` (`tests/LockFob.Tests/Observed.cs`), not `.AsTask()`: a
  `Task` made from a pending pooled acquisition completes one thread-pool hop after the grant, so "not yet granted"
  assertions on it pass vacuously.
- Coyote: run the scenario tests against the Coyote build. Coyote cannot control `System.Threading.Lock`; an
  `Interlocked` call made while holding it lets Coyote switch tasks inside the lock and the test hangs. A lock-free
  compare-and-swap at an object's creation (for example lazy pool creation) caused the same hang; plain `??=` under a
  lock does not.
- Record new measured results, with machine, runtime and date, in `docs/platform-results.md`; list what was not run.

## Performance work

- Measure before and after on the same machine with BenchmarkDotNet's default job; the macOS test machine is quiet
  and gives the steadiest numbers (the Windows VM's contended timings drift with host load). Compare within one run.
- Contended benchmarks are dominated by the asynchronous hand-off between threads (all libraries are equal there);
  LockFob's own cost shows on uncontended paths, in allocations and in the keyed lock's per-key entries.
- Optimize in rounds; stop when a round brings no more than 10% on its targets or would weaken a guarantee.

## CI

- `.github/workflows/ci.yml`: unit tests on Windows, Linux x64/arm64 and macOS; Native AOT smoke; pack check (unsigned,
  never published); host-application jobs per OS. Actions are pinned to commit SHAs. CI has no secrets and never
  signs or publishes.
- `.github/dependabot.yml`: weekly NuGet and GitHub Actions update PRs with a 14-day cooldown, grouped by purpose
  (a change to the two `netstandard2.0` runtime dependencies is its own PR: it alters the package's dependency range).
  Dependabot PRs go through the same CI and the same "merge only on the owner's OK" rule as any other PR.
- Host test steps have a 15-minute step timeout below the 30-minute job limit so a hang still uploads its evidence.
- On macOS CI, Mac Catalyst and iOS are skipped until the runner's Xcode is new enough, and Android always (no nested
  virtualization). The allow-list is in `build/test-hosts.ps1` with evidence comments.
- On macOS the browser launcher runs the headless browser in its own process group: killing a headless Edge that
  shared the test runner's process group made the macOS host job hang or die with SIGHUP (fixed in PR #8).

## Release

- `build/release.ps1` (Windows): clean-tree check, private key matches `build/LockFob.public.snk`, clean Release build,
  `sn -vf` on every `LockFob.dll`, Authenticode and NuGet signing through private signing commands outside the
  repository (`sign.ps1` calls them; it never handles passwords), package checks, local `release/v<version>` branch and
  `v<version>` tag. `build/publish.ps1` checks signatures, asks for confirmation and pushes with the API key stored by
  `nuget setapikey <key> -Source https://api.nuget.org/v3/index.json` (nuget.exe; the .NET CLI has no `setapikey`);
  the script pushes with nuget.exe, because `dotnet nuget push` did not get a usable key from what nuget.exe stored;
  `build/publish.ps1 -CheckKey` checks the stored key without publishing (it re-pushes an already published version,
  which nuget.org answers with 409 for an accepted key and 403 for a rejected one). `build/push-release.ps1` then
  pushes the tag and the release branch (same commit, in origin/main's history, version published; never forced). Both are the owner's to run; pushing the tag and branch needs the owner's OK.
- The changelog entry gets its release date (`## [x.y.z] - YYYY-MM-DD`) before the release build.

## graphify

This project has a graphify knowledge graph at graphify-out/.

Rules:
- Before answering architecture or codebase questions, read graphify-out/GRAPH_REPORT.md for god nodes and community structure
- If graphify-out/wiki/index.md exists, navigate it instead of reading raw files
- For cross-module "how does X relate to Y" questions, prefer `graphify query "<question>"`, `graphify path "<A>" "<B>"`, or `graphify explain "<concept>"` over grep — these traverse the graph's EXTRACTED + INFERRED edges instead of scanning files
- After modifying code files in this session, run `graphify update .` to keep the graph current (AST-only, no API cost)
