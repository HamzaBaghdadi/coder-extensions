# GitHub Copilot for Semi Coder

Brings the [GitHub Copilot CLI](https://github.com/features/copilot/cli), GitHub's coding agent, into Semi Coder:

- **A chat panel**: the **GitHub Copilot** tab in the secondary side bar is a chat. Replies stream in as Markdown,
  with a card for each command Copilot runs and each file it changes.
- **You approve changes**: when Copilot asks before running a command or editing a file, its card shows what it
  wants to do, with Copilot's own choices as buttons (allow once, always allow, reject).
- **Modes**: choose with the button under the input: **Agent** (the default: it works and asks before acting),
  **Plan** (it plans first and asks you to approve the plan) or **Autopilot** (it keeps going on its own).
- **Models**: pick any model your Copilot plan offers (they come from Copilot itself).
- **Commands**: type `/` for the commands Copilot offers in the chat.
- **Drag and drop**: drop files onto the chat, paste images, or run **GitHub Copilot: Add Selection to Chat**.
- **Context ring**: the ring beside Send shows how full the conversation's context is.
- **Chat history**: every chat is a Copilot session. Pick one from the history to continue it.
- **Prefer the terminal?** Run **GitHub Copilot: Open in Terminal** for Copilot's own terminal interface in the same tab.

## Use it

1. Install this extension from Semi Coder's Extensions view (`Ctrl+Shift+X`). Semi Coder asks whether to let it run: it
   includes a small program that connects Semi Coder and Copilot.
2. **First time only:** Copilot needs its CLI and a GitHub account with access to Copilot.
   Run **GitHub Copilot: Sign In** (`Ctrl+Shift+P`). If the CLI isn't installed, choose **Install** (it runs
   `npm install -g @github/copilot`, so it needs [Node.js](https://nodejs.org)); then run **GitHub Copilot: Sign In**
   again and follow the steps (`copilot login` opens GitHub in your browser). A GitHub token in `COPILOT_GITHUB_TOKEN`,
   `GH_TOKEN` or `GITHUB_TOKEN` works too.
3. Open the **GitHub Copilot** tab in the secondary side bar and type your message. If Copilot isn't signed in, the
   chat says so and how to sign in.

The chat tab needs Semi Coder 0.7.0 or later. In older versions, the tab is a terminal running `copilot`.

Under the hood, the extension's program runs `copilot --acp`: Copilot's own [Agent Client Protocol](https://agentclientprotocol.com)
server, which Semi Coder speaks. Your Copilot settings, sign-in, MCP servers and custom instructions apply as usual; this
extension never sees your credentials.

| Command | |
|---|---|
| GitHub Copilot: Open | Shows the Copilot chat |
| GitHub Copilot: Open in Terminal | Copilot's own interface in a terminal (installs it if needed) |
| GitHub Copilot: Sign In | Runs `copilot login` in the Copilot tab |
| GitHub Copilot: Add Selection to Chat | Attaches the selected lines to the chat |

## Credits and license

Licensed under the Apache License 2.0, like this repository. GitHub and GitHub Copilot are GitHub's; this extension
is not made or endorsed by GitHub. Using Copilot is subject to GitHub's terms and your Copilot plan. The icon is the
Copilot logo from the provider icons in the Kilo CLI (MIT), drawn in one color.
