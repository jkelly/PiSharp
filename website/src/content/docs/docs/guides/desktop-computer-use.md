---
title: Desktop computer use
description: "Let an agent in PiSharp Desktop see your screen and use the mouse and keyboard, with per-app approvals, blocked apps, hands-off while you use the PC, and a stop hotkey."
sidebar:
  badge:
    text: Experimental
    variant: caution
---

Computer use lets an agent in PiSharp Desktop see your screen and use the mouse and keyboard, the way you would. It is off for every thread and task until you turn it on, and you can stop it at any time with **Ctrl+Alt+Esc**.

It works with any model that accepts images: Claude, ChatGPT, Gemini and others. The agent takes screenshots, decides where to click or what to type, and looks again to check what happened.

The design is [decision 0021](https://github.com/jkelly/PiSharp/blob/main/docs/decisions/0021-desktop-computer-use.md); the routes are [section 6 of the host API](https://github.com/jkelly/PiSharp/blob/main/docs/desktop-host-api.md#6-computer-use-decision-0021).

## Turning it on

- **For a thread:** click the **Tools** chip in the thread's header and turn on **Computer use**. The chip then reads "Tools · computer".
- **For an Agent Task:** open the task, and in **Guardrails** turn on **Computer use**. The task's runs can then use the computer.

The change takes effect within a few seconds, even while the agent is working.

## How it asks

Settings › Tools & MCP › **Computer use** sets the default. Each thread or task can pick its own in the same place it is turned on.

| Mode | What happens |
| --- | --- |
| **Ask once per app** (default) | The first screenshot asks "Let the agent see your screen?". The first action in an app asks "Let the agent control notepad?". Choose **Always allow** to let the thread keep going in that app; a new app asks again. |
| **Ask every time** | Every screenshot and every action asks. |
| **Don't ask** | Nothing asks. The app asks you to confirm before turning this on. |

The cards say what the agent wants to do, such as "left click at 784, 441" or "type “hello”".

The apps a thread may use are listed in its Tools chip under **Allowed in this thread**. Click ✕ next to one to have it ask again. Turning computer use off forgets them, and so does stopping it.

## What it never does

These hold in every mode, "Don't ask" included:
- **It keeps out of blocked apps.** By default these are PiSharp Desktop itself (so an agent can never answer its own approvals), Windows' sign-in and administrator prompts, and common password managers (1Password, Bitwarden, KeePass, LastPass and others). Edit the list in Settings › Computer use.
- **It waits while you're using the PC.** If you've used the mouse or keyboard in the last 5 seconds, the agent is told you're busy and waits. Change the time in Settings.
- **It leaves full-screen apps alone**, such as games and videos, unless you add the app to **Full-screen apps allowed**.
- **It can't control administrator windows.**
- **It does one thing at a time.** Two threads never move the mouse at once, and an agent's steps happen in the order it asked for them.

The agent is also told never to type passwords or payment details.

## Knowing and stopping

- **Screenshots in the thread:** each screenshot the agent takes (and the one after each action) shows on its tool card in the transcript, so you can see what the agent saw. Click it to see it full size; click again to make it small.

- **The banner:** while an agent is using the computer, a small banner at the top of the screen says "PiSharp agent is using your computer", with the thread's name. Clicks go through it, and it never shows in the agent's screenshots.
- **Stop:** press **Ctrl+Alt+Esc** anywhere, or use **Stop computer use now** in the tray menu, or **Stop all now** in Settings. Stop does three things:
  - ends every run that was using the computer;
  - turns computer use off in those threads;
  - forgets every app you had allowed.

  Turn it on again in the Tools chip when you want it back. You can choose a different hotkey in Settings.

## Settings › Tools & MCP › Computer use

| Setting | Default | Meaning |
| --- | --- | --- |
| Default mode | Ask once per app | How screenshots and actions ask. |
| Blocked apps | see above | Process names, one per line, such as `steam` or `discord`. **Reset** restores the default list. |
| Full-screen apps allowed | none | Full-screen apps the agent may use. |
| Stop hotkey | `ctrl+alt+escape` | A chord with at least one of ctrl, alt, shift or win. |
| Hands off after your input | 5 seconds | 0 turns the wait off. |
| Screenshot size | 1568 pixels (long edge) | Smaller is cheaper; larger lets the model read small text. |
| Screenshot after each action | on | The model sees what each click did. Off saves tokens. |

## Tips

- Give the agent a clear goal and the app to use: "In Notepad, write a shopping list and save it to Documents as list.txt".
- Keyboard shortcuts are more reliable than clicks; the agent is told to prefer them.
- Screenshots cost tokens. A smaller screenshot size, or turning off "Screenshot after each action", makes long sessions cheaper.
- Computer use runs on your real desktop, with your apps and files. A sandboxed desktop (Windows Sandbox or a VM) is planned, not yet available.

## The tools

| Tool | What the agent can do |
| --- | --- |
| `computer_screenshot` | See a display or one window. |
| `computer_windows` | List the open windows. |
| `computer_focus` | Bring a window to the front. |
| `computer_click`, `computer_move`, `computer_drag`, `computer_scroll` | Use the mouse. |
| `computer_type`, `computer_key` | Type text, or press keys such as `ctrl+s`. |
| `computer_wait` | Wait a moment, then look again. |
