using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace ClaudeCode;

/// <summary>
/// The WebSocket server Claude Code connects to: localhost only, on a random port, and only with the
/// auth token from the lock file (<c>x-claude-code-ide-authorization</c>). Each connection is one
/// Claude Code session speaking MCP (JSON-RPC 2.0) in text frames.
/// </summary>
public sealed class IdeServer : IAsyncDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _token;
    private readonly Action<IdeClient> _connected;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<IdeClient> _clients = [];

    /// <param name="connected">Sets up a new session's handlers (called before it reads its first message).</param>
    public IdeServer(string token, Action<IdeClient> connected)
    {
        _token = token;
        _connected = connected;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync();
    }

    public int Port { get; }

    public IReadOnlyList<IdeClient> Clients
    {
        get
        {
            lock (_clients)
            {
                return _clients.ToList();
            }
        }
    }

    public async Task BroadcastAsync(string method, System.Text.Json.Nodes.JsonNode? parameters)
    {
        foreach (var client in Clients)
        {
            try
            {
                await client.Rpc.Notify(method, parameters?.DeepClone());
            }
            catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // that session is going away; its loop removes it
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        foreach (var client in Clients)
        {
            client.Abort();
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = ServeAsync(tcp);
        }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        using (tcp)
        {
            var stream = tcp.GetStream();
            WebSocket socket;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var request = await ReadRequestAsync(stream, timeout.Token);
                var response = Handshake(request, _token, out var protocol);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
                if (protocol is null)
                {
                    return; // refused (400 or 401 was sent)
                }

                socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
                {
                    IsServer = true,
                    SubProtocol = protocol is { Length: > 0 } ? protocol : null,
                    KeepAliveInterval = TimeSpan.FromSeconds(30),
                });
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or InvalidDataException or SocketException)
            {
                return;
            }

            var client = new IdeClient(socket);
            lock (_clients)
            {
                _clients.Add(client);
            }

            try
            {
                _connected(client);
                await client.RunAsync(_stop.Token);
            }
            finally
            {
                lock (_clients)
                {
                    _clients.Remove(client);
                }

                client.Rpc.Close();
                Log.Write("Claude Code disconnected.");
            }
        }
    }

    /// <summary>The HTTP upgrade request's lines, up to the blank line (read byte by byte: nothing after it is ours to read yet).</summary>
    private static async Task<List<string>> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        var one = new byte[1];
        while (lines.Count < 100)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                throw new IOException("The connection closed during the handshake.");
            }

            if (one[0] == '\n')
            {
                var text = line.ToString().TrimEnd('\r');
                if (text.Length == 0)
                {
                    return lines;
                }

                lines.Add(text);
                line.Clear();
            }
            else if (line.Length < 8192)
            {
                line.Append((char)one[0]);
            }
        }

        throw new InvalidDataException("Too many header lines.");
    }

    /// <summary>
    /// The HTTP response for an upgrade request: 101 with the accept key when it is a WebSocket upgrade
    /// carrying the right token, else 400/401. <paramref name="protocol"/> is the subprotocol to echo
    /// (empty when none was asked), or null when refused.
    /// </summary>
    internal static string Handshake(IReadOnlyList<string> request, string token, out string? protocol)
    {
        protocol = null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in request.Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        if (request.Count == 0 || !request[0].StartsWith("GET ", StringComparison.Ordinal)
            || !headers.TryGetValue("Upgrade", out var upgrade) || !upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase)
            || !headers.TryGetValue("Sec-WebSocket-Key", out var key) || key.Length == 0)
        {
            return "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
        }

        if (!headers.TryGetValue("x-claude-code-ide-authorization", out var given)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token)))
        {
            Log.Write("Refused a connection without the right token.");
            return "HTTP/1.1 401 Unauthorized\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
        }

        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
        protocol = headers.TryGetValue("Sec-WebSocket-Protocol", out var asked) ? asked.Split(',')[0].Trim() : string.Empty;
        var response = new StringBuilder()
            .Append("HTTP/1.1 101 Switching Protocols\r\n")
            .Append("Upgrade: websocket\r\n")
            .Append("Connection: Upgrade\r\n")
            .Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
        if (protocol.Length > 0)
        {
            response.Append("Sec-WebSocket-Protocol: ").Append(protocol).Append("\r\n");
        }

        return response.Append("\r\n").ToString();
    }
}

/// <summary>One Claude Code session on the WebSocket.</summary>
public sealed class IdeClient
{
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public IdeClient(WebSocket socket)
    {
        _socket = socket;
        Rpc = new JsonRpcPeer(SendAsync);
    }

    public JsonRpcPeer Rpc { get; }

    public void Abort() => _socket.Abort();

    /// <summary>Reads messages until the session ends.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > 64L * 1024 * 1024)
                {
                    throw new InvalidDataException("A message larger than 64 MB.");
                }

                if (result.EndOfMessage)
                {
                    Rpc.Receive(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                    message.SetLength(0);
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException or InvalidDataException)
        {
            // the session ended
        }
    }

    private async Task SendAsync(string json)
    {
        await _sendLock.WaitAsync();
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }
}

/// <summary>Writes to stderr, which Coder keeps for error messages (stdout is the protocol).</summary>
public static class Log
{
    public static void Write(string message) => Console.Error.WriteLine($"[claude-code] {message}");
}
