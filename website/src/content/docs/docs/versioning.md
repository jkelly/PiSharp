---
title: How versions work
description: PiSharp's version is the Pi version it matches.
---

PiSharp's version is the version of Pi it matches. When PiSharp syncs to a new Pi release, its version moves to that release's number.

C#-only fixes that don't change the Pi baseline add a fourth number.

| Version | Meaning |
| --- | --- |
| `0.99.1` | Matches Pi v0.99.1 |
| `0.99.1.1` | First C#-only patch on the Pi v0.99.1 baseline |
| `0.99.1.2` | Second C#-only patch, same baseline |
| `1.1.0` | Synced to Pi 1.1.0 |
| `1.2.0` | Synced to Pi 1.2.0 |
| `1.2.0.1` | C#-only patch on Pi 1.2.0: the experimental durable port |
| `1.2.0.2` | C#-only patch on Pi 1.2.0: experimental media, service tiers, custom agents and the durable device server |
| `1.5.0` | Synced to Pi 1.5.0. Pi 1.3.0 and 1.4.0 had no PiSharp release; their changes are in 1.5.0 |
| `1.5.0.1` | Patch on Pi 1.5.0: reviewed gap corrections, Chord/hosting, Durable.Store, remote environments and evaluation tooling |
| `1.5.2` | Synced to Pi 1.5.2, including 1.5.1; source, hosted and package validation retain explicit limitations |
| `1.6.0` | Synced to Pi 1.6.0 and Pi Durable 1.6.0; source, hosted and package validation retain explicit limitations |
| `1.6.0.1` | C# patch adding the Microsoft.Extensions.AI adapter and project templates |
| `1.6.0.2` | Published patch fixing interactive startup on Apple Silicon |
| `1.7.0` | Synced to Pi and Pi Durable 1.7.0, including 1.6.1 |
| `1.7.0.1` | C#-only patch adding autocomplete to the `pisharp durable` editor |
| `1.7.0.2` | C#-only patch adding PiSharp Desktop (a zip on the GitHub release) and `pisharp durable tasks` |
| `1.7.0.3` | C#-only patch fixing unsupported thinking-level crashes on custom `openai-completions` models and `RpcHostFailed` crash diagnostics |
| `1.7.0.4` | C#-only patch raising `openai-completions` stream chunk limits and preserving compaction transport retryability |
| `1.7.0.5` | C#-only patch honoring `compat.supportsMaxOutputTokens` on `openai-completions` and omitting output caps when `maxTokens` is unset in `models.json` |
| `1.7.0.6` | C#-only patch adding Desktop custom providers, local GGUF GPU memory manager, networked PiSharp peers with remote GPU sharing, and full per-model effort/thinking levels (`off`–`max`) |
| `1.7.0.7` | C#-only patch adding Desktop external harnesses (Antigravity ACP, Codex `app-server`, Claude Code `stream-json`), connected-only scrollable pickers with live model/effort discovery, Claude Code plan-review & live permission bridging, and updated Desktop website docs |
| `1.8.0` | Synced to Pi and Pi Durable 1.8.0, and added the Inno Setup 6 Windows installer (`PiSharp.Desktop-win-x64-1.8.0-setup.exe`) and embedded application icon for PiSharp Desktop |

Bumping the third number instead (`0.99.2`) would claim to match a Pi release that PiSharp doesn't match. NuGet and .NET both order four-part versions correctly, so `0.99.1.2` sorts after `0.99.1` and before `1.1.0`.

The [changelog](/changelog/) labels each release as either a **Pi sync** or a **C# patch**. [Releasing](/docs/contribute/releasing/) describes how a release is prepared and published.

NuGet carries **{{PISHARP_VERSION}}**. A source checkout reports its build version with `--version`. The 1.7.0 candidate incorporates upstream changes from 1.6.1 and 1.7.0. Candidate entries appear in the [changelog](/changelog/) and enter the release RSS feed after publication.