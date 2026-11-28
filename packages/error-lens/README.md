# Error Lens

See problems where they are. Error Lens shows each line's error or warning at the end of the line,
in the color of its severity, so you notice it while you type instead of hovering over a squiggle or
opening the Problems panel.

```
let total = price * qty      Cannot find name 'qty'. Did you mean 'quantity'?  +1
```

- **One message per line:** the most severe problem on the line. `+N` says how many more there are
  (hover the squiggle or open Problems to read them all).
- **Errors, warnings and information:** hints are left out, as they usually just fade unused code.
- **Always current:** it updates as your language servers report new problems.

## Use it

Install it from Coder's Extensions view (`Ctrl+Shift+X`). Coder asks whether to let it run: it includes a
small program that reads Coder's diagnostics and shows them in the editor. Messages appear in any file
your language servers check.

| Command | |
|---|---|
| Error Lens: Toggle | Turn the messages off, or back on |

Needs Coder 0.5.0 or later (end-of-line decorations).

## How it works

The program asks Coder for the current diagnostics (`diagnostics/get`) whenever they change
(`diagnostics/changed`) and shows one end-of-line decoration per line (`editor/setDecorations`). It
reads nothing else and changes no files. Its source is in
[`programs/error-lens`](https://github.com/HamzaBaghdadi/coder-extensions/tree/main/programs/error-lens).

## Credits and license

Inspired by [Error Lens](https://github.com/usernamehw/vscode-error-lens) for VS Code; this
is an independent implementation for Coder. Licensed under the Apache License 2.0, like this repository.
