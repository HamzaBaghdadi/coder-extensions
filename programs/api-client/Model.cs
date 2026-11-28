using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ApiClient;

/// <summary>A key/value row (a header, a query parameter, a variable) that can be switched off without deleting it.</summary>
public sealed class Pair
{
    public string Id { get; set; } = NewId();

    public bool On { get; set; } = true;

    public string Key { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public static string NewId() => Guid.NewGuid().ToString("N")[..10];
}

public sealed class Auth
{
    /// <summary><c>none</c>, <c>bearer</c> or <c>basic</c>.</summary>
    public string Type { get; set; } = "none";

    public string Token { get; set; } = string.Empty;

    public string User { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;
}

public sealed class Request
{
    public string Id { get; set; } = Pair.NewId();

    public string Name { get; set; } = "New Request";

    public string Method { get; set; } = "GET";

    public string Url { get; set; } = string.Empty;

    public List<Pair> Params { get; set; } = [];

    public List<Pair> Headers { get; set; } = [];

    /// <summary><c>none</c>, <c>json</c>, <c>text</c> or <c>form</c> (url-encoded, from <see cref="Form"/>).</summary>
    public string BodyType { get; set; } = "none";

    public string Body { get; set; } = string.Empty;

    public List<Pair> Form { get; set; } = [];

    public Auth Auth { get; set; } = new();
}

public sealed class Collection
{
    public string Id { get; set; } = Pair.NewId();

    public string Name { get; set; } = "New Collection";

    public List<Request> Requests { get; set; } = [];
}

public sealed class Environment
{
    public string Id { get; set; } = Pair.NewId();

    public string Name { get; set; } = "New Environment";

    public List<Pair> Variables { get; set; } = [];
}

/// <summary>Everything saved: collections of requests, environments and which one is active.</summary>
public sealed class Workspace
{
    public List<Collection> Collections { get; set; } = [];

    public List<Environment> Environments { get; set; } = [];

    public string? ActiveEnvironment { get; set; }

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public IEnumerable<Request> AllRequests => Collections.SelectMany(c => c.Requests);

    public Request? FindRequest(string id) => AllRequests.FirstOrDefault(r => r.Id == id);

    public Collection? CollectionOf(string requestId) => Collections.FirstOrDefault(c => c.Requests.Any(r => r.Id == requestId));

    public Environment? Active => Environments.FirstOrDefault(e => e.Id == ActiveEnvironment);

    /// <summary>A first-run workspace: one collection with an example request, and a local environment.</summary>
    public static Workspace Starter()
    {
        var local = new Environment { Name = "Local", Variables = [new Pair { Key = "baseUrl", Value = "https://httpbin.org" }] };
        return new Workspace
        {
            Collections =
            [
                new Collection
                {
                    Name = "Examples",
                    Requests =
                    [
                        new Request { Name = "Get JSON", Method = "GET", Url = "{{baseUrl}}/json", Headers = [new Pair { Key = "Accept", Value = "application/json" }] },
                        new Request { Name = "Post data", Method = "POST", Url = "{{baseUrl}}/post", BodyType = "json", Body = "{\n  \"hello\": \"world\"\n}" },
                    ],
                },
            ],
            Environments = [local],
            ActiveEnvironment = local.Id,
        };
    }
}

/// <summary>Loads and saves the workspace as JSON (in the open folder's <c>.api-client</c>, so a team can commit it).</summary>
public sealed class Store(string file)
{
    public string File { get; } = file;

    public Workspace Load()
    {
        try
        {
            if (System.IO.File.Exists(File))
            {
                return JsonSerializer.Deserialize(System.IO.File.ReadAllText(File), ApiClientJson.Default.Workspace) ?? Workspace.Starter();
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Couldn't read {File}: {exception.Message}");
        }

        return Workspace.Starter();
    }

    public void Save(Workspace workspace)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            var temporary = File + ".tmp";
            System.IO.File.WriteAllText(temporary, JsonSerializer.Serialize(workspace, ApiClientJson.Default.Workspace));
            System.IO.File.Move(temporary, File, overwrite: true); // whole, or not at all
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Couldn't save {File}: {exception.Message}");
        }
    }

    /// <summary>Where the workspace lives: the open folder's <c>.api-client/collections.json</c>, else the user's profile.</summary>
    public static string PathFor(string? folder) =>
        folder is { Length: > 0 }
            ? Path.Combine(folder, ".api-client", "collections.json")
            : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".coder", "api-client", "collections.json");
}

/// <summary>Source-generated JSON (the program is trimmed).</summary>
[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(Workspace))]
public sealed partial class ApiClientJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary><c>{{name}}</c> variables, and keeping a request's query parameters and its URL in step.</summary>
public static partial class Variables
{
    [GeneratedRegex(@"\{\{\s*([\w.\-]+)\s*\}\}")]
    private static partial Regex Reference();

    /// <summary>Replaces <c>{{name}}</c> with the environment's value (unknown names stay as they are).</summary>
    public static string Resolve(string text, Environment? environment)
    {
        if (environment is null || !text.Contains("{{", StringComparison.Ordinal))
        {
            return text;
        }

        var values = environment.Variables.Where(v => v.On && v.Key.Length > 0).GroupBy(v => v.Key).ToDictionary(g => g.Key, g => g.Last().Value);
        return Reference().Replace(text, m => values.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value);
    }

    /// <summary>The query parameters written in a URL (after <c>?</c>), keeping the ids of rows that match.</summary>
    public static List<Pair> ParamsOf(string url, IReadOnlyList<Pair> previous)
    {
        var query = url.IndexOf('?', StringComparison.Ordinal) is var at and >= 0 ? url[(at + 1)..] : string.Empty;
        var hash = query.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            query = query[..hash];
        }

        var parsed = new List<Pair>();
        var i = 0;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var key = Uri.UnescapeDataString((equals < 0 ? part : part[..equals]).Replace('+', ' '));
            var value = equals < 0 ? string.Empty : Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' '));
            var enabled = previous.Where(p => p.On).ToList();
            parsed.Add(new Pair { Id = i < enabled.Count ? enabled[i].Id : Pair.NewId(), Key = key, Value = value });
            i++;
        }

        // Switched-off rows aren't in the URL: keep them.
        parsed.AddRange(previous.Where(p => !p.On));
        return parsed;
    }

    /// <summary>The URL with its query rebuilt from the switched-on parameters (<c>{{variables}}</c> left unescaped).</summary>
    public static string WithParams(string url, IReadOnlyList<Pair> parameters)
    {
        var at = url.IndexOf('?', StringComparison.Ordinal);
        var hash = url.IndexOf('#', StringComparison.Ordinal);
        var fragment = hash >= 0 ? url[hash..] : string.Empty;
        var path = at >= 0 ? url[..at] : hash >= 0 ? url[..hash] : url;
        var query = string.Join("&", parameters.Where(p => p.On && p.Key.Length > 0).Select(p => p.Value.Length > 0 ? $"{Escape(p.Key)}={Escape(p.Value)}" : Escape(p.Key)));
        return path + (query.Length > 0 ? "?" + query : string.Empty) + fragment;
    }

    private static string Escape(string text) =>
        Reference().IsMatch(text) ? text : Uri.EscapeDataString(text).Replace("%2C", ",", StringComparison.Ordinal);
}

/// <summary>The answer to a request, or why there wasn't one.</summary>
public sealed record Response(int Status, string Reason, long Milliseconds, long Bytes, IReadOnlyList<(string Key, string Value)> Headers, string Body, string Language)
{
    public string? Error { get; init; }

    public static Response Failed(string error, long milliseconds) => new(0, string.Empty, milliseconds, 0, [], string.Empty, "plaintext") { Error = error };
}

/// <summary>Sends a request (variables resolved, auth applied) and reads the response.</summary>
public static class Sender
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public static HttpRequestMessage Build(Request request, Environment? environment)
    {
        string R(string text) => Variables.Resolve(text, environment);
        var url = R(request.Url).Trim();
        if (!url.Contains("://", StringComparison.Ordinal))
        {
            url = "https://" + url; // like Postman: a bare host means https
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"\"{url}\" isn't an http(s) address.");
        }

        var message = new HttpRequestMessage(new HttpMethod(request.Method), uri);
        HttpContent? content = request.BodyType switch
        {
            "json" => new StringContent(R(request.Body), System.Text.Encoding.UTF8, "application/json"),
            "text" => new StringContent(R(request.Body), System.Text.Encoding.UTF8, "text/plain"),
            "form" => new FormUrlEncodedContent(request.Form.Where(p => p.On && p.Key.Length > 0).Select(p => new KeyValuePair<string, string>(R(p.Key), R(p.Value)))),
            _ => null,
        };
        if (content is not null && request.Method is not ("GET" or "HEAD"))
        {
            message.Content = content;
        }

        switch (request.Auth.Type)
        {
            case "bearer" when request.Auth.Token.Length > 0:
                message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + R(request.Auth.Token));
                break;
            case "basic":
                var credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{R(request.Auth.User)}:{R(request.Auth.Password)}"));
                message.Headers.TryAddWithoutValidation("Authorization", "Basic " + credentials);
                break;
        }

        foreach (var header in request.Headers.Where(h => h.On && h.Key.Length > 0))
        {
            var key = R(header.Key);
            var value = R(header.Value);
            if (!message.Headers.TryAddWithoutValidation(key, value))
            {
                message.Content?.Headers.Remove(key);
                message.Content?.Headers.TryAddWithoutValidation(key, value); // Content-Type and friends
            }
        }

        return message;
    }

    public static async Task<Response> SendAsync(HttpClient http, Request request, Environment? environment, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var message = Build(request, environment);
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            clock.Stop();
            var headers = response.Headers.Concat(response.Content.Headers).SelectMany(h => h.Value.Select(v => (h.Key, v))).ToList();
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var text = DecodeBody(bytes, response.Content.Headers.ContentType?.CharSet);
            var (body, language) = Pretty(text, mediaType);
            return new Response((int)response.StatusCode, response.ReasonPhrase ?? string.Empty, clock.ElapsedMilliseconds, bytes.LongLength, headers, body, language);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Response.Failed("Cancelled.", clock.ElapsedMilliseconds);
        }
        catch (TaskCanceledException)
        {
            return Response.Failed($"No answer within {Timeout.TotalSeconds:N0} seconds.", clock.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is HttpRequestException or ArgumentException or InvalidOperationException or FormatException or NotSupportedException)
        {
            return Response.Failed(exception.InnerException is { } inner ? $"{exception.Message} {inner.Message}" : exception.Message, clock.ElapsedMilliseconds);
        }
    }

    private static string DecodeBody(byte[] bytes, string? charset)
    {
        try
        {
            var encoding = charset is { Length: > 0 } ? System.Text.Encoding.GetEncoding(charset.Trim('"')) : System.Text.Encoding.UTF8;
            return encoding.GetString(bytes);
        }
        catch (ArgumentException)
        {
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>JSON indented, and the language to show the body in.</summary>
    public static (string Body, string Language) Pretty(string text, string mediaType)
    {
        var trimmed = text.TrimStart();
        if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                return (JsonNode.Parse(text)?.ToJsonString(Workspace.Json) ?? text, "json");
            }
            catch (JsonException)
            {
                // not JSON after all
            }
        }

        return mediaType switch
        {
            _ when mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) => (text, "html"),
            _ when mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) => (text, "xml"),
            _ when mediaType.Contains("javascript", StringComparison.OrdinalIgnoreCase) => (text, "javascript"),
            _ when mediaType.Contains("css", StringComparison.OrdinalIgnoreCase) => (text, "css"),
            _ => (text, "plaintext"),
        };
    }
}
