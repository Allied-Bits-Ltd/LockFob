# Platform results

Results of `build/test-remote.ps1` (and, for Windows, the same steps run in place) against commit `2e8a5bb`
(branch `v1`), run on 2026-12-03. Each host ran, in order: `LockFob.Tests` (Release), `LockFob.Tests.Hooks`
(Release), `LockFob.Coyote` (Release), then `LockFob.Stress --scenario all --seconds 300`. Test runs use
`dotnet test --project <dir> -c Release`. These runs show that the suites passed on these hosts on this date; they are
not a claim about any other platform, runtime version or load.

The three remote hosts ran the `git archive HEAD` of `2e8a5bb` (exactly the committed tree). The Windows run used
the working tree in place, not an archive; at that time the tree was at `2e8a5bb` with no uncommitted changes other
than the `dotnet test --project` wording edit in `docs/testing.md` and the then-untracked `build/test-remote.ps1`
(no library or test sources differed from `2e8a5bb`).

"Max stall" is the longest time any stress operation went without progress, as measured by the runner's watchdog
(stall limit 20 s); `<0.1s` is the runner's resolution floor. "Violations" are oracle violations reported by the
stress scenarios (mutual-exclusion, ownership, quiescence checks); "environmental stalls" are watchdog stalls the
runner attributes to the host rather than to the library.

| Host | OS / arch | SDK | Runtime used | CPUs |
| --- | --- | --- | --- | --- |
| Local | Windows 11 Pro 10.0.26340, x64 | 10.0.404 | .NET 10.0.15 (`net10.0`); .NET Framework 4.8.1 (`net481`) | 6 |
| `user@linux-x64-host` | Ubuntu 26.04.1 LTS, Linux 7.0.0, x64 | 10.0.115 | .NET 10.0.15 | 6 |
| `user@linux-arm64-host` | Ubuntu 25.10, Linux 6.17.0, arm64 | 10.0.109 | .NET 10.0.9 | 2 |
| `macos-arm64-host` | macOS 15.7.7 (Darwin 24.6.0), arm64 | 10.0.103 | .NET 10.0.3 (also has .NET 8.0.4, used by Coyote) | 8 |

SDK versions as reported by `dotnet --version` / `dotnet --list-sdks` on each host:

| Host | `dotnet --version` | `dotnet --list-sdks` |
| --- | --- | --- |
| Local | 10.0.404 | 6.0.313, 8.0.102, 10.0.404, 11.0.100 |
| `user@linux-x64-host` | 10.0.115 | 10.0.115 |
| `user@linux-arm64-host` | 10.0.109 | 10.0.109 |
| `macos-arm64-host` | 10.0.103 | 6.0.300, 8.0.204, 9.0.203, 10.0.103 |

`global.json` pins SDK 10.0.100 with `rollForward: latestFeature`, so each reported 10.0.x SDK was selected.

## Test results

| Host | `LockFob.Tests` | `LockFob.Tests.Hooks` | `LockFob.Coyote` |
| --- | --- | --- | --- |
| Local (Windows x64) | `net10.0`: 191 passed; `net481`: 187 passed; 0 failed, 0 skipped (378 total in the combined run) | 24 passed, 0 failed, 0 skipped | 5 passed, 0 failed, 0 skipped |
| `user@linux-x64-host` (Linux x64) | 191 passed, 0 failed, 0 skipped | 24 passed, 0 failed, 0 skipped | not run (no .NET 8 runtime on the host) |
| `user@linux-arm64-host` (Linux arm64) | 191 passed, 0 failed, 0 skipped | 24 passed, 0 failed, 0 skipped | not run (no .NET 8 runtime on the host) |
| `macos-arm64-host` (macOS arm64) | 191 passed, 0 failed, 0 skipped | 24 passed, 0 failed, 0 skipped | 5 passed, 0 failed, 0 skipped |

`net481` runs only on Windows (see [testing.md](testing.md)). The Coyote CLI is pinned to a .NET 8 runtime
(`rollForward: false` in `dotnet-tools.json`); no runtime was installed on the two Linux hosts for this purpose, so
Coyote was not run there. The Windows run used the .NET 8 runtime already present on this machine, as the Coyote
project's rewrite step requires.

## Stress results (`--scenario all --seconds 300`, context `none`)

| Host | Total ops | Violations | Environmental stalls | Max stall | Quiescence | Exit code |
| --- | --- | --- | --- | --- | --- | --- |
| Local (Windows x64) | 424,411,165 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |
| `user@linux-x64-host` (Linux x64) | 306,584,644 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |
| `user@linux-arm64-host` (Linux arm64) | 139,692,855 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |
| `macos-arm64-host` (macOS arm64) | 359,417,146 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |

Per-scenario operation counts (millions, rounded):

| Scenario | Local | linux-x64-host | linux-arm64-host | macOS arm64 |
| --- | ---: | ---: | ---: | ---: |
| mutex-forkjoin | 40.6 | 26.1 | 10.6 | 40.5 |
| keyed-churn | 223.6 | 139.4 | 62.0 | 136.0 |
| rw-mixed | 49.2 | 32.7 | 13.2 | 46.6 |
| rw-upgrade | 41.7 | 27.2 | 9.9 | 40.2 |
| reentrant-tree | 37.2 | 23.3 | 8.1 | 37.2 |
| cancel-storm | 32.1 | 57.9 | 35.8 | 58.9 |

Notes on comparability: the four runs executed concurrently (the Windows stress run shared this machine with the
ssh orchestration, and the remote hosts had no other load from this work), so operation counts reflect host speed and
core count and should not be compared as a benchmark; use `benchmarks/` for performance.

## Not run

- Coyote on `user@linux-x64-host` and `user@linux-arm64-host`: no .NET 8 runtime installed; none was installed for this task.
- Stress with `--context` values other than `none`, and `--starve`: not part of this verification.
- Native AOT smoke test and package validation on remote hosts: not part of this verification (see
  [building.md](building.md)).
- Other operating systems, architectures and .NET runtime versions than those listed above.
