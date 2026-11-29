using System.Globalization;
using System.Text.RegularExpressions;

namespace Codex.Acp;

/// <summary>
/// Applies the unified diff Codex reports for a file change to the file's text, so the chat can show the whole
/// file before and after. Hunks are found near where they say, then anywhere after the previous hunk.
/// </summary>
public static partial class UnifiedDiff
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HunkHeader();

    /// <summary>The text after the diff, or null when a hunk doesn't match the text.</summary>
    public static string? Apply(string original, string diff)
    {
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var endsWithNewline = original.Length == 0 || original.EndsWith('\n');
        var lines = Split(original);
        var result = new List<string>();
        var position = 0; // next line of the original not yet copied
        var hunks = Hunks(diff);
        if (hunks.Count == 0)
        {
            return null;
        }

        foreach (var (start, oldLines, newLines) in hunks)
        {
            var at = Find(lines, oldLines, Math.Max(position, start - 1), position);
            if (at < 0)
            {
                return null;
            }

            result.AddRange(lines.Skip(position).Take(at - position));
            result.AddRange(newLines);
            position = at + oldLines.Count;
        }

        result.AddRange(lines.Skip(position));
        var text = string.Join(newline, result);
        return endsWithNewline && result.Count > 0 ? text + newline : text;
    }

    /// <summary>The lines a diff takes out and puts in (for a change that can't be applied to the file).</summary>
    public static (string Removed, string Added) Sides(string diff)
    {
        var hunks = Hunks(diff);
        return (string.Join("\n", hunks.SelectMany(h => h.Old)), string.Join("\n", hunks.SelectMany(h => h.New)));
    }

    private static List<(int Start, List<string> Old, List<string> New)> Hunks(string diff)
    {
        var hunks = new List<(int, List<string>, List<string>)>();
        List<string>? old = null, @new = null;
        foreach (var raw in Split(diff))
        {
            var line = raw.TrimEnd('\r');
            if (HunkHeader().Match(line) is { Success: true } header)
            {
                old = [];
                @new = [];
                hunks.Add((int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture), old, @new));
                continue;
            }

            if (old is null || @new is null)
            {
                continue; // file headers before the first hunk
            }

            if (line.Length == 0)
            {
                old.Add(string.Empty); // an empty context line whose space was trimmed
                @new.Add(string.Empty);
                continue;
            }

            switch (line[0])
            {
                case ' ':
                    old.Add(line[1..]);
                    @new.Add(line[1..]);
                    break;
                case '-':
                    old.Add(line[1..]);
                    break;
                case '+':
                    @new.Add(line[1..]);
                    break;
            }
        }

        // A trailing empty "context" line is just the diff's last newline.
        foreach (var (_, o, n) in hunks)
        {
            if (o.Count > 0 && n.Count > 0 && o[^1].Length == 0 && n[^1].Length == 0)
            {
                o.RemoveAt(o.Count - 1);
                n.RemoveAt(n.Count - 1);
            }
        }

        return hunks;
    }

    private static int Find(List<string> lines, List<string> needle, int expected, int earliest)
    {
        bool Matches(int at) => at >= 0 && at + needle.Count <= lines.Count && needle.Select((l, i) => l == lines[at + i]).All(x => x);
        if (needle.Count == 0)
        {
            return Math.Clamp(expected, earliest, lines.Count);
        }

        if (Matches(expected))
        {
            return expected;
        }

        for (var at = earliest; at + needle.Count <= lines.Count; at++)
        {
            if (Matches(at))
            {
                return at;
            }
        }

        return -1;
    }

    private static List<string> Split(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (text.EndsWith('\n'))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }
}
