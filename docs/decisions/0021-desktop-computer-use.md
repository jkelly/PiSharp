# PiSharp Desktop computer use

Status: asked for by the project owner on 2026-11-29 ("I want to add computer use to the desktop app"), built on branch `feature/desktop` on 2026-11-29 (local commits only, not pushed or merged). The owner's answers: the real desktop now and a sandbox later; any model, through plain tools; approvals as a configurable option. Every suite passes. The tests never touch the real screen, mouse or keyboard. The real-desktop check ran on 2026-11-29: Claude Haiku 5.5 and ChatGPT (gpt-6.1-sol) each opened Notepad, typed a line and saved it, and Ctrl+Alt+Esc stopped a live run and hid the banner. It found three bugs, all fixed: a round's computer calls ran in parallel, out of order (every computer tool is now sequential); Windows 11 Notepad turned a burst of typed characters into dots (typing now sends one character at a time, 5 ms apart); and a blocked app in front still asked for approval (it is now refused without asking). The contract is [docs/desktop-host-api.md](../desktop-host-api.md), section 6; the person's guide is [docs/desktop-computer-use.md](../desktop-computer-use.md).

## Context

Agents in PiSharp Desktop ([decision 0019](0019-pisharp-desktop.md), with tools from [decision 0020](0020-desktop-tools-and-mcp.md)) could edit files and run commands, but couldn't see or use the screen.

What PiSharp already had:
- **Images in tool results.** The Anthropic, OpenAI Responses/Codex and Google projectors send them to the model, and fit-images resizes them to each model's limits.
- **Tool areas.** Tools that install while a thread runs, and per-call approval policies through `WebApproval.SetPolicy`.

What it lacked: any code that captures the screen or sends input on Windows.

## Decision

1. **A target seam, and the person's desktop as the first target.**
   - `PiSharp.Desktop.Computer` (net10.0, not packed) declares `IComputerTarget`: displays, windows, capture, focus, mouse, keyboard, and the time of the person's last input.
   - `LocalDesktopTarget` implements it with plain Win32 P/Invoke, with no WPF or WinForms:
     - **Capture:** GDI capture, per-monitor DPI aware.
     - **Input:** `SendInput` with absolute virtual-desk coordinates. Text goes in as Unicode, and key chords are parsed from text such as `ctrl+s`.
     - **Elevated windows:** input aimed at an administrator window is refused up front, because Windows' UIPI would drop it without saying so.
   - A sandbox target (Windows Sandbox or a VM) is a later, second implementation of the same seam.
2. **Plain tools, so any model can use them.**
   - A fourth tool area, `Tools/Computer`, adds one extension, `desk.computer`, with ten tools: `computer_screenshot`, `computer_windows`, `computer_focus`, `computer_click`, `computer_move`, `computer_drag`, `computer_scroll`, `computer_type`, `computer_key` and `computer_wait`.
   - **Screenshots** are PNG image blocks in tool results. Provider-native computer tools are not used.
   - **Coordinates:** the model works in the last screenshot's pixels, which are scaled down to a long edge of 1568 by default; the host maps them back to the screen.
   - **After each action** the tool returns a new screenshot (a setting turns this off).
   - **Replay:** actions are `ToolReplay.Unsafe`, so an interrupted action is never sent again after a restart.
3. **Off until the person turns it on.**
   - Each thread has its own Computer use switch, in its Tools chip, and each Agent Task has one in the task editor.
   - The extension is installed and removed live, the way MCP servers are.
4. **Approvals are a setting.** The default mode lives in Settings › Tools & MCP › Computer use, and a thread or task can choose its own:
   - `perApp` (the default): the first screenshot in a thread asks to see the screen, and the first action in each app asks to control that app. "Always" grants that app to the thread. The approval card names the app: `DeskApproval` gains a `subject`.
   - `everyAction`: every screenshot and action asks.
   - `auto`: nothing asks. Turning it on asks the person to confirm first.

   Grants live in memory and end with the host. Seeing the screen counts as a grant (`screen`). The thread's access mode doesn't change any of this.
5. **Rules that hold in every mode, `auto` included:**
   - **Blocked apps:** actions are refused in PiSharp Desktop itself (so an agent can't answer its own approvals), in Windows' credential and UAC prompts, and in common password managers. The list can be edited.
   - **Hands off:** an action is refused while the person has used the mouse or keyboard in the last 5 s (configurable). Input the target sent itself is not counted.
   - **Full-screen apps** (games, videos) are left alone unless the person allows that app.
   - **Administrator windows** are refused.
   - **One action at a time:** a single lock covers the whole desktop.
6. **Stop and see.**
   - **Stop hotkey:** the app registers a system-wide hotkey, Ctrl+Alt+Esc by default. It calls `POST /v1/desk/computer/stop`, which aborts every run that used the computer in the last minute, turns computer use off in those threads and tasks, and drops every grant. The tray menu and Settings have the same Stop.
   - **Banner:** while an agent uses the computer, a click-through banner sits at the top of the screen, naming the thread and the hotkey. It is excluded from screen capture, so agents never see it in their screenshots.

## Consequences

- An agent with computer use can do anything the person can do in an app they haven't blocked. The controls are the approvals, the blocked apps, the hands-off rule and Stop; there is no sandbox yet.
- The tests drive every tool, mode and guard through `FakeComputerTarget` (selected with `PISHARP_DESKTOP_COMPUTER_FAKE`). The real capture and input code compiles and has unit tests for its math, but runs only in the real-model check, which follows [decision 0019](0019-pisharp-desktop.md)'s rule and the owner's rule that nothing opens windows or moves the mouse while they use the PC.
- Screenshots cost tokens. The size setting and the "screenshot after each action" switch are the levers.
