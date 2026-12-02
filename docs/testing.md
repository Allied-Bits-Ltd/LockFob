# Testing

## Systematic testing

Spike: Microsoft Coyote 1.7.11 (`Microsoft.Coyote`, `Microsoft.Coyote.Test`, local tool `microsoft.coyote.cli`
via `dotnet-tools.json`), project `tests/LockFob.Coyote` (net10.0 only).

**How it runs.** An MSBuild target (`CoyoteRewrite`) copies fresh `LockFob.dll` and `LockFob.Coyote.dll` into the
Coyote project's own output directory and runs `dotnet coyote rewrite` on those copies. Other projects and
`src/LockFob/bin` are never touched (verified: the shipped output has no Coyote rewriting types). Tests use
`TestingEngine` with 100 iterations each, fixed seed, `FakeTimeProvider` for all time.

**Result: Coyote controls the scheduling that matters for this library, with caveats.**

| Test | Iterations | Result |
| --- | --- | --- |
| `Mutex_ForkJoin_NoOverlap` (3 workers, `AsyncLock`) | 100 (95 unique schedules) | 0 bugs |
| `Keyed_CancelVsGrant_NoLeak` (cancel racing release, `AsyncKeyedLock`) | 100 (73 unique) | 0 bugs |
| `Timeout_VsGrant_NoLeak` (timed wait vs release vs fake-clock advance) | 100 (67 unique) | 0 bugs |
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

- `System.Threading.Lock` and `lock`/`Monitor` are not rewritten (no Monitor/Lock support in `Microsoft.Coyote.dll`;
  `EnterScope` remains a plain call in the rewritten `LockFob.dll`). This is harmless here: Coyote runs one
  controlled task at a time and the library never blocks or yields while holding its monitor, so the monitor is
  never contended. Coyote therefore explores interleavings only BETWEEN critical sections, not inside them.
- `ExecutionContext.SuppressFlow/RestoreFlow` (used when arming CT registrations/timers) are reported uncontrolled;
  they are not scheduling points.
- `Task.WhenAll(params ReadOnlySpan<Task>)` (the .NET 10 overload) is reported uncontrolled; tests must pass arrays.
- Real `TimeProvider` timers (threadpool) are uncontrolled; only the `FakeTimeProvider` path was tested.
- Only 3 scenarios, 3 tasks each, were tried; this is evidence of a useful tool, not proof of correctness.
- Coyote 1.7.11 prints "Anonymized telemetry is enabled"; the project's rewrite target sets
  `COYOTE_CLI_TELEMETRY_OPTOUT=1`, but test runs themselves are not opted out unless the variable is set.
- The `TestingEngine` prints an "Unhandled exception" trace from a controlled thread for the deliberate-bug test;
  the test still passes.

**Recommendation: adopt in CI (net10.0 job only), alongside the existing property tests and hook-based
interleavings.** It runs in about 2 seconds, found an injected mutual-exclusion bug immediately, and adds
scheduling-order coverage the other suites do not have. Treat it as a bug-finder, not a verification tool.
