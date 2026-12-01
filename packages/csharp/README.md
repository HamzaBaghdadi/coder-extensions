# C# for Semi Coder

C# and .NET in Semi Coder: a full C# development environment.

- **Language features**: Microsoft's own C# language server (Roslyn): completions, errors and warnings as you type,
  hover, go to definition and references, rename, code actions and refactorings, and formatting.
- **Solution Explorer**: its own icon in the Activity Bar. Your solution (`.sln` or `.slnx`), its folders and
  projects, each project's dependencies, and its files. Right-click for new files from templates (class,
  interface, record, enum, controller, test class…), build, rebuild, clean, run, set as startup project, add and
  remove project references, and manage NuGet packages.
- **NuGet**: browse nuget.org, see what a project has installed, and update packages, in a tab per project.
- **Test Explorer**: finds your xUnit, NUnit and MSTest tests, runs all of them or one, and shows what passed and
  what failed, with the failure's message.
- **Debugging**: press **F5**. The startup project is built and started under the debugger, using its launch
  profile (`Properties/launchSettings.json`). Set breakpoints by clicking left of a line number or with **F9**;
  step with **F10**, **F11** and **Shift+F11**; see variables, the call stack and watches in Run and Debug; hover a
  variable while paused to see its value; evaluate expressions in the Debug Console. A `.coder/launch.json` with
  `"type": "coreclr"` works too.
- **Build, run and publish**: commands for build, rebuild, clean, restore, run, `dotnet watch` (hot reload), test
  and publish, in the command palette (`Ctrl+Shift+P`, type "C#").

## Use it

1. Install this extension from Semi Coder's Extensions view (`Ctrl+Shift+X`). Semi Coder asks whether to let it run: it
   includes a program that connects Semi Coder with the language server, the debugger and the .NET SDK.
2. You need the [.NET SDK](https://dotnet.microsoft.com/download) for your projects (the language server itself needs
   .NET 10, which the extension tells you about if it's missing).
3. Open a folder with a solution or a project. The first time, the extension downloads Microsoft's C# language
   server and, when you first debug, the debugger. Both are checked against fixed hashes before they run.

Debugging needs Semi Coder 0.10.0 or later.

## About the debugger

Microsoft's .NET debugger (vsdbg) may only be used in Microsoft's own products, so this extension uses
[netcoredbg](https://github.com/Samsung/netcoredbg), Samsung's open-source (MIT) .NET debugger, the one other
editors outside Microsoft's use too. It debugs .NET Core and .NET 5 and later, on Windows, Linux and macOS (Apple
silicon).
