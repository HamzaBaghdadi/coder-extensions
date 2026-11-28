using System.Text.Json.Nodes;

namespace ApiClient;

/// <summary>The panels' content: Coder panel nodes (see Coder's EXTENSION-API.md, "Panels").</summary>
public static class Ui
{
    public static string MethodColor(string method) => method switch
    {
        "GET" => "green",
        "POST" => "orange",
        "PUT" => "blue",
        "PATCH" => "purple",
        "DELETE" => "red",
        _ => "gray",
    };

    // The collections side bar --------------------------------------------------------------------------

    public static JsonObject Collections(Workspace workspace, string? selectedCollection)
    {
        var environments = new JsonArray(Option("none", "No environment"));
        foreach (var environment in workspace.Environments)
        {
            environments.Add((JsonNode)Option(environment.Id, environment.Name));
        }

        var tree = new JsonArray();
        foreach (var collection in workspace.Collections)
        {
            var requests = new JsonArray();
            foreach (var request in collection.Requests)
            {
                requests.Add((JsonNode)new JsonObject
                {
                    ["id"] = request.Id,
                    ["label"] = request.Name,
                    ["badge"] = new JsonObject { ["text"] = request.Method, ["color"] = MethodColor(request.Method) },
                });
            }

            tree.Add((JsonNode)new JsonObject { ["id"] = collection.Id, ["label"] = collection.Name, ["detail"] = $"{collection.Requests.Count}", ["expanded"] = true, ["children"] = requests });
        }

        var children = new JsonArray
        {
            Row(Button("newRequest", "New Request", "primary"), Button("newCollection", "New Collection", "secondary")),
            Row(Select("environment", workspace.ActiveEnvironment ?? "none", environments, grow: true), Button("environments", "Edit", "ghost")),
            Divider(),
        };
        if (workspace.Collections.FirstOrDefault(c => c.Id == selectedCollection) is { } selected)
        {
            children.Add((JsonNode)Row(Input("collectionName", selected.Name, "Collection name", grow: true), Button("deleteCollection", "Delete", "ghost")));
        }

        children.Add(workspace.Collections.Count == 0
            ? Text("No requests yet. Create one with New Request.", "muted")
            : new JsonObject { ["type"] = "tree", ["id"] = "tree", ["items"] = tree, ["selected"] = selectedCollection });
        return new JsonObject { ["type"] = "column", ["padding"] = 12, ["gap"] = 8, ["scroll"] = true, ["children"] = children };
    }

    // A request tab ------------------------------------------------------------------------------------

    public static JsonObject Request(Request request, string section, string responseSection, bool sending, Response? response, Environment? environment)
    {
        var methods = new JsonArray();
        foreach (var method in App.Methods)
        {
            methods.Add((JsonNode)Option(method, method, MethodColor(method)));
        }

        var header = Row(
            Input("name", request.Name, "Request name", grow: true),
            Button("duplicate", "Duplicate", "ghost"),
            Button("delete", "Delete", "ghost"));
        var urlBar = Row(
            Select("method", request.Method, methods),
            Input("url", request.Url, "Enter a URL, like https://api.example.com/users or {{baseUrl}}/users", grow: true, monospace: true),
            sending ? Button("cancel", "Cancel", "secondary") : Button("send", "Send", "primary"));

        var enabled = (List<Pair> pairs) => pairs.Count(p => p.On && p.Key.Length > 0);
        var tabs = new JsonObject
        {
            ["type"] = "tabs",
            ["id"] = "section",
            ["selected"] = section,
            ["items"] = new JsonArray
            {
                Tab("params", "Params", enabled(request.Params), PairTable("params", request.Params, "Parameter")),
                Tab("headers", "Headers", enabled(request.Headers), PairTable("headers", request.Headers, "Header")),
                Tab("body", "Body", request.BodyType == "none" ? 0 : 1, Body(request)),
                Tab("auth", "Auth", request.Auth.Type == "none" ? 0 : 1, AuthSection(request.Auth)),
            },
        };

        var resolved = Variables.Resolve(request.Url, environment);
        var preview = resolved != request.Url && resolved.Length > 0 ? Text("→ " + resolved, "muted", selectable: true) : null;
        var top = new JsonObject
        {
            ["type"] = "column",
            ["gap"] = 8,
            ["children"] = new JsonArray([.. new JsonNode?[] { header, urlBar, preview, Grow(tabs) }.Where(n => n is not null)]),
        };

        return new JsonObject
        {
            ["type"] = "column",
            ["padding"] = 12,
            ["children"] = new JsonArray
            {
                Grow(new JsonObject { ["type"] = "split", ["id"] = "split", ["orientation"] = "vertical", ["ratio"] = 0.45, ["first"] = top, ["second"] = ResponseSection(sending, response, responseSection) }),
            },
        };
    }

    private static JsonNode Body(Request request)
    {
        var kinds = new JsonArray(Option("none", "None"), Option("json", "JSON"), Option("text", "Text"), Option("form", "Form (url-encoded)"));
        var editor = request.BodyType switch
        {
            "json" or "text" => Grow(new JsonObject { ["type"] = "code", ["id"] = "body", ["value"] = request.Body, ["language"] = request.BodyType == "json" ? "json" : "plaintext", ["minHeight"] = 120 }),
            "form" => PairTable("form", request.Form, "Field"),
            _ => Text(request.Method is "GET" or "HEAD" ? "GET and HEAD requests have no body." : "This request has no body.", "muted"),
        };
        return new JsonObject { ["type"] = "column", ["gap"] = 8, ["children"] = new JsonArray(Row(Select("bodyType", request.BodyType, kinds)), editor) };
    }

    private static JsonNode AuthSection(Auth auth)
    {
        var kinds = new JsonArray(Option("none", "No auth"), Option("bearer", "Bearer token"), Option("basic", "Basic (user and password)"));
        var children = new JsonArray(Row(Select("authType", auth.Type, kinds)));
        switch (auth.Type)
        {
            case "bearer":
                children.Add((JsonNode)Input("token", auth.Token, "Token (or {{variable}})", monospace: true));
                break;
            case "basic":
                children.Add((JsonNode)Input("user", auth.User, "User"));
                children.Add((JsonNode)Input("password", auth.Password, "Password"));
                break;
            default:
                children.Add((JsonNode)Text("Requests are sent without credentials. Add headers yourself, or pick a kind of auth.", "muted"));
                break;
        }

        return new JsonObject { ["type"] = "column", ["gap"] = 8, ["children"] = children };
    }

    private static JsonNode ResponseSection(bool sending, Response? response, string section)
    {
        if (sending)
        {
            return Column(Text("Sending…", "muted"));
        }

        if (response is null)
        {
            return Column(Text("Response", "title"), Text("Send the request to see its response here.", "muted"));
        }

        if (response.Error is { } error)
        {
            return Column(Row(new JsonObject { ["type"] = "badge", ["text"] = "Error", ["color"] = "red" }, Text($"{response.Milliseconds} ms", "muted")), Text(error, "error", selectable: true));
        }

        var color = response.Status switch
        {
            < 300 => "green",
            < 400 => "blue",
            < 500 => "orange",
            _ => "red",
        };
        var headers = new JsonArray();
        var i = 0;
        foreach (var (key, value) in response.Headers)
        {
            headers.Add((JsonNode)new JsonObject { ["id"] = $"h{i++}", ["cells"] = new JsonObject { ["key"] = key, ["value"] = value } });
        }

        var tabs = new JsonObject
        {
            ["type"] = "tabs",
            ["id"] = "responseSection",
            ["selected"] = section,
            ["items"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["id"] = "body", ["label"] = "Body", ["content"] = Grow(new JsonObject { ["type"] = "code", ["id"] = "response", ["value"] = response.Body, ["language"] = response.Language, ["readOnly"] = true }) },
                (JsonNode)new JsonObject
                {
                    ["id"] = "headers",
                    ["label"] = "Headers",
                    ["badge"] = response.Headers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["content"] = new JsonObject
                    {
                        ["type"] = "column",
                        ["scroll"] = true,
                        ["children"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "table",
                            ["id"] = "responseHeaders",
                            ["columns"] = new JsonArray(
                                new JsonObject { ["id"] = "key", ["label"] = "Header", ["editable"] = false, ["width"] = 220 },
                                new JsonObject { ["id"] = "value", ["label"] = "Value", ["editable"] = false }),
                            ["rows"] = headers,
                        }),
                    },
                },
            },
        };

        return new JsonObject
        {
            ["type"] = "column",
            ["padding"] = 4,
            ["children"] = new JsonArray(
                Row(
                    new JsonObject { ["type"] = "badge", ["text"] = $"{response.Status} {response.Reason}".Trim(), ["color"] = color },
                    Text($"{response.Milliseconds} ms", "muted"),
                    Text(App.Size(response.Bytes), "muted")),
                Grow(tabs)),
        };
    }

    // Environments --------------------------------------------------------------------------------------

    public static JsonObject Environments(Workspace workspace, Environment? selected)
    {
        var options = new JsonArray();
        foreach (var environment in workspace.Environments)
        {
            options.Add((JsonNode)Option(environment.Id, environment.Id == workspace.ActiveEnvironment ? $"{environment.Name} (active)" : environment.Name));
        }

        var children = new JsonArray
        {
            Text("Environments", "heading"),
            Text("Variables are used as {{name}} in URLs, headers, bodies and auth. The active environment's values are sent.", "muted"),
            Row(
                workspace.Environments.Count > 0 ? Select("pick", selected?.Id ?? string.Empty, options) : Text("No environments yet.", "muted"),
                Button("newEnvironment", "New Environment", "secondary")),
        };
        if (selected is not null)
        {
            children.Add((JsonNode)Divider());
            children.Add((JsonNode)Row(
                Input("envName", selected.Name, "Environment name", grow: true),
                selected.Id == workspace.ActiveEnvironment ? Text("Active", "success") : Button("makeActive", "Use This One", "primary"),
                Button("deleteEnvironment", "Delete", "ghost")));
            children.Add((JsonNode)PairTable("variables", selected.Variables, "Variable"));
        }

        return new JsonObject { ["type"] = "column", ["padding"] = 16, ["gap"] = 10, ["scroll"] = true, ["children"] = children };
    }

    // Building blocks ----------------------------------------------------------------------------------

    private static JsonNode PairTable(string id, List<Pair> pairs, string noun)
    {
        var rows = new JsonArray();
        foreach (var pair in pairs)
        {
            rows.Add((JsonNode)new JsonObject { ["id"] = pair.Id, ["cells"] = new JsonObject { ["on"] = pair.On, ["key"] = pair.Key, ["value"] = pair.Value } });
        }

        return new JsonObject
        {
            ["type"] = "column",
            ["scroll"] = true,
            ["children"] = new JsonArray(new JsonObject
            {
                ["type"] = "table",
                ["id"] = id,
                ["canAdd"] = true,
                ["canRemove"] = true,
                ["columns"] = new JsonArray(
                    new JsonObject { ["id"] = "on", ["kind"] = "checkbox", ["width"] = 32, ["label"] = string.Empty },
                    new JsonObject { ["id"] = "key", ["label"] = noun },
                    new JsonObject { ["id"] = "value", ["label"] = "Value" }),
                ["rows"] = rows,
            }),
        };
    }

    private static JsonNode Tab(string id, string label, int count, JsonNode content)
    {
        var tab = new JsonObject { ["id"] = id, ["label"] = label, ["content"] = content };
        if (count > 0)
        {
            tab["badge"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return tab;
    }

    private static JsonNode Row(params JsonNode?[] children) =>
        new JsonObject { ["type"] = "row", ["gap"] = 8, ["align"] = "center", ["children"] = new JsonArray([.. children.Where(c => c is not null)]) };

    private static JsonNode Column(params JsonNode?[] children) =>
        new JsonObject { ["type"] = "column", ["gap"] = 8, ["padding"] = 4, ["children"] = new JsonArray([.. children.Where(c => c is not null)]) };

    private static JsonNode Text(string text, string style = "body", bool selectable = false) =>
        new JsonObject { ["type"] = "text", ["text"] = text, ["style"] = style, ["selectable"] = selectable };

    private static JsonNode Button(string id, string label, string style) => new JsonObject { ["type"] = "button", ["id"] = id, ["label"] = label, ["style"] = style };

    private static JsonNode Input(string id, string value, string placeholder, bool grow = false, bool monospace = false) =>
        new JsonObject { ["type"] = "input", ["id"] = id, ["value"] = value, ["placeholder"] = placeholder, ["grow"] = grow, ["monospace"] = monospace };

    private static JsonNode Select(string id, string value, JsonArray options, bool grow = false) =>
        new JsonObject { ["type"] = "select", ["id"] = id, ["value"] = value, ["options"] = options, ["grow"] = grow };

    private static JsonNode Option(string value, string label, string? color = null)
    {
        var option = new JsonObject { ["value"] = value, ["label"] = label };
        if (color is not null)
        {
            option["color"] = color;
        }

        return option;
    }

    private static JsonNode Divider() => new JsonObject { ["type"] = "divider" };

    private static JsonNode Grow(JsonObject node)
    {
        node["grow"] = true;
        return node;
    }
}
