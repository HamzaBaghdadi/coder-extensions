using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace ApiClient.Tests;

/// <summary>The API Client between a fake Coder (panel/show in, panel/event out) and a fake HTTP server.</summary>
public sealed class ApiClientTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("api-client-").FullName;
    private readonly JsonRpcPeer _coder;
    private readonly JsonRpcPeer _program;
    private readonly App _app;
    private readonly FakeServer _server = new();
    private readonly List<JsonObject> _shown = [];

    public ApiClientTests()
    {
        _coder = new JsonRpcPeer(text =>
        {
            _program!.Receive(text);
            return Task.CompletedTask;
        });
        _program = new JsonRpcPeer(text =>
        {
            _coder.Receive(text);
            return Task.CompletedTask;
        });
        _coder.OnRequest("panel/show", (p, _) =>
        {
            lock (_shown)
            {
                _shown.Add((JsonObject)p!.DeepClone());
            }

            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        _coder.OnRequest("panel/close", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["closed"] = true }));
        _coder.OnRequest("window/showMessage", (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        _coder.OnRequest("window/showMessageRequest", (p, _) =>
        {
            Asked.Add(p!["message"]!.GetValue<string>());
            return Task.FromResult(Confirm ? p["actions"]![0]!.DeepClone() : p["actions"]![1]!.DeepClone());
        });
        _coder.OnRequest("window/showOpenDialog", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["paths"] = new JsonArray([.. Picked.Select(path => (JsonNode)path)]) }));
        _app = new App(_program, _server, Path.Combine(_folder, "cookies.json"));
        _app.Register(new TaskCompletionSource());
    }

    /// <summary>Whether the user confirms questions (Delete…).</summary>
    private bool Confirm { get; set; } = true;

    private List<string> Asked { get; } = [];

    /// <summary>What the file dialog returns.</summary>
    private string[] Picked { get; set; } = [];

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Variables_resolve_and_params_follow_the_url_both_ways()
    {
        var environment = new Environment { Variables = [new Pair { Key = "baseUrl", Value = "https://api.test" }, new Pair { Key = "off", Value = "x", On = false }] };
        Assert.Equal("https://api.test/users/{{off}}", Variables.Resolve("{{baseUrl}}/users/{{off}}", environment));

        var parameters = Variables.ParamsOf("https://api.test/users?page=2&q=hello%20world&flag", []);
        Assert.Equal([("page", "2"), ("q", "hello world"), ("flag", "")], parameters.Select(p => (p.Key, p.Value)));

        parameters[0].Value = "3";
        parameters.Add(new Pair { Key = "token", Value = "{{secret}}" });
        parameters.Add(new Pair { Key = "hidden", Value = "1", On = false });
        Assert.Equal("https://api.test/users?page=3&q=hello%20world&flag&token={{secret}}", Variables.WithParams("https://api.test/users?old=1", parameters));

        // Switched-off rows survive a URL edit.
        var again = Variables.ParamsOf("https://api.test/users?page=4", parameters);
        Assert.Contains(again, p => p.Key == "hidden" && !p.On);
        Assert.Equal(parameters[0].Id, again[0].Id); // the row keeps its id (and so its control in Coder)
    }

    [Fact]
    public void A_request_becomes_an_http_message_with_auth_headers_and_body()
    {
        var environment = new Environment { Variables = [new Pair { Key = "token", Value = "abc" }] };
        var request = new Request
        {
            Method = "POST",
            Url = "api.test/items",
            Headers = [new Pair { Key = "X-Trace", Value = "1" }, new Pair { Key = "Content-Type", Value = "application/vnd.api+json" }, new Pair { Key = "Off", On = false }],
            BodyType = "json",
            Body = "{\"a\":1}",
            Auth = new Auth { Type = "bearer", Token = "{{token}}" },
        };

        using var message = ApiClient.Sender.Build(request, environment);

        Assert.Equal("https://api.test/items", message.RequestUri!.ToString()); // a bare host means https
        Assert.Equal("Bearer abc", message.Headers.GetValues("Authorization").Single());
        Assert.Equal("1", message.Headers.GetValues("X-Trace").Single());
        Assert.False(message.Headers.Contains("Off"));
        Assert.Equal("application/vnd.api+json", message.Content!.Headers.ContentType!.MediaType); // a header overrides the body's type
        Assert.Throws<ArgumentException>(() => ApiClient.Sender.Build(new Request { Url = "ftp://nope" }, null));
    }

    [Fact]
    public async Task The_app_shows_collections_opens_requests_sends_them_and_saves()
    {
        await _coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_folder) }, TestContext.Current.CancellationToken);
        Assert.Equal(Path.Combine(_folder, ".api-client", "collections.json"), _app.StoreFile);

        // The side bar: the starter collection in a tree.
        await _coder.RequestAsync("commands/execute", new JsonObject { ["command"] = App.ShowCommand }, TestContext.Current.CancellationToken);
        var collections = Last(App.CollectionsView);
        Assert.True(collections["reveal"]!.GetValue<bool>());
        Assert.Contains("Get JSON", collections["content"]!.ToJsonString(), StringComparison.Ordinal);

        // New Request opens its tab.
        await Event(App.CollectionsView, string.Empty, "newRequest", "click");
        var request = _app.Workspace.AllRequests.Last();
        Assert.Equal(("New Request", request.Id), (request.Name, Last(App.RequestPanel)["key"]!.GetValue<string>()));

        // Typing a URL fills Params; a new param row goes back into the URL.
        await Event(App.RequestPanel, request.Id, "url", "change", "https://api.test/users?page=1");
        Assert.Equal(("page", "1"), (request.Params.Single().Key, request.Params.Single().Value));
        await Event(App.RequestPanel, request.Id, "params", "add", new JsonObject { ["column"] = "key", ["value"] = "q" });
        await Event(App.RequestPanel, request.Id, "params", "change", new JsonObject { ["row"] = request.Params[1].Id, ["column"] = "value", ["value"] = "cats" });
        Assert.Equal("https://api.test/users?page=1&q=cats", request.Url);

        // Send: the server's JSON comes back pretty, with its status, time and size.
        _server.Respond(HttpStatusCode.OK, "{\"users\":[{\"id\":1}]}", "application/json");
        await Event(App.RequestPanel, request.Id, "send", "click");
        Assert.Equal("https://api.test/users?page=1&q=cats", _server.LastUrl);
        var content = Last(App.RequestPanel)["content"]!.ToJsonString();
        Assert.Contains("200 OK", content, StringComparison.Ordinal);
        Assert.Contains("\\u0022users\\u0022: [", content.Replace("\\\"", "\\u0022", StringComparison.Ordinal), StringComparison.Ordinal); // indented JSON
        Assert.Contains("\"language\":\"json\"", content, StringComparison.Ordinal);

        // A failure reads as an error, not a crash.
        _server.Fail("Connection refused");
        await Event(App.RequestPanel, request.Id, "send", "click");
        Assert.Contains("Connection refused", Last(App.RequestPanel)["content"]!.ToJsonString(), StringComparison.Ordinal);

        // Renaming shows in the tab title and the tree; it's saved to the folder.
        await Event(App.RequestPanel, request.Id, "name", "change", "List users");
        Assert.Equal("GET List users", Last(App.RequestPanel)["title"]!.GetValue<string>());
        _app.SaveNow();
        var saved = await File.ReadAllTextAsync(_app.StoreFile, TestContext.Current.CancellationToken);
        Assert.Contains("List users", saved, StringComparison.Ordinal);
        Assert.Contains("q=cats", saved, StringComparison.Ordinal);

        // Loading again gives the same workspace.
        var reloaded = new Store(_app.StoreFile).Load();
        Assert.Equal("List users", reloaded.FindRequest(request.Id)!.Name);
    }

    [Fact]
    public async Task Environments_switch_and_feed_variables()
    {
        await _coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_folder) }, TestContext.Current.CancellationToken);
        await Event(App.CollectionsView, string.Empty, "environments", "click");
        Assert.Contains("Environments", Last(App.EnvironmentsPanel)["content"]!.ToJsonString(), StringComparison.Ordinal);

        await Event(App.EnvironmentsPanel, string.Empty, "newEnvironment", "click");
        var created = _app.Workspace.Environments.Last();
        await Event(App.EnvironmentsPanel, string.Empty, "variables", "add", new JsonObject { ["column"] = "key", ["value"] = "baseUrl" });
        await Event(App.EnvironmentsPanel, string.Empty, "variables", "change", new JsonObject { ["row"] = created.Variables[0].Id, ["column"] = "value", ["value"] = "https://staging.test" });
        await Event(App.EnvironmentsPanel, string.Empty, "makeActive", "click");
        Assert.Equal(created.Id, _app.Workspace.ActiveEnvironment);

        var example = _app.Workspace.AllRequests.First(); // {{baseUrl}}/json
        _server.Respond(HttpStatusCode.OK, "ok", "text/plain");
        await _app.SendAsync(example);
        Assert.Equal("https://staging.test/json", _server.LastUrl);
    }

    private JsonObject Last(string panel)
    {
        lock (_shown)
        {
            return _shown.Last(s => s["panel"]!.GetValue<string>() == panel);
        }
    }

    private Task Event(string panel, string key, string id, string type, JsonNode? value = null) =>
        _app.OnEventAsync(new JsonObject { ["panel"] = panel, ["key"] = key, ["id"] = id, ["type"] = type, ["value"] = value });

    [Fact]
    public async Task Form_data_uploads_files_and_text_and_a_file_can_be_the_whole_body()
    {
        var photo = Path.Combine(_folder, "me.png");
        await File.WriteAllBytesAsync(photo, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3], TestContext.Current.CancellationToken);
        var request = new Request
        {
            Method = "POST",
            Url = "https://api.test/upload",
            BodyType = "multipart",
            Multipart = [new Pair { Key = "title", Value = "Holiday" }, new Pair { Key = "photo", Value = photo, Type = "file" }, new Pair { Key = "skip", Value = "x", On = false }],
        };
        _server.Respond(HttpStatusCode.Created, "{}", "application/json");

        var response = await ApiClient.Sender.SendAsync(new HttpClient(_server), request, null, TestContext.Current.CancellationToken);

        Assert.Equal(201, response.Status);
        Assert.StartsWith("multipart/form-data", _server.LastContentType, StringComparison.Ordinal);
        Assert.Contains("name=title", _server.LastBody, StringComparison.Ordinal);
        Assert.Contains("Holiday", _server.LastBody, StringComparison.Ordinal);
        Assert.Contains("filename=me.png", _server.LastBody, StringComparison.Ordinal);
        Assert.Contains("Content-Type: image/png", _server.LastBody, StringComparison.Ordinal);
        Assert.DoesNotContain("skip", _server.LastBody, StringComparison.Ordinal);

        // One file as the body, typed by its extension.
        request.BodyType = "file";
        request.BodyFile = photo;
        await ApiClient.Sender.SendAsync(new HttpClient(_server), request, null, TestContext.Current.CancellationToken);
        Assert.Equal("image/png", _server.LastContentType);
        Assert.Equal(7, _server.LastBytes);

        // A missing file reads as an error.
        request.BodyFile = Path.Combine(_folder, "gone.bin");
        var missing = await ApiClient.Sender.SendAsync(new HttpClient(_server), request, null, TestContext.Current.CancellationToken);
        Assert.Contains("doesn't exist", missing.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_files_picks_with_the_dialog_and_file_rows_switch_type()
    {
        await _coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_folder) }, TestContext.Current.CancellationToken);
        var request = _app.Workspace.AllRequests.Last();
        await Event(App.RequestPanel, request.Id, "bodyType", "change", "multipart");
        Picked = [@"C:\data\report.pdf", @"C:\data\chart.png"];
        await Event(App.RequestPanel, request.Id, "chooseFiles", "click");
        Assert.Equal([("report", @"C:\data\report.pdf", "file"), ("chart", @"C:\data\chart.png", "file")], request.Multipart.Select(p => (p.Key, p.Value, p.Type)));

        await Event(App.RequestPanel, request.Id, "multipart", "change", new JsonObject { ["row"] = request.Multipart[0].Id, ["column"] = "type", ["value"] = "text" });
        Assert.Equal("text", request.Multipart[0].Type);
        var content = Last(App.RequestPanel)["content"]!.ToJsonString();
        Assert.Contains("\"kind\":\"select\"", content, StringComparison.Ordinal); // the Type column

        Picked = [@"C:\data\blob.bin"];
        await Event(App.RequestPanel, request.Id, "bodyType", "change", "file");
        await Event(App.RequestPanel, request.Id, "chooseBodyFile", "click");
        Assert.Equal(@"C:\data\blob.bin", request.BodyFile);
    }

    [Fact]
    public async Task Cookies_set_by_a_response_are_sent_back_shown_saved_and_managed()
    {
        await _coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_folder) }, TestContext.Current.CancellationToken);
        var login = new Request { Method = "POST", Url = "https://api.test/login" };
        var me = new Request { Url = "https://api.test/me" };
        _app.Workspace.Collections[0].Requests.AddRange([login, me]);

        _server.Respond(HttpStatusCode.OK, "{}", "application/json", ("Set-Cookie", "session=abc123; Path=/; HttpOnly"), ("Set-Cookie", "theme=dark; Path=/"));
        await _app.SendAsync(login);
        var shown = Last(App.RequestPanel)["content"]!.ToJsonString();
        Assert.Contains("abc123", shown, StringComparison.Ordinal); // the response's Cookies tab
        Assert.Equal(2, _app.Cookies.All.Count);

        // The next request to the site sends them; another site doesn't get them.
        _server.Respond(HttpStatusCode.OK, "{}", "application/json");
        await _app.SendAsync(me);
        Assert.Contains("session=abc123", _server.LastCookie, StringComparison.Ordinal);
        Assert.Contains("theme=dark", _server.LastCookie, StringComparison.Ordinal);
        await _app.SendAsync(new Request { Url = "https://other.test/" });
        Assert.Null(_server.LastCookie);

        // Saved in the cookie file (not the project), and back after a restart.
        Assert.Contains("abc123", await File.ReadAllTextAsync(Path.Combine(_folder, "cookies.json"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", File.Exists(_app.StoreFile) ? await File.ReadAllTextAsync(_app.StoreFile, TestContext.Current.CancellationToken) : string.Empty, StringComparison.Ordinal);
        var jar = new CookieJar(Path.Combine(_folder, "cookies.json"));
        jar.Load();
        Assert.Equal(2, jar.All.Count);

        // The Cookies panel: edit a value, remove one, add one, clear all (confirmed).
        await Event(App.CollectionsView, string.Empty, "cookies", "click");
        Assert.Contains("abc123", Last(App.CookiesPanel)["content"]!.ToJsonString(), StringComparison.Ordinal);
        var session = CookieJar.KeyOf(_app.Cookies.All.First(c => c.Name == "session"));
        await Event(App.CookiesPanel, string.Empty, "cookies", "change", new JsonObject { ["row"] = session, ["column"] = "value", ["value"] = "xyz" });
        Assert.Equal("xyz", _app.Cookies.All.First(c => c.Name == "session").Value);
        await Event(App.CookiesPanel, string.Empty, "cookies", "remove", new JsonObject { ["row"] = CookieJar.KeyOf(_app.Cookies.All.First(c => c.Name == "theme")) });
        Assert.Equal(["session"], _app.Cookies.All.Select(c => c.Name));
        await Event(App.CookiesPanel, string.Empty, "newDomain", "change", "api.test");
        await Event(App.CookiesPanel, string.Empty, "newName", "change", "lang");
        await Event(App.CookiesPanel, string.Empty, "newValue", "change", "en");
        await Event(App.CookiesPanel, string.Empty, "addCookie", "click");
        Assert.Equal(["lang", "session"], _app.Cookies.All.Select(c => c.Name));
        await Event(App.CookiesPanel, string.Empty, "clearCookies", "click");
        Assert.Empty(_app.Cookies.All);
    }

    [Fact]
    public async Task The_tree_menus_duplicate_move_and_delete_after_asking()
    {
        await _coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(_folder) }, TestContext.Current.CancellationToken);
        await Event(App.CollectionsView, string.Empty, "newCollection", "click");
        var examples = _app.Workspace.Collections[0];
        var other = _app.Workspace.Collections[1];
        var request = examples.Requests[0];

        // Each request has a menu; moving lists the other collections.
        await _app.ShowCollectionsAsync(reveal: false);
        var tree = Last(App.CollectionsView)["content"]!.ToJsonString();
        Assert.Contains($"Move to {other.Name}", tree, StringComparison.Ordinal);
        Assert.Contains("\"danger\":true", tree, StringComparison.Ordinal);

        await Menu(request.Id, "duplicate");
        Assert.Equal($"{request.Name} copy", examples.Requests[1].Name);

        await Menu(request.Id, $"move:{other.Id}");
        Assert.Contains(request, other.Requests);
        Assert.DoesNotContain(request, examples.Requests);

        // Delete asks first: Cancel keeps it, Delete removes it.
        Confirm = false;
        await Menu(request.Id, "delete");
        Assert.Contains(request, other.Requests);
        Assert.Equal($"Delete \"{request.Name}\"?", Asked[^1]);
        Confirm = true;
        await Menu(request.Id, "delete");
        Assert.DoesNotContain(request, other.Requests);

        // A collection's menu: New Request in it, then delete it.
        await Menu(other.Id, "newRequest");
        Assert.Single(other.Requests);
        await Menu(other.Id, "delete");
        Assert.DoesNotContain(other, _app.Workspace.Collections);
    }

    private Task Menu(string item, string action) =>
        Event(App.CollectionsView, string.Empty, "tree", "menu", new JsonObject { ["item"] = item, ["action"] = action });

    /// <summary>Answers every request with what the test set; remembers what it received.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private Func<HttpResponseMessage> _answer = () => new HttpResponseMessage(HttpStatusCode.NoContent);

        public string? LastUrl { get; private set; }

        public string LastBody { get; private set; } = string.Empty;

        public long LastBytes { get; private set; }

        public string? LastContentType { get; private set; }

        public string? LastCookie { get; private set; }

        public void Respond(HttpStatusCode status, string body, string mediaType, params (string Name, string Value)[] headers) =>
            _answer = () =>
            {
                var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
                foreach (var (name, value) in headers)
                {
                    response.Headers.TryAddWithoutValidation(name, value);
                }

                return response;
            };

        public void Fail(string message) => _answer = () => throw new HttpRequestException(message);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri!.ToString();
            LastCookie = request.Headers.TryGetValues("Cookie", out var cookie) ? string.Join("; ", cookie) : null;
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            LastBytes = bytes.LongLength;
            LastBody = Encoding.UTF8.GetString(bytes);
            LastContentType = request.Content?.Headers.ContentType?.MediaType is { } type && request.Content.Headers.ContentType.ToString() is var full
                ? (type.StartsWith("multipart", StringComparison.Ordinal) ? full : type)
                : null;
            var response = _answer();
            response.RequestMessage = request;
            return response;
        }
    }
}
