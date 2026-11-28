using System.Globalization;
using System.Text.Json.Nodes;

namespace ApiClient;

/// <summary>
/// The API Client: collections of HTTP requests you build, send and save, with environments of <c>{{variables}}</c>.
/// Its interface is Coder panels (<c>panel/show</c>): the collections in the side bar, each request in its own tab.
/// Every change updates the model, shows the affected panels again, and is saved shortly after.
/// </summary>
/// <param name="cookieFile">Where cookies are kept (the user's profile by default; tests use a temporary file).</param>
public sealed class App(JsonRpcPeer coder, HttpMessageHandler? handler = null, string? cookieFile = null)
{
    public const string CollectionsView = "apiClient.collections";
    public const string RequestPanel = "apiClient.request";
    public const string EnvironmentsPanel = "apiClient.environments";
    public const string CookiesPanel = "apiClient.cookies";
    public const string ShowCommand = "apiClient.showCollections";
    public const string NewRequestCommand = "apiClient.newRequest";

    public static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];

    // Cookies are the jar's job (UseCookies off): they're shown, edited and saved, and work with any handler.
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All, UseCookies = false }) { Timeout = Sender.Timeout };
    private readonly CookieJar _cookies = LoadCookies(cookieFile ?? CookieJar.DefaultFile);
    private readonly Dictionary<string, string> _newCookie = [];
    private bool _cookiesOpen;
    private readonly Dictionary<string, RequestView> _open = [];
    private readonly Lock _gate = new();
    private Store _store = new(Store.PathFor(null));
    private Workspace _workspace = new();
    private string? _selectedCollection;
    private string? _selectedEnvironment;
    private CancellationTokenSource? _saveDelay;

    /// <summary>What a request tab shows besides the request itself.</summary>
    private sealed class RequestView
    {
        public string Section { get; set; } = "params";

        public string ResponseSection { get; set; } = "body";

        public CancellationTokenSource? Sending { get; set; }

        public Response? Response { get; set; }
    }

    public Workspace Workspace => _workspace;

    public CookieJar Cookies => _cookies;

    private static CookieJar LoadCookies(string file)
    {
        var jar = new CookieJar(file);
        jar.Load();
        return jar;
    }

    public string StoreFile => _store.File;

    public void Register(TaskCompletionSource exit)
    {
        coder.OnRequest("initialize", (p, _) =>
        {
            Load(p?["workspaceFolders"]?[0]?.GetValue<string>());
            return Task.FromResult<JsonNode?>(new JsonObject { ["name"] = "api-client" });
        });
        coder.OnNotification("initialized", _ => { });
        coder.OnNotification("workspace/foldersChanged", p =>
        {
            Load(p?["folders"]?[0]?.GetValue<string>());
            _ = ShowCollectionsAsync(reveal: false);
        });
        coder.OnNotification("editor/activeChanged", _ => { });
        coder.OnNotification("editor/selectionChanged", _ => { });
        coder.OnNotification("diagnostics/changed", _ => { });
        coder.OnRequest("commands/execute", async (p, _) =>
        {
            switch (p?["command"]?.GetValue<string>())
            {
                case ShowCommand:
                    await ShowCollectionsAsync(reveal: true);
                    break;
                case NewRequestCommand:
                    await NewRequestAsync();
                    break;
                default:
                    throw new RpcException(RpcException.MethodNotFound, $"Unknown command {p?["command"]}");
            }

            return null;
        });
        coder.OnNotification("panel/event", p => _ = OnEventAsync(p));
        coder.OnNotification("panel/closed", p =>
        {
            if (p?["panel"]?.GetValue<string>() == CookiesPanel)
            {
                _cookiesOpen = false;
            }

            if (p?["panel"]?.GetValue<string>() == RequestPanel && p["key"]?.GetValue<string>() is { } key)
            {
                lock (_gate)
                {
                    if (_open.Remove(key, out var view))
                    {
                        view.Sending?.Cancel();
                    }
                }
            }
        });
        coder.OnRequest("shutdown", (_, _) =>
        {
            SaveNow();
            return Task.FromResult<JsonNode?>(null);
        });
        coder.OnNotification("exit", _ => exit.TrySetResult());
    }

    public void Load(string? folder)
    {
        _store = new Store(Store.PathFor(folder));
        _workspace = _store.Load();
        _selectedCollection = _workspace.Collections.FirstOrDefault()?.Id;
        _selectedEnvironment = _workspace.ActiveEnvironment ?? _workspace.Environments.FirstOrDefault()?.Id;
    }

    // Events ------------------------------------------------------------------------------------------

    public async Task OnEventAsync(JsonNode? e)
    {
        var panel = e?["panel"]?.GetValue<string>();
        var key = e?["key"]?.GetValue<string>() ?? string.Empty;
        var id = e?["id"]?.GetValue<string>() ?? string.Empty;
        var type = e?["type"]?.GetValue<string>() ?? string.Empty;
        var value = e?["value"];
        try
        {
            switch (panel)
            {
                case CollectionsView:
                    await OnCollectionsEventAsync(id, type, value);
                    break;
                case RequestPanel:
                    await OnRequestEventAsync(key, id, type, value);
                    break;
                case EnvironmentsPanel:
                    await OnEnvironmentsEventAsync(id, type, value);
                    break;
                case CookiesPanel:
                    await OnCookiesEventAsync(id, type, value);
                    break;
            }
        }
        catch (Exception exception) when (exception is RpcException or InvalidOperationException or ArgumentException or IOException)
        {
            Console.Error.WriteLine($"API Client: {exception.Message}");
        }
    }

    private async Task OnCollectionsEventAsync(string id, string type, JsonNode? value)
    {
        switch (id, type)
        {
            case ("newRequest", "click"):
                await NewRequestAsync();
                return;
            case ("newCollection", "click"):
                var collection = new Collection { Name = $"Collection {_workspace.Collections.Count + 1}" };
                _workspace.Collections.Add(collection);
                _selectedCollection = collection.Id;
                break;
            case ("collectionName", "change") when SelectedCollection is { } renamed:
                renamed.Name = Text(value);
                break;
            case ("deleteCollection", "click") when SelectedCollection is { } doomed:
                await DeleteCollectionAsync(doomed);
                return;
            case ("environment", "change"):
                _workspace.ActiveEnvironment = Text(value) is { Length: > 0 } active && active != "none" ? active : null;
                break;
            case ("environments", "click"):
                await ShowEnvironmentsAsync(reveal: true);
                return;
            case ("cookies", "click"):
                await ShowCookiesAsync(reveal: true);
                return;
            case ("tree", "menu") when ItemOf(value) is { } target:
                await OnTreeMenuAsync(target, Field(value, "action") ?? string.Empty);
                return;
            case ("tree", "select" or "activate") when ItemOf(value) is { } item:
                if (_workspace.FindRequest(item) is not null)
                {
                    _selectedCollection = _workspace.CollectionOf(item)?.Id;
                    await ShowRequestAsync(item, reveal: true);
                }
                else
                {
                    _selectedCollection = item;
                }

                break;
            default:
                return;
        }

        ScheduleSave();
        await ShowCollectionsAsync(reveal: false);
    }

    private async Task OnRequestEventAsync(string key, string id, string type, JsonNode? value)
    {
        if (_workspace.FindRequest(key) is not { } request)
        {
            return;
        }

        var view = View(key);
        var saveAndShowTree = false;
        switch (id, type)
        {
            case ("name", "change"):
                request.Name = Text(value);
                saveAndShowTree = true;
                break;
            case ("method", "change"):
                request.Method = Text(value);
                saveAndShowTree = true;
                break;
            case ("url", "change"):
                request.Url = Text(value);
                request.Params = Variables.ParamsOf(request.Url, request.Params);
                break;
            case ("url", "submit") or ("send", "click"):
                await SendAsync(request, view);
                return;
            case ("cancel", "click"):
                view.Sending?.Cancel();
                return;
            case ("section", "select"):
                view.Section = Text(value);
                break;
            case ("responseSection", "select"):
                view.ResponseSection = Text(value);
                break;
            case ("params", _):
                EditPairs(request.Params, type, value);
                request.Url = Variables.WithParams(request.Url, request.Params);
                break;
            case ("headers", _):
                EditPairs(request.Headers, type, value);
                break;
            case ("form", _):
                EditPairs(request.Form, type, value);
                break;
            case ("multipart", _):
                EditPairs(request.Multipart, type, value);
                break;
            case ("chooseFiles", "click"):
                foreach (var path in await PickFilesAsync("Choose files to upload", multiple: true))
                {
                    request.Multipart.Add(new Pair { Key = Path.GetFileNameWithoutExtension(path), Value = path, Type = "file" });
                }

                break;
            case ("chooseBodyFile", "click"):
                if ((await PickFilesAsync("Choose the file to send", multiple: false)).FirstOrDefault() is { } chosen)
                {
                    request.BodyFile = chosen;
                }

                break;
            case ("bodyFile", "change"):
                request.BodyFile = Text(value);
                break;
            case ("manageCookies", "click"):
                await ShowCookiesAsync(reveal: true);
                return;
            case ("bodyType", "change"):
                request.BodyType = Text(value);
                break;
            case ("body", "change"):
                request.Body = Text(value);
                break;
            case ("authType", "change"):
                request.Auth.Type = Text(value);
                break;
            case ("token", "change"):
                request.Auth.Token = Text(value);
                break;
            case ("user", "change"):
                request.Auth.User = Text(value);
                break;
            case ("password", "change"):
                request.Auth.Password = Text(value);
                break;
            case ("duplicate", "click"):
                var copy = Copy(request);
                (_workspace.CollectionOf(key) ?? _workspace.Collections[0]).Requests.Add(copy);
                ScheduleSave();
                await ShowCollectionsAsync(reveal: false);
                await ShowRequestAsync(copy.Id, reveal: true);
                return;
            case ("delete", "click"):
                await DeleteRequestAsync(request);
                return;
            default:
                return;
        }

        ScheduleSave();
        await ShowRequestAsync(key, reveal: false);
        if (saveAndShowTree)
        {
            await ShowCollectionsAsync(reveal: false);
        }
    }

    private async Task OnEnvironmentsEventAsync(string id, string type, JsonNode? value)
    {
        switch (id, type)
        {
            case ("pick", "change"):
                _selectedEnvironment = Text(value);
                break;
            case ("newEnvironment", "click"):
                var environment = new Environment { Name = $"Environment {_workspace.Environments.Count + 1}" };
                _workspace.Environments.Add(environment);
                _selectedEnvironment = environment.Id;
                _workspace.ActiveEnvironment ??= environment.Id;
                break;
            case ("envName", "change") when SelectedEnvironment is { } renamed:
                renamed.Name = Text(value);
                break;
            case ("deleteEnvironment", "click") when SelectedEnvironment is { } doomed:
                _workspace.Environments.Remove(doomed);
                if (_workspace.ActiveEnvironment == doomed.Id)
                {
                    _workspace.ActiveEnvironment = null;
                }

                _selectedEnvironment = _workspace.Environments.FirstOrDefault()?.Id;
                break;
            case ("makeActive", "click") when SelectedEnvironment is { } chosen:
                _workspace.ActiveEnvironment = chosen.Id;
                break;
            case ("variables", _) when SelectedEnvironment is { } edited:
                EditPairs(edited.Variables, type, value);
                break;
            default:
                return;
        }

        ScheduleSave();
        await ShowEnvironmentsAsync(reveal: false);
        await ShowCollectionsAsync(reveal: false);
    }

    /// <summary>A right-click menu entry on a request or a collection in the tree.</summary>
    private async Task OnTreeMenuAsync(string target, string action)
    {
        if (_workspace.FindRequest(target) is { } request)
        {
            switch (action)
            {
                case "open":
                    await ShowRequestAsync(request.Id, reveal: true);
                    return;
                case "send":
                    await ShowRequestAsync(request.Id, reveal: true);
                    await SendAsync(request);
                    return;
                case "duplicate":
                    var copy = Copy(request);
                    var into = _workspace.CollectionOf(request.Id)!;
                    into.Requests.Insert(into.Requests.IndexOf(request) + 1, copy);
                    break;
                case "delete":
                    await DeleteRequestAsync(request);
                    return;
                case var move when move.StartsWith("move:", StringComparison.Ordinal)
                                   && _workspace.Collections.FirstOrDefault(c => c.Id == move[5..]) is { } destination:
                    _workspace.CollectionOf(request.Id)?.Requests.Remove(request);
                    destination.Requests.Add(request);
                    _selectedCollection = destination.Id;
                    break;
                default:
                    return;
            }
        }
        else if (_workspace.Collections.FirstOrDefault(c => c.Id == target) is { } collection)
        {
            switch (action)
            {
                case "newRequest":
                    _selectedCollection = collection.Id;
                    await NewRequestAsync();
                    return;
                case "rename":
                    _selectedCollection = collection.Id; // its name box shows above the tree
                    break;
                case "delete":
                    await DeleteCollectionAsync(collection);
                    return;
                default:
                    return;
            }
        }
        else
        {
            return;
        }

        ScheduleSave();
        await ShowCollectionsAsync(reveal: false);
    }

    /// <summary>Asks first (Coder's own dialog); true when the user confirmed.</summary>
    private async Task<bool> ConfirmAsync(string message, string detail, string action)
    {
        try
        {
            var answer = await coder.RequestAsync("window/showMessageRequest", new JsonObject
            {
                ["message"] = message,
                ["detail"] = detail,
                ["actions"] = new JsonArray(new JsonObject { ["title"] = action }, new JsonObject { ["title"] = "Cancel" }),
            });
            return answer?["title"]?.GetValue<string>() == action;
        }
        catch (RpcException)
        {
            return true; // a Coder that can't ask: the click was the confirmation
        }
    }

    private async Task DeleteRequestAsync(Request request)
    {
        if (!await ConfirmAsync($"Delete \"{request.Name}\"?", "The request is removed from its collection.", "Delete"))
        {
            return;
        }

        _workspace.CollectionOf(request.Id)?.Requests.Remove(request);
        ScheduleSave();
        await coder.RequestAsync("panel/close", new JsonObject { ["panel"] = RequestPanel, ["key"] = request.Id });
        await ShowCollectionsAsync(reveal: false);
    }

    private async Task DeleteCollectionAsync(Collection collection)
    {
        var count = collection.Requests.Count;
        if (!await ConfirmAsync($"Delete \"{collection.Name}\"?", count == 0 ? "The collection is empty." : $"Its {count} request{(count == 1 ? string.Empty : "s")} are deleted with it.", "Delete"))
        {
            return;
        }

        _workspace.Collections.Remove(collection);
        foreach (var request in collection.Requests)
        {
            await coder.RequestAsync("panel/close", new JsonObject { ["panel"] = RequestPanel, ["key"] = request.Id });
        }

        _selectedCollection = _workspace.Collections.FirstOrDefault()?.Id;
        ScheduleSave();
        await ShowCollectionsAsync(reveal: false);
    }

    private async Task OnCookiesEventAsync(string id, string type, JsonNode? value)
    {
        switch (id, type)
        {
            case ("cookies", "change") when Field(value, "column") == "value" && Field(value, "row") is { } key:
                _cookies.SetValue(key, Field(value, "value") ?? string.Empty);
                break;
            case ("cookies", "remove") when Field(value, "row") is { } key:
                _cookies.Remove(key);
                break;
            case ("clearCookies", "click"):
                if (!await ConfirmAsync("Clear all cookies?", "Every site's cookies are deleted; sign-ins kept in cookies end.", "Clear All"))
                {
                    return;
                }

                _cookies.Clear();
                break;
            case ("newDomain" or "newName" or "newValue", "change"):
                _newCookie[id] = Text(value);
                return; // nothing to show yet
            case ("addCookie", "click"):
                var domain = _newCookie.GetValueOrDefault("newDomain", string.Empty).Trim();
                var name = _newCookie.GetValueOrDefault("newName", string.Empty).Trim();
                if (domain.Length == 0 || name.Length == 0)
                {
                    await coder.RequestAsync("window/showMessage", new JsonObject { ["text"] = "API Client: a cookie needs a domain and a name." });
                    return;
                }

                try
                {
                    _cookies.Add(domain, name, _newCookie.GetValueOrDefault("newValue", string.Empty));
                }
                catch (System.Net.CookieException exception)
                {
                    await coder.RequestAsync("window/showMessage", new JsonObject { ["text"] = $"API Client: {exception.Message}" });
                    return;
                }

                _newCookie.Clear();
                break;
            default:
                return;
        }

        _cookies.Save();
        await ShowCookiesAsync(reveal: false);
    }

    /// <summary>Coder's file dialog; empty when cancelled or when this Coder can't show one.</summary>
    private async Task<IReadOnlyList<string>> PickFilesAsync(string title, bool multiple)
    {
        try
        {
            var answer = await coder.RequestAsync("window/showOpenDialog", new JsonObject { ["title"] = title, ["multiple"] = multiple });
            return [.. (answer?["paths"] as JsonArray ?? []).Select(p => p?.GetValue<string>()).OfType<string>()];
        }
        catch (RpcException)
        {
            return [];
        }
    }

    /// <summary>A table edit: a cell changed, a row added (typing in the empty row), or removed.</summary>
    public static void EditPairs(List<Pair> pairs, string type, JsonNode? value)
    {
        switch (type)
        {
            case "change" when pairs.FirstOrDefault(p => p.Id == value?["row"]?.GetValue<string>()) is { } pair:
                switch (value?["column"]?.GetValue<string>())
                {
                    case "on":
                        pair.On = value["value"]?.GetValue<bool>() == true;
                        break;
                    case "key":
                        pair.Key = Text(value["value"]);
                        break;
                    case "value":
                        pair.Value = Text(value["value"]);
                        break;
                    case "type":
                        pair.Type = Text(value["value"]) == "file" ? "file" : "text";
                        break;
                }

                break;
            case "add":
                var added = new Pair();
                if (value?["column"]?.GetValue<string>() == "value")
                {
                    added.Value = Text(value["value"]);
                }
                else
                {
                    added.Key = Text(value?["value"]);
                }

                pairs.Add(added);
                break;
            case "remove":
                pairs.RemoveAll(p => p.Id == value?["row"]?.GetValue<string>());
                break;
        }
    }

    // Actions -----------------------------------------------------------------------------------------

    public async Task NewRequestAsync()
    {
        var collection = SelectedCollection ?? _workspace.Collections.FirstOrDefault();
        if (collection is null)
        {
            collection = new Collection { Name = "My Requests" };
            _workspace.Collections.Add(collection);
        }

        var request = new Request { Name = "New Request" };
        collection.Requests.Add(request);
        _selectedCollection = collection.Id;
        ScheduleSave();
        await ShowCollectionsAsync(reveal: false);
        await ShowRequestAsync(request.Id, reveal: true);
    }

    public Task SendAsync(Request request) => SendAsync(request, View(request.Id));

    private async Task SendAsync(Request request, RequestView view)
    {
        view.Sending?.Cancel();
        using var sending = new CancellationTokenSource();
        view.Sending = sending;
        view.Response = null;
        await ShowRequestAsync(request.Id, reveal: false);
        var response = await Sender.SendAsync(_http, request, _workspace.Active, _cookies, sending.Token);
        if (response.Cookies.Count > 0)
        {
            _cookies.Save();
            if (_cookiesOpen)
            {
                await ShowCookiesAsync(reveal: false);
            }
        }

        if (ReferenceEquals(view.Sending, sending))
        {
            view.Sending = null;
            view.Response = response;
            await ShowRequestAsync(request.Id, reveal: false);
        }
    }

    private RequestView View(string requestId)
    {
        lock (_gate)
        {
            if (!_open.TryGetValue(requestId, out var view))
            {
                _open[requestId] = view = new RequestView();
            }

            return view;
        }
    }

    private static Request Copy(Request source)
    {
        static List<Pair> Pairs(IEnumerable<Pair> pairs) => [.. pairs.Select(p => new Pair { On = p.On, Key = p.Key, Value = p.Value })];
        return new Request
        {
            Name = source.Name + " copy",
            Method = source.Method,
            Url = source.Url,
            Params = Pairs(source.Params),
            Headers = Pairs(source.Headers),
            BodyType = source.BodyType,
            Body = source.Body,
            Form = Pairs(source.Form),
            Auth = new Auth { Type = source.Auth.Type, Token = source.Auth.Token, User = source.Auth.User, Password = source.Auth.Password },
        };
    }

    private Collection? SelectedCollection => _workspace.Collections.FirstOrDefault(c => c.Id == _selectedCollection);

    private Environment? SelectedEnvironment => _workspace.Environments.FirstOrDefault(e => e.Id == _selectedEnvironment);

    private static string? Field(JsonNode? node, string name) => node is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? ItemOf(JsonNode? value) => value is JsonObject o ? o["item"]?.GetValue<string>() : null;

    private static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

    private void ScheduleSave()
    {
        _saveDelay?.Cancel();
        var delay = _saveDelay = new CancellationTokenSource();
        _ = Task.Delay(500, delay.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
            {
                SaveNow();
            }
        }, TaskScheduler.Default);
    }

    public void SaveNow()
    {
        lock (_gate)
        {
            _store.Save(_workspace);
        }
    }

    // Panels ------------------------------------------------------------------------------------------

    public Task ShowCollectionsAsync(bool reveal) =>
        coder.RequestAsync("panel/show", new JsonObject { ["panel"] = CollectionsView, ["reveal"] = reveal, ["content"] = Ui.Collections(_workspace, _selectedCollection) });

    public Task ShowRequestAsync(string id, bool reveal)
    {
        if (_workspace.FindRequest(id) is not { } request)
        {
            return Task.CompletedTask;
        }

        var view = View(id);
        return coder.RequestAsync("panel/show", new JsonObject
        {
            ["panel"] = RequestPanel,
            ["key"] = id,
            ["title"] = $"{request.Method} {request.Name}",
            ["reveal"] = reveal,
            ["content"] = Ui.Request(request, view.Section, view.ResponseSection, view.Sending is not null, view.Response, _workspace.Active),
        });
    }

    public Task ShowCookiesAsync(bool reveal)
    {
        _cookiesOpen = true;
        return coder.RequestAsync("panel/show", new JsonObject { ["panel"] = CookiesPanel, ["title"] = "Cookies", ["reveal"] = reveal, ["content"] = Ui.Cookies(_cookies.All) });
    }

    public Task ShowEnvironmentsAsync(bool reveal) =>
        coder.RequestAsync("panel/show", new JsonObject { ["panel"] = EnvironmentsPanel, ["title"] = "Environments", ["reveal"] = reveal, ["content"] = Ui.Environments(_workspace, SelectedEnvironment) });

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / 1024.0 / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
    };
}
