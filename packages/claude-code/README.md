# Claude Code for Semi Coder

Brings [Claude Code](https://claude.com/claude-code) into Semi Coder:

- **A real chat panel**: the **Claude Code** tab in the secondary side bar is a chat. Replies stream in as
  Markdown, and each tool Claude uses shows as a card.
- **You approve each change**: before Claude edits a file or runs a command, a card asks you with **Allow**,
  **Always allow** (that tool, for this chat) or **Reject**, and shows the file change as a diff.
- **Drag and drop**: drop files and folders from the explorer, a tab or Windows onto the chat, paste images, or
  press `Ctrl+Alt+K` to attach the selected lines.
- **Models and modes**: pick the model (Default, Fable, Opus, Sonnet, Haiku) and how freely Claude may act
  (**Ask before edits**, **Edit automatically**, **Plan mode**, **Bypass permissions**) with the buttons under the
  input. Your choice carries over to new chats; an approved plan switches Plan mode back to asking.
- **Slash commands and skills**: type `/` to list Claude's commands and your skills and custom commands, with
  what they do; Tab completes. `/compact` frees up context; `/clear` starts a new chat.
- **Context ring**: the ring beside Send shows how full the conversation's context is (amber when nearly full);
  hover it for the tokens and what the chat has cost.
- **New Chat and chat history**: every chat is saved. Open the history (the clock button) to search your earlier
  chats, then pick one up again: Claude continues the same session, so it still remembers what you discussed.
- **Prefer the CLI?** Run **Claude Code: Open in Terminal**. Claude runs connected to Semi Coder: it sees your open
  file and selection, reads your errors, and proposes edits as diffs you accept.

## Use it

1. Install this extension from Semi Coder's Extensions view (`Ctrl+Shift+X`). Semi Coder asks whether to let it
   run: it includes a small program that connects Semi Coder and Claude Code.
2. Open the **Claude Code** tab in the secondary side bar (next to Semi Coder Agent), or press `Ctrl+Escape`, and type
   your message.
3. **First time only:** Claude Code needs its CLI and your Claude account. If it isn't installed, run
   **Claude Code: Open in Terminal** (`Ctrl+Shift+P`), choose **Install Claude Code**, and sign in when Claude
   asks. Prefer to do it yourself? See https://claude.com/claude-code.

A `claude` started in any other terminal can connect too: type `/ide` and pick Semi Coder.

The chat tab needs Semi Coder 0.7.0 or later. In older versions, the tab is a terminal running `claude`, and you can
chat with Claude in **Semi Coder Agent** instead: click the model button and pick **Claude Code · Agent**.

Under the hood, the extension's program speaks the open [Agent Client Protocol](https://agentclientprotocol.com)
with Semi Coder and runs `claude` in its headless mode for each message. Each chat is a Claude Code session, so you can
also continue it later with `claude --resume`.

| Command | Key |
|---|---|
| Claude Code: Open (its chat tab) | `Ctrl+Escape` |
| Claude Code: Open in Terminal | |
| Claude Code: Add Selection to Prompt (the chat, or a `claude` in a terminal) | `Ctrl+Alt+K` |

## How a terminal `claude` connects

The extension's program listens on a local WebSocket (127.0.0.1 only) and writes
`~/.claude/ide/<port>.lock` with a random token, which is how Claude Code finds an editor; a
connection without the token is refused. Claude then calls the editor's tools (open a file, show a
diff, read the selection, open editors and diagnostics), which the program answers through Semi Coder's
extension API. The lock file is removed when Semi Coder closes.

Your Claude account, sign-in and usage are Claude Code's own; this extension never sees them.

## Credits and license

The editor-side protocol is documented in [claudecode.nvim](https://github.com/coder/claudecode.nvim)'s
`PROTOCOL.md` (MIT); this extension is an independent C# implementation. Licensed under the Apache
License 2.0, like this repository. Claude and Claude Code are Anthropic's; this extension is not made
or endorsed by Anthropic.
