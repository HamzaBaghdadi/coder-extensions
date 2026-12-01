# Semi Coder extensions

The extension registry for Semi Coder, a fast, focused code editor.
Semi Coder reads [`index.json`](index.json) from this repository and shows its extensions in the Extensions
view (`Ctrl+Shift+X`), next to the color themes from Open VSX.

**Publishing is a pull request**: add your entry to `index.json`. A check downloads your package and
verifies it before anyone reviews it.

## Documentation

| Guide | Read it to |
|---|---|
| [Building and testing](docs/building.md) | set up your machine, build packages and programs, run tests and the check |
| [Releasing a new version](docs/releasing.md) | publish an update step by step, and fix CI failures |
| [Reference](docs/index-reference.md) | look up every `index.json` and `package.json` field, and every rule the check enforces |

## What an extension can contain

Semi Coder uses the standard extension package layout (`package.json`, `.vsix`). Today it uses:

- **Color themes** (`contributes.themes`).
- **Snippets** (`contributes.snippets`): standard JSON snippet files, offered in the suggestion list by
  prefix, with tab stops, placeholders, choices and variables (`$TM_FILENAME_BASE`, `$CURRENT_YEAR`,
  transforms such as `${TM_FILENAME_BASE/(.*)/${1:/pascalcase}/}`).

  ```json
  "contributes": {
    "snippets": [{ "language": "csharp", "path": "./snippets/csharp.json" }]
  }
  ```

  Use the usual language ids (`csharp`, `typescriptreact`, `scss`...). A file declared without a
  `language` is read like a `.code-snippets` file: each snippet's `scope` lists its languages.

- **A program** (`coder.program`): an executable Semi Coder starts and talks to over stdio, through Semi Coder's
  Editor API (open files and the selection, diffs the user accepts, diagnostics, terminals), with
  commands and keys from `contributes.commands` / `contributes.keybindings`. The protocol is in
  Semi Coder's [`tools/registry/EXTENSION-API.md`](https://github.com/HamzaBaghdadi/Coder/blob/main/tools/registry/EXTENSION-API.md);
  [`packages/claude-code`](packages/claude-code) (with its source in [`programs/claude-code`](programs/claude-code))
  is a complete example.
- **A language server** (`coder.languageServers`): an npm package (Node.js) Semi Coder installs into the
  extension's own folder on first use, and runs beside a file's main server in the projects it is for.
  No program to build, one package for every platform. [`packages/angular`](packages/angular) is a
  complete example:

  ```json
  "coder": { "languageServers": [{
    "name": "Angular Language Service", "languages": ["html", "typescript"],
    "npm": ["@angular/language-server@21.2.26"], "script": "@angular/language-server/index.js",
    "args": ["--stdio", "--tsProbeLocations", "${projectRoot},${serverHome}", "--ngProbeLocations", "${serverHome},${projectRoot}"],
    "rootMarkers": ["angular.json", "nx.json"],
    "activation": { "files": ["angular.json"], "dependencies": ["@angular/core"] }
  }] }
  ```

  `${projectRoot}` and `${serverHome}` (the folder holding its `node_modules`) are filled in. npm
  versions must be exact. A `server` folder in the package (with `node_modules`) is used instead of
  installing. Like a program, it runs only after the user allows it, and only verified entries may bring one.

Next: icon themes, declared in the same `package.json`.

Semi Coder downloads a package, checks it against the SHA-256 in the index, refuses anything over 64 MB or
any file path that leaves the package, and unpacks it into its own extensions folder. Themes and
snippets are only read. A program runs only after the user allows it on that machine (asked again
after each update), and only **verified** entries may include one.

## Publish an extension

1. **Make the package**: a folder with `package.json` (`publisher`, `name`, `version`, `displayName`,
   `description`, optional `icon`, and `contributes.themes` and/or `contributes.snippets`) and the files
   they point to. See [`packages/csharp-snippets`](packages/csharp-snippets) for a complete example.
2. **Pack it**: `pwsh ./scripts/pack.ps1 path/to/your-folder`. It writes
   `<publisher>.<name>-<version>.zip` and prints its SHA-256. An existing `.vsix` works as is.
3. **Host it**: attach the zip to a GitHub Release of your own repository (the address must be https
   and must not change).
4. **Add your entry** to `index.json` and open a pull request:

   ```json
   {
     "publisher": "your-name",
     "name": "your-theme",
     "displayName": "Your Theme",
     "description": "One sentence about it.",
     "version": "1.0.0",
     "download": "https://github.com/you/your-theme/releases/download/v1.0.0/your-name.your-theme-1.0.0.zip",
     "sha256": "the 64 hex characters pack.ps1 printed",
     "icon": "https://raw.githubusercontent.com/you/your-theme/main/icon.png",
     "readme": "https://raw.githubusercontent.com/you/your-theme/main/README.md"
   }
   ```

5. **The check** (`scripts/validate.ps1`, run on every pull request) confirms the entry has every field,
   the download works, the checksum matches, `package.json` agrees with the entry, the README (shown on
   the extension's page before anyone installs it) can be read, and every theme file
   is in the package. Run it yourself first: `pwsh ./scripts/validate.ps1`.

**Updating**: bump `version` in your `package.json`, rebuild the zip, attach it to a new release, then
change `version`, `download` and `sha256` in your entry. Changing only the entry fails the check: the zip
must contain the new version. Semi Coder offers the new version. Full steps: [Releasing a new version](docs/releasing.md).

**An extension with a program** is built once per platform:
`pwsh ./scripts/build-program.ps1 -Package packages/your-extension -Project programs/your-program/Your.csproj -Platforms win-x64,linux-x64,osx-arm64`
publishes the program (one self-contained file, no .NET needed) and writes one zip per platform. Its
entry has `"program": true` and, instead of `download`/`sha256`, a `platforms` map that the script prints:

```json
"program": true,
"verified": true,
"platforms": {
  "win-x64": { "download": "https://.../your-name.your-extension-1.0.0-win-x64.zip", "sha256": "..." }
}
```

Semi Coder installs the package for its platform and doesn't list the extension where there is none.

## Rules

- `publisher` and `name` use lowercase letters, digits and dashes; together they are unique.
- One entry per extension. Your first entry claims the publisher name; only you update its entries.
- Themes must be readable: text clearly visible against its background.
- No trademarks or names you don't own.
- A program must do only what its README says, with its source public. Entries with a program are
  marked `verified` by the registry's maintainer after reviewing it; the check refuses unverified ones.

## License

This repository (the index, scripts, C# Snippets' packaging and Claude Code for Semi Coder) is licensed under the [Apache License 2.0](LICENSE). Each listed extension keeps its own license.
