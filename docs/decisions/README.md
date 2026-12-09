# Decisions

The owner's decisions that set PiSharp's scope, targets and designs, newest last. Each record states its status and the branch it applies to. A later record that supersedes part of an earlier one says so in its status line; the earlier record is not rewritten.

| No. | Decision | Applies to |
| --- | --- | --- |
| [0001](0001-initial-implementation-scope.md) | Initial implementation scope: the offline .NET 10 stream seam and the pinned Pi source | `main` |
| [0002](0002-pi-1.1.0-sync.md) | Pi v1.1.0 sync | `main` |
| [0003](0003-codemode-javascript-engine.md) | Codemode JavaScript engine | `main` |
| [0004](0004-full-parity-owner-decisions.md) | Owner decisions for full Pi v1.1.0 parity | `main` |
| [0005](0005-pi-durable-experimental.md) | Experimental port of pi-durable (released as experimental in 1.2.0.1, on pi-durable v1.5.0 from 1.5.0) | `main` |
| [0006](0006-pi-1.2.0-sync.md) | Pi v1.2.0 sync | `main` |
| [0007](0007-media-generation.md) | Media generation, embeddings and model operations (released as experimental in 1.2.0.2). [SQL Server storage for durable sessions](0007-durable-sql-server-storage.md) (experimental, not packed) uses the number too | `main` |
| [0008](0008-durable-network-host-and-web.md) | Durable network: device host, device server and web UI (the device server released as experimental in the 1.2.0.2 tool) | `main` |
| [0009](0009-recurring-jobs-and-execution-history.md) | Recurring jobs, scoped triggers, execution history and audits | `main` |
| [0010](0010-durable-application-contracts.md) | Durable application contracts (F1) | `main` |
| [0011](0011-web-agent.md) | PiSharp Web Agent: a local chat app and model playground on durable sessions | `main` |
| [0012](0012-custom-agents.md) | Custom agents, workflows and subagents on the durable harness (released as experimental in 1.2.0.2) | `main` |
| [0013](0013-pi-1.5.0-sync.md) | Pi v1.5.0 sync, straight from v1.2.0, with every upstream package in scope. Supersedes the package exclusions of 0006. Released in 1.5.0 (phases 0 to 4 and the close-out); phases 5 to 7 follow in 1.5.0.x | `main` |
| [0014](0014-pi-1.5.2-sync.md) | Pi v1.5.2 sync, including v1.5.1, released in 1.5.2 | `main` |
| [0015](0015-pi-1.6.0-sync.md) | Pi v1.6.0 and Pi Durable 1.6.0 sync, released in 1.6.0 | `main` |
| [0016](0016-transport-retry-classification.md) | Internal transport retry classification alongside sanitized error messages (effective in 1.6.0.1) | `main` |
| [0017](0017-experimental-graduation-tier1.md) | Tier-1 `[Experimental]` API graduation (effective in 1.6.0.1) | `main` |
| [0018](0018-pi-1.7.0-sync.md) | Pi and Pi Durable 1.7.0 source candidate, including the Chord peer compatibility decision | `sync/pi-1.7.0` |
| [0019](0019-pisharp-desktop.md) | PiSharp Desktop: a Windows agent workbench and scheduled Agent Tasks; the Web Agent's services move to PiSharp.Agents.Workbench | `feature/desktop` |
| [0020](0020-desktop-tools-and-mcp.md) | PiSharp Desktop tools and MCP integration | `main` |
| [0021](0021-desktop-computer-use.md) | PiSharp Desktop computer use support | `main` |
| [0022](0022-external-harnesses.md) | External coding-agent harnesses (`agy acp`, `codex app-server`, `claude`) | `main` |
| [0023](0023-pi-1.8.0-sync.md) | Pi and Pi Durable 1.8.0 source update, retaining the Chord v1 peer protocol | `sync/v1.8.0` |

Technical notes kept beside the numbered records:
- [ecmascript-json-boundary.md](ecmascript-json-boundary.md): the explicit boundary between PiSharp's native JSON values and JavaScript's parsed JSON.
