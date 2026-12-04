# Building, signing and packing

## Strong naming

Assemblies are strong-named with the LockFob release key (public key token `305c608f6303f46f`). Only its public half
is in the repository: `build/LockFob.public.snk` (the public key, `sn -p` format) and `build/LockFob.publickey.props`
(the same key as the MSBuild property `LockFobPublicKey`, used by every `InternalsVisibleTo`). The private key pair is
kept by the owner outside the repository and never reaches CI or the test hosts.

Ordinary builds, local, on the ssh test hosts and on CI, **public-sign** (`PublicSign=true`): the assemblies get the
release identity and public key token without the private key, so nothing needs setting up after cloning. A
public-signed assembly carries no valid signature. .NET (Core) never checks one, and .NET Framework skips the check
for full-trust applications (strong-name bypass, the default), which the .NET Framework host tests confirm; such
builds are for development and testing, not for release.

Release builds sign for real: `build/release.ps1` passes the private key with `-p:LockFobKeyFile=<path>` (MSBuild then
sets `PublicSign=false`), first checking that the key pair matches the committed public key, and afterwards verifies
the full signature of every `LockFob.dll` with `sn.exe -vf`. The key is read from `-KeyFile`, else
`LOCKFOB_RELEASE_KEY`, else `~/.lockfob/LockFob.release.snk`.

`build/new-key.ps1 -PrivateKeyPath <path outside the repository>` generated the key pair (the private key to that
path, the two public files to `build/`). It refuses to replace the committed public key without `-Force`; re-keying
changes the identity of every later version, so it is not done after the first release. Back the private key up
offline: losing it means a new identity.

Coyote: `tests/LockFob.Coyote` rewrites a copy of `LockFob.dll`. The rewriter keeps the assembly identity (including
the public key token); .NET (Core) does not verify strong-name signatures at load, so the Coyote tests run unaffected;
the rewritten copy is never packed.

## Packing

```
dotnet build LockFob.slnx -c Release
dotnet pack src/LockFob -c Release -o artifacts
pwsh build/verify-package.ps1 -Artifacts artifacts [-ExpectedPublicKeyToken <token>]
```

`verify-package.ps1` checks the nuspec (license `Apache-2.0`, copyright, README, repository, dependency groups: none
for `net10.0`, only `System.Threading.Tasks.Extensions` and `Microsoft.Bcl.TimeProvider` for `netstandard2.0`), that
both `LockFob.dll` files are strong-named, and that neither contains `TestHooks.Hit` call sites or the
`TestHooks.Handler` field (the hooks are compiled out of the shipped build). Package validation
(`EnablePackageValidation`) runs during `dotnet pack`.

## Code signing

`build/sign.ps1` (PowerShell 7 or later, `pwsh`) Authenticode-signs `LockFob.dll` (every TFM) and runs
`dotnet nuget sign` on the `.nupkg` (symbols packages, `.snupkg`, are left unsigned), then runs `dotnet nuget verify --signatures` and checks that the assemblies inside the `.nupkg` carry a
valid Authenticode signature. Only a certificate in the Windows certificate store (CurrentUser\My or
LocalMachine\My) is supported, selected with `LOCKFOB_SIGN_CERT_THUMBPRINT` (SHA-1 or SHA-256; optional
`LOCKFOB_SIGN_TIMESTAMP_URL`). The script never handles passwords or key material, and nothing is stored in the
repository. With no thumbprint configured it prints "signing skipped" and exits 0, so unsigned builds still work.
Other signing setups (PFX, HSM, Azure Trusted Signing / Key Vault) are owner decisions that are still pending, and
must never pass secrets on command lines.

```
dotnet build src/LockFob -c Release
pwsh build/sign.ps1 -Artifacts artifacts          # -Stage All: sign assemblies, pack --no-build, sign packages
```

`-Stage All` first removes any existing `.nupkg`/`.snupkg` files from the artifacts directory so only freshly packed
packages are signed. `-Stage Assemblies` and `-Stage Packages` run the halves separately; `-SelfTest` checks the composed command lines
without a certificate. `dotnet pack --no-build` packs the `bin/` copies of `LockFob.dll` (verified), so the signed
assemblies are what ends up in the package.

## Native AOT smoke app

`dotnet publish tests/LockFob.AotSmoke -c Release -r win-x64` must produce no trim/AOT warnings; running the
resulting executable must exit with code 0. On Windows the native linker needs the Visual Studio C++ build tools,
and `vswhere.exe` (in `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer`) must be on `PATH`.

## Continuous integration

The GitHub Actions workflow (`.github/workflows/ci.yml`, described in [testing.md](testing.md#continuous-integration)) generates a
public-signed build (the private strong-name key never reaches CI) and never signs or publishes. Its package artifact is unsigned and not for release.

## Documentation site

The documentation site is built with [docfx](https://dotnet.github.io/docfx/), pinned as a local tool in
`dotnet-tools.json`. `docs/docfx.json` generates the API reference from the XML documentation of `src/LockFob`
(the `net10.0` build; both target frameworks share one public API baseline) and combines it with `docs/index.md`,
the articles in `docs/articles` and the existing documents (`docs/semantics.md`, `docs/testing.md`,
`docs/building.md`, `docs/platform-results.md`, `CHANGELOG.md`, `benchmarks/README.md`). The site template adds only a
stylesheet (`docs/lockfob`) to the docfx `modern` template.

```
pwsh docs/build.ps1          # restore docfx, generate the API metadata, build docs/_site
pwsh docs/build.ps1 -Serve   # the same, then serve the site at http://localhost:8080
```

The script treats docfx warnings as errors, so an unresolved cross-reference or a broken link fails it. Generating the
metadata compiles `src/LockFob` (public-signed, see above). `docs/_site` and `docs/api` are
generated and git-ignored. The site is not published by CI.
