using System.Text.Json.Nodes;
using CSharp.Solution;
using static CSharp.Explorer.Ui;

namespace CSharp.Explorer;

/// <summary>
/// The NuGet package manager for one project, an editor tab like Visual Studio's: Browse (search nuget.org and
/// install a version), Installed (update or remove), Updates (packages with a newer version, update all).
/// </summary>
public sealed class NuGetView(JsonRpcPeer coder, string projectPath, Func<ProjectInfo?> project, Func<IReadOnlyList<string>, string?, string?, Task<bool>> runDotNet)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _chosenVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _latest = new(StringComparer.OrdinalIgnoreCase);
    private string _tab = "browse";
    private string _query = string.Empty;
    private bool _prerelease;
    private bool _searching;
    private string? _error;
    private string? _busy;
    private IReadOnlyList<NuGetPackage> _results = [];
    private CancellationTokenSource? _search;
    private bool _checkedUpdates;

    public async Task ShowAsync()
    {
        await RenderAsync(reveal: true);
        if (_results.Count == 0 && !_searching)
        {
            await SearchAsync(); // popular packages, before anything is typed
        }
    }

    public async Task OnEventAsync(string id, string type, JsonNode? value)
    {
        switch (id, type)
        {
            case ("tab", "select"):
                _tab = value?.GetValue<string>() ?? "browse";
                await RenderAsync();
                if (_tab != "browse" && !_checkedUpdates)
                {
                    await CheckUpdatesAsync();
                }

                return;
            case ("search", "submit" or "change"):
                _query = value?.GetValue<string>() ?? string.Empty;
                await SearchAsync();
                return;
            case ("prerelease", "change"):
                _prerelease = value?.GetValue<bool>() ?? false;
                await SearchAsync();
                return;
            case ("updateAll", "click"):
                await UpdateAllAsync();
                return;
        }

        if (id.StartsWith("ver:", StringComparison.Ordinal) && type == "change" && value?.GetValue<string>() is { } version)
        {
            lock (_gate)
            {
                _chosenVersions[id[4..]] = version;
            }

            await RenderAsync();
            return;
        }

        if (type != "click")
        {
            return;
        }

        var colon = id.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return;
        }

        var (action, package) = (id[..colon], id[(colon + 1)..]);
        switch (action)
        {
            case "install":
                var chosenVersion = _chosenVersions.GetValueOrDefault(package) ?? _results.FirstOrDefault(r => r.Id.Equals(package, StringComparison.OrdinalIgnoreCase))?.Version;
                await RunAsync(["add", projectPath, "package", package, .. chosenVersion is null ? Array.Empty<string>() : ["--version", chosenVersion]],
                    $"Installing {package} {chosenVersion}…", $"Installed {package} {chosenVersion}.");
                break;
            case "update":
                var target = _chosenVersions.GetValueOrDefault(package) ?? _latest.GetValueOrDefault(package) ?? await NuGetClient.LatestStableAsync(package);
                if (target is not null)
                {
                    await RunAsync(["add", projectPath, "package", package, "--version", target], $"Updating {package} to {target}…", $"{package} is now {target}.");
                }

                break;
            case "remove":
                await RunAsync(["remove", projectPath, "package", package], $"Removing {package}…", $"Removed {package}.");
                break;
        }
    }

    private async Task RunAsync(IReadOnlyList<string> args, string doing, string done)
    {
        _busy = doing;
        await RenderAsync();
        try
        {
            await runDotNet(args, doing, done);
        }
        finally
        {
            _busy = null;
            await RenderAsync();
        }
    }

    private async Task SearchAsync()
    {
        _search?.Cancel();
        var cancel = _search = new CancellationTokenSource();
        _searching = true;
        _error = null;
        await RenderAsync();
        try
        {
            var results = await NuGetClient.SearchAsync(_query, _prerelease, cancel.Token);
            if (!cancel.IsCancellationRequested)
            {
                _results = results;
            }
        }
        catch (OperationCanceledException)
        {
            return; // a newer search replaced it
        }
        catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException)
        {
            _error = $"Couldn't reach nuget.org: {exception.Message}";
        }

        _searching = false;
        await RenderAsync();
    }

    private async Task CheckUpdatesAsync()
    {
        _checkedUpdates = true;
        var installed = project()?.Packages ?? [];
        await Task.WhenAll(installed.Select(async p =>
        {
            var latest = await NuGetClient.LatestStableAsync(p.Id);
            lock (_gate)
            {
                _latest[p.Id] = latest;
            }
        }));
        await RenderAsync();
    }

    private async Task UpdateAllAsync()
    {
        foreach (var package in Updates())
        {
            await RunAsync(["add", projectPath, "package", package.Id, "--version", _latest[package.Id]!], $"Updating {package.Id}…", $"{package.Id} is now {_latest[package.Id]}.");
        }
    }

    private List<PackageReference> Updates()
    {
        lock (_gate)
        {
            return (project()?.Packages ?? [])
                .Where(p => p.Version is not null && _latest.GetValueOrDefault(p.Id) is { } latest && NuGetClient.Compare(latest, p.Version) > 0)
                .ToList();
        }
    }

    // Content ---------------------------------------------------------------------------------------------------

    private async Task RenderAsync(bool reveal = false)
    {
        JsonNode content;
        lock (_gate)
        {
            content = Content();
        }

        try
        {
            await coder.RequestAsync("panel/show", new JsonObject
            {
                ["panel"] = App.NuGetPanel,
                ["key"] = projectPath,
                ["title"] = $"NuGet: {Path.GetFileNameWithoutExtension(projectPath)}",
                ["content"] = content,
                ["reveal"] = reveal,
            });
        }
        catch (Exception exception) when (exception is RpcException or IOException)
        {
            await Console.Error.WriteLineAsync($"panel/show failed: {exception.Message}");
        }
    }

    private JsonNode Content()
    {
        var info = project();
        var installed = info?.Packages ?? [];
        var updates = Updates();
        var header = Row(
            Text($"NuGet packages · {Path.GetFileNameWithoutExtension(projectPath)}", "title"),
            new JsonObject { ["type"] = "spacer" },
            _busy is not null ? Text(_busy, "muted") : null);
        var tabs = new JsonObject
        {
            ["type"] = "tabs",
            ["id"] = "tab",
            ["selected"] = _tab,
            ["items"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["id"] = "browse", ["label"] = "Browse", ["content"] = Browse(installed) },
                (JsonNode)new JsonObject { ["id"] = "installed", ["label"] = "Installed", ["badge"] = installed.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), ["content"] = Installed(installed) },
                (JsonNode)new JsonObject { ["id"] = "updates", ["label"] = "Updates", ["badge"] = updates.Count > 0 ? updates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, ["content"] = UpdatesList(updates) },
            },
        };
        return new JsonObject { ["type"] = "column", ["padding"] = 16, ["gap"] = 10, ["scroll"] = true, ["children"] = new JsonArray(header, tabs) };
    }

    private JsonNode Browse(IReadOnlyList<PackageReference> installed)
    {
        var search = Row(
            Input("search", _query, "Search nuget.org (Enter)", grow: true),
            new JsonObject { ["type"] = "checkbox", ["id"] = "prerelease", ["checked"] = _prerelease, ["label"] = "Include prerelease" });
        var list = new JsonArray();
        if (_error is not null)
        {
            list.Add(Text(_error, "error"));
        }
        else if (_searching && _results.Count == 0)
        {
            list.Add(Text("Searching…", "muted"));
        }

        foreach (var package in _results)
        {
            var have = installed.FirstOrDefault(p => p.Id.Equals(package.Id, StringComparison.OrdinalIgnoreCase));
            var chosen = _chosenVersions.GetValueOrDefault(package.Id) ?? package.Version;
            var versions = new JsonArray(package.Versions.Take(60).Select(v => (JsonNode)new JsonObject { ["value"] = v, ["label"] = v }).ToArray());
            if (versions.Count == 0)
            {
                versions.Add((JsonNode)new JsonObject { ["value"] = package.Version, ["label"] = package.Version });
            }

            var action = have is null
                ? Button($"install:{package.Id}", "Install", "primary", disabled: _busy is not null)
                : have.Version == chosen
                    ? (JsonNode)Badge($"installed {have.Version}", "green")
                    : Button($"update:{package.Id}", have.Version is null ? "Set version" : $"Change from {have.Version}", "secondary", disabled: _busy is not null);
            list.Add(Column(
                Row(
                    Text(package.Id, "heading"),
                    package.Verified ? Badge("verified", "blue") : null,
                    Text(NuGetClient.FormatDownloads(package.Downloads), "muted"),
                    new JsonObject { ["type"] = "spacer" },
                    new JsonObject { ["type"] = "select", ["id"] = $"ver:{package.Id}", ["value"] = chosen, ["options"] = versions },
                    action),
                Text(Shorten(package.Description), "muted")));
            list.Add(Divider());
        }

        return Column(search, Column([.. list]));
    }

    private JsonNode Installed(IReadOnlyList<PackageReference> installed)
    {
        if (installed.Count == 0)
        {
            return Column(Text("No packages yet. Find one in Browse.", "muted"));
        }

        var rows = new List<JsonNode>();
        foreach (var package in installed)
        {
            var latest = _latest.GetValueOrDefault(package.Id);
            var newer = latest is not null && package.Version is not null && NuGetClient.Compare(latest, package.Version) > 0;
            rows.Add(Row(
                Text(package.Id, "heading"),
                Text(package.Version ?? "version set centrally", "muted"),
                newer ? Badge($"{latest} available", "orange") : null,
                new JsonObject { ["type"] = "spacer" },
                newer ? Button($"update:{package.Id}", $"Update to {latest}", "secondary", disabled: _busy is not null) : null,
                Button($"remove:{package.Id}", "Remove", "ghost", disabled: _busy is not null)));
            rows.Add(Divider());
        }

        return Column([.. rows]);
    }

    private JsonNode UpdatesList(List<PackageReference> updates)
    {
        if (!_checkedUpdates)
        {
            return Column(Text("Checking for updates…", "muted"));
        }

        if (updates.Count == 0)
        {
            return Column(Text("Every package is on its latest version.", "success"));
        }

        var rows = new List<JsonNode> { Row(Text($"{updates.Count} update{(updates.Count == 1 ? string.Empty : "s")} available", "heading"), new JsonObject { ["type"] = "spacer" }, Button("updateAll", "Update All", "primary", disabled: _busy is not null)) };
        foreach (var package in updates)
        {
            rows.Add(Row(Text(package.Id), Text($"{package.Version} → {_latest[package.Id]}", "muted"), new JsonObject { ["type"] = "spacer" },
                Button($"update:{package.Id}", "Update", "secondary", disabled: _busy is not null)));
        }

        return Column([.. rows]);
    }

    private static string Shorten(string text)
    {
        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length > 220 ? single[..217] + "…" : single;
    }
}
