# Testing and Platform Support

## Target frameworks

The package contains three builds with the same public API:

| Target | Used by | Dependencies |
| --- | --- | --- |
| `net11.0` | .NET 11 and later | None. Marked trimmable and Native AOT-compatible. |
| `net10.0` | .NET 10 | None. Marked trimmable and Native AOT-compatible. |
| `netstandard2.0` | Other platforms that implement .NET Standard 2.0, such as .NET Framework | `System.Threading.Tasks.Extensions`, `Microsoft.Bcl.TimeProvider` |

All builds are compiled from the same sources against one public API baseline (`PublicAPI.Shipped.txt`), so the
[API Reference](xref:LockFob), which is generated from the `net10.0` build, applies to all of them.

## How the library is tested

LockFob is tested in layers, each of which finds a different kind of problem: unit and regression tests (on
`net11.0`, `net10.0` and, on Windows, `net481`), hooked deterministic interleavings, model-based property tests, Coyote systematic
testing, a stress runner with a watchdog, a Native AOT smoke app, and host-application tests that run shared
scenarios inside real console, Native AOT, worker, ASP.NET Core, Blazor WebAssembly, WinForms, WPF, classic ASP.NET
and MAUI applications. None of these layers is a proof of correctness.
[Testing](../testing.md) describes what each layer covers and what it does not, and how to run it.

## Where the tests have been run

[Platform Results](../platform-results.md) records which suites were run on which machine, with which SDK and
runtime, and with what result: Windows x64, Linux x64, Linux arm64 and macOS arm64 at the time of writing. It also
lists what was *not* run. In particular:

* The MAUI host has run on Windows only; the Mac Catalyst build has not run on a real machine.
* The GitHub Actions workflow has not yet run, so no result on hosted CI runners is claimed.
* Other operating systems, architectures and runtime versions have not been tested.

Treat those pages, not this summary, as the record; they are updated when the tests are run again.

## Building from source

[Building, Signing and Packing](../building.md) explains the one-time strong-name key setup after cloning, packing,
code signing and the Native AOT smoke app. The benchmark suite is described in [Benchmarks](../../benchmarks/README.md).
