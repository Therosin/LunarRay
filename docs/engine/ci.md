---
title: CI, packaging & rolling releases
description: The unified build/test/package pipeline, distribution layout and rolling-release conditions.
---

# CI, packaging & rolling releases

The repository has one pipeline: `.github/workflows/ci.yml`. The old separate
`rolling-release.yml` workflow was retired.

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
`--port 0 --idle-tickrate 2 --smoke-test`, then verifies the packaged `Assets` and `Scripts`
were mounted via the server log.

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

## Local reproduction

```sh
dotnet restore LunarRay.sln &&
dotnet build LunarRay.sln -c Release --no-restore -p:SkipPackageCopy=true &&
dotnet test LunarRay.sln -c Release --no-build --no-restore &&

(for suite in tests/lua/*.lua; do lua "$suite" || exit; done) &&

dotnet publish LunarRay.csproj -c Release --self-contained false --no-build --no-restore \
  -p:SkipPackageCopy=true -o artifacts/client &&
dotnet publish LunarRay.Server/LunarRay.Server.csproj -c Release --self-contained false \
  --no-build --no-restore -p:SkipPackageCopy=true -o artifacts/server
```

Then run the platform assembly script from `.github/scripts/` and execute the server smoke
command from the generated distribution directory. Release archives are framework-dependent:
the extracted host needs the matching .NET 10 runtime installed.
