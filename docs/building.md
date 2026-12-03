# Building, signing and packing

## Fresh clone: one-time key setup

Assemblies are strong-name signed, and the test/benchmark/stress assemblies receive `InternalsVisibleTo` from the
signed library, so every project needs the key. The key is not committed (`build/*.snk` and
`build/LockFob.publickey.props` are git-ignored). After cloning, run once:

```
pwsh build/new-key.ps1
```

It writes `build/LockFob.snk` (2048-bit RSA key pair) and `build/LockFob.publickey.props` (the public key as the
single MSBuild property `LockFobPublicKey`, used by every `InternalsVisibleTo`), and prints the public key token.
Until it has run, the build fails with a message naming the script. Re-keying: `pwsh build/new-key.ps1 -Force`.

A different key can be supplied at build time: pass `-p:LockFobKeyFile=<path>` and define `LockFobPublicKey`
(hex, strong-name public key format) via a props file or `-p:LockFobPublicKey=...`. Any machine that builds the
solution (for example the ssh test hosts) needs the same two files; copy them along with the sources.
Note that assemblies built with different keys are not interchangeable, so the key used for a release must be the
one the owner designates.

Coyote: `tests/LockFob.Coyote` rewrites a copy of `LockFob.dll`. The rewriter keeps the assembly identity (including
the public key token) but invalidates the strong-name signature of that copy. .NET (Core) does not verify strong-name
signatures at load, so the Coyote tests run unaffected; the rewritten copy is never packed.

## Packing

```
dotnet build LockFob.slnx -c Release
dotnet pack src/LockFob -c Release -o artifacts
pwsh build/verify-package.ps1 -Artifacts artifacts
```

`verify-package.ps1` checks the nuspec (license `Apache-2.0`, copyright, README, repository, dependency groups: none
for `net10.0`, only `System.Threading.Tasks.Extensions` and `Microsoft.Bcl.TimeProvider` for `netstandard2.0`), that
both `LockFob.dll` files are strong-named, and that neither contains `TestHooks.Hit` call sites or the
`TestHooks.Handler` field (the hooks are compiled out of the shipped build). Package validation
(`EnablePackageValidation`) runs during `dotnet pack`.

## Code signing

`build/sign.ps1` Authenticode-signs `LockFob.dll` (every TFM) and runs `dotnet nuget sign` on the `.nupkg` and
`.snupkg`. The certificate comes only from the environment (`LOCKFOB_SIGN_CERT_THUMBPRINT`, or
`LOCKFOB_SIGN_PFX_PATH` plus `LOCKFOB_SIGN_PFX_PASSWORD`; optional `LOCKFOB_SIGN_TIMESTAMP_URL`); nothing is stored in
the repository. With nothing configured it prints "signing skipped" and exits 0, so unsigned builds still work.

```
dotnet build src/LockFob -c Release
pwsh build/sign.ps1 -Stage Assemblies
dotnet pack src/LockFob -c Release --no-build -o artifacts
pwsh build/sign.ps1 -Stage Packages -Artifacts artifacts
```

## Native AOT smoke app

`dotnet publish tests/LockFob.AotSmoke -c Release -r win-x64` must produce no trim/AOT warnings; running the
resulting executable must exit with code 0. On Windows the native linker needs the Visual Studio C++ build tools,
and `vswhere.exe` (in `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer`) must be on `PATH`.
