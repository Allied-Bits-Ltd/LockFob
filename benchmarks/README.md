# LockFob benchmarks

BenchmarkDotNet suite comparing LockFob with other .NET async-lock libraries. Third-party libraries are referenced
by this project only, as baselines (never by `src/` or `tests/`); this project is not packable.

## Run

```
dotnet run -c Release --project benchmarks/LockFob.Benchmarks -- --filter * --job short
```

Omit `--job short` for the default (slower, tighter) job. Useful variants:

- `--validate-only` runs only the validation pass and exits.
- `LOCKFOB_BENCH_LIBS=LockFob` (environment variable; comma-separated name prefixes) times only the listed libraries,
  for comparing versions of LockFob. Validation still covers every library.
- `--filter "*MutexContention*"` runs one scenario family (standard BenchmarkDotNet filters).

Results land in `BenchmarkDotNet.Artifacts/` (git-ignored). Numbers depend on hardware, OS and runtime; always
quote the machine and runtime they were measured on.

## Validation comes first

Before anything is timed, every benchmark body runs once under an inside-counter exclusion oracle (mutex, per-key,
reader/writer variants) plus scenario postconditions (no waiter acquires while the holder still holds, cancelled
waiters stay cancelled, no keyed entries leak, no hang within a 30 s watchdog). The same code path is then timed
without the oracle.

- A violation in LockFob prints `LOCKFOB VIOLATION`, nothing is timed, and the process exits with code 1.
- A violation in a third-party library prints `THIRD-PARTY VIOLATION`, is listed in the summary and written to
  `BenchmarkDotNet.Artifacts/validation-results.tsv`, and does not fail the run. Timings for such a case are not
  meaningful. A library that hangs in a scenario is excluded from that scenario's timed run (see the comment in
  `Benchmarks.cs`).

A third category, `NOTE`, marks a documented library behaviour that is not a defect (see Known findings); it is
printed and recorded separately and does not abort the run.

What the oracle can and cannot see: contended bodies hold the critical section for a short fixed spin, so overlap
would plausibly be caught. The uncontended bodies are single-threaded and only validate postconditions (no throw,
no hang). The keyed churn body uses never-reused keys, so its per-key oracle cannot fire; validation therefore adds
a churn pre-pass (`KeyedChurnContended`) in which every worker steps through the same sequence of keys, so each key
is created, contended and removed while the oracle runs (plus an entry-leak check for LockFob.Keyed).

## Scenarios

| Class | Scenario |
|---|---|
| `MutexUncontendedBench` | 1000 sequential lock/unlock cycles, single thread, synchronous completion |
| `MutexContentionBench` | 16384 critical sections split over 2 (low), 8 (medium) or 64 (high) workers; time includes joining all workers |
| `MutexCancelBench` | 256 queued waiters, 3/4 cancelled at once, the rest acquire in turn after the holder releases |
| `MutexTimeoutBench` | 64 timed waiters expire (10 ms) behind a holder, then 64 long-timeout waiters acquire in turn |
| `KeyedBench` | 8 workers x 2048 ops: one hot key, uniform over 1024 keys, 16384 never-reused keys (entry churn) |
| `RwBench` | 8 workers x 2048 ops: read-heavy (5% writes), write-heavy (80% writes), single-thread read+write cycle (the unit of the uncontended row is one read+write cycle, i.e. two acquisitions) |

The critical section is a short fixed spin in all contended scenarios, so results mostly reflect lock overhead and
hand-off behaviour, not user work.

## Reading the labels

The `Lib` column carries a semantics label in brackets. Compare like with like:

- **FIFO / unordered**: whether waiters are granted in arrival order. SemaphoreSlim is FIFO only for async-only
  waiters. `ordering unspecified` / `ordering per library` means this suite makes no ordering claim for that library.
- **reentrant / non-reentrant**: LockFob's `ReentrantAsyncLock` uses explicit scopes; NeoSmart's lock is
  reentrant through ambient async context. Non-reentrant locks generally do less work; reentrant and non-reentrant
  rows are not directly comparable.
- **exact-key / striped**: the keyed locks (`LockFob.Keyed`, `AsyncKeyedLock`) lock exactly the requested key.
  The hand-rolled `Striped SemaphoreSlim x64` baseline maps keys onto 64 semaphores, so unrelated keys can block
  each other; it is a lower-cost approximation, not an equivalent.
- **timeout emulated by CTS**: the library has no (usable) timeout API, so the adapter creates a
  `CancellationTokenSource` per timed wait. That cost is part of the measurement for that library.

Other notes: all adapters return a uniform struct handle through a pooling `ValueTask` builder so the adapter layer
is intended to add none; the cancellation scenario throws `OperationCanceledException` in every library;
the timeout scenario includes about 10 ms of timer latency by design.

## Known findings

- NeoSmart.AsyncLock 3.2.1: observed in this repository's validation harness (`dotnet run -c Release --project
  benchmarks/LockFob.Benchmarks -- --validate-only`, NeoSmart.AsyncLock 3.2.1, observed on 2026-12-02): with 64 or more
  waiters, a mass cancellation immediately followed by a release left the remaining waiters pending although the lock
  was free. It was also reproduced outside the oracle, in the harness's own workload code. This was observed only in
  that harness and has not been reported upstream; no wider claim about the library is made. The library is excluded
  from `MutexCancelBench`, which would otherwise hang.
- SemaphoreSlim: cancel/grant race. A waiter whose token was cancelled before the release can still be granted the
  semaphore, so the amount of work in the cancellation scenario varies from run to run. That row is not like-for-like
  with LockFob, where the outcome is deterministic.
