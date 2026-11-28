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

    /// <summary>In a multipart form: <c>text</c>, or <c>file</c> (the value is the file's path).</summary>
    public string Type { get; set; } = "text";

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

    /// <summary>
    /// <c>none</c>, <c>json</c>, <c>text</c>, <c>form</c> (url-encoded, from <see cref="Form"/>), <c>multipart</c>
    /// (form data with files, from <see cref="Multipart"/>) or <c>file</c> (one file as the body, <see cref="BodyFile"/>).
    /// </summary>
    public string BodyType { get; set; } = "none";

    public string Body { get; set; } = string.Empty;

    public List<Pair> Form { get; set; } = [];

    public List<Pair> Multipart { get; set; } = [];

    public string BodyFile { get; set; } = string.Empty;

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
[System.Text.Json.Serialization.JsonSerializable(typeof(List<SavedCookie>))]
public sealed partial class ApiClientJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>A cookie as saved to disk.</summary>
public sealed class SavedCookie
{
    public string Domain { get; set; } = string.Empty;

    public string Path { get; set; } = "/";

    public string Name { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public DateTime? Expires { get; set; }

    public bool Secure { get; set; }

    public bool HttpOnly { get; set; }
}

/// <summary>
/// Cookies, like a browser's: responses set them (<c>Set-Cookie</c>), requests to the same site send them back
/// (<c>Cookie</c>). Kept in the user's profile — not in the open folder, as cookies are often sign-ins.
/// </summary>
public sealed class CookieJar(string file)
{
    private System.Net.CookieContainer _cookies = new();

    public string File { get; } = file;

    public static string DefaultFile => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".coder", "api-client", "cookies.json");

    /// <summary>The live cookies (expired ones dropped), by domain then name.</summary>
    public IReadOnlyList<System.Net.Cookie> All =>
        [.. _cookies.GetAllCookies().Where(c => !c.Expired).OrderBy(c => c.Domain, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Name, StringComparer.Ordinal)];

    /// <summary>The <c>Cookie</c> header for a request, or null when the site has none.</summary>
    public string? HeaderFor(Uri uri) => _cookies.GetCookieHeader(uri) is { Length: > 0 } header ? header : null;

    /// <summary>Takes a response's <c>Set-Cookie</c> headers; returns the cookies they set (bad ones are skipped).</summary>
    public List<System.Net.Cookie> Take(Uri uri, IEnumerable<string> setCookies)
    {
        var set = new List<System.Net.Cookie>();
        foreach (var header in setCookies)
        {
            try
            {
                var one = new System.Net.CookieContainer();
                one.SetCookies(uri, header);
                set.AddRange(one.GetAllCookies());
                _cookies.SetCookies(uri, header);
            }
            catch (System.Net.CookieException exception)
            {
                Console.Error.WriteLine($"Ignored a cookie from {uri.Host}: {exception.Message}");
            }
        }

        return set;
    }

    public void Add(string domain, string name, string value, string path = "/")
    {
        _cookies.Add(new System.Net.Cookie(name, value, path.Length > 0 ? path : "/", domain.TrimStart('.')));
    }

    public void SetValue(string key, string value)
    {
        if (All.FirstOrDefault(c => KeyOf(c) == key) is { } cookie)
        {
            cookie.Value = value; // the container holds this same object
        }
    }

    public void Remove(string key)
    {
        foreach (var cookie in All.Where(c => KeyOf(c) == key))
        {
            cookie.Expired = true;
        }
    }

    public void Clear() => _cookies = new System.Net.CookieContainer();

    /// <summary>A stable id for a cookie (its domain, path and name).</summary>
    public static string KeyOf(System.Net.Cookie cookie) => $"{cookie.Domain}|{cookie.Path}|{cookie.Name}";

    public void Load()
    {
        try
        {
            if (!System.IO.File.Exists(File))
            {
                return;
            }

            foreach (var saved in JsonSerializer.Deserialize(System.IO.File.ReadAllText(File), ApiClientJson.Default.ListSavedCookie) ?? [])
            {
                if (saved.Expires is { } expires && expires < DateTime.UtcNow)
                {
                    continue;
                }

                var cookie = new System.Net.Cookie(saved.Name, saved.Value, saved.Path, saved.Domain) { Secure = saved.Secure, HttpOnly = saved.HttpOnly };
                if (saved.Expires is { } when)
                {
                    cookie.Expires = when;
                }

                _cookies.Add(cookie);
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException or System.Net.CookieException)
        {
            Console.Error.WriteLine($"Couldn't read {File}: {exception.Message}");
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            var saved = All.Select(c => new SavedCookie
            {
                Domain = c.Domain,
                Path = c.Path,
                Name = c.Name,
                Value = c.Value,
                Expires = c.Expires == DateTime.MinValue ? null : c.Expires.ToUniversalTime(),
                Secure = c.Secure,
                HttpOnly = c.HttpOnly,
            }).ToList();
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(saved, ApiClientJson.Default.ListSavedCookie));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Couldn't save {File}: {exception.Message}");
        }
    }
}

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

    /// <summary>The cookies this response set.</summary>
    public IReadOnlyList<System.Net.Cookie> Cookies { get; init; } = [];

    public static Response Failed(string error, long milliseconds) => new(0, string.Empty, milliseconds, 0, [], string.Empty, "plaintext") { Error = error };
}

/// <summary>Sends a request (variables resolved, auth applied) and reads the response.</summary>
public static class Sender
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// <summary>A file's media type from its extension (what a browser would send).</summary>
    public static string MediaTypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".pdf" => "application/pdf",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".csv" => "text/csv",
        ".txt" or ".log" or ".md" => "text/plain",
        ".html" or ".htm" => "text/html",
        ".zip" => "application/zip",
        ".mp4" => "video/mp4",
        ".mp3" => "audio/mpeg",
        _ => "application/octet-stream",
    };

    /// <summary>A file for an upload; a clear error when it isn't there.</summary>
    private static StreamContent FileContent(string path)
    {
        if (path.Length == 0 || !File.Exists(path))
        {
            throw new ArgumentException(path.Length == 0 ? "Choose a file to upload." : $"{path} doesn't exist.");
        }

        var content = new StreamContent(File.OpenRead(path)); // disposed with the request
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(MediaTypeOf(path));
        return content;
    }

    public static HttpRequestMessage Build(Request request, Environment? environment, CookieJar? cookies = null)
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
            "multipart" => Multipart(request.Multipart, R),
            "file" => FileContent(R(request.BodyFile)),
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

        // The site's cookies, unless the request sets its own Cookie header.
        if (cookies?.HeaderFor(uri) is { } cookie && !request.Headers.Any(h => h.On && h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)))
        {
            message.Headers.TryAddWithoutValidation("Cookie", cookie);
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

    /// <summary>Form data: text fields, and files (with their names and types).</summary>
    private static MultipartFormDataContent Multipart(IEnumerable<Pair> fields, Func<string, string> resolve)
    {
        var form = new MultipartFormDataContent();
        foreach (var field in fields.Where(f => f.On && f.Key.Length > 0))
        {
            if (field.Type == "file")
            {
                var path = resolve(field.Value);
                form.Add(FileContent(path), resolve(field.Key), Path.GetFileName(path));
            }
            else
            {
                form.Add(new StringContent(resolve(field.Value)), resolve(field.Key));
            }
        }

        return form;
    }

    public static async Task<Response> SendAsync(HttpClient http, Request request, Environment? environment, CancellationToken cancellationToken) =>
        await SendAsync(http, request, environment, null, cancellationToken);

    public static async Task<Response> SendAsync(HttpClient http, Request request, Environment? environment, CookieJar? cookies, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var message = Build(request, environment, cookies);
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
            var taken = cookies is not null && setCookies.Count > 0 ? cookies.Take(response.RequestMessage?.RequestUri ?? message.RequestUri!, setCookies) : [];
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            clock.Stop();
            var headers = response.Headers.Concat(response.Content.Headers).SelectMany(h => h.Value.Select(v => (h.Key, v))).ToList();
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var text = DecodeBody(bytes, response.Content.Headers.ContentType?.CharSet);
            var (body, language) = Pretty(text, mediaType);
            return new Response((int)response.StatusCode, response.ReasonPhrase ?? string.Empty, clock.ElapsedMilliseconds, bytes.LongLength, headers, body, language) { Cookies = taken };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Response.Failed("Cancelled.", clock.ElapsedMilliseconds);
        }
        catch (TaskCanceledException)
        {
            return Response.Failed($"No answer within {Timeout.TotalSeconds:N0} seconds.", clock.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is HttpRequestException or ArgumentException or InvalidOperationException or FormatException or NotSupportedException or IOException or UnauthorizedAccessException)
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
