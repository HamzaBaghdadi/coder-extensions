# Reference: `index.json` and `package.json`

Every field Semi Coder reads, and every rule the check enforces.

## `index.json`

```json
{
  "extensions": [ { ...entry... }, { ...entry... } ]
}
```

### Entry fields

| Field | Required | Description |
|---|---|---|
| `publisher` | yes | Lowercase letters, digits and dashes, starting with a letter or digit. Your first entry claims it. |
| `name` | yes | Same rules as `publisher`. `publisher.name` must be unique in the index. |
| `displayName` | yes | The name shown in Semi Coder's Extensions view. |
| `description` | yes | One sentence, shown under the name. |
| `version` | yes | `major.minor.patch`, such as `1.0.2`. Must equal `version` in the package's `package.json`. |
| `download` | yes, unless `platforms` | https address of the zip (or `.vsix`). Must never change once published. |
| `sha256` | yes, unless `platforms` | SHA-256 of that file: 64 hex characters (either case). |
| `platforms` | for extensions with a program | A map from platform to `{ "download", "sha256" }`, used instead of the two fields above. |
| `program` | for extensions with a program | `true` when the package includes a program. |
| `verified` | for extensions with a program | `true` once the maintainer has reviewed the program. Set by the maintainer only. |
| `icon` | no | https address of an image. |
| `downloads` | no | Download count shown in Semi Coder. Leave it at `0`. |

Platforms are `win-x64`, `win-arm64`, `win-x86`, `linux-x64`, `linux-arm64`, `linux-x86`, `osx-x64` and
`osx-arm64`. Semi Coder doesn't show the extension on a platform that has no package.

### Example: snippets

```json
{
  "publisher": "coder",
  "name": "csharp-snippets",
  "displayName": "C# Snippets",
  "description": "The C# snippets you know.",
  "version": "1.0.0",
  "download": "https://github.com/HamzaBaghdadi/coder-extensions/releases/download/coder.csharp-snippets-1.0.0/coder.csharp-snippets-1.0.0.zip",
  "sha256": "E28DD43BC52A5899EAA7262C21D7C1C4501E4FA5758B7F1684795167887F7CAC",
  "downloads": 0,
  "verified": true
}
```

### Example: with a program

```json
{
  "publisher": "coder",
  "name": "claude-code",
  "displayName": "Claude Code for Semi Coder",
  "description": "Use Claude Code with Semi Coder.",
  "version": "1.0.1",
  "downloads": 0,
  "verified": true,
  "program": true,
  "platforms": {
    "win-x64": {
      "download": "https://github.com/HamzaBaghdadi/coder-extensions/releases/download/coder.claude-code-1.0.1/coder.claude-code-1.0.1-win-x64.zip",
      "sha256": "0520F70769766433B150F5E30F65EC105592E639F49C42DF56C5698EB127F091"
    }
  }
}
```

## The package and its `package.json`

A package is a zip with `package.json` at its root, or in `extension/` (the layout of a
`.vsix`).

| Field | Description |
|---|---|
| `publisher`, `name`, `version` | Must match the index entry. |
| `displayName`, `description` | Same text as the entry, normally. |
| `icon` | Optional, path of an image in the package. |
| `contributes.themes` | Color themes: `[{ "label", "uiTheme", "path" }]`. Each `path` must be in the package. |
| `contributes.snippets` | Snippet files: `[{ "language", "path" }]`. Each file must be in the package, be valid JSON (comments and trailing commas allowed), and hold at least one snippet with a `prefix` and a `body`. Leave out `language` to read the file like a `.code-snippets` file, where each snippet's `scope` lists its languages. |
| `coder.program` | Map from platform to the program's path inside the package, such as `{ "win-x64": "bin/claude-code.exe" }`. `build-program.ps1` puts the program there. |
| `coder.views` | Side-bar tabs: `[{ "id", "title", "location", "command", "type"?, "agent"? }]`. A terminal the program opens (default), a `"panel"`, or (Semi Coder 0.7.0+) `"type": "agent"` with `"agent": "<coder.agents id>"`: Semi Coder's chat, talking to that agent. |
| `coder.agents` | Coding agents for Semi Coder Agent's picker (Semi Coder 0.5.0+): `[{ "id", "name", "args"?, "program"? }]`. Each runs the extension's program with `args` (or its own `program`, a map by platform) and speaks the [Agent Client Protocol](https://agentclientprotocol.com). |
| `contributes.commands` | Commands for a program: `[{ "command", "title", "category" }]`. |
| `contributes.keybindings` | Keys for those commands: `[{ "command", "key", "mac" }]`. |

A package must contribute at least one thing Semi Coder uses: themes, snippets or a program.

For what a program can do and the messages it exchanges with Semi Coder, see Semi Coder's
[`EXTENSION-API.md`](https://github.com/HamzaBaghdadi/Coder/blob/main/tools/registry/EXTENSION-API.md).
[`programs/claude-code`](../programs/claude-code) is a complete working example.

## What the check verifies

`scripts/validate.ps1` runs on every pull request and every push to `main` that changes `index.json`,
`scripts/` or `.github/workflows/`. For each entry it checks that:

1. `publisher`, `name`, `displayName`, `description` and `version` are present;
2. `publisher` and `name` use the allowed characters, and `publisher.name` appears only once;
3. `version` looks like `1.2.3`;
4. there is a `download` and a `sha256`, or a `platforms` map with known platform names;
5. each download is https and actually downloads;
6. the file is at most 64 MB and its SHA-256 matches the index;
7. it opens as a zip, and no file path in it is absolute or uses `..`;
8. it has a `package.json` whose `publisher.name` and `version` match the entry;
9. it contributes themes, snippets or a program, and every file those point to is in the zip;
10. snippet files parse and contain at least one usable snippet;
11. a package with a program has `"program": true`, `"verified": true` and `platforms`, and its program
    file for each platform is in the zip (and `"program": true` without a program is refused).
