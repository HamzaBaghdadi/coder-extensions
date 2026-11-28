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
        _app = new App(_program, _server);
        _app.Register(new TaskCompletionSource());
    }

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

    /// <summary>Answers every request with what the test set; remembers the last URL.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private Func<HttpResponseMessage> _answer = () => new HttpResponseMessage(HttpStatusCode.NoContent);

        public string? LastUrl { get; private set; }

        public void Respond(HttpStatusCode status, string body, string mediaType) =>
            _answer = () => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

        public void Fail(string message) => _answer = () => throw new HttpRequestException(message);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri!.ToString();
            return Task.FromResult(_answer());
        }
    }
}
