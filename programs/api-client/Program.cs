namespace ApiClient;

/// <summary>
/// Coder starts this program for the API Client extension. It talks to Coder on stdio (Coder's Editor API) and
/// draws its interface with Coder panels: build HTTP requests, send them, read the responses, save collections.
/// </summary>
public static class Program
{
    public static async Task<int> Main()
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
                Console.Error.WriteLine($"Semi Coder's connection broke: {exception.Message}");
            }
        });

        await Task.WhenAny(reading, exit.Task); // Coder said exit, or Coder is gone
        app.SaveNow();
        coder.Close();
        return 0;
    }
}
