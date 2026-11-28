using System.Text;

namespace ClaudeCode.Acp;

/// <summary>
/// <c>claude-code --acp</c>: Claude Code as an Agent Client Protocol agent on stdio. Messages are JSON-RPC, one per
/// line (ACP's framing, not the Content-Length framing of Coder's Editor API). Logs go to stderr.
/// </summary>
public static class AcpMain
{
    public static async Task<int> RunAsync()
    {
        var output = Console.OpenStandardOutput();
        var writing = new SemaphoreSlim(1, 1);
        var client = new JsonRpcPeer(async json =>
        {
            var line = Encoding.UTF8.GetBytes(json + "\n"); // serialized JSON has no raw newlines
            await writing.WaitAsync();
            try
            {
                await output.WriteAsync(line);
                await output.FlushAsync();
            }
            finally
            {
                writing.Release();
            }
        });
        await using var agent = new AcpAgent(client, ClaudeCli.Find);
        var exit = new TaskCompletionSource();
        agent.Register(exit);

        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var reading = Task.Run(async () =>
        {
            try
            {
                while (await input.ReadLineAsync() is { } line)
                {
                    if (line.Trim().Length > 0)
                    {
                        client.Receive(line);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                Console.Error.WriteLine($"The client's connection broke: {exception.Message}");
            }
        });

        await Task.WhenAny(reading, exit.Task); // stdin closed (ACP's way to end), or exit
        client.Close();
        return 0;
    }
}
