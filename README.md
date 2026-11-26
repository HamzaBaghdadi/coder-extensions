# Coder extensions

The extension registry for Coder, a fast, focused code editor.
Coder reads [`index.json`](index.json) from this repository and shows its extensions in the Extensions
view (`Ctrl+Shift+X`), next to the color themes from Open VSX.

**Publishing is a pull request**: add your entry to `index.json`. A check downloads your package and
verifies it before anyone reviews it.

## What an extension can contain

Coder uses the same package layout as VS Code, so one package can work in both editors. Today Coder
uses **color themes** (`contributes.themes`). Next: language servers, snippets and icon themes, declared
in the same `package.json`.

Coder never runs code from an extension. It downloads the package, checks it against the SHA-256 in
the index, refuses anything over 64 MB or any file path that leaves the package, and unpacks it into
its own extensions folder.

## Publish an extension

1. **Make the package**: a folder with `package.json` (`publisher`, `name`, `version`, `displayName`,
   `description`, optional `icon`, and `contributes.themes`) and your theme files. See
   [`packages/coder-dusk`](packages/coder-dusk) for a complete example.
2. **Pack it**: `pwsh ./scripts/pack.ps1 path/to/your-folder`. It writes
   `<publisher>.<name>-<version>.zip` and prints its SHA-256. A `.vsix` built for VS Code works as is.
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
     "icon": "https://raw.githubusercontent.com/you/your-theme/main/icon.png"
   }
   ```

5. **The check** (`scripts/validate.ps1`, run on every pull request) confirms the entry has every field,
   the download works, the checksum matches, `package.json` agrees with the entry, and every theme file
   is in the package. Run it yourself first: `pwsh ./scripts/validate.ps1`.

**Updating**: publish a new release, then change `version`, `download` and `sha256` in your entry.
Coder offers the new version.

## Rules

- `publisher` and `name` use lowercase letters, digits and dashes; together they are unique.
- One entry per extension. Your first entry claims the publisher name; only you update its entries.
- Themes must be readable: text clearly visible against its background.
- No trademarks or names you don't own.

## License

This repository (the index, scripts and Coder Dusk) is licensed under the [Apache License 2.0](LICENSE). Each listed extension keeps its own license.
