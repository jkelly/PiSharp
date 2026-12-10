# PiSharp

**Published release [1.7.0.7](https://github.com/jkelly/PiSharp/releases/tag/v1.7.0.7)** adds external coding-agent harnesses (Google Antigravity ACP, OpenAI Codex `app-server`, and Anthropic Claude Code `stream-json`), connected-only scrollable model pickers with live model & per-model effort discovery, Claude Code plan-review & live permission bridging, and updated [PiSharp Desktop](docs/desktop.md) documentation (building on custom providers, local GGUF GPU models, networked PiSharp peers, and full per-model effort levels in [1.7.0.6](docs/release-notes/1.7.0.6.md), `supportsMaxOutputTokens` and uncapped custom models in [1.7.0.5](docs/release-notes/1.7.0.5.md), stream-chunk and compaction-retry fixes in [1.7.0.4](docs/release-notes/1.7.0.4.md), thinking-level crash fixes in [1.7.0.3](docs/release-notes/1.7.0.3.md), and the experimental PiSharp Desktop Windows app and `pisharp durable tasks` from [1.7.0.2](docs/release-notes/1.7.0.2.md)). It uses the Pi and Pi Durable 1.7.0 baseline. The [1.7.0.7 release notes](docs/release-notes/1.7.0.7.md) list the changes. The [1.7.0 release notes](docs/release-notes/1.7.0.md) cover the Pi v1.7.0 sync and the Durable API migration. The [1.6.0.1 release notes](docs/release-notes/1.6.0.1.md) cover `PiSharp.Extensions.AI`, `PiSharp.Templates`, `DiagnosticsTelemetry`, Tier-1 `[Experimental]` graduation ([decision 0017](docs/decisions/0017-experimental-graduation-tier1.md)), Durable 1.6.0 end-to-end signal and workflow wiring, `JsonlStorage` byte-offset indexing, `ChordStore` SQLite group commit, four-transport retry classification ([decision 0016](docs/decisions/0016-transport-retry-classification.md)), and the CLI packaging diet. The [1.6.0 release notes](docs/release-notes/1.6.0.md) cover the Pi v1.6.0 sync. Source validation, package qualification and [publication evidence](AI_DOCS/release-1.6.0.1-publication-results.md) are recorded separately.

The package set contains 29 libraries plus the CLI tool and `PiSharp.Templates` (31 packages), adding `PiSharp.Extensions.AI` and `PiSharp.Templates` alongside the experimental `PiSharp.Chord`, `PiSharp.Chord.Hosting`, `PiSharp.Durable.Store`, `PiSharp.Env.Protocol` and `PiSharp.Env` libraries introduced in 1.5.0.1. See [package admission](docs/contracts/gap-package-admission.md) for dependencies, opt-in diagnostics and the external package-consumer gate. Native daemon ZIPs from the earlier 1.5.0.1 release retain their own [release assets and qualification records](https://github.com/jkelly/PiSharp/releases/tag/v1.5.0.1); they are separate from the 1.6.0.x and 1.7.0.x NuGet packages. Windows PTY creation remains explicitly unsupported; live provider accounts, real SSH hosts and physical macOS key behavior retain separate qualification boundaries.

PiSharp 1.8.0 (source candidate) updates the native .NET 10 port to [Pi and Pi Durable v1.8.0](https://github.com/earendil-works/pi/tree/867444aa64f64a5dd69efe74a620530fa5fd37ea) ([decision 0023](docs/decisions/0023-pi-1.8.0-sync.md)), building on the published 1.7.0.x baseline and preserving [decision 0018](docs/decisions/0018-pi-1.7.0-sync.md) and the Chord v1 peer protocol. See the [1.7.0 release notes and Durable migration guide](docs/release-notes/1.7.0.md) for the earlier 1.7.0 Durable API changes.

For the published 1.7.0.x series, the upstream commit is `fb0fe823539f6d04850f6e34748c01f01f212e1f`; the [source validation](compatibility/sync-1.7.0-acceptance.json), [source applicability map](compatibility/sync-1.7.0-applicability.json) and [decision 0018](docs/decisions/0018-pi-1.7.0-sync.md) record scope, breaking changes and limitations. For the earlier 1.6.0.x series, the upstream commit is `faac585884ae2c013a6b1400f3e9e77f10b34bac`. The [accepted source validation](compatibility/sync-1.6.0-acceptance.json), [source applicability map](compatibility/sync-1.6.0-applicability.json) and [decision 0015](docs/decisions/0015-pi-1.6.0-sync.md) record scope, breaking changes and limitations. The earlier **1.5.2** release remains on Pi **v1.5.2**, with its [accepted source validation](compatibility/sync-1.5.2-acceptance.json) and [decision 0014](docs/decisions/0014-pi-1.5.2-sync.md); the **1.5.0.1** release remains on Pi **v1.5.0**, and its [historical applicability](compatibility/sync-1.5.0-applicability.json) and the [Parity page](https://pisharp.ai/parity/) retain their evidence. A fourth version number marks a C#-only patch.

Install the CLI with `dotnet tool install -g PiSharp.Cli --version 1.7.0.7` (or scaffold starter projects with `dotnet new install PiSharp.Templates@1.7.0.7`) and run `pisharp` as you would run `pi`. It takes Pi's command line and reads Pi's files in `~/.pi/agent` and `.pi`: settings, credentials, models, MCP servers, context files, skills, prompt templates, themes, extensions and sessions. It provides Pi v1.7.0 chat APIs and provider catalogs, the built-in tools (with images), codemode and `tool_search`, interactive mode and slash commands, and print, JSON and RPC modes, subject to the documented compatibility differences. Native C# extensions load from the same folders. PiSharp 1.7.0.x installs the pinned Pi 1.7.0 packages for TypeScript extensions under the reviewed [runtime attribution policy](website/src/content/docs/docs/extensions/node-bridge.md). The historical [1.5.0 release notes](docs/release-notes/1.5.0.md) retain that release's package inventory and limitations.

`pisharp durable` and the `PiSharp.Durable`, `PiSharp.Durable.Tools` and `PiSharp.Durable.Sqlite` packages ship as **experimental**: a port of Pi's durable agent harness whose sessions survive a crash, following `pi-durable` v1.7.0. The command, its session format and the libraries' API may change in any release, and PiSharp 1.2.0.x can't continue a session that 1.5.0 has opened; see the [durable guide](https://pisharp.ai/docs/guides/durable/). `PiSharp.Telemetry`, new in 1.5.0, is experimental too: a port of Pi's telemetry contract (plus an opt-in `DiagnosticsTelemetry` `ActivitySource`/`Meter` bridge in 1.6.0.1) that records only what a host asks for and sends nothing. PiSharp's own additions from 1.2.0.2 include the experimental [media](https://pisharp.ai/docs/guides/media/) library and tools, [service tiers](https://pisharp.ai/docs/guides/service-tiers/) (`--tier`, `/tier`; graduated to stable in 1.6.0.1 per decision 0017), questions and plan mode in `pisharp durable`, and `pisharp durable serve`, which runs a durable device.

`PiSharp.CustomAgents`, with `PiSharp.CustomAgents.JavaScript` and `PiSharp.CustomAgents.Scripting`, is an experimental library on that harness, packaged from 1.2.0.2:
- custom agents in C#, with tools written in C#, JavaScript, C# scripts or plugin DLLs, which can change while the agents run;
- a ready-made `web_search` tool over Brave Search, Tavily, Firecrawl, or the hosted search of OpenAI, Anthropic, xAI or OpenRouter, and X (Twitter) search through xAI;
- workflows of typed actions over one shared Data object: code, model calls with structured output, or agent runs;
- subagents that message the orchestrator and each other.

Runs resume after a crash. [Decision 0012](docs/decisions/0012-custom-agents.md) describes the design.

Two samples run on scripted models or a real provider:
- [CustomAgents.Examples](samples/CustomAgents.Examples) runs the library's features one by one.
- [CustomAgents.Research](samples/CustomAgents.Research) is a research team: a lead agent splits a topic between researcher subagents, which search X and the web in parallel, and merges their findings into one Markdown report.

Documentation is at [pisharp.ai](https://pisharp.ai/docs/). The full-parity work is tracked in [full-parity-v1.1.0.md](docs/plans/full-parity-v1.1.0.md) and [full-parity-progress.json](docs/plans/full-parity-progress.json), the Pi 1.2.0 sync in [decision 0006](docs/decisions/0006-pi-1.2.0-sync.md) and the Pi 1.5.0 sync in [decision 0013](docs/decisions/0013-pi-1.5.0-sync.md).

Explore [62 runnable agent samples](samples/agents/README.md): practical workflows, fixture demos, live model integration, and automated model/pricing and NuGet vulnerability maintainers. Each sample includes inputs, documentation, and focused verification.

## PiSharp Desktop (experimental, Windows)

PiSharp Desktop is a Windows agent workbench on Pi Durable ([decision 0019](docs/decisions/0019-pisharp-desktop.md)). Nothing is packed or released, and it may change in any commit. It has two parts:
- **The app** (`PiSharp.Desktop.exe`, WPF) shows projects and their agent threads. A thread can work in the project folder or in its own git worktree. The app also has the live transcript with approvals, questions and plan review, and Diff, Terminal and Git panels.
- **The host** (`PiSharp.Desktop.Host.exe`) is a per-user background process that runs the threads and **Agent Tasks**, so they keep running while the window is closed. It listens on `127.0.0.1:4795` with a bearer token, and adds itself to your HKCU Run key so it starts at sign-in. Turn that off in Settings › Host, or with `--no-autostart`.

The app finds the running host through `host.json` in the data folder, or starts the host from its own folder. Data lives in `%LOCALAPPDATA%\PiSharpDesktop`, or in `PISHARP_DESKTOP_DATA`.

Agent Tasks are agent work that runs on a schedule (cron with a time zone, one-off, interval), on a trigger (file change, git commit, webhook) or after another task (chains). Each task sets an approval policy for unattended runs (auto-allow list, ask, deny), overlap and missed-run policies, a timeout and a budget cap. Every run is a durable session you can open as a thread.

```powershell
dotnet build src/PiSharp.Desktop/PiSharp.Desktop.csproj -c Release           # the app (net10.0-windows)
dotnet run --project src/PiSharp.Desktop.Host -c Release -- --faux --no-autostart   # a host with faux models only
./tools/desktop/publish-desktop.ps1     # self-contained app + host: zip and Inno Setup Windows installer under artifacts/desktop/
```

The terminal panel needs the Microsoft Edge WebView2 Runtime, which Windows 11 includes. `pisharp durable tasks list|create|show|run|pause|resume|runs|cancel|delete|preview --device http://127.0.0.1:4795` manages tasks from the command line, with the host's `token` file in `PISHARP_DEVICE_TOKEN`. See the [user guide](docs/desktop.md) and the [host API](docs/desktop-host-api.md).

## Native validation tooling

Use the .NET SDK version pinned in `global.json`. The retained [native test runner](tools/test-native.ps1) consumes separately prepared, exactly pinned source and build receipts through `SourceManifest`, `SourceManifestSha256`, `PermittedBuildReceipt`, and `PermittedBuildReceiptSha256`. It validates and runs those existing products; it does not restore, rebuild, or publish them. The [preparation tool](tools/prepare-native-products.ps1) separately requires an explicit source manifest, runtime allocation, and finite execution budget.

These historical preparation and recapture tools intentionally fail closed when their exact inputs are unavailable. Private qualification receipts are not transferable authority for this public checkout. The export includes source and portable fixture integrity checks, but does not claim that this public tree or the complete native gate was executed. A direct SDK project build is a separate operation and has not been certified by export metadata checks. See [public snapshot provenance](PUBLIC-SNAPSHOT-PROVENANCE.md) for the source basis, derivative fixture rules, and bounded historical results.

Provider fixtures distinguish authored contract cases from captured observations. Path-normalized public derivatives are labeled as such; they must not be treated as original raw wire evidence or whole-provider equivalence.

## Design

- A native C# core that runs without Node.js.
- Native C# extensions through a dedicated extension SDK.
- A Node.js bridge for Pi's TypeScript extensions; Node.js is only needed when an extension uses it.

Read the [architecture and implementation strategy](docs/architecture.md) and the [planning index](docs/plans/README.md) for the phases.

## Explicit session imports and exports

The CLI accepts explicit source and new destination paths. `session migrate` converts supported legacy records using an explicit v1 ID plan; `session copy --format native-exact` preserves valid current source bytes; `--format current-jsonl` emits current records with transformation receipts. `--format native-archive-exact` preserves a complete future or damaged source as inert archival data. Existing destinations are never overwritten. See the [command contract](docs/contracts/session-copy-command.md) for complete arguments and the [P4-05 milestone](docs/compatibility/p4-05-interoperability-milestone.md) for qualification status.

## Upstream baseline and attribution

The canonical upstream is [earendil-works/pi](https://github.com/earendil-works/pi). The current target baseline is **v1.8.0**, commit [`867444aa64f64a5dd69efe74a620530fa5fd37ea`](https://github.com/earendil-works/pi/tree/867444aa64f64a5dd69efe74a620530fa5fd37ea), in [the target lock](compatibility/target.lock.json). The preserved **v1.7.0**, **v1.6.0**, **v1.5.2**, and **v1.5.0** locks are retained in `compatibility/target.v1.*.lock.json`; planning started from v0.99.1, commit `d86654abb8862e201933517d6f1fce9f88dd117f`.

Upstream Pi is MIT-licensed. Its [license at the planning baseline](https://github.com/earendil-works/pi/blob/d86654abb8862e201933517d6f1fce9f88dd117f/LICENSE) identifies **Copyright (c) 2025 Mario Zechner**. Public upstream contracts and behavior inform this implementation; applicable attribution is retained in [third-party notices](THIRD-PARTY-NOTICES.md). No private project code or context is used.

PiSharp is an independent project; no upstream endorsement is claimed.

## Contributing

Planning feedback and documentation improvements are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) before proposing changes.

## License

PiSharp's original contributions are available under the [MIT License](LICENSE).
