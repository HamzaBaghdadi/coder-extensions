using System.Text.Json.Nodes;

namespace CSharp.Explorer;

/// <summary>Builders for Coder panel nodes (Coder's EXTENSION-API.md, "Panels").</summary>
public static class Ui
{
    public static JsonNode Column(params JsonNode?[] children) =>
        new JsonObject { ["type"] = "column", ["gap"] = 6, ["children"] = new JsonArray(children.Where(c => c is not null).ToArray()) };

    public static JsonNode Row(params JsonNode?[] children) =>
        new JsonObject { ["type"] = "row", ["gap"] = 6, ["align"] = "center", ["children"] = new JsonArray(children.Where(c => c is not null).ToArray()) };

    public static JsonNode Text(string text, string style = "body", bool selectable = false) =>
        new JsonObject { ["type"] = "text", ["text"] = text, ["style"] = style, ["selectable"] = selectable };

    public static JsonNode Button(string id, string label, string style = "secondary", bool disabled = false) =>
        new JsonObject { ["type"] = "button", ["id"] = id, ["label"] = label, ["style"] = style, ["disabled"] = disabled };

    public static JsonNode Input(string id, string value, string placeholder, bool grow = false) =>
        new JsonObject { ["type"] = "input", ["id"] = id, ["value"] = value, ["placeholder"] = placeholder, ["grow"] = grow };

    public static JsonNode Badge(string text, string color) => new JsonObject { ["type"] = "badge", ["text"] = text, ["color"] = color };

    public static JsonNode Divider() => new JsonObject { ["type"] = "divider" };

    public static JsonNode Menu(string id, string label, bool danger = false) => new JsonObject { ["id"] = id, ["label"] = label, ["danger"] = danger };

    public static JsonNode Separator() => new JsonObject { ["label"] = "-" };

    /// <summary>A tree item; children only when given, so a leaf has no arrow.</summary>
    public static JsonNode Item(string id, string label, string? icon = null, string? detail = null, JsonArray? children = null, JsonArray? menu = null,
        bool expanded = false, JsonNode? badge = null)
    {
        var item = new JsonObject { ["id"] = id, ["label"] = label };
        if (icon is not null)
        {
            item["icon"] = icon;
        }

        if (detail is not null)
        {
            item["detail"] = detail;
        }

        if (badge is not null)
        {
            item["badge"] = badge;
        }

        if (children is { Count: > 0 })
        {
            item["children"] = children;
        }

        if (menu is { Count: > 0 })
        {
            item["menu"] = menu;
        }

        if (expanded)
        {
            item["expanded"] = true;
        }

        return item;
    }

    public static JsonArray Items(IEnumerable<JsonNode> items) => new(items.ToArray());
}
