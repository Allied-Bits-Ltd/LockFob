# LockFob benchmarks

BenchmarkDotNet suite comparing LockFob with other .NET async-lock libraries. Third-party libraries are referenced
by this project only, as baselines (never by `src/` or `tests/`); this project is not packable.

## Run

```
dotnet run -c Release --project benchmarks/LockFob.Benchmarks -- --filter * --job short
```

Omit `--job short` for the default (slower, tighter) job. Useful variants:

- `--validate-only` runs only the validation pass and exits.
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

## Scenarios

| Class | Scenario |
|---|---|
| `MutexUncontendedBench` | 1000 sequential lock/unlock cycles, single thread, synchronous completion |
| `MutexContentionBench` | 16384 critical sections split over 2 (low), 8 (medium) or 64 (high) workers; time includes joining all workers |
| `MutexCancelBench` | 256 queued waiters, 3/4 cancelled at once, the rest acquire in turn after the holder releases |
| `MutexTimeoutBench` | 64 timed waiters expire (10 ms) behind a holder, then 64 long-timeout waiters acquire in turn |
| `KeyedBench` | 8 workers x 2048 ops: one hot key, uniform over 1024 keys, 16384 never-reused keys (entry churn) |
| `RwBench` | 8 workers x 2048 ops: read-heavy (5% writes), write-heavy (80% writes), single-thread read+write cycle |

The critical section is a short fixed spin in all contended scenarios, so results mostly reflect lock overhead and
hand-off behaviour, not user work.

## Reading the labels

The `Lib` column carries a semantics label in brackets. Compare like with like:

- **FIFO / unordered**: whether waiters are granted in arrival order. SemaphoreSlim is FIFO only for async-only
  waiters. `ordering unspecified` / `ordering per library` means this suite makes no ordering claim for that library.
- **reentrant / non-reentrant**: LockFob's `ReentrantAsyncLock` uses explicit scopes; NeoSmart's lock is
  reentrant through ambient async context. Non-reentrant locks do strictly less work and are not comparable to
  reentrant ones.
- **exact-key / striped**: the keyed locks (`LockFob.Keyed`, `AsyncKeyedLock`) lock exactly the requested key.
  The hand-rolled `Striped SemaphoreSlim x64` baseline maps keys onto 64 semaphores, so unrelated keys can block
  each other; it is a lower-cost approximation, not an equivalent.
- **timeout emulated by CTS**: the library has no (usable) timeout API, so the adapter creates a
  `CancellationTokenSource` per timed wait. That cost is part of the measurement for that library.

Other notes: all adapters return a uniform struct handle through a pooling `ValueTask` builder so the adapter layer
adds no steady-state allocation; the cancellation scenario throws `OperationCanceledException` in every library;
the timeout scenario includes about 10 ms of timer latency by design.
