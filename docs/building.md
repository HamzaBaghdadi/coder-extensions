# Building and testing

How to set up this repository on your machine, build the packages, and check them before you publish.

## What you need

| Tool | Needed for | Check with |
|---|---|---|
| [PowerShell](https://learn.microsoft.com/powershell/) 7 (`pwsh`), or Windows PowerShell 5.1 | every script in `scripts/` | `pwsh --version` |
| [.NET SDK 10](https://dotnet.microsoft.com/download) | building and testing a program (`programs/`) | `dotnet --version` (10.0.x) |
| [GitHub CLI](https://cli.github.com/) (`gh`), signed in | creating releases from the terminal (optional: the GitHub website works too) | `gh auth status` |
| Git | everything | `git --version` |

Themes and snippets only need PowerShell. The .NET SDK is only needed for extensions that ship a program.

## Repository layout

```
index.json                  The registry. Coder reads this file; every entry points to a package.
packages/                   The source of each package: package.json plus the files it lists.
  csharp-snippets/          A snippets extension (no program).
  react-snippets/           Snippets for React; nextjs-snippets/ and react-native-snippets/ alongside it.
  claude-code/              An extension with a program (the program is added at build time).
  codex/                    OpenAI Codex: a chat tab and a terminal, like Claude Code.
  copilot/                  GitHub Copilot: its CLI's own ACP agent in a chat tab, and a terminal.
  kilo-code/                Kilo Code: the same for the Kilo CLI.
  error-lens/               Another one: inline diagnostics.
  api-client/               A Postman-style HTTP client, its interface in Coder panels.
programs/                   Source of the programs that extensions ship (C#, .NET 10).
  shared/                   JsonRpc.cs: JSON-RPC with Coder, linked into every program.
    AgentBridge/            For agents whose CLI speaks ACP itself (Copilot, Kilo): finds, installs and runs it,
                            passes ACP through (config options as modes and models, sign-in help), the commands.
    AgentBridgeTests/       Its tests (a fake agent in memory), linked into copilot.Tests and kilo-code.Tests.
  claude-code/              ClaudeCode.csproj: the Claude Code program (Acp/: its ACP agent mode).
  claude-code.Tests/        Its tests (xUnit).
  codex/                    Codex.csproj: the Codex program (Acp/: an ACP agent over codex app-server).
  codex.Tests/              Its tests (a fake app server in memory).
  copilot/, kilo-code/      Copilot.csproj, KiloCode.csproj: an AgentCli each, on top of shared/AgentBridge.
  copilot.Tests/, kilo-code.Tests/  Their tests: the shared bridge tests plus each agent's own.
  error-lens/               ErrorLens.csproj: the Error Lens program.
  error-lens.Tests/         Its tests.
  api-client/               ApiClient.csproj: the API Client program (requests, collections, panels).
  api-client.Tests/         Its tests.
scripts/
  pack.ps1                  Zips a package folder (themes, snippets).
  build-program.ps1         Builds a program for each platform and zips it with its package.
  validate.ps1              Checks index.json the way Coder and CI do.
tools/
  IconTool/                 Draws every package icon.png from icons.json: the logo in one color on the black tile.
.github/workflows/
  validate.yml              Runs validate.ps1 on pull requests and on pushes to main.
dist/                       Build output (zips). Not committed: see .gitignore.
```

## Packing a theme or snippets extension

```powershell
pwsh ./scripts/pack.ps1 packages/csharp-snippets
```

This writes `dist/<publisher>.<name>-<version>.zip`, named from `package.json`, and prints the zip's
SHA-256. Every file in the folder is included, so keep stray files out of it.

## Building an extension with a program

```powershell
pwsh ./scripts/build-program.ps1 -Package packages/claude-code -Project programs/claude-code/ClaudeCode.csproj
```

For each platform the script:

1. runs `dotnet publish` (Release, self-contained, single file, trimmed), so users don't need .NET;
2. zips the package folder plus the built program, placed at the path `coder.program.<platform>` names
   in `package.json` (for example `bin/claude-code.exe`);
3. prints the file, its size and its SHA-256.

At the end it prints the `"platforms"` block to paste into `index.json`.

**Platforms.** Only `win-x64` is built by default. To build more:

```powershell
pwsh ./scripts/build-program.ps1 -Package packages/claude-code -Project programs/claude-code/ClaudeCode.csproj `
  -Platforms win-x64,win-arm64,linux-x64,linux-arm64,osx-x64,osx-arm64
```

Each platform must have an entry under `coder.program` in `package.json`. .NET can cross-compile
these from Windows, but test on the real OS before you list it in `index.json`.

**Offline builds.** `-RuntimeVersion 10.0.7` bundles a .NET runtime you already have, instead of
downloading the latest.

**Other options.** `-OutDir <folder>` writes the zips somewhere other than `dist/`.

## Running the programs' tests

```powershell
dotnet test programs/claude-code.Tests
dotnet test programs/codex.Tests
dotnet test programs/error-lens.Tests
dotnet test programs/api-client.Tests
```

Error Lens is built the same way as Claude Code:
`pwsh ./scripts/build-program.ps1 -Package packages/error-lens -Project programs/error-lens/ErrorLens.csproj`.

The tests run the program between a fake Coder (in memory) and a fake Claude Code (a real WebSocket
client that finds the server through the lock file). They need nothing installed beyond the .NET SDK.
Run them before every release.

You can also build without publishing:

```powershell
dotnet build programs/claude-code
```

Warnings are treated as errors in the program project (`TreatWarningsAsErrors`), and trimming warnings
are on, so a clean build means the published file will work.

## Checking the index

```powershell
pwsh ./scripts/validate.ps1
```

This does exactly what CI does: it downloads every package listed in `index.json` from its real
`download` address, checks the SHA-256, opens the zip and compares `package.json` with the entry. See
[the index reference](index-reference.md#what-the-check-verifies) for the full list of checks.

Because it downloads from the real address, **validation fails until the GitHub release exists**. Run
it after you create the release, before you push or open the pull request.

To check a different file: `pwsh ./scripts/validate.ps1 -Index path/to/index.json`.
