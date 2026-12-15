---
title: CI, packaging & rolling releases
description: The unified build/test/package pipeline, distribution layout and rolling-release conditions.
---

# CI, packaging & rolling releases

Releases are built by `.github/workflows/ci.yml`. The old separate
`rolling-release.yml` workflow was retired. Two smaller workflows sit beside it:
`docs.yml` publishes this documentation site to GitHub Pages (see
[Docs deployment](#docs-deployment)), and `discord-issues.yml` posts a Discord
notification embed when an issue is opened (no build or deploy work).

## Jobs

| Job | Purpose |
|---|---|
| `build-test` | Windows x64 + Linux x64 matrix: restore and build the solution once, run all solution tests, publish client/server, assemble and smoke-test the distribution, upload the archive |
| `lua-tests` | Runs the plain Lua 5.1 contract suites under `tests/lua/` for the optional inventory/build systems |
| `docs-check` | VitePress docs build |
| `publish-rolling` | Only for successful `main`/`develop` pushes (or manual dispatch on those branches); consumes the build artifacts and updates the rolling release |

A pull request runs `build-test`, `lua-tests` and `docs-check`, uploads both platform archives
as workflow artifacts, and **does not** publish a rolling release.

## One build per platform

Each matrix entry does:

```sh
dotnet restore LunarRay.sln
dotnet build LunarRay.sln -c Release --no-restore -p:SkipPackageCopy=true
dotnet test LunarRay.sln -c Release --no-build --no-restore
```

Testing the solution means **every test project registered in `LunarRay.sln`** runs. New test
projects join CI automatically. The retired legacy suite is not part of the solution and is
excluded from the client compile.

Publishing reuses that build output:

```sh
dotnet publish LunarRay.csproj -c Release --self-contained false --no-build --no-restore \
  -p:SkipPackageCopy=true -o artifacts/client

dotnet publish LunarRay.Server/LunarRay.Server.csproj -c Release --self-contained false \
  --no-build --no-restore -p:SkipPackageCopy=true -o artifacts/server
```

`SkipPackageCopy=true` prevents the local-development post-build copy into `package/` from
mutating CI staging. `--no-build`/`--no-restore` keep the client and server publishes from
recompiling anything.

## Distribution

Exactly two archives are produced:

```text
LunarRay-windows-x64.zip
LunarRay-linux-x64.zip
```

Each archive contains one flat distribution root:

```text
LunarRay[.exe]              client
LunarRay.Server[.exe]       dedicated server
LunarRay.dll                shared engine runtime
LunarRay.Server.dll         server runtime
shared managed/native dependencies
engine.toml
package/
  Assets/
  Scripts/
  data/
```

Both executables run from the same extracted directory. Client and server publish outputs are
merged by the assembly scripts; a shared file that differs between the two is treated as an
error rather than silently overwritten. The framework-dependent output is pruned to the target
native `runtimes/<rid>` folder, and the Linux apphosts are marked executable before zipping.
`package/data/` ships as an empty writable root; local worlds, logs and player identity are not
packaged.

The dedicated server smoke test runs **from the assembled distribution** with
`--port 0 --idle-tickrate 2 --log-file package/data/logs/server-smoke.log --smoke-test`,
then fails unless the newest `server-smoke*.log` contains both `Mounted assets`
and `Mounted scripts`. The exact commands are in
[Local reproduction](#local-reproduction) below.

## Rolling releases

`publish-rolling` runs only when:

- the event is a push (or manual dispatch) on `refs/heads/main` or `refs/heads/develop`;
- `build-test`, `lua-tests` and `docs-check` succeeded;
- both release artifacts are present.

It downloads the existing archives, force-moves the tag, uploads the two current archives,
removes obsolete split-client/server and old unified asset names, and edits the release:

| Branch | Tag | Release behavior |
|---|---|---|
| `main` | `main-rolling` | latest |
| `develop` | `develop-rolling` | prerelease |

Release notes contain the branch and full commit SHA. The release job never restores, builds
or tests the project.

## Docs deployment

`.github/workflows/docs.yml` is **separate** from `ci.yml`. It runs only on pushes
to `main` that touch `docs/**`, `tools/**` or the workflow file itself (plus manual
dispatch). It installs bun, runs `bun install && bun run build` in `docs/`,
uploads `docs/.vitepress/dist` as the Pages artifact, and deploys it to GitHub
Pages. It never builds or tests engine code — that remains `ci.yml`'s
`docs-check` job, which every PR also runs.

## Local reproduction

Prerequisites: .NET 10 SDK, Lua 5.1 on `PATH`, PowerShell 7 (`pwsh`) on Windows
or bash + `unzip` on Linux. Release archives are framework-dependent: the
extracted host needs the matching .NET 10 runtime installed.

Build, test, publish, assemble and smoke-test exactly as CI does. Windows
(PowerShell) form first; the Linux equivalent follows:

```powershell
dotnet restore LunarRay.sln
dotnet build LunarRay.sln -c Release --no-restore -p:SkipPackageCopy=true
dotnet test LunarRay.sln -c Release --no-build --no-restore
foreach ($suite in Get-ChildItem tests/lua/*.lua) { lua $suite.FullName; if ($LASTEXITCODE) { exit $LASTEXITCODE } }
dotnet publish LunarRay.csproj -c Release --self-contained false --no-build --no-restore -p:SkipPackageCopy=true -o artifacts/client
dotnet publish LunarRay.Server/LunarRay.Server.csproj -c Release --self-contained false --no-build --no-restore -p:SkipPackageCopy=true -o artifacts/server
./.github/scripts/assemble-distribution.ps1 `
  -ClientDir artifacts/client `
  -ServerDir artifacts/server `
  -OutputDir "dist/LunarRay-windows-x64" `
  -ArchivePath "dist/LunarRay-windows-x64.zip" `
  -RepositoryRoot . `
  -RuntimeIdentifier win-x64 `
  -ClientExecutable LunarRay.exe `
  -ServerExecutable LunarRay.Server.exe
```

All eight `assemble-distribution.ps1` parameters are mandatory — that invocation
mirrors `ci.yml` step-for-step. The Linux script takes the same eight values
positionally:

```sh
bash ./.github/scripts/assemble-distribution.sh \
  artifacts/client artifacts/server \
  "dist/LunarRay-linux-x64" "dist/LunarRay-linux-x64.zip" \
  . linux-x64 LunarRay LunarRay.Server
```

Then smoke-test from the assembled distribution directory (CI extracts the zip to
`dist/verify` first; running from the assembled output folder checks the same
files). Set-Location into that folder and run:

```powershell
./LunarRay.Server.exe --port 0 --idle-tickrate 2 --log-file package/data/logs/server-smoke.log --smoke-test
$log = Get-ChildItem -LiteralPath "package/data/logs" -Filter 'server-smoke*.log' |
  Sort-Object LastWriteTime | Select-Object -Last 1
if ($null -eq $log) { throw "Server smoke test did not create a server-smoke log." }
$text = Get-Content -LiteralPath $log.FullName -Raw
if ($text -notmatch 'Mounted assets') { throw "Packaged Assets were not mounted." }
if ($text -notmatch 'Mounted scripts') { throw "Packaged Scripts were not mounted." }
```

Expected result: the server exits cleanly, `package/data/logs/server-smoke*.log`
exists, and it contains lines matching `Mounted assets` and `Mounted scripts` —
the same checks `ci.yml` gates the upload on.
