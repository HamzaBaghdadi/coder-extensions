using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace ClaudeCode.Tests;

/// <summary>
/// The extension between a fake Coder (its Editor API, in memory) and a fake Claude Code (a real
/// WebSocket client that finds the server through the lock file, as the CLI does).
/// </summary>
public sealed class IntegrationTests : IAsyncLifetime
{
    private readonly string _lockFolder = Directory.CreateTempSubdirectory("claude-code-locks-").FullName;
    private readonly string _work = Directory.CreateTempSubdirectory("claude-code-work-").FullName;
    private readonly FakeCoder _coder = new();
    private Integration _integration = null!;

    /// <summary>Where the program finds <c>claude</c> (null: not installed), so tests don't depend on this machine.</summary>
    private string? _claude;

    public async ValueTask InitializeAsync()
    {
        _integration = new Integration(_coder.ExtensionSide, coderPid: 4242, _lockFolder, () => _claude);
        _integration.Register(new TaskCompletionSource());
        _coder.Connect(_integration);
        await _coder.Coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_work) });
    }

    public async ValueTask DisposeAsync()
    {
        await _integration.DisposeAsync();
        Directory.Delete(_lockFolder, recursive: true);
        Directory.Delete(_work, recursive: true);
    }

    [Fact]
    public void The_lock_file_announces_coder_with_its_folders_and_a_token()
    {
        var lockFile = JsonNode.Parse(File.ReadAllText(Path.Combine(_lockFolder, $"{_integration.Port}.lock")))!;

        Assert.Equal(4242, lockFile["pid"]!.GetValue<int>());
        Assert.Equal(_work, lockFile["workspaceFolders"]![0]!.GetValue<string>());
        Assert.Equal("Semi Coder", lockFile["ideName"]!.GetValue<string>());
        Assert.Equal("ws", lockFile["transport"]!.GetValue<string>());
        Assert.Equal(_integration.Token, lockFile["authToken"]!.GetValue<string>());
        Assert.Equal(36, _integration.Token.Length);
    }

    [Fact]
    public async Task A_connection_without_the_token_is_refused()
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("x-claude-code-ide-authorization", "wrong");
        await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_integration.Port}"), TestContext.Current.CancellationToken));

        using var noToken = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<WebSocketException>(() => noToken.ConnectAsync(new Uri($"ws://127.0.0.1:{_integration.Port}"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Claude_initializes_lists_the_tools_and_hears_about_the_selection()
    {
        await using var claude = await FakeClaude.ConnectAsync(_lockFolder);
        var initialize = await claude.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = "2024-11-05", ["capabilities"] = new JsonObject() });
        Assert.Equal("2024-11-05", initialize!["protocolVersion"]!.GetValue<string>());

        var tools = (await claude.RequestAsync("tools/list", null))!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["openFile", "openDiff", "getCurrentSelection", "getLatestSelection", "getOpenEditors", "getWorkspaceFolders", "getDiagnostics", "checkDocumentDirty", "saveDocument", "closeAllDiffTabs"], tools);

        var file = Path.Combine(_work, "a.cs");
        await _coder.Coder.Notify("editor/selectionChanged", CoderSelection(file, "int x", 2, 4, 2, 9));
        var changed = await claude.NextNotificationAsync("selection_changed");
        Assert.Equal("int x", changed["text"]!.GetValue<string>());
        Assert.Equal(file, changed["filePath"]!.GetValue<string>());
        Assert.Equal(new Uri(file).AbsoluteUri, changed["fileUrl"]!.GetValue<string>());
        Assert.Equal(4, changed["selection"]!["start"]!["character"]!.GetValue<int>());
        Assert.False(changed["selection"]!["isEmpty"]!.GetValue<bool>());

        // The latest selection stays when the caret moves on.
        await _coder.Coder.Notify("editor/selectionChanged", CoderSelection(file, "", 5, 0, 5, 0));
        var latest = Json(await claude.CallToolAsync("getLatestSelection", new JsonObject()));
        Assert.Equal("int x", latest["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Tools_answer_through_coders_editor_api()
    {
        var file = Path.Combine(_work, "Program.cs");
        await File.WriteAllTextAsync(file, "class A\n{\n    void Run() { }\n}\n", TestContext.Current.CancellationToken);
        _coder.Answer("editor/text", _ => new JsonObject { ["text"] = File.ReadAllText(file), ["isOpen"] = false });
        _coder.Answer("editor/open", p => new JsonObject { ["path"] = p!["path"]!.DeepClone(), ["languageId"] = "csharp", ["lineCount"] = 5 });
        _coder.Answer("editor/selection", _ => CoderSelection(file, "Run", 2, 9, 2, 12));
        _coder.Answer("editor/list", _ => new JsonObject { ["editors"] = new JsonArray(new JsonObject { ["path"] = file, ["title"] = "Program.cs", ["languageId"] = "csharp", ["isActive"] = true, ["isDirty"] = true }) });
        _coder.Answer("workspace/folders", _ => new JsonObject { ["folders"] = new JsonArray(_work) });
        _coder.Answer("diagnostics/get", _ => new JsonObject
        {
            ["files"] = new JsonArray(new JsonObject
            {
                ["path"] = file,
                ["diagnostics"] = new JsonArray(new JsonObject { ["range"] = CoderRange(2, 9, 2, 12), ["severity"] = "warning", ["message"] = "Unused", ["source"] = "csharp", ["code"] = "CS0168" }),
            }),
        });
        _coder.Answer("editor/isDirty", _ => new JsonObject { ["isOpen"] = true, ["isDirty"] = true });
        _coder.Answer("editor/save", _ => new JsonObject { ["saved"] = true });
        await using var claude = await FakeClaude.ConnectAsync(_lockFolder);

        // openFile by text selects from startText to the end of endText.
        Assert.Equal($"Opened file: {file}", Text(await claude.CallToolAsync("openFile", new JsonObject { ["filePath"] = file, ["startText"] = "void", ["endText"] = "}" })));
        var opened = _coder.Last("editor/open")!;
        Assert.Equal(CoderRange(2, 4, 2, 18).ToJsonString(), opened["range"]!.ToJsonString());
        Assert.True(opened["focus"]!.GetValue<bool>());

        // ...by lines, in the background.
        var background = Json(await claude.CallToolAsync("openFile", new JsonObject { ["filePath"] = file, ["startLine"] = 1, ["endLine"] = 2, ["makeFrontmost"] = false }));
        Assert.Equal("csharp", background["languageId"]!.GetValue<string>());
        Assert.Equal(CoderRange(0, 0, 1, 1).ToJsonString(), _coder.Last("editor/open")!["range"]!.ToJsonString());

        var selection = Json(await claude.CallToolAsync("getCurrentSelection", new JsonObject()));
        Assert.Equal("Run", selection["text"]!.GetValue<string>());

        var tab = Json(await claude.CallToolAsync("getOpenEditors", new JsonObject()))["tabs"]![0]!;
        Assert.Equal((new Uri(file).AbsoluteUri, true, true, "Program.cs"), (tab["uri"]!.GetValue<string>(), tab["isActive"]!.GetValue<bool>(), tab["isDirty"]!.GetValue<bool>(), tab["label"]!.GetValue<string>()));

        var folders = Json(await claude.CallToolAsync("getWorkspaceFolders", new JsonObject()));
        Assert.Equal(_work, folders["rootPath"]!.GetValue<string>());

        var diagnostics = Json(await claude.CallToolAsync("getDiagnostics", new JsonObject { ["uri"] = new Uri(file).AbsoluteUri }));
        Assert.Equal(file, _coder.Last("diagnostics/get")!["path"]!.GetValue<string>());
        Assert.Equal("Warning", diagnostics[0]!["diagnostics"]![0]!["severity"]!.GetValue<string>());

        Assert.True(Json(await claude.CallToolAsync("checkDocumentDirty", new JsonObject { ["filePath"] = file }))["isDirty"]!.GetValue<bool>());
        Assert.True(Json(await claude.CallToolAsync("saveDocument", new JsonObject { ["filePath"] = file }))["saved"]!.GetValue<bool>());

        // A tool that doesn't exist, or a missing argument, is a JSON-RPC error.
        var unknown = await Assert.ThrowsAsync<RpcException>(() => claude.CallToolAsync("nope", new JsonObject()));
        Assert.Equal(RpcException.MethodNotFound, unknown.Code);
        var missing = await Assert.ThrowsAsync<RpcException>(() => claude.CallToolAsync("openFile", new JsonObject()));
        Assert.Equal(RpcException.InvalidParams, missing.Code);
    }

    [Fact]
    public async Task OpenDiff_waits_for_the_user_and_reports_saved_or_rejected()
    {
        var file = Path.Combine(_work, "a.txt");
        var decisions = Channel.CreateUnbounded<bool>();
        _coder.AnswerAsync("diff/review", async p =>
        {
            var accepted = await decisions.Reader.ReadAsync();
            return new JsonObject { ["accepted"] = accepted, ["text"] = accepted ? p!["proposed"]!.DeepClone() : null };
        });
        _coder.Answer("diff/close", _ => new JsonObject { ["closed"] = 1 });
        _coder.Answer("diff/closeAll", _ => new JsonObject { ["closed"] = 3 });
        await using var claude = await FakeClaude.ConnectAsync(_lockFolder);
        var arguments = new JsonObject { ["old_file_path"] = file, ["new_file_path"] = file, ["new_file_contents"] = "new text\n", ["tab_name"] = "✻ [Claude Code] a.txt" };

        var saved = claude.CallToolAsync("openDiff", arguments);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(saved.IsCompleted); // blocked on the user
        var review = _coder.Last("diff/review")!;
        Assert.Equal((file, "new text\n", "✻ [Claude Code] a.txt", false), (review["path"]!.GetValue<string>(), review["proposed"]!.GetValue<string>(), review["title"]!.GetValue<string>(), review["apply"]!.GetValue<bool>()));
        decisions.Writer.TryWrite(true);
        Assert.Equal(["FILE_SAVED", "new text\n"], Texts(await saved));

        var rejected = claude.CallToolAsync("openDiff", (JsonObject)arguments.DeepClone());
        decisions.Writer.TryWrite(false);
        Assert.Equal(["DIFF_REJECTED", "✻ [Claude Code] a.txt"], Texts(await rejected));

        Assert.Equal("TAB_CLOSED", Text(await claude.CallToolAsync("close_tab", new JsonObject { ["tab_name"] = "✻ [Claude Code] a.txt" })));
        Assert.Equal("✻ [Claude Code] a.txt", _coder.Last("diff/close")!["title"]!.GetValue<string>());
        Assert.Equal("CLOSED_3_DIFF_TABS", Text(await claude.CallToolAsync("closeAllDiffTabs", new JsonObject())));
    }

    [Fact]
    public async Task Commands_open_a_connected_terminal_and_mention_the_selection()
    {
        var file = Path.Combine(_work, "a.cs");
        _coder.Answer("terminal/create", _ => new JsonObject());
        _coder.Answer("window/showMessage", _ => new JsonObject());
        _coder.Answer("editor/selection", _ => CoderSelection(file, "x", 3, 0, 7, 0));

        // Claude opens in its side-bar tab, run directly and connected to this server.
        _claude = @"C:\Users\Some One\.local\bin\claude.exe";
        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.OpenCommand });
        var terminal = _coder.Last("terminal/create")!;
        Assert.Equal(("Claude Code", Integration.ViewId, _work), (terminal["name"]!.GetValue<string>(), terminal["view"]!.GetValue<string>(), terminal["cwd"]!.GetValue<string>()));
        Assert.Equal(_integration.Port.ToString(), terminal["env"]!["CLAUDE_CODE_SSE_PORT"]!.GetValue<string>());
        Assert.Equal("true", terminal["env"]!["ENABLE_IDE_INTEGRATION"]!.GetValue<string>());
        Assert.Equal(_claude, terminal["program"]!.GetValue<string>());
        Assert.Empty(terminal["args"]!.AsArray());
        Assert.Null(terminal["message"]);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal($"& \"{_claude}\"", terminal["command"]!.GetValue<string>()); // for a Coder that can only type it (PowerShell)
        }

        // npm's claude.cmd runs through cmd.exe.
        _claude = @"C:\npm\claude.cmd";
        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.OpenCommand });
        terminal = _coder.Last("terminal/create")!;
        Assert.Equal(("cmd.exe", "/c", _claude), (terminal["program"]!.GetValue<string>(), terminal["args"]![0]!.GetValue<string>(), terminal["args"]![1]!.GetValue<string>()));
        _claude = null;

        // With no Claude connected, adding the selection explains why nothing happened.
        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.AddSelectionCommand });
        Assert.Contains("isn't connected", _coder.Last("window/showMessage")!["text"]!.GetValue<string>(), StringComparison.Ordinal);

        await using var claude = await FakeClaude.ConnectAsync(_lockFolder);
        await WaitUntilAsync(() => _integration.Server!.Clients.Count == 1);
        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.AddSelectionCommand });
        var mention = await claude.NextNotificationAsync("at_mentioned");
        Assert.Equal((file, 3, 6), (mention["filePath"]!.GetValue<string>(), mention["lineStart"]!.GetValue<int>(), mention["lineEnd"]!.GetValue<int>())); // ends at line 7's start: lines 3-6
    }

    [Fact]
    public async Task Without_the_cli_Coder_asks_to_install_it_and_the_tab_runs_the_installer_then_claude()
    {
        _coder.Answer("terminal/create", _ => new JsonObject());
        _coder.Answer("window/showMessageRequest", p => p!["actions"]![0]!.DeepClone()); // the user picks "Install Claude Code"

        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.OpenCommand });
        var question = _coder.Last("window/showMessageRequest")!;
        Assert.Equal("Claude Code isn't installed. Install it now?", question["message"]!.GetValue<string>());
        Assert.Contains(ClaudeCli.InstallerUrl, question["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(Integration.InstallAction, question["actions"]![0]!["title"]!.GetValue<string>());

        var terminal = _coder.Last("terminal/create")!;
        var (program, arguments) = ClaudeCli.InstallThenRun();
        Assert.Equal(program, terminal["program"]!.GetValue<string>());
        Assert.Equal(arguments, terminal["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Contains(ClaudeCli.InstallCommand, arguments[^1], StringComparison.Ordinal); // the installer, then Claude
        Assert.True(terminal["replace"]!.GetValue<bool>());
        Assert.Equal(_integration.Port.ToString(), terminal["env"]!["CLAUDE_CODE_SSE_PORT"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_the_cli_declining_or_an_older_coder_shows_how_to_install_it()
    {
        _coder.Answer("terminal/create", _ => new JsonObject());

        // "Not Now": the tab explains how to install it by hand.
        _coder.Answer("window/showMessageRequest", p => p!["actions"]![1]!.DeepClone());
        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.OpenCommand });
        var terminal = _coder.Last("terminal/create")!;
        Assert.Null(terminal["program"]);
        Assert.Contains(ClaudeCli.InstallCommand, terminal["message"]!.GetValue<string>(), StringComparison.Ordinal);

        // A Coder before 0.5.0 can't ask (unknown method): the same help, no error.
        _coder.AnswerAsync("window/showMessageRequest", _ => throw new RpcException(RpcException.MethodNotFound, "Unknown method window/showMessageRequest."));
        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.OpenCommand });
        Assert.Contains("isn't installed", _coder.Last("terminal/create")!["message"]!.GetValue<string>(), StringComparison.Ordinal);

        // Once installed, Claude replaces the help shell.
        _claude = "claude.exe";
        await _coder.Coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Integration.OpenCommand });
        terminal = _coder.Last("terminal/create")!;
        Assert.Equal(("claude.exe", true), (terminal["program"]!.GetValue<string>(), terminal["replace"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task Shutting_down_removes_the_lock_file_and_stale_ones_from_an_earlier_run()
    {
        var stale = Path.Combine(_lockFolder, "1.lock");
        var someoneElse = Path.Combine(_lockFolder, "2.lock");
        await File.WriteAllTextAsync(stale, """{ "pid": 4242, "ideName": "Coder", "authToken": "old" }""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(someoneElse, """{ "pid": 4242, "ideName": "Visual Studio Code", "authToken": "theirs" }""", TestContext.Current.CancellationToken);
        var ownCoder = new FakeCoder();
        var second = new Integration(ownCoder.ExtensionSide, 4242, _lockFolder);
        second.Register(new TaskCompletionSource());
        ownCoder.Connect(second);
        await ownCoder.Coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_work) });

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(someoneElse));
        var own = Path.Combine(_lockFolder, $"{second.Port}.lock");
        Assert.True(File.Exists(own));

        await ownCoder.Coder.RequestAsync("shutdown", null);
        Assert.False(File.Exists(own));
    }

    /// <summary>The published program as Coder runs it: a real process on stdio, and Claude over a real socket.</summary>
    [Fact]
    public async Task The_built_program_serves_claude_over_stdio_and_websocket()
    {
        // CLAUDE_CODE_PROGRAM tests a published build (trimmed, single file); else the one built beside the tests.
        var program = Environment.GetEnvironmentVariable("CLAUDE_CODE_PROGRAM") is { Length: > 0 } published
            ? published
            : Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "claude-code.exe" : "claude-code");
        Assert.True(File.Exists(program), program);
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            Environment = { ["CODER_PID"] = "4343", ["CLAUDE_CONFIG_DIR"] = Path.Combine(_lockFolder, "process") },
        };
        using var process = Process.Start(start)!;
        process.BeginErrorReadLine();
        var stdio = new ContentLengthStream(process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
        var coder = new JsonRpcPeer(stdio.WriteAsync);
        coder.OnRequest("editor/selection", (_, _) => Task.FromResult<JsonNode?>(CoderSelection(Path.Combine(_work, "x.cs"), "hello", 0, 0, 0, 5)));
        _ = Task.Run(async () =>
        {
            while (await stdio.ReadAsync() is { } message)
            {
                coder.Receive(message);
            }
        });

        var initialized = await coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_work) }).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("claude-code", initialized!["name"]!.GetValue<string>());
        var locks = Path.Combine(_lockFolder, "process", "ide");
        await using (var claude = await FakeClaude.ConnectAsync(locks))
        {
            var selection = Json(await claude.CallToolAsync("getCurrentSelection", new JsonObject()));
            Assert.Equal("hello", selection["text"]!.GetValue<string>());
        }

        await coder.RequestAsync("shutdown", null).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await coder.Notify("exit", null);
        Assert.True(process.WaitForExit(10_000), "the program didn't exit");
        Assert.Empty(Directory.GetFiles(locks, "*.lock"));
    }

    // Helpers -----------------------------------------------------------------------------------

    private static JsonObject CoderRange(int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startCharacter },
        ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCharacter },
    };

    private static JsonObject CoderSelection(string path, string text, int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["path"] = path,
        ["text"] = text,
        ["range"] = CoderRange(startLine, startCharacter, endLine, endCharacter),
        ["isEmpty"] = text.Length == 0,
    };

    private static List<string> Texts(JsonNode? result) => result!["content"]!.AsArray().Select(c => c!["text"]!.GetValue<string>()).ToList();

    private static string Text(JsonNode? result) => Texts(result)[0];

    private static JsonNode Json(JsonNode? result) => JsonNode.Parse(Text(result))!;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(condition());
    }

    /// <summary>Coder's side of the stdio connection, in memory: answers the Editor API calls it is told to and records them.</summary>
    private sealed class FakeCoder
    {
        private readonly Dictionary<string, JsonNode?> _last = new(StringComparer.Ordinal);
        private Integration? _integration;

        public FakeCoder()
        {
            JsonRpcPeer? coder = null;
            JsonRpcPeer? extension = null;
            coder = new JsonRpcPeer(message =>
            {
                extension!.Receive(message);
                return Task.CompletedTask;
            });
            extension = new JsonRpcPeer(message =>
            {
                coder.Receive(message);
                return Task.CompletedTask;
            });
            Coder = coder;
            ExtensionSide = extension;
        }

        /// <summary>Coder's end: requests to the extension, and the Editor API it answers.</summary>
        public JsonRpcPeer Coder { get; }

        /// <summary>The end the extension writes to.</summary>
        public JsonRpcPeer ExtensionSide { get; }

        public void Connect(Integration integration) => _integration = integration;

        public void Answer(string method, Func<JsonNode?, JsonNode?> answer) =>
            Coder.OnRequest(method, (p, _) =>
            {
                lock (_last)
                {
                    _last[method] = p?.DeepClone();
                }

                return Task.FromResult(answer(p));
            });

        public void AnswerAsync(string method, Func<JsonNode?, Task<JsonNode?>> answer) =>
            Coder.OnRequest(method, (p, _) =>
            {
                lock (_last)
                {
                    _last[method] = p?.DeepClone();
                }

                return answer(p);
            });

        public JsonNode? Last(string method)
        {
            lock (_last)
            {
                return _last.GetValueOrDefault(method);
            }
        }
    }

    /// <summary>Claude Code's side: finds the server in the lock file and connects with its token, as the CLI does.</summary>
    private sealed class FakeClaude : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket;
        private readonly JsonRpcPeer _rpc;
        private readonly Channel<(string Method, JsonNode? Params)> _notifications = Channel.CreateUnbounded<(string, JsonNode?)>();
        private readonly CancellationTokenSource _stop = new();

        private FakeClaude(ClientWebSocket socket)
        {
            _socket = socket;
            _rpc = new JsonRpcPeer(async json => await _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None));
            foreach (var method in new[] { "selection_changed", "at_mentioned" })
            {
                _rpc.OnNotification(method, p => _notifications.Writer.TryWrite((method, p)));
            }

            _ = ReadAsync();
        }

        public static async Task<FakeClaude> ConnectAsync(string lockFolder)
        {
            var file = Directory.GetFiles(lockFolder, "*.lock").Single(f => JsonNode.Parse(File.ReadAllText(f))?["ideName"]?.GetValue<string>() == "Semi Coder");
            var lockFile = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("x-claude-code-ide-authorization", lockFile["authToken"]!.GetValue<string>());
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{Path.GetFileNameWithoutExtension(file)}"), CancellationToken.None);
            var claude = new FakeClaude(socket);
            await claude._rpc.Notify("ide_connected", new JsonObject { ["pid"] = Environment.ProcessId });
            return claude;
        }

        public Task<JsonNode?> RequestAsync(string method, JsonNode? parameters) => _rpc.RequestAsync(method, parameters).WaitAsync(TimeSpan.FromSeconds(10));

        public Task<JsonNode?> CallToolAsync(string name, JsonObject arguments) =>
            _rpc.RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments }).WaitAsync(TimeSpan.FromSeconds(10));

        public async Task<JsonNode> NextNotificationAsync(string method)
        {
            while (true)
            {
                var (name, parameters) = await _notifications.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (name == method)
                {
                    return parameters!;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _socket.Abort();
            _socket.Dispose();
        }

        private async Task ReadAsync()
        {
            var buffer = new byte[64 * 1024];
            var message = new MemoryStream();
            try
            {
                while (_socket.State == WebSocketState.Open)
                {
                    var result = await _socket.ReceiveAsync(buffer, _stop.Token);
                    message.Write(buffer, 0, result.Count);
                    if (result.EndOfMessage)
                    {
                        _rpc.Receive(Encoding.UTF8.GetString(message.ToArray()));
                        message.SetLength(0);
                    }
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // closed
            }
        }
    }
}
