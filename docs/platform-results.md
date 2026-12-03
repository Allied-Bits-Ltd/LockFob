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
| Linux x64 host | Ubuntu 26.04.1 LTS, Linux 7.0.0, x64 | 10.0.115 | .NET 10.0.15 | 6 |
| Linux arm64 host | Ubuntu 25.10, Linux 6.17.0, arm64 | 10.0.109 | .NET 10.0.9 | 2 |
| macOS arm64 host | macOS 15.7.7 (Darwin 24.6.0), arm64 | 10.0.103 | .NET 10.0.3 (also has .NET 8.0.4, used by Coyote) | 8 |

SDK versions as reported by `dotnet --version` / `dotnet --list-sdks` on each host:

| Host | `dotnet --version` | `dotnet --list-sdks` |
| --- | --- | --- |
| Local | 10.0.404 | 6.0.313, 8.0.102, 10.0.404, 11.0.100 |
| Linux x64 host | 10.0.115 | 10.0.115 |
| Linux arm64 host | 10.0.109 | 10.0.109 |
| macOS arm64 host | 10.0.103 | 6.0.300, 8.0.204, 9.0.203, 10.0.103 |

`global.json` pins SDK 10.0.100 with `rollForward: latestFeature`, so each reported 10.0.x SDK was selected.

## Test results

| Host | `LockFob.Tests` | `LockFob.Tests.Hooks` | `LockFob.Coyote` |
| --- | --- | --- | --- |
| Local (Windows x64) | `net10.0`: 191 passed; `net481`: 187 passed; 0 failed, 0 skipped (378 total in the combined run) | 24 passed, 0 failed, 0 skipped | 5 passed, 0 failed, 0 skipped |
| Linux x64 host | 191 passed, 0 failed, 0 skipped | 24 passed, 0 failed, 0 skipped | not run (no .NET 8 runtime on the host) |
| Linux arm64 host | 191 passed, 0 failed, 0 skipped | 24 passed, 0 failed, 0 skipped | not run (no .NET 8 runtime on the host) |
| macOS arm64 host | 191 passed, 0 failed, 0 skipped | 24 passed, 0 failed, 0 skipped | 5 passed, 0 failed, 0 skipped |

`net481` runs only on Windows (see [testing.md](testing.md)). The Coyote CLI is pinned to a .NET 8 runtime
(`rollForward: false` in `dotnet-tools.json`); no runtime was installed on the two Linux hosts for this purpose, so
Coyote was not run there. The Windows run used the .NET 8 runtime already present on this machine, as the Coyote
project's rewrite step requires.

## Stress results (`--scenario all --seconds 300`, context `none`)

| Host | Total ops | Violations | Environmental stalls | Max stall | Quiescence | Exit code |
| --- | --- | --- | --- | --- | --- | --- |
| Local (Windows x64) | 424,411,165 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |
| Linux x64 host | 306,584,644 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |
| Linux arm64 host | 139,692,855 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |
| macOS arm64 host | 359,417,146 | 0 | 0 | <0.1s | ok (all scenarios) | 0 |

Per-scenario operation counts (millions, rounded):

| Scenario | Local | Linux x64 | Linux arm64 | macOS arm64 |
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

- Coyote on Linux x64 host and Linux arm64 host: no .NET 8 runtime installed; none was installed for this task.
- Stress with `--context` values other than `none`, and `--starve`: not part of this verification.
- Native AOT smoke test and package validation on remote hosts: not part of this verification (see
  [building.md](building.md)).
- Other operating systems, architectures and .NET runtime versions than those listed above.

## Host-application tests

Results of `build/test-hosts.ps1` (Windows, in place) and `build/test-remote.ps1 -Hosts` (the three remote hosts,
`git archive HEAD`). All four runs used commit `2ec2f8f` (branch `v1`) on 2026-12-03. Environment `local-*`, Release.
See [testing.md](testing.md#host-application-tests) for what the hosts do. "pass (n)" means that the host ran and
every one of its n catalog scenarios passed. The host's environment checks (context type, library target, browser
flags) also passed. "fail (env)" means that the host could not be built on that machine for the reason given; it is
not a library failure.

| Host / variant | Windows x64 (local) | Linux x64 host | Linux arm64 host | macOS arm64 host |
| --- | --- | --- | --- | --- |
| Console/default | pass (12) | pass (12) | pass (12) | pass (12) |
| Console/servergc | pass (12) | pass (12) | pass (12) | pass (12) |
| Console/restricted-pool | pass (12) | pass (12) | pass (12) | pass (12) |
| Aot/default | pass (11) | fail (env) ¹ | fail (env) ² | fail (env) ³ |
| Worker/default | pass (13) | pass (13) | pass (13) | pass (13) |
| AspNetCore/default | pass (15) | pass (15) | pass (15) | pass (15) |
| BlazorWasm/default | pass (11), Edge | pass (11), Edge | pass (11), Firefox (snap) | pass (11), Edge |
| WinForms/net10 | pass (14) | n/a | n/a | n/a |
| WinForms/net481 | pass (14) | n/a | n/a | n/a |
| Wpf/net10 | pass (14) | n/a | n/a | n/a |
| Wpf/net481 | pass (14) | n/a | n/a | n/a |
| ClassicAspNet/net481 | pass (14) | n/a | n/a | n/a |
| Maui/windows | pass (14) | n/a | n/a | n/a |
| Maui/maccatalyst | n/a | n/a | n/a | fail (env) ⁴ |
| Orchestrator total (`LockFob.Tests.Hosts`) | 245: 230 passed, 15 skipped, 0 failed | 245: 128 passed, 105 skipped, 12 failed | 245: 128 passed, 105 skipped, 12 failed | 245: 128 passed, 90 skipped, 27 failed |

"n/a": the variant is not expected on that OS, so its rows are skipped ("runs only on Windows/macOS"). All the
failed orchestrator rows come from the "fail (env)" builds: one row per catalog scenario plus the environment row.

The counts above are for the catalog at `2ec2f8f` (11 common scenarios). Three cross-thread release scenarios were
added afterwards (`ReaderWriter.`, `Keyed.` and `Reentrant.CrossThreadRelease`; 14 common scenarios), together with
the source-stamp, skip and environment checks. With them, `build/test-hosts.ps1` on Windows x64 (local, in place,
2026-12-03) passed every expected host: orchestrator total 303, 285 passed, 18 skipped (`Maui/maccatalyst`, macOS
only), 0 failed. The remote hosts have not run the host-application tests with these scenarios yet.

1. Linux x64 host (Ubuntu 26.04, Ubuntu's .NET build): the Native AOT link fails because the Brotli development
   libraries are not installed: `cannot find -lbrotlienc` / `-lbrotlidec` / `-lbrotlicommon`.
2. Linux arm64 host (Ubuntu's .NET build): the Native AOT link fails because the OpenSSL development libraries are
   not installed: `cannot find -lssl` / `-lcrypto`.
3. macOS arm64 host: the SDK is 10.0.103, and its ILCompiler package 10.0.3 has a known high-severity vulnerability.
   `NU1903` is a warning treated as an error, so restore fails. A newer SDK is needed.
4. macOS arm64 host: the `maui-maccatalyst` workload (27.2) is installed, but it requires Xcode 27.2, and the
   machine has Xcode 26.0: "This version of .NET for MacCatalyst (27.2.10000) requires Xcode 27.2". A probe build
   with the Xcode check turned off (not committed) still failed. The UIKit bindings reference types that are not in
   the Mac Catalyst 26.0 SDK (`MT4162`). The Mac Catalyst app was therefore not launched.

Runtimes: Windows and both Linux hosts ran .NET 10.0.15, and the macOS host ran .NET 10.0.3. BlazorWasm ran the
.NET 10.0.15 WebAssembly runtime, single-threaded, on every machine. The `net481` hosts ran .NET Framework 4.8.1.

### Host-application tests not run

- Maui/maccatalyst on any machine. As a result, the macOS app launcher, the `UIKit.UIKitSynchronizationContext`
  context type in the catalog, the macOS kill path for a hung app (`lsappinfo`, then `pkill`) and the Mac Catalyst
  behaviour on an unhandled exception have not been run on a real machine.
- Native AOT on the three remote hosts (see notes 1–3).
- The CI host jobs (`hosts-windows`, `hosts-linux`, `hosts-macos`): the branch has not been pushed, so CI has not run.
  The `ci-windows` IIS Express allow-list entry and the macOS hosted-runner GUI question are therefore unverified.
- Android and iOS hosts: deferred, not part of this version.
