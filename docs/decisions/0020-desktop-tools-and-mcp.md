# PiSharp Desktop tools: the app itself, MCP servers, skills and script tools

Status: asked for by the project owner on 2026-11-29 ("I want the desktop app aware of itself and the ability to add MCP Servers and other tools"), built on branch `feature/desktop` on 2026-11-29 (local commits only, not pushed or merged). Every suite passes. A real model (Claude Haiku through the host API) used an MCP tool, a skill, a script tool, the docs search and `desk_create_task`, and each change waited for approval in auto mode. The contract is [docs/desktop-host-api.md](../desktop-host-api.md), section 5.

## Context

Before this decision, PiSharp Desktop ([decision 0019](0019-pisharp-desktop.md)) gave its agents only the durable default tools: coding tools, questions, plan mode and fit-images. An agent didn't know it ran inside the app. It couldn't see or schedule tasks, and the person couldn't add tools.

What PiSharp already had:
- **An MCP client in a library.** `PiSharp.Extensions.Runtime` has `McpServerRuntime` (connect, list, refresh, call) with stdio and streamable-HTTP transports, and `PiSharp.Extensions.Abstractions` has the config reader. The CLI's MCP code builds on them, but the code that turns a config entry into a channel (process admission on Windows, HTTP binding) is internal to `PiSharp.Cli`.
- **Tools that change at runtime.** Durable registries install and replace extensions at any time, and an agent without an exact selection gets every installed extension at its next request.
- **An approval hook.** `WebApproval` asks before any tool the effects table doesn't know.

## Decision

1. **One seam file, three areas.**
   - `PiSharp.Desktop.Host/Tools/DeskTools.cs` declares partial seams: open, install into each session's registry, attach, policy, routes and close.
   - `Tools/Mcp`, `Tools/Self` and `Tools/Skills` implement them, so each area can be built and tested on its own.
2. **A per-call approval policy in Workbench.**
   - `WebApproval.SetPolicy` adds `Allow` and `AlwaysAsk` per session and tool. The Web Agent attaches none, so its behaviour doesn't change.
   - The tools that change the app (tasks, threads, MCP servers) **always ask**, even in auto mode and in task runs, because their effects outlive the thread. This is the owner's default.
3. **The app knows itself.** Three parts:
   - a `desk-context` prompt section;
   - `desk_*` tools that run inside the host;
   - `search_app_docs` over the embedded desktop docs.

   The host also serves those tools as an MCP endpoint (`/v1/desk/mcp`), so outside agents can drive the app. Their writes need a switch that's off by default.
4. **MCP servers use the existing runtime.**
   - The host references `PiSharp.Extensions.Runtime` and builds channels from the CLI's code: the stdio admission and Windows command resolution, and the HTTP binding. That code moves out of `PiSharp.Cli` into the shared library, so the CLI and the desktop run the same code.
   - Servers are host-wide connections, shared by every session that uses them. Each server's tools are one durable extension, `mcp.<name>`.
   - MCP calls keep `ToolReplay.Unsafe`: an interrupted call is never sent again after a restart.
   - Project servers need trust, and the trust is tied to a hash of their config.
   - HTTP servers sign in with OAuth (added on 2026-11-29 at the owner's request, "add OAuth sign-in for HTTP MCP servers"). The CLI's sign-in code moves to `PiSharp.ModelRuntime/Mcp/Authentication`, so both run the same discovery, registration, PKCE and refresh. The host runs the loopback callback, and the app opens the authorization URL in the browser. Tokens are kept in `<data>\mcp-auth.dat`, protected with DPAPI.
5. **Skills and script tools.**
   - Skills are `SKILL.md` folders. A prompt section lists them, and `read_skill` reads one.
   - Script tools are `*.tool.json` files that run a command with the arguments as JSON on stdin.
   - Project script tools need trust.
6. **Pi extensions (npm packages) are not part of this decision.** They need the Node extension host. That work would follow the CustomAgents adapter.

## Consequences

- Every desktop session's tool set can now change while it runs, through MCP servers, script tools and skills.
- Tests can't catch everything through faux models. Real-model checks follow [decision 0019](0019-pisharp-desktop.md)'s rule.
- A tool the person adds can do anything the user can. Approvals, trust and per-tool policies are the controls; there is no sandbox.
