# Testing

LockFob is tested in several layers. Each finds a different kind of problem, and none of them is a proof of
correctness; this page says what each one does and what it does not. Results per platform are recorded in
[platform-results.md](platform-results.md).

Run the main suite from the repository root (on Windows it runs `net11.0`, `net10.0` and `net481`, elsewhere `net11.0` and `net10.0`):

```
dotnet test --project tests/LockFob.Tests -c Release
```

## Layers

### Unit and regression tests (`tests/LockFob.Tests`)

One class group per primitive: acquisition, release, FIFO order, cancellation and timeout (with `FakeTimeProvider`,
so no test depends on wall-clock time), argument validation and timeout boundaries, check order, handle misuse,
disposal on other threads, execution-context isolation, and regression tests for defects found during development
and review. Internal pieces (validation, wait queue, arming of cancellation and timers) have their own tests.

Covers: the documented behaviour of each public member, on the scenarios the authors thought of.
Does not cover: schedules nobody wrote a test for; real concurrency beyond what the tests spawn.

### Hooked deterministic interleavings (`tests/LockFob.Tests.Hooks`)

The library sources are compiled a second time into `LockFob.Hooked` with `LOCKFOB_TEST_HOOKS` defined (not
packaged). The hooks are calls at points between a lock's critical sections (for example after a waiter is enqueued
and before it is armed, or after a release dequeues a waiter and before it is completed). A test installs an action
at a hook point and runs it synchronously on the thread that reaches it, which forces one specific interleaving
every time, such as a cancellation landing exactly between enqueue and arming, or a timeout racing a grant.

Covers: the specific races the hooks expose, deterministically and repeatably.
Does not cover: interleavings at points that have no hook, or inside a critical section; the hooked build is not the
shipped binary.

### Model-based property tests (`tests/LockFob.Tests/Properties`, net10.0 only)

CsCheck generates random operation sequences (acquire with each overload, cancel, advance the fake clock, release,
upgrade and so on). Each sequence is run, from a single thread, both against the real primitive and against a small
sequential reference model of the documented semantics. After every operation the outcome of every request and the
primitive's snapshot properties must equal the model's. Failures are shrunk, and the message carries the seed and
the operation trace.

Covers: a large space of single-threaded sequences against an independent statement of the rules.
Does not cover: true concurrency, and anything the model shares a misunderstanding about, since the model was
written by the same people as the code.

### Coyote systematic testing (`tests/LockFob.Coyote`, net10.0 only)

See [Systematic testing](#systematic-testing) below: Microsoft Coyote explores task schedules of a few small
scenarios on a rewritten copy of the library (built with a `Monitor` as the internal lock, which Coyote controls).
It is a bug-finder with documented blind spots (it does not control real timers or some task APIs).

### Stress runner with watchdog (`tests/LockFob.Stress`)

A console program that runs scenarios concurrently for a chosen time: mutex fork/join, keyed churn, mixed
reader/writer, upgrades, reentrant trees and a cancellation storm. Each scenario carries an exclusion oracle (an
inside-counter checked by every holder) and a quiescence check at the end (nothing held, nothing queued, keyed count
zero). Scenarios can run on the thread pool, on a single-threaded `SynchronizationContext` or on a custom
`TaskScheduler`, and with a starved thread pool. A watchdog thread outside the pool watches progress; when progress
stops it prints the internal state dumps and reports a deadlock only if a dump shows a waiter that the grant rule
should already have granted (confirmed by a second dump). Other stalls are reported as environmental and the run
continues. Exit codes distinguish oracle violations, deadlocks and hangs.

```
dotnet run -c Release --project tests/LockFob.Stress -- --scenario all --seconds 60
```

Known blind spot: a lost wake-up of a "ghost holder" (a waiter that was dequeued and recorded as the holder, but
whose task never completed) looks like a slow holder. The watchdog then reports an environmental stall (exit code 0)
or, if other work keeps progressing, nothing at all. That failure class is covered by the unit and hooked
interleaving tests, not by the stress watchdog.

Covers: real multi-threaded interleavings over time, on whatever machine runs it.
Does not cover: anything that does not occur during the run; a clean run shows that no violation was observed, not
that none exists. Results depend on core count, OS and runtime.

### Resource and context tests (`ResourceTests`, `ContextTests`)

Resource tests check that nothing a wait attaches (queue node, cancellation registration, timer, keyed entry)
outlives the wait: for example, 100,000 cancelled waiters leave the lock empty and the waiters collectable (checked
with weak references while the lock is still alive). Context tests run small scenarios of every primitive under a
single-threaded `SynchronizationContext` and under a non-default `TaskScheduler` and require that every continuation
returns to that context and every scenario completes.

Covers: retention and context-independence for the scenarios written.
Does not cover: other garbage-collector behaviour, or contexts with different rules.

### Benchmark validation (`benchmarks/LockFob.Benchmarks`)

Before anything is timed, every benchmark body runs once under an exclusion oracle with scenario postconditions; a
violation in LockFob stops the run. This guards against benchmarking something that is wrong, and nothing more. See
[benchmarks/README.md](../benchmarks/README.md).

### Documentation examples (`DocExamplesTests`)

Compiles and runs the C# examples in `README.md` and `docs/semantics.md`, and fails if a C# block in either file
differs from the tested code.

### Native AOT smoke test (`tests/LockFob.AotSmoke`)

A small console app that exercises every primitive; it is published with Native AOT and must produce no trim or AOT
warnings and exit with code 0. See [building.md](building.md).

## Host-application tests

### What and why

The unit, hooks, Coyote and stress layers run inside a test runner, where `SynchronizationContext.Current` is null
and the thread pool has its default settings. Applications are different: a UI thread has a single-threaded context,
a classic ASP.NET request has its own context, a browser has a single-threaded WebAssembly runtime, a server uses
server GC, and a host may restrict the thread pool. The host-application tests run the same scenarios inside real
applications of each kind. They check that the library works there and that waiters resume on the right context.
For example, a waiter queued on the UI thread and released from a thread-pool thread must resume on the UI thread,
not inline on the releaser's thread.

| Host (`tests/hosts`, `tests/LockFob.AotSmoke`) | Variants | Platforms | Extra scenarios |
| --- | --- | --- | --- |
| Console | `default`, `servergc`, `restricted-pool` | all | parallel contention |
| Aot (Native AOT) | `default` | all | — |
| Worker (Generic Host) | `default` | all | contending services, shutdown cancels waits |
| AspNetCore | `default` | all | keyed and reader/writer request bursts, starved pool, aborted requests |
| BlazorWasm (headless Edge, Chrome or Firefox) | `default` | all | — |
| WinForms, Wpf | `net10`, `net481` | Windows | UI-context scenarios |
| ClassicAspNet (IIS Express) | `net481` | Windows | keyed and reader/writer request bursts, aborted requests |
| Maui | `windows`, `maccatalyst`, `iossimulator`, `android` | Windows, macOS | UI-context scenarios |

Every host runs the common scenarios of `tests/LockFob.HostScenarios`, which uses only the public API: contention,
cancellation and timeout, `TryLock` while held, reader/writer upgrade and downgrade, reentrant nesting, and
cross-thread release for each of the four primitives. The cross-thread release scenarios queue waiters on the host's
context and release them from a thread-pool thread: an `AsyncLock` waiter; a batch of readers released by a writer,
an upgrade and a writer released by a reader (`AsyncReaderWriterLock`); a keyed waiter; and a nested wait and a
stranger released by disposing a child and a top-level scope (`ReentrantAsyncLock`). Each waiter must resume on the
host's context and never inside the releasing `Dispose()`. Each host writes a JSON report with the runtime,
architecture, the library target framework it loaded, whether dynamic code is supported, the synchronization context
type, and the result of each scenario. The xUnit orchestrator `tests/LockFob.Tests.Hosts` starts each host and reads
its report. It produces one test row per host and scenario, and it fails a row when:

- a scenario fails, or reports itself skipped while its catalog entry does not allow that skip (no entry allows one
  today);
- the catalog (`HostCatalog.cs`) expects a scenario that is missing from the report;
- the context type, the library target, the runtime (.NET Framework for the `net481` variants), the dynamic-code flag
  (false for Native AOT) or the browser flags differ from the catalog. Such a host-level problem fails the host row
  and every scenario row of that host;
- the host binaries are stale: each manifest row carries a fingerprint of the host sources, and a row whose
  fingerprint no longer matches fails with "host builds are stale; re-run build/test-hosts.ps1";
- the host crashes, in which case the failure carries the exit code and the output tail;
- the host hangs. Watchdogs bound every run: each scenario has 30 seconds inside the host; a host process or macOS
  app is killed after 5 minutes, a browser after 3 minutes; the server drivers give a request burst 30 seconds, the
  starved-pool scenario 3 minutes, a status poll 60 seconds and server start-up 60 seconds. A macOS app that writes a
  complete report but does not exit also fails.

Assertions are never timing-based: the timeouts are watchdogs only. The host rows run alone, never concurrently with
the orchestrator's self-tests.

### Running

```
pwsh build/test-hosts.ps1                     # build every host this OS expects, write the manifest, run the tests
pwsh build/test-hosts.ps1 -Only Console -NoTest
pwsh build/test-hosts.ps1 -KeepResults        # also keep results and each host's report under artifacts/hosts-results/
pwsh build/test-remote.ps1 -Host <ssh-host> -Hosts -Label linux-x64
```

`build/test-hosts.ps1` builds or publishes each expected host variant to `artifacts/hosts/` and writes
`artifacts/hosts/manifest.json`, recording each variant as built, failed with a reason, or skipped with an allow-listed
reason. It then runs `dotnet test --project tests/LockFob.Tests.Hosts`, and it exits non-zero if a build or a test
failed. Without a manifest, as in a plain `dotnet test` of the solution, every host row is an explicit skip:
"host apps not built; run build/test-hosts.ps1". The orchestrator's self-tests still run then: a plain
`dotnet test` of `LockFob.Tests.Hosts` builds the Console host into a temporary folder (unless an up-to-date build is
in `artifacts/hosts/`) and may start a headless browser.

`build/test-remote.ps1 -Hosts` ships `git archive HEAD` to an ssh host and runs `build/test-hosts.ps1 -KeepResults`
there. It fetches the manifest, the test results and the host reports back to `artifacts/remote/<label>/`, then
deletes the remote work directory. The strong-name key policy is the same as for the other remote runs (see the
script header). PowerShell 7 must be installed on the host. The script looks for it on `PATH` and in the usual
install locations, preview builds included.

Requirements: the .NET 11 SDK (pinned in `global.json`) and the .NET 10 runtime on every machine (the hosts, the
Native AOT smoke app, Coyote and the stress runner target `net10.0`). Windows also needs the .NET Framework 4.8.1 targeting pack, IIS
Express for ClassicAspNet, and the MAUI workload with the Windows App SDK. macOS needs the `maui-maccatalyst` and
`maui-ios` workloads, the Xcode version they require, and an iOS Simulator runtime (Xcode > Settings > Components).
The iOS host runs on a simulator device named "LockFob host (iPhone)", created on first use with the newest iOS
runtime; the user's own simulators are not touched. The Android host (expected on macOS only, for now) needs the
`maui-android` workload, a JDK, and the Android SDK (`ANDROID_HOME`, `ANDROID_SDK_ROOT` or `~/Library/Android/sdk`)
with `platform-tools`, `emulator`, `cmdline-tools` and a system image of the machine's ABI. It runs on a headless
emulator of a virtual device named `LockFob_host`, created on first use from the newest installed system image, with
a 2 GB data partition; the app cannot be given environment variables, so it writes its report to its own external
storage, which the launcher reads with `adb`. BlazorWasm needs Edge, Chrome or Firefox; snap-packaged
Firefox on Ubuntu is supported. Native AOT needs the platform toolchain: on Linux, clang or gcc and the development
packages the runtime links against (zlib, OpenSSL and Brotli on Ubuntu's own .NET build).

Strong naming: host builds public-sign like every other build (see [building.md](building.md#strong-naming)), except
the ClassicAspNet site. Classic ASP.NET verifies strong-name signatures, so it cannot load public-signed assemblies;
`build/test-hosts.ps1` builds that site fully signed with a throwaway key generated for the build. The .NET Framework
WinForms and WPF hosts load the public-signed assemblies (strong-name bypass for full-trust applications).

### Environments and allow-lists

`-Environment` defaults from the OS: `local-windows`, `local-linux` or `local-macos`, and `ci-*` when `CI=true`.
`$ExpectedHosts` in the script lists the variants each environment must build. A variant that cannot be built fails,
unless the environment's `$AllowedSkips` lists it with a reason. A skip may depend on a prerequisite check, and then
it applies only while that prerequisite is missing; a prerequisite probe that fails (for example `dotnet workload
list` exiting non-zero) fails the variant as "failed (probe error)" and is never skipped. The current entries are:

- `ci-windows`: `ClassicAspNet/net481`, when IIS Express is not installed on the hosted runner. On the first CI runs
  `windows-latest` had IIS Express, so the host was built and run.
- `ci-macos`: `Maui/maccatalyst`, while the runner's Xcode is older than the Mac Catalyst workload requires (the
  first CI runs found Xcode 26.6 at most on `macos-latest`, the workload needs 27.2). The skip lifts by itself once the
  image has a new enough Xcode.
- `ci-macos`: `Maui/iossimulator`, for the same reason (the iOS workload requires the same Xcode).
- `ci-macos`: `Maui/android`, while the Android workload or SDK is missing, which the CI job does not install: GitHub's
  arm64 macOS runners have no nested virtualization, which the Android emulator needs.

Add an entry only with recorded evidence, in a comment next to it.

### Adding a host

1. Create the app under `tests/hosts/LockFob.Host.<Name>/`. It inherits `tests/hosts/Directory.Build.props` and
   references `LockFob.HostScenarios`. Do not add it to `LockFob.slnx`. The app runs `ScenarioRunner` with
   `HostSettings` from the environment and writes the report.
2. Add a `HostEntry` to `HostCatalog.cs` with the platform, the expected context type, the scenarios and the
   launcher kind (process, server, IIS Express, browser or macOS app).
3. Add its build to `$HostBuilds` in `build/test-hosts.ps1`, and add the variants to `$ExpectedHosts` for each
   environment.
4. Run `pwsh build/test-hosts.ps1 -Only <Name>`, then the full script.

Results per machine are in [platform-results.md](platform-results.md#host-application-tests).

## Continuous integration

`.github/workflows/ci.yml` runs on pushes and pull requests to `main`, and can be started manually
(`workflow_dispatch`). A newer run for the same ref cancels an older one only for pull requests. A test job on `windows-latest`, `ubuntu-latest`,
`ubuntu-24.04-arm` and `macos-latest` builds `LockFob.slnx` in Release and runs `LockFob.Tests` (plus `net481` on
Windows), `LockFob.Tests.Hooks`, `LockFob.Coyote` and the 60-second stress run; test results and logs are uploaded
when a job fails. A separate job installs clang and the zlib headers, then publishes and runs the Native AOT smoke app on
`ubuntu-latest`; the job fails if the toolchain is still missing. A Windows job packs the library, runs `build/verify-package.ps1`
and uploads the package as `UNSIGNED-NOT-FOR-RELEASE-nupkg`.
Three host-application jobs (`hosts-windows`, `hosts-linux`, `hosts-macos`) run `build/test-hosts.ps1` with the
`ci-*` environment and upload the manifest, test results and host reports (see
[Host-application tests](#host-application-tests)). On Linux CI, Chromium-family browsers run without their sandbox
(the hosted runner's Edge sandbox helper is not set up); the macOS job selects the newest Xcode on the image. Results
of the first runs are in [platform-results.md](platform-results.md#host-application-tests).

On macOS the browser launcher starts the browser in a process group of its own (through `/bin/sh` with job control)
and kills that whole group when the run ends. Started directly, a headless Edge shared the test runner's process
group, and killing it sometimes brought the test run down with it: the `hosts-macos` job hung until its 30-minute
limit in 3 of 12 runs, without logs. Diagnosed on 2026-12-05 with a temporary watchdog wrapper on CI (12 runs: every
failure happened while the self-test that kills a browser was running); with the browser in its own group, 12 of 12
further runs passed.

CI has no access to the private strong-name key or to any code-signing certificate and references no secrets: its
builds public-sign with the committed public key (see [building.md](building.md#strong-naming)). Packages from CI are for checking the packaging pipeline only;
release packages are built and signed by the owner (see [building.md](building.md)). CI never publishes.

## What the layers do not establish

Together these layers raise confidence; they do not verify the library formally, and they were run on the platforms
listed in [platform-results.md](platform-results.md), not on every platform the target frameworks can run on.

## Systematic testing

Spike: Microsoft Coyote 1.7.11 (`Microsoft.Coyote`, `Microsoft.Coyote.Test`, local tool `microsoft.coyote.cli`
via `dotnet-tools.json`), project `tests/LockFob.Coyote` (net10.0 only).

**How it runs.** The tests reference `src/LockFob.CoyoteBuild`: the same sources, built as `LockFob.dll` with
`LOCKFOB_MONITOR_SYNC` defined, so the internal lock is a `Monitor` (`lock` on an object) instead of
`System.Threading.Lock`. Coyote rewrites `Monitor`, `Interlocked` and `Volatile` into controlled versions but has no
counterpart for `System.Threading.Lock`: with it, a scheduling point Coyote inserts at an `Interlocked` call made
while a task holds the lock lets another task block on that lock for real, and the test hangs (observed when
`AsyncLock` gained its lock-free fast path). Mutual exclusion is the same with either lock. An MSBuild target
(`CoyoteRewrite`) copies fresh `LockFob.dll` and `LockFob.Coyote.dll` into the Coyote project's own output
directory and runs `dotnet coyote rewrite` on those copies. Other projects and
`src/LockFob/bin` are never touched (verified: the shipped output has no Coyote rewriting types). Tests use
`TestingEngine` with 100 iterations each, fixed seed, `FakeTimeProvider` for all time.

**Result: Coyote controls task/continuation scheduling, and (with the `Monitor` build) the critical sections and
atomic operations inside them, with caveats.**

| Test | Iterations | Result |
| --- | --- | --- |
| `Mutex_ForkJoin_NoOverlap` (3 workers, `AsyncLock`) | 100 (100 unique schedules) | 0 bugs |
| `Keyed_CancelVsGrant_NoLeak` (cancel racing release, `AsyncKeyedLock`) | 100 (88 unique) | 0 bugs |
| `Timeout_VsGrant_NoLeak` (timed wait vs release vs fake-clock advance) | 100 (88 unique) | 0 bugs |
| `Deliberate_Bug_IsFound` (test double that skips the lock for one worker) | 100 | bug found |

Deliberate library mutation (temporary, reverted, never committed): in `MutexState.ReleaseLocked`, handing off to
a waiter without recording the new holder (`HolderToken = 0`). Coyote reported the failure on the first explored
schedule of the mutex test and within 3 schedules of the keyed test.

**Controlled** (observed: Coyote reported controlled operations and many distinct schedules): `Task.Run`,
`Task.Yield`, `await` continuations, `Task.WhenAll(Task[])`, `TaskCompletionSource` (rewritten to Coyote's
type, including `RunContinuationsAsynchronously` completions), and, because cancellation callbacks and
`FakeTimeProvider` timer callbacks run synchronously on whichever controlled task calls `Cancel()` / `Advance()`,
the interleavings of those callbacks with lock operations were explored.

**Not controlled / caveats** (evidence: Coyote's "uncontrolled invocations" report and inspection of the rewritten
assemblies):

- `System.Threading.Lock` is not rewritten (Coyote has no counterpart for it), which is why the tests use the
  `Monitor` build. In the rewritten `LockFob.dll` of that build, the type references to `Monitor`, `Interlocked` and
  `Volatile` point to `Microsoft.Coyote.Rewriting.Types.Threading` (checked with a metadata reader), so Coyote also
  explores interleavings inside critical sections and at the lock-free fast paths' atomic operations. (Earlier runs,
  against the `System.Threading.Lock` build, explored only interleavings between critical sections: 95, 73 and 67
  unique schedules.)
- `ExecutionContext.SuppressFlow/RestoreFlow` (used when arming CT registrations/timers) are reported uncontrolled;
  they are not scheduling points.
- `Task.WhenAll(params ReadOnlySpan<Task>)` (the .NET 10 overload) is reported uncontrolled; tests must pass arrays.
- Real `TimeProvider` timers (threadpool) are uncontrolled; only the `FakeTimeProvider` path was tested.
- Fixed seed (12345): runs are reproducible but always explore the same 100 schedules; vary the seed to explore more.
- Only 3 scenarios, 3 tasks each, were tried; this is evidence of a useful tool, not proof of correctness.
- The `TestingEngine` prints an "Unhandled exception" trace from a controlled thread for the deliberate-bug test;
  the test still passes.

**Recommendation: run it in CI on every platform (it is net10.0 only), alongside the existing property tests and hook-based
interleavings.** It runs in about 2 seconds, found an injected mutual-exclusion bug immediately, and adds
scheduling-order coverage the other suites do not have. Treat it as a bug-finder, not a verification tool.

**Guard test.** `LockFob_Assembly_IsRewritten` fails if the loaded `LockFob.dll` has no assembly reference to
`Microsoft.Coyote`, which Coyote's rewriter adds to every assembly it rewrites (the shipped build output has none).
`Deliberate_Bug_IsFound` alone only proves the test assembly is controlled.

**Re-running the library-mutation check.** In `src/LockFob/Internal/MutexState.cs`, line 84 (`ReleaseLocked`),
replace `grantedToken = HolderToken = NextToken();` with `grantedToken = NextToken(); HolderToken = 0;`, run
`dotnet test --project tests/LockFob.Coyote -c Release`. Expected: `Mutex_ForkJoin_NoOverlap` and `Keyed_CancelVsGrant_NoLeak`
fail (verified; the mutex test fails on the first schedule). Revert with `git checkout` afterwards; never commit it.

**Contributor notes.**
- The project is net10.0-only and is run per project (`dotnet test --project tests/LockFob.Coyote -c Release`), not via a
  solution-wide `-f net481`. Building it (including `dotnet build LockFob.slnx`) runs `dotnet tool restore` from the
  repo root, then `dotnet coyote rewrite`, so no manual restore is needed on a fresh clone.
- The Coyote CLI (`dotnet-tools.json`, `rollForward: false`) targets .NET 8 and needs a .NET 8 runtime installed.
- Telemetry: the rewrite target, a module initializer in the test assembly and `Configuration.WithTelemetryEnabled(false)`
  all opt out. For manual `dotnet coyote ...` invocations set `COYOTE_CLI_TELEMETRY_OPTOUT=1` yourself.
