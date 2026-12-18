---
title: Releasing
description: How a PiSharp release is versioned, prepared, built and published.
---

A PiSharp release is a Git tag. Pushing a `v*` tag runs [`release.yml`](https://github.com/jkelly/PiSharp/blob/main/.github/workflows/release.yml), which tests, packs and publishes everything. Most of the work is the preparation before the tag: the version, the notes, and the records the website and the release scripts read. This page describes the process as the repository's files and past release commits show it.

:::note
No tag, release or package is published without the project owner's explicit go-ahead. [Decision 0006](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0006-pi-1.2.0-sync.md) states the rule.
:::

## Versioning

PiSharp's version is the Pi version it matches, and a fourth number marks a C#-only patch on the same baseline: 1.2.0 and 1.5.0 are the Pi v1.2.0 and v1.5.0 syncs, and 1.2.0.1 and 1.2.0.2 added C# work on top of 1.2.0. See [Versioning](/docs/versioning/).

The release scripts enforce this:

- The version must match `^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?(-[0-9A-Za-z.-]+)?$`.
- Its first three numbers must equal the tag in `compatibility/target.lock.json` (`v1.7.0` on the candidate checkout). A sync to a new Pi release therefore comes before its release. See [How the port tracks Pi](/docs/contribute/porting/).
- A version with a `-` suffix becomes a GitHub prerelease.

Every assembly gets the release version, except `PiSharp.ExtensionHost`, which keeps assembly version `1.0.0.0`.

## Prepare the release

Releases are prepared on a `release/<version>` branch, such as `release/1.5.0`, and merged into `main` with a pull request. The preparation commit touches these files:

| File | Change |
| --- | --- |
| [`Directory.Build.props`](https://github.com/jkelly/PiSharp/blob/main/Directory.Build.props) | Set `VersionPrefix` to the new version. |
| `docs/release-notes/<version>.md` | The full release notes. The GitHub release uses this file as its body. |
| `website/src/content/changelog/<version>.md` | The short changelog entry for the [changelog page](/changelog/). See [Changelog entries](/docs/contribute/website/#changelog-entries). |
| [`CHANGELOG.md`](https://github.com/jkelly/PiSharp/blob/main/CHANGELOG.md) | Regenerate it from the website entries. See [below](#regenerate-changelogmd). |
| [`compatibility/public-release.json`](https://github.com/jkelly/PiSharp/blob/main/compatibility/public-release.json) | Set `version`, `proposedReleaseTag` and `releaseCandidate` (branch, decision, experimental parts, notes and changelog paths), reset `publication` to false, and move the previous release into `previousReleases`. |
| [`docs/plans/full-parity-progress.json`](https://github.com/jkelly/PiSharp/blob/main/docs/plans/full-parity-progress.json) | Mark the previous release `published` with its tag and date, and add an entry for the new one with status `release-candidate`. |
| `README.md`, `THIRD-PARTY-NOTICES.md` | Update the version and any new third-party notices. |
| Decision records and `compatibility/*` | Record what ships, for example the decision's status and the sync rows that name the release. |
| `website/src/data/packages.ts`, `website/src/data/parity.json`, `website/src/pages/*.astro` | Update the package list, the parity page and the pages that name the version. |
| Docs pages with version pins | Update every `PackageReference` and version mention. Find them with `git grep -n "<previous version>" -- website/src`. |

A separate commit then re-seals the derivative integrity table, because `Directory.Build.props`, `README.md`, `THIRD-PARTY-NOTICES.md` and other files above are pinned there. See [Derivative integrity pins](/docs/contribute/porting/#derivative-integrity-pins).

### Published release 1.7.0.7

The 1.7.0.7 patch adds external coding-agent harnesses (Google Antigravity ACP, OpenAI Codex `app-server`, and Anthropic Claude Code `stream-json`), connected-only scrollable model pickers with live model & per-model effort discovery, Claude Code plan-review & live permission bridging, and updated PiSharp Desktop documentation, on the Pi and Pi Durable 1.7.0 baseline. The tagged workflow passed on attempt 2 from commit `a91b3c4fdcaa7adf3b17d15eb7b68d46f463894c` with all gates and published the 31 NuGet packages and `PiSharp.Desktop-win-x64-1.7.0.7.zip`. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.7) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/48320097344)

### Earlier release: 1.7.0.6

The 1.7.0.6 patch adds custom provider management, a local GGUF runner with GPU memory management, networked PiSharp peering with remote GPU sharing, and full per-model effort/thinking levels (`off` through `max`) to PiSharp Desktop and the durable stack, on the Pi and Pi Durable 1.7.0 baseline. The tagged workflow passed on attempt 1 from commit `c61c19dbadf1cb08cc23e52c1c4b61b44c733a57` with all gates and published the 31 NuGet packages and `PiSharp.Desktop-win-x64-1.7.0.6.zip`. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.6) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/47977785652)

### Earlier release: 1.7.0.5

The 1.7.0.5 patch adds `compat.supportsMaxOutputTokens` support to `openai-completions` and stops sending output token caps on custom `models.json` OpenAI models when `maxTokens` is unset, on the Pi and Pi Durable 1.7.0 baseline. The tagged workflow passed on attempt 1 from commit `9d36f3da0513b2992b5753cf714dbe916963d4df` with all gates and published the 31 NuGet packages and `PiSharp.Desktop-win-x64-1.7.0.5.zip`. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.5) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/47555970178)

### Earlier release: 1.7.0.4

The 1.7.0.4 patch raises `OpenAICompletionsWireOptions` stream chunk defaults and preserves transport retry classification across durable and classic compaction summaries. The tagged workflow passed on attempt 1 from commit `11147f93a03242924ac054f92af883c50beaa7e0` with all gates and published the 31 NuGet packages and `PiSharp.Desktop-win-x64-1.7.0.4.zip`. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.4) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/47459070573)

### Earlier release: 1.7.0.3

The 1.7.0.3 patch fixes unsupported thinking-level crashes on custom `openai-completions` models and records `RpcHostFailed`/`CleanupFailed` crashes for `/bug`. The tagged workflow passed on attempt 2 from commit `e668c87fd6c684adb9bf576dbb85f58656cdf268` with all gates and published the 31 NuGet packages and `PiSharp.Desktop-win-x64-1.7.0.3.zip`. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.3) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/47378510955)

### Earlier release: 1.7.0.2

The 1.7.0.2 patch adds the experimental PiSharp Desktop app and `pisharp durable tasks`, on the same Pi and Pi Durable 1.7.0 baseline. It is the first release whose GitHub release carries `PiSharp.Desktop-win-x64-1.7.0.2.zip` next to the 31 packages. The tagged workflow published from commit `d5f83427c6907e61d959d7a8138400bd8a951ac7` with all gates. It took three attempts: a macOS Chord timing test failed once and passed on rerun, then the `PiSharp.Cli` upload hit the 300-second `dotnet nuget push` timeout after 18 packages, and the third attempt pushed the remaining 13 with `--skip-duplicate`. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.2) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/46492217669)

### Earlier release: 1.7.0.1

The 1.7.0.1 patch adds autocomplete to the `pisharp durable` editor and uses the same Pi and Pi Durable 1.7.0 baseline as 1.7.0. The tagged workflow published the 31 packages from commit `045c5375581be512e32af2e625472631e1d6cc1f`. For this tag only, the workflow skipped its test suites and validation gates; commit `fa386105` restored them. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.1) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/46205607764)

### Earlier release: 1.7.0

Release **1.7.0** syncs to Pi and Pi Durable 1.7.0, including the upstream 1.6.1 changes, and publishes 31 packages. Tag [`v1.7.0`](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0) identifies source `276c8d7f0bb9e0c6f44f73f85bf589efeed91567`. The tagged workflow passed its release gates ([run 46115000769](https://github.com/jkelly/PiSharp/actions/runs/46115000769)). No separate post-publication consumer verification was run. [Release notes](https://github.com/jkelly/PiSharp/blob/main/docs/release-notes/1.7.0.md)

### Earlier release: 1.6.0.2

The 1.6.0.2 patch fixes interactive startup on Apple Silicon and uses the same Pi and Pi Durable 1.6.0 baseline as 1.6.0.1. The tagged workflow published the 31 packages from commit `fce4394aa5ea58d2bf933930d0ff1149fe5519aa`. [Release and assets](https://github.com/jkelly/PiSharp/releases/tag/v1.6.0.2) · [Tagged workflow](https://github.com/jkelly/PiSharp/actions/runs/46075103812)

### Earlier release: 1.6.0.1

Release **1.6.0.1** is a C#-only patch on the Pi v1.6.0 and Pi Durable 1.6.0 baseline, publishing 29 libraries, the CLI tool, and `PiSharp.Templates` (31 packages). Tag [`v1.6.0.1`](https://github.com/jkelly/PiSharp/releases/tag/v1.6.0.1) identifies source `1a74a207b30613444d5f8ef884957e7580860539`. The [publication record](https://github.com/jkelly/PiSharp/blob/main/AI_DOCS/release-1.6.0.1-publication-results.md) records exact-tag validation (run `45198502548`) and official NuGet verification (run `45207181360`).

### Earlier release: 1.6.0

Release **1.6.0** publishes 28 libraries plus the CLI (29 packages) on the Pi v1.6.0 and Pi Durable 1.6.0 baseline. Tag [`v1.6.0`](https://github.com/jkelly/PiSharp/releases/tag/v1.6.0) identifies source `711aa190dc2f4e339cf9232db48f70d8102504ff`. The [publication record](https://github.com/jkelly/PiSharp/blob/main/AI_DOCS/release-1.6.0-publication-results.md) records exact-tag validation and official NuGet verification.

### Earlier release: 1.5.2

Release **1.5.2** publishes 28 libraries plus the CLI (29 packages) on the Pi v1.5.2 baseline. Tag [`v1.5.2`](https://github.com/jkelly/PiSharp/releases/tag/v1.5.2) identifies source `f786a55dc32d1767ac220ed1ad4c44748bccba97`. The [publication record](https://github.com/jkelly/PiSharp/blob/main/AI_DOCS/release-1.5.2-publication-results.md) records exact-tag validation and official NuGet verification.

<a id="published-release-1501"></a>

### Earlier release: 1.5.0.1

Release **1.5.0.1** keeps the Pi v1.5.0 source pin and publishes 28 libraries plus the CLI (29 packages). Chord, Chord.Hosting, Durable.Store, Env.Protocol and Env are added experimental libraries. Validation of all 29 archives and a fresh external consumer of the five new libraries passed against the release source and exact sibling references. Three qualified native daemon ZIPs remain separate from NuGet.

Tag [`v1.5.0.1`](https://github.com/jkelly/PiSharp/releases/tag/v1.5.0.1) identifies immutable source `8144e3eaa138a5faf56f5cbb0de477a56fd48f8f`. The [publication record](https://github.com/jkelly/PiSharp/blob/main/AI_DOCS/release-1.5.0.1-publication-results.md) records actual package/release verification and asset integrity. `compatibility/public-release.json` preserves the complete 1.5.0 record in `previousReleases`. For future candidates, keep publication flags false and `status: in-progress` until publication is verified; only then promote the changelog and its RSS entry.

### Regenerate CHANGELOG.md

`CHANGELOG.md` ships next to the CLI, where What's New and `/changelog` read it. It is generated from `website/src/content/changelog/*.md`, newest version first, as `## [version] - date` sections in Pi's format, with site-relative links made absolute. The `InteractiveParity` case `changelog.sync.generated-from-website` fails when the file is out of date. With `PISHARP_WRITE_CHANGELOG=1`, it rewrites the file instead:

```powershell
$env:PISHARP_WRITE_CHANGELOG = '1'
$env:INTERACTIVEPARITY_FILTER = 'changelog.'
dotnet run --project tests/PiSharp.InteractiveParity.Tests -c Release
Remove-Item Env:PISHARP_WRITE_CHANGELOG, Env:INTERACTIVEPARITY_FILTER
```

The file is written as UTF-8 without a byte order mark, with LF line endings.

### When you add a package

The package list is written out in several places. A new library needs all of them:

| File | Change |
| --- | --- |
| [`tools/release/build-release-packages.ps1`](https://github.com/jkelly/PiSharp/blob/main/tools/release/build-release-packages.ps1) | Add it to `$libraries`, in dependency order. The script packs this list, the CLI and the project templates. |
| [`tools/release/PiSharp.NativeSdk.targets`](https://github.com/jkelly/PiSharp/blob/main/tools/release/PiSharp.NativeSdk.targets) | Add it to the `PiSharpNativeSdkPackage` condition, and give it a `Description`. |
| [`tools/release/native-sdk-package.ps1`](https://github.com/jkelly/PiSharp/blob/main/tools/release/native-sdk-package.ps1) | Add it to the allowed package ids, its PiSharp dependencies to `$siblings`, its third-party pins to `$external`, and any license files it must carry. |
| [`website/src/data/packages.ts`](https://github.com/jkelly/PiSharp/blob/main/website/src/data/packages.ts) | List it on the [SDK page](/sdk/). |
| `release.yml` | If the CLI tool carries the new assemblies, add them to the tool payload check. |

`native-sdk-package.ps1` also expects the provenance SDK version `10.0.401`. Update it with `global.json` when the SDK changes.

## Dry run

Run the release workflow by hand from the Actions tab to build and check a version without publishing anything. Set `version` to match the source target of the selected branch. The 1.7.0 candidate uses the following defaults. It takes three inputs:

| Input | Default | Effect |
| --- | --- | --- |
| `version` | `1.7.0` | The version to build and validate. |
| `skip_tests` | `false` | Skip the 23 release-list suites in a dry run. Core and Durable validation still run. |
| `include_standalone` | `false` | Also build self-contained standalone archives (`win-x64`, `linux-x64`, `osx-arm64`) and Homebrew/Scoop/Winget manifests. |

A dry run runs the build and the reusable validation gates. The publish and GitHub release jobs run only for a pushed tag.

You can also build the packages locally. See [Install your build as a tool](/docs/contribute/build/#install-your-build-as-a-tool).

## Tag and publish

After approval and merge, set `release_tag` to the new version tag and `qualified_commit` to the verified commit SHA. The commit must be on `main`: the workflow's first job refuses any other. Then publish the tag:

```sh
git tag "$release_tag" "$qualified_commit"
git push origin "refs/tags/$release_tag"
```

## The release workflow

`release.yml` starts with a gate job, then runs four reusable validation gates, the PiSharp Desktop job, the release suites, and the packing, SBOM, provenance and publication jobs, each receiving the exact release `github.sha`. Required failures must be diagnosed and corrected before readiness is claimed. Local Windows receipts or a workflow definition do not establish hosted success. Separate web/browser suites are optional for this release path.

### Release source gate

The `gate` job resolves the version and, for a pushed tag, fetches `main` in full and fails unless the tagged commit is an ancestor of it. Every other job waits for it, so a tag on a branch that never reached `main` builds and publishes nothing. A manual dry run skips the check, since it publishes nothing. The check does not stop someone with push rights from merging to `main` and tagging that; a required reviewer on the `nuget` environment and a ruleset that limits who can push `v*` tags do, and both are repository settings.

### Four required validation gates

| Gate | Required evidence |
| --- | --- |
| `core-validation` / `core.yml` | Core suites and provenance at the exact source SHA. |
| `durable-validation` / `durable.yml` | Three-OS suites, zero-retention reruns, SQL Server, hosting/server checks and four SQLite publish RIDs. |
| `gap-validation` / `gap-regressions.yml` | Registered gap/Chord/Env suites, exact case/skip ledgers, production Pi runtime installer and fresh-cache provenance. |
| `native-env-validation` / `env-native.yml` | Native daemon publish, notices/integrity and real platform smoke/PTY checks. Windows verifies explicit PTY `ENOTSUP`. |

The build/package validation is also required. The package inventory (29 packages in published 1.6.0; 31 packages from 1.6.0.1 with `PiSharp.Extensions.AI` and `PiSharp.Templates`) and new-library consumer gate must pass against the intended candidate sources. A successful platform job covers its tested toolchain/ABI, not additional RIDs or older operating systems. Review actual logs and artifacts before marking the candidate ready.

### PiSharp Desktop

The `desktop` job calls [`desktop.yml`](https://github.com/jkelly/PiSharp/blob/main/.github/workflows/desktop.yml) with the release version once the gate job has resolved it. On Windows it runs the Desktop host, app and panels suites. A second job then publishes the self-contained `PiSharp.Desktop-win-x64-<version>.zip` and `-setup.exe` installer from a fresh checkout, so no test code runs in the workspace they come from, smoke-runs both and uploads them as the `pisharp-desktop-win-x64` artifact. Its RID-specific restore stays unlocked, because the lock files have no `win-x64` runtime section. The publish job waits for it, so a desktop failure stops the release before anything reaches NuGet. The app stays experimental and is not a NuGet package.

### Release suites and build

The release suites run third-party code, the Pi npm packages among it, so they and the packing run in separate Ubuntu jobs with the SDK from `global.json`. The version comes from the tag, without the `v`.

1. The `tests` job runs the 23 offline release suites with `dotnet run` and lock-file checking on, with Node.js 22: the 19 suites in the macOS release matrix, plus `Extensions.AI`, `Durable`, `DurableCli` and `CustomAgents`. A tag push always runs them. See [Tests](/docs/contribute/testing/#release-suites).
2. Once they pass, the `build` job checks out the commit afresh and runs `build-release-packages.ps1` with the version and the commit. It runs no tests. See [Build the packages](#build-the-packages).
3. The `build` job checks the CLI tool's durable payload: the durable and SQLite assemblies and their license files must be in the package, the `e_sqlite3` native library for `win-x64`, `linux-x64`, `linux-musl-x64` and `osx-arm64` must match the SQLitePCLRaw package byte for byte, no native `.pdb` files may be present, and the archive must stay within the 80 MiB budget.
4. The `build` job uploads the packages and the validation reports as the `packages` artifact.
5. The `templates` job smoke-tests `PiSharp.Templates` from that artifact via `tools/ci/test-templates.ps1` (installs the packed template package into an isolated hive, scaffolds, builds, and runs all three templates against the local packages).

### SBOM, checksums and provenance

The `sbom` job writes a CycloneDX SBOM, `PiSharp-<version>.cdx.json`, with [Syft](https://github.com/anchore/sbom-action). It covers the locked dependency graph of every packed project and of PiSharp Desktop, and the files in the Desktop zip, including the .NET runtime it bundles. The `provenance` job then writes `SHA256SUMS` for the packages, the Desktop zip and installer and the SBOM, and creates a signed SLSA build provenance attestation for each of them with [`actions/attest-build-provenance`](https://github.com/actions/attest-build-provenance). It is the only job besides publishing that can mint an OIDC token, and it runs no build or test code. A dry run writes the SBOM and checksums but no attestation. Publication waits for both jobs.

Check a downloaded file with `sha256sum -c SHA256SUMS --ignore-missing` or `gh attestation verify <file> --repo jkelly/PiSharp`. NuGet.org adds its repository signature to each package it serves, so a package from nuget.org no longer matches the hash of the GitHub release copy.

### Publish

The publish job runs in the `nuget` environment and uses NuGet trusted publishing. `NuGet/login` exchanges the run's OIDC token for a short-lived API key for the account in the `NUGET_USER` repository variable, so no long-lived key is stored. It then pushes every package:

```sh
dotnet nuget push "artifacts/packages/*.nupkg" --api-key <short-lived key> --source https://api.nuget.org/v3/index.json --skip-duplicate --timeout 1200
```

`--skip-duplicate` lets a rerun skip the packages that already went up. The workflow also passes `--timeout 1200`, because the CLI package is large enough to exceed the 300-second default.

### GitHub release

After the publish job succeeds, the release job creates the GitHub release for the tag, titled `PiSharp <version>`, with `--verify-tag`. Its body is `docs/release-notes/<version>.md`, or generated notes if that file doesn't exist. The packages are attached, followed by `PiSharp.Desktop-win-x64-<version>.zip` and `-setup.exe`, the SBOM and `SHA256SUMS`. `publish-github-release.mjs` refuses to publish if the zip or installer is missing, names another version, or sits beside any other file, and if `SHA256SUMS` does not list exactly those assets with matching digests. [`verify-release.yml`](https://github.com/jkelly/PiSharp/blob/main/.github/workflows/verify-release.yml) compares the `.nupkg` assets with NuGet, checks `SHA256SUMS`, and verifies each asset's build provenance.

## Build the packages

[`tools/release/build-release-packages.ps1`](https://github.com/jkelly/PiSharp/blob/main/tools/release/build-release-packages.ps1) needs PowerShell 7.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Version` | (required) | The release version. |
| `-SourceCommit` | (required) | The full 40-character commit the packages come from. |
| `-OutputDirectory` | `artifacts/packages` | Where the packages go. |
| `-PackageSource` | `https://api.nuget.org/v3/index.json` | The feed restore uses, since `NuGet.Config` clears every feed. |

It writes provenance files to `artifacts/release-inputs/`, recording the commit, version, Pi baseline and SDK. Then it packs:

- The current 29-library admission list (28 libraries in published 1.6.0, plus `PiSharp.Extensions.AI` from 1.6.0.1), with `tools/release/PiSharp.NativeSdk.targets`. The targets file sets the package id, version, description, license, readme and notices, embeds the provenance, and fails without a version, a commit, the provenance file or `net10.0`. Each package is checked by `Assert-PiSharpNativeSdkPackage`: its members, its dependencies (PiSharp siblings at exactly the release version, `[<version>]`, so a consumer can't mix packages from different releases, as Pi pins its own packages from 1.3.0; third-party packages at their pinned versions or approved inclusive minimum ranges) and its assembly. The targets file is what makes `dotnet pack` write `[<version>]` for project references; NuGet would otherwise write the release version as a minimum.
- The CLI, as the `PiSharp.Cli` tool with the command `pisharp`, with `tools/packaging/PiSharp.Distribution.targets`, checked by `tools/packaging/validate-distribution.ps1`.
- The `PiSharp.Templates` `dotnet new` template package (`templates/PiSharp.Templates.csproj`), checked by `Assert-PiSharpTemplatesPackage`.

The reports go to `artifacts/validation/`. From 1.6.0.1 the list contains 29 libraries, the CLI tool, and the template package (31 packages; 1.5.0.1 through 1.6.0 contained 29 packages, and earlier 1.5.0 contained 24 packages). The script checks its exact library-list count. Chord, Chord.Hosting, Durable.Store, Env.Protocol and Env additionally require the package-only external consumer gate documented in `docs/contracts/gap-package-admission.md`. The Env daemon is a separately verified native artifact, never a library package.

## After the release

Record the publication in `compatibility/public-release.json`: set `tagCreated`, `binaryReleasePublished` and `nugetPackagesPublished` to true, and add `publishedOn`, `tagCommit` and `releaseRun`. The website reads this file to show the current release. Until `nugetPackagesPublished` is true, it shows the last release in `previousReleases` that has it.

## Legacy release documents

[`docs/release/`](https://github.com/jkelly/PiSharp/tree/main/docs/release) holds design records from before the current pipeline. No workflow uses the scripts they describe; `tests/release/` still tests those scripts.

| Document | Describes |
| --- | --- |
| `native-sdk-private-packages.md` | The first proposal for private native SDK packages. |
| `r296-artifact-metadata-leaf.md` | `ReleaseArtifactManifest.ps1`, a manifest validator for four payload profiles. |
| `r297-artifact-byte-admission.md` | `ReleaseArtifactFiles.ps1`, hash and length checks of staged payload files. |
| `standalone-release.md` | `standalone-release.ps1`, helpers for self-contained archives for `win-x64`, `linux-x64` and `osx-arm64`. |
| `windows-native-tool.md` | A framework-dependent Windows tool profile. |
