# C# Snippets

The C# snippets from Microsoft's open-source C# extension (MIT), packaged for Semi Coder. Type a prefix, pick it
from the suggestion list, then press Tab to move between the placeholders. `class`, `ctor`,
`interface` and the other type snippets name themselves after the file.

| Prefix | Inserts | Prefix | Inserts |
|---|---|---|---|
| `prop` | auto property | `ctor` | constructor |
| `propfull` | property with a backing field | `propg` | auto property with a private setter |
| `propex`, `propexfull` | expression-bodied property (without / with a field) | `indexer` | indexer |
| `class` | class | `struct` | struct |
| `interface` | interface | `enum` | enum |
| `namespace` | namespace block | `fsnamespace` | file-scoped namespace |
| `cw` | `Console.WriteLine` | `svm`, `sim` | `void Main()`, `int Main()` |
| `if`, `else` | if / else | `switch` | switch |
| `for`, `forr` | for, reverse for | `foreach` | foreach |
| `while`, `do` | while, do-while | `try`, `tryf` | try-catch, try-finally |
| `using` | using statement | `lock` | lock |
| `exception` | custom exception class | `attribute` | custom attribute class |
| `equals` | `Equals` by the guidelines | `iterator`, `iterindex` | iterator, named iterator/indexer pair |
| `invoke` | safe event invoke | `mbox` | `MessageBox.Show` |
| `region` | `#region` | `ifd` | `#if` |
| `checked`, `unchecked`, `unsafe` | blocks | `disableformat` | turn formatting off for a region |
| `fact` | an xUnit test | | |

## Source and license

The snippets in [`snippets/csharp.json`](snippets/csharp.json) are copied unchanged from
[dotnet/vscode-csharp](https://github.com/dotnet/vscode-csharp/blob/3062c5612aa8ae658af4e662798ccce9adb7b0a8/snippets/csharp.json)
(commit `3062c56`). They are © .NET Foundation and Contributors and licensed under the MIT License,
included in [`LICENSE.txt`](LICENSE.txt). This package is not made or endorsed by Microsoft.
