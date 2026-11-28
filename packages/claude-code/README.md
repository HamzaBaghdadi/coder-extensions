# Claude Code for Coder

Connects [Claude Code](https://claude.com/claude-code) to Coder, the way its VS Code extension does:

- **Claude sees what you see**: the file you're in and the text you select, as you work.
- **Edits arrive as diffs**: when Claude wants to change a file, Coder opens the change side by side
  with **Accept** and **Reject**. Nothing is written until you accept.
- **Claude reads your errors**: the diagnostics Coder's language servers report.
- **Send code to the prompt**: select lines and press `Ctrl+Alt+K` to add them as `@file#L3-9`.

## Use it

1. Install this extension from Coder's Extensions view (`Ctrl+Shift+X`). Coder asks whether to let it
   run: it includes a small program that connects Coder and Claude Code.
2. Open the **Claude Code** tab in the secondary side bar (next to Coder Agent), or press `Ctrl+Escape`.
   Claude starts there, already connected.
3. **First time only:** if the Claude Code CLI isn't installed, Coder offers to install it. Choose
   **Install Claude Code** and Anthropic's official installer runs in the tab, then Claude starts and asks
   you to sign in with your Claude account. Prefer to do it yourself? Choose **Not Now** and the tab shows
   the install command (or see https://claude.com/claude-code).

A `claude` started in any other terminal can connect too: type `/ide` and pick Coder.

## Or chat with it in Coder Agent

Claude Code also works inside Coder's own chat panel (Coder 0.5.0+): open **Coder Agent**, click the model
button and pick **Claude Code · Agent**. You get the chat view instead of a terminal:

- Claude's replies and reasoning stream in as messages, and each tool it uses shows as a card.
- Before Claude edits a file or runs a command, a card asks you with **Allow**, **Always allow** (that tool,
  for this chat) or **Reject**, and shows the file change as a diff you can open side by side.
- Its to-do list shows as a checklist that updates as it works. **Stop** ends the current step; your next
  message continues the same conversation.

It uses the same Claude Code installation and sign-in as the tab. Under the hood, the extension's program speaks
the open [Agent Client Protocol](https://agentclientprotocol.com) with Coder and runs `claude` in its headless
mode for each message.

Installing from the tab needs Coder 0.5.0 or later; older versions show the install command instead.

| Command | Key |
|---|---|
| Claude Code: Open (its side-bar tab) | `Ctrl+Escape` |
| Claude Code: Add Selection to Prompt | `Ctrl+Alt+K` |

## How it works

The extension's program listens on a local WebSocket (127.0.0.1 only) and writes
`~/.claude/ide/<port>.lock` with a random token, which is how Claude Code finds an editor; a
connection without the token is refused. Claude then calls the editor's tools (open a file, show a
diff, read the selection, open editors and diagnostics), which the program answers through Coder's
extension API. The lock file is removed when Coder closes.

Your Claude account, sign-in and usage are Claude Code's own; this extension never sees them.

## Credits and license

The editor-side protocol is documented in [claudecode.nvim](https://github.com/coder/claudecode.nvim)'s
`PROTOCOL.md` (MIT); this extension is an independent C# implementation. Licensed under the Apache
License 2.0, like this repository. Claude and Claude Code are Anthropic's; this extension is not made
or endorsed by Anthropic.
