---
title: Build from source
description: Clone, build and run PiSharp and its samples.
---

You build PiSharp from source to work on it, to run its tests, or to use a feature that is on the `main` branch but in no release yet: to use one, you [reference the projects from your app](#reference-the-projects-from-your-app).

## Prerequisites

| Tool | Version | Needed for |
| --- | --- | --- |
| .NET SDK | 10.0.401 exactly | Everything. [`global.json`](https://github.com/jkelly/PiSharp/blob/main/global.json) pins it with `"rollForward": "disable"` to match the deterministic offline contract. Run `./tools/bootstrap-sdk.ps1` (Windows/PowerShell) or `./tools/bootstrap-sdk.sh` (macOS/Linux) to install the exact pinned SDK locally under `.dotnet/` without touching your system SDKs. |
| Git | Any recent | Cloning, and the test cases that run `git`. |
| Node.js | 22.19 or later, with npm | The [Node bridge](/docs/extensions/node-bridge/) for Pi's TypeScript extensions, the `ExtensionParity` suite, and the Node tools under `tools/`. |
| Node.js | 22 or later | The [website](/docs/contribute/website/). |
| PowerShell | 7 | `tools/release/build-release-packages.ps1` and the other release scripts. |

You need a network connection, or a NuGet cache that already holds the packages, for the third-party packages listed in [Restore and lock files](#restore-and-lock-files). The libraries and the CLI target `net10.0`.

## Get the source

```sh
git clone https://github.com/jkelly/PiSharp.git
cd PiSharp
```

`main` holds the latest work, including unreleased features. Check out `v1.7.0.7` to reproduce the published release.

## Repository layout

| Folder | Contents |
| --- | --- |
| [`src/`](https://github.com/jkelly/PiSharp/tree/main/src) | The libraries and the CLI (`PiSharp.Cli`). See [Architecture](/docs/reference/architecture/). |
| [`tests/`](https://github.com/jkelly/PiSharp/tree/main/tests) | The test suites, which are console programs. See [Tests](/docs/contribute/testing/). |
| [`samples/`](https://github.com/jkelly/PiSharp/tree/main/samples) | Runnable sample apps and two native extensions. See [Samples](#samples). |
| [`benchmarks/`](https://github.com/jkelly/PiSharp/tree/main/benchmarks) | `PiSharp.Durable.Benchmarks`, ports of upstream's durable benchmarks. |
| [`tools/`](https://github.com/jkelly/PiSharp/tree/main/tools) | The Node bridge host scripts, the compatibility and integrity tools, and the release and packaging scripts. |
| [`compatibility/`](https://github.com/jkelly/PiSharp/tree/main/compatibility) | The Pi baseline locks, sync worklists, the durable port map and the release record. See [How the port tracks Pi](/docs/contribute/porting/). |
| [`fixtures/`](https://github.com/jkelly/PiSharp/tree/main/fixtures) | Captured and authored test fixtures. |
| [`docs/`](https://github.com/jkelly/PiSharp/tree/main/docs) | Design documents, decision records, plans and release notes. |
| [`schemas/`](https://github.com/jkelly/PiSharp/tree/main/schemas) | JSON schemas for extension manifests. |
| [`website/`](https://github.com/jkelly/PiSharp/tree/main/website) | This site. |
| [`third-party/`](https://github.com/jkelly/PiSharp/tree/main/third-party) | License files of the third-party code PiSharp ships. |

At the root, [`PiSharp.slnx`](https://github.com/jkelly/PiSharp/blob/main/PiSharp.slnx) lists every library, the core, companion and release test suites, the samples other than the extension samples, and the benchmarks. [`Directory.Build.props`](https://github.com/jkelly/PiSharp/blob/main/Directory.Build.props) holds the settings every project shares, and [`NuGet.Config`](https://github.com/jkelly/PiSharp/blob/main/NuGet.Config) clears every package feed.

## Build

Build one project and the projects it references:

```powershell
dotnet build src/PiSharp.Cli/PiSharp.Cli.csproj -c Release -p:RestoreSources=https://api.nuget.org/v3/index.json -p:RestoreLockedMode=false
```

The CLI lands in `src/PiSharp.Cli/bin/Release/net10.0/`. Run it with `dotnet`:

```powershell
dotnet src/PiSharp.Cli/bin/Release/net10.0/PiSharp.Cli.dll --help
```

To build everything in the solution, pass `PiSharp.slnx` instead of a project. The solution holds about 95 projects, so building one project is faster when that is all you need.

Every project gets these settings from `Directory.Build.props`:

| Setting | Value | Effect |
| --- | --- | --- |
| `VersionPrefix` | `1.7.0` | The candidate version a build reports unless you pass `-p:VersionPrefix`. |
| `TargetFramework` | `net10.0` | |
| `Nullable`, `ImplicitUsings` | `enable` | |
| `TreatWarningsAsErrors` | `true` | Any compiler warning fails the build. |
| `Deterministic` | `true` | |
| `RestorePackagesWithLockFile` | `true` | Restore reads and writes `packages.lock.json`. |
| `NuGetAudit` | `false` | Restore does not query vulnerability data. |

The CLI has one build switch of its own. `-p:EnablePromptTemplateYaml=false` builds it without `PiSharp.PromptTemplates.Yaml` and YamlDotNet, and restores against `packages.prompt-yaml-disabled.lock.json`. It defaults to `true`.

## Restore and lock files

The committed `NuGet.Config` clears every package source. A project with no third-party packages restores without any feed. A project that has them restores only when the packages are already in your NuGet cache, or when you name a feed, as the CI and release builds do:

```powershell
dotnet build src/PiSharp.Codemode/PiSharp.Codemode.csproj -p:RestoreSources=https://api.nuget.org/v3/index.json -p:RestoreLockedMode=false
```

These projects use third-party packages:

| Project | Packages |
| --- | --- |
| `PiSharp.Codemode` | Jint 4.16.3 (and Acornima, which Jint brings) |
| `PiSharp.PromptTemplates.Yaml` | YamlDotNet 16.3.0 |
| `PiSharp.Tools.Skia` | SkiaSharp 4.152.1 and its native assets for Windows, macOS and Linux |
| `PiSharp.Durable.Sqlite` | Microsoft.Data.Sqlite 10.0.12 and SQLitePCLRaw 2.1.12 |
| `PiSharp.CustomAgents.Scripting` | Microsoft.CodeAnalysis.CSharp 5.6.0 |

Each project commits a `packages.lock.json`. The release runs its suites and packs with lock-file checking on (`RestoreLockedMode=true`), so its packages build only from the packages and content hashes in those files, and `core.yml` restores every project in `PiSharp.slnx` the same way on each pull request. Some lock files still record the sibling PiSharp projects at an older version; NuGet doesn't check those, so a version bump needs no refresh. Other CI builds and test runs keep checking off (`RestoreLockedMode=false`), and so do the RID-specific Desktop and standalone publishes, because the lock files have no runtime sections. Lock-file checking is not on by default, but pass the switch anyway to match them.

Don't commit lock-file changes a restore makes as a side effect: delete untracked lock files it creates and revert tracked ones it rewrites. When you add or change a package reference or a version property in `Directory.Build.props` on purpose, commit the updated lock files with it, or the lock-file check fails.

## Run the CLI from source

`dotnet run` builds the CLI and starts it. Arguments after `--` go to `pisharp`:

```powershell
dotnet run --project src/PiSharp.Cli -p:RestoreSources=https://api.nuget.org/v3/index.json -- --help
dotnet run --project src/PiSharp.Cli -- -p "Summarize this repository"
dotnet run --project src/PiSharp.Cli -- durable
```

Once the packages are in your cache, you can leave out `-p:RestoreSources`. The CLI runs the code in your current checkout. See [Command line](/docs/reference/cli/).

`dotnet run` starts in Debug. Add `-c Release` for the build the packages use. The build copies `CHANGELOG.md` next to the executable, where What's New and `/changelog` read it.

## Install your build as a tool

From the 1.7.0 candidate checkout, build a local prerelease package and install it in its own tool directory. PowerShell 7 and the pinned .NET SDK are required.

```powershell
$commit = (git rev-parse HEAD).Trim()
$version = "1.7.0-local.g$($commit.Substring(0, 7))"
$packages = "artifacts/packages-$version"
pwsh ./tools/release/build-release-packages.ps1 -Version $version -SourceCommit $commit -OutputDirectory $packages
dotnet tool install PiSharp.Cli --tool-path "./artifacts/tools-$version" --source $packages --version $version
& "./artifacts/tools-$version/pisharp" --version
```

The pack script checks 31 packages in the output directory: 29 libraries, the CLI and the project templates. The version's first three numbers must match the Pi tag in `compatibility/target.lock.json`. The local suffix identifies your source build and the separate tool path preserves your installed release. [Package checks](/docs/contribute/releasing/#build-the-packages)

## Reference the projects from your app

Features that are in no release yet have no NuGet package. To use them, add project references from your app to the PiSharp projects in your clone. This also works for any released library, when you want `main` or a local change.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <!-- The experimental APIs this app uses. -->
    <NoWarn>$(NoWarn);PISHARP_DURABLE001;PISHARP_AGENTS001</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../PiSharp/src/PiSharp.CustomAgents/PiSharp.CustomAgents.csproj" />
    <ProjectReference Include="../PiSharp/src/PiSharp.Durable.Sqlite/PiSharp.Durable.Sqlite.csproj" />
  </ItemGroup>
</Project>
```

Your app must target `net10.0`. Reference every PiSharp library you use from source, and don't mix in PiSharp NuGet packages: the packages are built from a release and the projects from your clone, and the two can differ. Restore your app with `-p:RestoreSources=https://api.nuget.org/v3/index.json` if it can't find a third-party package that a PiSharp project needs.

Experimental APIs carry `[Experimental]`, and using one is a compiler error until you suppress its id:

| Feature | Projects | Suppress |
| --- | --- | --- |
| [Durable agents](/docs/embed/durable/) (experimental) | `PiSharp.Durable`, `PiSharp.Durable.Sqlite`, `PiSharp.Durable.Tools` | `PISHARP_DURABLE001` |
| [Custom agents](/docs/custom-agents/overview/) (experimental) | `PiSharp.CustomAgents`, `PiSharp.CustomAgents.JavaScript`, `PiSharp.CustomAgents.Scripting` | `PISHARP_AGENTS001` and `PISHARP_DURABLE001` |
| [Media library](/docs/embed/media/) (experimental) | `PiSharp.AI`, namespace `PiSharp.AI.Media` | `PISHARP_MEDIA001` |
| [Telemetry](/docs/embed/telemetry/) (experimental) | `PiSharp.Telemetry`, and the telemetry members of `PiSharp.AI` | `PISHARP_TELEMETRY001` |

The Pi 1.5.0 sync adds more ids for single types and members; the [SDK page](/docs/embed/sdk/#experimental-apis) lists them all.

The durable, custom agents and telemetry projects mark the whole assembly, so every type in them needs the suppression. The media and tier attributes sit on single types and members. An app inside the PiSharp folder, like the samples, also inherits `Directory.Build.props`, so its warnings are errors and restore writes a lock file for it.

## Samples

The samples reference the `src/` projects, so they always build against the code beside them. Run them from the repository root.

| Sample | What it shows | Run |
| --- | --- | --- |
| [`Durable.Chat`](https://github.com/jkelly/PiSharp/tree/main/samples/Durable.Chat) | One prompt answered by a real provider through a durable session, on SQLite by default, with optional coding tools. | `dotnet run --project samples/Durable.Chat -- --provider anthropic --model <id> "<prompt>"` |
| [`Durable.Examples`](https://github.com/jkelly/PiSharp/tree/main/samples/Durable.Examples) | Ports of upstream's durable examples on scripted models. Name examples by number or file name, or run them all. | `dotnet run --project samples/Durable.Examples -- [--storage memory\|jsonl\|sqlite] [example ...]` |
| [`CustomAgents.Examples`](https://github.com/jkelly/PiSharp/tree/main/samples/CustomAgents.Examples) (experimental) | An orders workflow, a team, and web search, on scripted models unless you pass `--provider` and `--model`. | `dotnet run --project samples/CustomAgents.Examples -- [orders\|team\|web\|all]` |
| [`CustomAgents.Research`](https://github.com/jkelly/PiSharp/tree/main/samples/CustomAgents.Research) (experimental) | A research workflow that writes a report. See its README. | `dotnet run --project samples/CustomAgents.Research -c Release -- "<question>"` |
| [`extensions/StatefulTodo`](https://github.com/jkelly/PiSharp/tree/main/samples/extensions/StatefulTodo) | A native extension with a `todo` tool whose state lives in the session. | See below. |
| [`extensions/SessionCheckpoint`](https://github.com/jkelly/PiSharp/tree/main/samples/extensions/SessionCheckpoint) | A native extension with a `/checkpoint` command that switches sessions. | See below. |

`Durable.Chat` reads the provider's API key from its environment variable, such as `ANTHROPIC_API_KEY`. The custom agents samples are covered in [Custom agents samples](/docs/custom-agents/samples/), and the durable ones in [Pi Durable](/docs/guides/durable/).

The extension samples are not in `PiSharp.slnx`. Build one, then load it for one run with `-e`:

```powershell
dotnet build samples/extensions/StatefulTodo/StatefulTodo.csproj -c Release
pisharp -e samples/extensions/StatefulTodo/bin/Release/net10.0/pisharp-extension.json
```

Or copy the `bin/Release/net10.0` folder into `~/.pi/agent/extensions/<name>/`, where it loads like any extension. See [Build an extension](/docs/extensions/build-an-extension/).

The durable benchmarks run the same way: `dotnet run -c Release --project benchmarks/PiSharp.Durable.Benchmarks -- storage`. [`docs/durable-benchmarks.md`](https://github.com/jkelly/PiSharp/blob/main/docs/durable-benchmarks.md) lists the benchmarks and their arguments.
