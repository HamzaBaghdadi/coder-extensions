using System.Globalization;
using System.Text.Json.Nodes;

namespace ApiClient;

/// <summary>
/// The API Client: collections of HTTP requests you build, send and save, with environments of <c>{{variables}}</c>.
/// Its interface is Coder panels (<c>panel/show</c>): the collections in the side bar, each request in its own tab.
/// Every change updates the model, shows the affected panels again, and is saved shortly after.
/// </summary>
public sealed class App(JsonRpcPeer coder, HttpMessageHandler? handler = null)
{
    public const string CollectionsView = "apiClient.collections";
    public const string RequestPanel = "apiClient.request";
    public const string EnvironmentsPanel = "apiClient.environments";
    public const string ShowCommand = "apiClient.showCollections";
    public const string NewRequestCommand = "apiClient.newRequest";

    public static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = Sender.Timeout };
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
                _workspace.Collections.Remove(doomed);
                foreach (var request in doomed.Requests)
                {
                    await coder.RequestAsync("panel/close", new JsonObject { ["panel"] = RequestPanel, ["key"] = request.Id });
                }

                _selectedCollection = _workspace.Collections.FirstOrDefault()?.Id;
                break;
            case ("environment", "change"):
                _workspace.ActiveEnvironment = Text(value) is { Length: > 0 } active && active != "none" ? active : null;
                break;
            case ("environments", "click"):
                await ShowEnvironmentsAsync(reveal: true);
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
                _workspace.CollectionOf(key)?.Requests.Remove(request);
                ScheduleSave();
                await coder.RequestAsync("panel/close", new JsonObject { ["panel"] = RequestPanel, ["key"] = key });
                await ShowCollectionsAsync(reveal: false);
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
        var response = await Sender.SendAsync(_http, request, _workspace.Active, sending.Token);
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

    public Task ShowEnvironmentsAsync(bool reveal) =>
        coder.RequestAsync("panel/show", new JsonObject { ["panel"] = EnvironmentsPanel, ["title"] = "Environments", ["reveal"] = reveal, ["content"] = Ui.Environments(_workspace, SelectedEnvironment) });

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / 1024.0 / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
    };
}
