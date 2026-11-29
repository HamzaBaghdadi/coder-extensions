# Codex for Coder

Brings OpenAI's [Codex](https://developers.openai.com/codex) into Coder, the way its VS Code extension does:

- **A chat panel**: the **Codex** tab in the secondary side bar is a chat. Replies stream in as Markdown, with
  Codex's reasoning, its plan, and a card for each command it runs and each file it changes.
- **You approve changes**: when Codex asks before running a command or editing files, a card shows the command or
  the change as a diff, with **Allow**, **Always allow** (for the rest of the chat) or **Reject**.
- **Modes**: choose how freely Codex may act with the button under the input:
  - **Read only**: Codex reads and answers, and asks before it changes anything.
  - **Ask first**: Codex asks before it runs any command that isn't a known safe read.
  - **Agent** (the default): Codex edits and runs commands in your folder, and asks before going outside it or
    using the network.
  - **Full access**: Codex does everything without asking, network included. Use with care.
- **Models**: pick any model your Codex account offers (they come from Codex itself), or keep the default from your
  Codex config.
- **Commands and skills**: type `/` for `/review` (reviews your uncommitted changes; add what to focus on),
  `/compact` (frees up context), `/init` (writes an `AGENTS.md`), and your Codex skills.
- **Drag and drop**: drop files onto the chat, paste images, or run **Codex: Add Selection to Chat**.
- **Context ring**: the ring beside Send shows how full the conversation's context is.
- **Chat history**: every chat is a Codex session. Pick one from the history to continue it; Codex still remembers
  what you discussed. You can also continue it in a terminal with `codex resume`.
- **Prefer the terminal?** Run **Codex: Open in Terminal** for Codex's own terminal interface in the same tab.

## Use it

1. Install this extension from Coder's Extensions view (`Ctrl+Shift+X`). Coder asks whether to let it run: it
   includes a small program that connects Coder and Codex.
2. **First time only:** Codex needs its CLI and your account. Run **Codex: Open in Terminal** (`Ctrl+Shift+P`).
   If Codex isn't installed, choose **Install Codex** (it runs `npm install -g @openai/codex`, so it needs
   [Node.js](https://nodejs.org)). Then sign in when Codex asks, with your ChatGPT account or an OpenAI API key.
3. Open the **Codex** tab in the secondary side bar and type your message.

The chat tab needs Coder 0.7.0 or later. In older versions, the tab is a terminal running `codex`.

Under the hood, the extension's program speaks the open [Agent Client Protocol](https://agentclientprotocol.com)
with Coder and runs `codex app-server`, the same interface OpenAI's own editor extensions use. Your Codex config
(`~/.codex/config.toml`), sign-in, MCP servers and skills apply as usual; this extension never sees your
credentials.

| Command | |
|---|---|
| Codex: Open | Shows the Codex chat |
| Codex: Open in Terminal | Codex's own interface in a terminal (installs it if needed) |
| Codex: Add Selection to Chat | Attaches the selected lines to the chat |

## Credits and license

Licensed under the Apache License 2.0, like this repository. Codex, ChatGPT and OpenAI are OpenAI's; this extension
is not made or endorsed by OpenAI. The icon is the Codex logo from [Lobe Icons](https://github.com/lobehub/lobe-icons)
(MIT), drawn in one color.
