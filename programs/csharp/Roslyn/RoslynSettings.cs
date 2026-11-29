using System.Text.Json.Nodes;

namespace CSharp.Roslyn;

/// <summary>
/// Answers Roslyn's <c>workspace/configuration</c> requests. It asks for options by name
/// (<c>csharp|inlay_hints.dotnet_enable_inlay_hints_for_parameters</c>); null keeps its default. These are the
/// choices Microsoft's C# extension makes, plus parameter-name hints for literals (<c>Add(count: 3)</c>).
/// </summary>
public static class RoslynSettings
{
    private static readonly Dictionary<string, JsonNode?> Values = new(StringComparer.Ordinal)
    {
        // Inlay hints: parameter names where a literal is passed, nothing else (quiet by default).
        ["inlay_hints.dotnet_enable_inlay_hints_for_parameters"] = true,
        ["inlay_hints.dotnet_enable_inlay_hints_for_literal_parameters"] = true,
        ["inlay_hints.dotnet_enable_inlay_hints_for_indexer_parameters"] = false,
        ["inlay_hints.dotnet_enable_inlay_hints_for_object_creation_parameters"] = false,
        ["inlay_hints.dotnet_enable_inlay_hints_for_other_parameters"] = false,
        ["inlay_hints.dotnet_suppress_inlay_hints_for_parameters_that_differ_only_by_suffix"] = true,
        ["inlay_hints.dotnet_suppress_inlay_hints_for_parameters_that_match_method_intent"] = true,
        ["inlay_hints.dotnet_suppress_inlay_hints_for_parameters_that_match_argument_name"] = true,
        ["inlay_hints.csharp_enable_inlay_hints_for_types"] = false,
        ["inlay_hints.csharp_enable_inlay_hints_for_implicit_variable_types"] = false,
        ["inlay_hints.csharp_enable_inlay_hints_for_lambda_parameter_types"] = false,
        ["inlay_hints.csharp_enable_inlay_hints_for_implicit_object_creation"] = false,

        // Completion: types from namespaces not imported yet (adds the using), and name suggestions.
        ["completion.dotnet_show_completion_items_from_unimported_namespaces"] = true,
        ["completion.dotnet_show_name_completion_suggestions"] = true,
        ["completion.dotnet_provide_regex_completions"] = true,

        // Errors and analyzers for open files, like Microsoft's extension.
        ["background_analysis.dotnet_analyzer_diagnostics_scope"] = "openFiles",
        ["background_analysis.dotnet_compiler_diagnostics_scope"] = "openFiles",

        ["code_style.formatting.indentation_and_spacing.tab_width"] = null,
        ["symbol_search.dotnet_search_reference_assemblies"] = true,
        ["quick_info.dotnet_show_remarks_in_quick_info"] = true,
        ["navigation.dotnet_navigate_to_decompiled_sources"] = true,
        ["highlighting.dotnet_highlight_related_regex_components"] = true,
        ["highlighting.dotnet_highlight_related_json_components"] = true,
        ["projects.dotnet_enable_automatic_restore"] = true,
    };

    /// <summary>The answer for one section: <c>csharp|area.option</c> or <c>visual_basic|…</c> (same values), or a plain name (null).</summary>
    public static JsonNode? For(string? section)
    {
        if (section is null)
        {
            return null;
        }

        var bar = section.IndexOf('|', StringComparison.Ordinal);
        var name = bar >= 0 ? section[(bar + 1)..] : section;
        return Values.TryGetValue(name, out var value) ? value?.DeepClone() : null;
    }

    /// <summary>The answer to a whole <c>workspace/configuration</c> request: one value per item, in order.</summary>
    public static JsonArray Answer(JsonNode? parameters)
    {
        var answer = new JsonArray();
        foreach (var item in parameters?["items"]?.AsArray() ?? [])
        {
            answer.Add(For(item?["section"]?.GetValue<string>()));
        }

        return answer;
    }
}
