# Kilo Code for Semi Coder

Brings [Kilo Code](https://kilo.ai)'s coding agent, through the [Kilo CLI](https://kilo.ai/cli), into Semi Coder:

- **A chat panel**: the **Kilo Code** tab in the secondary side bar is a chat. Replies stream in as Markdown, with a card
  for each command Kilo runs and each file it changes.
- **You approve changes**: when Kilo asks before running a command or editing a file, its card shows what it wants
  to do, with Kilo's own choices as buttons.
- **Modes**: choose Kilo's agent with the button under the input: **Code** (the default), **Ask**, **Debug**,
  **Orchestrator**, **Plan**, and your own agents.
- **Models**: hundreds of models through the Kilo Gateway, or those of the providers you connected to Kilo with your
  own keys (Anthropic, OpenAI, OpenRouter, a local model...).
- **Commands**: type `/` for the commands Kilo offers in the chat.
- **Drag and drop**: drop files onto the chat, paste images, or run **Kilo Code: Add Selection to Chat**.
- **Chat history**: every chat is a Kilo session. Pick one from the history to continue it.
- **Prefer the terminal?** Run **Kilo Code: Open in Terminal** for Kilo's own terminal interface in the same tab.

## Use it

1. Install this extension from Semi Coder's Extensions view (`Ctrl+Shift+X`). Semi Coder asks whether to let it run: it
   includes a small program that connects Semi Coder and Kilo.
2. **First time only:** Kilo needs its CLI and a sign-in. Run **Kilo Code: Sign In** (`Ctrl+Shift+P`). If the CLI
   isn't installed, choose **Install** (it runs `npm install -g @kilocode/cli`, so it needs [Node.js](https://nodejs.org));
   then run **Kilo Code: Sign In** again (it runs `kilo auth login`) and sign in to Kilo, or add a provider's API key.
3. Open the **Kilo Code** tab in the secondary side bar and type your message. Kilo Gateway models (`kilo/...`) need
   the Kilo sign-in: without it, the chat says so and how to sign in, or pick a model of a provider you connected.

The chat tab needs Semi Coder 0.7.0 or later. In older versions, the tab is a terminal running `kilo`.

Under the hood, the extension's program runs `kilo acp`: Kilo's own [Agent Client Protocol](https://agentclientprotocol.com)
server, which Semi Coder speaks. Your Kilo config, sign-ins, MCP servers and rules apply as usual. The extension reads
only which providers Kilo is signed in to (the names in Kilo's `auth.json`), never the credentials.

| Command | |
|---|---|
| Kilo Code: Open | Shows the Kilo chat |
| Kilo Code: Open in Terminal | Kilo's own interface in a terminal (installs it if needed) |
| Kilo Code: Sign In | Runs `kilo auth login` in the Kilo tab |
| Kilo Code: Add Selection to Chat | Attaches the selected lines to the chat |

## Credits and license

Licensed under the Apache License 2.0, like this repository. Kilo and Kilo Code are Kilo Code, Inc.'s; this
extension is not made or endorsed by Kilo Code. The icon is the Kilo logo from the Kilo CLI (MIT), drawn in one color.
