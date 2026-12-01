namespace CSharp.Explorer;

/// <summary>The extension program Coder starts with the window: Solution Explorer, tests, NuGet and the commands.</summary>
public static class ExtensionMain
{
    public static async Task<int> RunAsync()
    {
        var stdio = new ContentLengthStream(Console.OpenStandardInput(), Console.OpenStandardOutput());
        var coder = new JsonRpcPeer(stdio.WriteAsync);
        var app = new App(coder);
        var exit = new TaskCompletionSource();
        app.Register(exit);

        var reading = Task.Run(async () =>
        {
            try
            {
                while (await stdio.ReadAsync() is { } message)
                {
                    coder.Receive(message);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
            {
                await Console.Error.WriteLineAsync($"Semi Coder's connection broke: {exception.Message}");
            }
        });

        await Task.WhenAny(reading, exit.Task); // Coder said exit, or Coder is gone
        app.Dispose();
        coder.Close();
        return 0;
    }
}
