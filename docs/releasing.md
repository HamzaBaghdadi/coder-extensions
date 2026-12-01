# Releasing a new version

The step-by-step for publishing a new version of an extension in this repository (Claude Code for Semi Coder,
C# Snippets) or of your own extension. For a first-time publish, start with the
[README](../README.md#publish-an-extension).

A release always has four parts. Skipping one is the usual reason CI fails:

1. a **new version number** in the package's source;
2. a **new zip** built from that source;
3. a **GitHub release** holding that zip;
4. an **`index.json` entry** pointing to that zip, with its SHA-256.

Changing only `index.json` doesn't work: the zip is what users install, and it must contain the new
version.

## Extension with a program (Claude Code for Semi Coder)

Example: releasing `1.0.2`.

### 1. Bump the version in both places

| File | Field |
|---|---|
| `packages/claude-code/package.json` | `"version": "1.0.2"` |
| `programs/claude-code/ClaudeCode.csproj` | `<Version>1.0.2</Version>` |

`package.json` is what Semi Coder and the check read. The `.csproj` version is what the program reports to
Claude Code. Keep them the same.

### 2. Test and build

```powershell
dotnet test programs/claude-code.Tests
pwsh ./scripts/build-program.ps1 -Package packages/claude-code -Project programs/claude-code/ClaudeCode.csproj
```

The build writes `dist/coder.claude-code-1.0.2-win-x64.zip` and prints:

```json
"platforms" for index.json:
{
    "win-x64":  {
                    "download":  "https://github.com/HamzaBaghdadi/coder-extensions/releases/download/coder.claude-code-1.0.2/coder.claude-code-1.0.2-win-x64.zip",
                    "sha256":  "..."
                }
}
```

Keep this output: you need it in step 4.

### 3. Create the GitHub release

The tag must be `<publisher>.<name>-<version>`, because that's the address the script printed:

```powershell
gh release create coder.claude-code-1.0.2 dist/coder.claude-code-1.0.2-win-x64.zip `
  --title "Claude Code for Semi Coder 1.0.2" --notes "What changed in this version."
```

Attach one zip per platform you built. On the website: **Releases → Draft a new release**, type the tag,
then drag the zip(s) in.

### 4. Update `index.json`

In the `coder.claude-code` entry:

- set `"version"` to `1.0.2`;
- replace the `"platforms"` block with the one the script printed (both `download` and `sha256` change).

### 5. Validate, commit, push

```powershell
pwsh ./scripts/validate.ps1
git checkout -b release/claude-code-1.0.2
git add packages/claude-code/package.json programs/claude-code/ClaudeCode.csproj index.json
git commit -m "Release Claude Code for Semi Coder 1.0.2"
git push -u origin release/claude-code-1.0.2
gh pr create --fill
```

Using a pull request means CI checks the change before it reaches `main`. Merge when **Validate index**
passes. Semi Coder offers the update to users once the change is on `main`.

## Theme or snippets extension (C# Snippets)

Example: releasing `1.0.1`.

1. Set `"version": "1.0.1"` in `packages/csharp-snippets/package.json`.
2. Pack it:
   ```powershell
   pwsh ./scripts/pack.ps1 packages/csharp-snippets
   ```
   This writes `dist/coder.csharp-snippets-1.0.1.zip` and prints its SHA-256.
3. Create the release:
   ```powershell
   gh release create coder.csharp-snippets-1.0.1 dist/coder.csharp-snippets-1.0.1.zip `
     --title "C# Snippets 1.0.1" --notes "What changed."
   ```
4. In `index.json`, set `version`, plus `download` to
   `https://github.com/HamzaBaghdadi/coder-extensions/releases/download/coder.csharp-snippets-1.0.1/coder.csharp-snippets-1.0.1.zip`
   and `sha256` to the printed hash.
5. Validate, commit and open a pull request, as above.

## Rules for releases

- **Never replace the zip in an existing release.** Users who already have that version check it
  against the old SHA-256, and the check would fail. Fix a bad release by publishing a new version.
- **Never reuse a version number.** Each version gets its own tag and its own zip.
- Versions look like `1.2.3`. Semi Coder offers an update when the index's version differs from the one
  installed.
- An update to an extension with a program asks the user to allow it again, so keep releases deliberate.

## When CI fails

The check prints one line per problem. The usual ones:

| Message | Cause | Fix |
|---|---|---|
| `download failed: ... 404 (Not Found)` | No release with that tag, or no file with that name in it | Create the release (step 3), or correct the URL. Tag and file name must match exactly. |
| `sha256 is X, the index says Y` | The hash in the index isn't that file's | Paste the hash the build printed. If you rebuilt after copying it, use the new one, and upload the new zip. |
| `package.json version is 1.0.0, the index says 1.0.1` | The zip was built before the version bump, or is the old zip | Bump `package.json` (step 1), rebuild, and upload the new zip. |
| `package.json is a.b` | `publisher`/`name` in the zip differ from the entry | Make them match. These can't change after the first publish. |
| `coder.program has no program for <platform>` | A platform in `index.json` that `package.json` doesn't list | Add it under `coder.program`, or remove the platform from the index. |
| `the program ... is not in the package` | The zip was made with `pack.ps1` instead of `build-program.ps1` | Build with `build-program.ps1`. |
| `only verified entries may include a program` | `"verified": true` is missing | Only the registry maintainer sets this, after reviewing the program. |
| `package is larger than 64 MB` | Too big | Remove unneeded files from the package folder. |

To see a failing run: `gh run list -L 5`, then `gh run view <id> --log-failed`.
