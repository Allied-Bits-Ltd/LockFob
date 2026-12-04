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
`git archive HEAD`), run on 2026-12-03 at commit `0e70c1a` (branch `v1`) after the owner updated the remote machines:
the Brotli and OpenSSL development packages are now on both Linux hosts, and the macOS host has .NET SDK 10.0.404
with the `maui-maccatalyst` workload for the 10.0.400 band (Xcode is still 26.0). Environment `local-*`, Release.
See [testing.md](testing.md#host-application-tests) for what the hosts do. "pass (n)" means that the host ran and
every one of its n catalog scenarios passed, and its environment checks (context type, library target, runtime,
dynamic-code and browser flags, source stamp) also passed. "fail (env)" means that the host could not be built on
that machine for the reason given; it is not a library failure.

| Host / variant | Windows x64 (local) | Linux x64 host | Linux arm64 host | macOS arm64 host |
| --- | --- | --- | --- | --- |
| Console/default | pass (15) | pass (15) | pass (15) | pass (15) |
| Console/servergc | pass (15) | pass (15) | pass (15) | pass (15) |
| Console/restricted-pool | pass (15) | pass (15) | pass (15) | pass (15) |
| Aot/default | pass (14) | pass (14) | pass (14) | pass (14) |
| Worker/default | pass (16) | pass (16) | pass (16) | pass (16) |
| AspNetCore/default | pass (18) | pass (18) | pass (18) | pass (18) |
| BlazorWasm/default | pass (14) | pass (14) | pass (14) | pass (14) |
| WinForms/net10 | pass (17) | n/a | n/a | n/a |
| WinForms/net481 | pass (17) | n/a | n/a | n/a |
| Wpf/net10 | pass (17) | n/a | n/a | n/a |
| Wpf/net481 | pass (17) | n/a | n/a | n/a |
| ClassicAspNet/net481 | pass (17) | n/a | n/a | n/a |
| Maui/windows | pass (17) | n/a | n/a | n/a |
| Maui/maccatalyst | n/a | n/a | n/a | pass (17) ¹ |
| Maui/iossimulator | n/a | n/a | n/a | pass (17) ² |
| Maui/android | n/a | n/a | n/a | pass (17) ³ |
| Orchestrator total (`LockFob.Tests.Hosts`) | 303: 285 passed, 18 skipped, 0 failed | 303: 177 passed, 126 skipped, 0 failed | 303: 177 passed, 126 skipped, 0 failed | 304: 196 passed, 108 skipped, 0 failed ¹ |

"n/a": the variant is not expected on that OS, so its rows are skipped ("runs only on Windows/macOS"). The totals
include the orchestrator's 63 self-tests. The 18 failed rows on macOS all come from the `Maui/maccatalyst` build
(one row per catalog scenario plus the environment row). The Native AOT reports show `dynamicCode` false on all
four machines.

1. macOS arm64 host, rerun on 2026-12-03 at commit `39317d6`: the host has Xcode 27.2 installed alongside 26.0 (which
   `xcode-select` still points at); `build/test-hosts.ps1` now builds with the newest installed Xcode. Mac Catalyst
   needed the UIKit scene lifecycle (`UIApplicationSceneManifest`, error `MT7199` with the 27 SDK) and the script now
   collects the `.app` bundle from the project's `bin` folder. The app then launched through `open`, reported
   `UIKit.UIKitSynchronizationContext`, and passed all 17 scenarios. The 0e70c1a run had failed here on the Xcode
   26.0 requirement; that run's macOS total was 303: 177 passed, 108 skipped, 18 failed.
2. Added on 2026-12-04 (branch `release-signing-and-ios`, commit `4ba3e11`), with the `maui-ios` workload installed
   on the macOS host: the MAUI host built for the iOS Simulator (`iossimulator-arm64`, iOS 27.2 SDK) ran on a
   simulator device that `SimulatorLauncher` created with the newest runtime, iOS 27.2. It reported
   `UIKit.UIKitSynchronizationContext` and `dynamicCode` false (no runtime code generation, as on iOS devices), and
   passed all 17 scenarios. With the catalog's 18 new rows the macOS total was 322: 214 passed, 108 skipped, 0
   failed. Every host in that run was a public-signed build (see [building.md](building.md#strong-naming)). The
   Windows rerun at the same commit passed as well, 322: 286 passed, 36 skipped (the two macOS-only variants), 0
   failed, with the ClassicAspNet site built fully signed with a throwaway key (classic ASP.NET rejects public-signed
   assemblies: "Strong name signature could not be verified").
3. Added on 2026-12-04 (branch `android-host`), with the `maui-android` workload, the Android SDK (emulator 37.3) and
   an Android 16 (API 36) Google APIs arm64 system image installed on the macOS host: the MAUI host built as an
   `android-arm64` `.apk` ran on a headless emulator, reported `Android.App.SyncContext` and passed all 17 scenarios;
   the emulator was shut down afterwards. Two launcher fixes came from the first runs: the default data partition
   needed 7.4 GB of free disk space, more than the host had (now 2 GB), and `monkey` aborts on emulators without
   hardware keys (the app is now started with `am start`). With the catalog's 18 new rows the macOS total was 340:
   232 passed, 108 skipped, 0 failed.

SDKs: Windows and both Linux hosts 10.0.115, macOS 10.0.404. Runtimes: every machine ran .NET 10.0.15. BlazorWasm
ran the .NET 10.0.15 WebAssembly runtime, single-threaded, on every machine. The `net481` hosts ran .NET Framework
4.8.1. The browser is not recorded in the reports; the first one the launcher looks for that is installed is Edge on
Windows, the Linux x64 host and the macOS host, and Firefox (`/usr/bin/firefox`) on the Linux arm64 host.

Earlier run (`2ec2f8f`, 11 common scenarios, before the environment updates): Windows passed every host; Native AOT
failed to build on all three remote hosts (missing Brotli or OpenSSL development libraries on Linux; SDK 10.0.103's
ILCompiler package flagged by `NU1903` on macOS), and Maui/maccatalyst failed on the Xcode requirement.

### Host-application tests not run

- The macOS kill path for a hung Mac Catalyst app (`lsappinfo`, then `pkill`) and the Mac Catalyst behaviour on an
  unhandled exception: the app ran and exited normally, so neither path was exercised.
- On CI (GitHub-hosted runners, first runs on PR #1, 2026-12-03): `hosts-windows` built every Windows variant,
  including classic ASP.NET (the runner has IIS Express), and passed 285 rows with 18 skipped (the macOS-only rows).
  `hosts-linux` passed once Chromium-family browsers run without their sandbox on Linux CI (the runner's Edge sandbox
  helper is not set up). On `hosts-macos` every row except Maui/maccatalyst passed; Maui/maccatalyst cannot be built
  there (newest Xcode on `macos-latest` is 26.6, the workload requires 27.2) and is allow-listed for `ci-macos` while
  that holds, so Mac Catalyst has run only on the macOS arm64 host, not on CI.
- iOS on a physical device (needs provisioning and signing) and on CI (the hosted runner's Xcode is too old for the
  iOS workload, as for Mac Catalyst). The iOS host has run only in the iOS Simulator on the macOS arm64 host.
- The iOS Simulator timeout path (`simctl terminate`): the app ran and exited normally.
- Android on a physical device, on other API levels, and on Windows or Linux machines; Android on CI (no emulator on
  the hosted macOS runners). The Android host has run only on the emulator on the macOS arm64 host.
- The Android timeout path (`am force-stop`): the app ran and exited normally.
