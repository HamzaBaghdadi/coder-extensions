using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;

// Draws every icon in icons.json (or only the names given) into packages/<name>/icon.png.
// Usage: dotnet run --project tools/IconTool [-- <name>...]
var repository = FindRepository();
var spec = JsonSerializer.Deserialize<IconSet>(File.ReadAllText(Path.Combine(repository, "tools", "IconTool", "icons.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
var only = args.ToHashSet(StringComparer.OrdinalIgnoreCase);

using var session = HeadlessUnitTestSession.StartNew(typeof(IconToolApp));
await session.Dispatch(() =>
{
    foreach (var icon in spec.Icons.Where(i => only.Count == 0 || only.Contains(i.Name)))
    {
        var folder = Path.Combine(repository, "packages", icon.Name);
        Directory.CreateDirectory(folder);
        using var bitmap = Tile.Draw(icon, 256);
        bitmap.Save(Path.Combine(folder, "icon.png"));
        Console.WriteLine($"packages/{icon.Name}/icon.png ({icon.Source})");
    }
}, CancellationToken.None);
return 0;

static string FindRepository()
{
    for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
    {
        if (File.Exists(Path.Combine(folder.FullName, "index.json")) && Directory.Exists(Path.Combine(folder.FullName, "packages")))
        {
            return folder.FullName;
        }
    }

    throw new InvalidOperationException("Run this from inside the coder-extensions repository.");
}

internal sealed record IconSet(List<IconSpec> Icons);

/// <param name="ViewBox">x, y, width, height of the artwork's coordinate space.</param>
/// <param name="Style">"fill" (a solid logo) or "stroke" (an outline icon drawn with <paramref name="StrokeWidth"/>).</param>
/// <param name="Transforms">Optional, one per path: a matrix ("m11,m12,m21,m22,dx,dy") placing that path in the view box, or null to leave it.</param>
internal sealed record IconSpec(string Name, string Source, double[] ViewBox, string Style, List<string> Paths, bool EvenOdd = false, double StrokeWidth = 2, List<string?>? Transforms = null);

/// <summary>The look shared by every icon: a soft black rounded tile with a hairline edge, the logo in off-white.</summary>
internal static class Tile
{
    private static readonly Color Background = Color.Parse("#141519");
    private static readonly Color Edge = Color.Parse("#26282E");
    private static readonly Color Ink = Color.Parse("#ECEDEF");

    /// <summary>How much of the tile's side the artwork may take.</summary>
    private const double ArtworkShare = 0.56;

    public static RenderTargetBitmap Draw(IconSpec icon, int size)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size));
        using var context = bitmap.CreateDrawingContext();
        var inset = size * 0.03;
        var tile = new Rect(inset, inset, size - 2 * inset, size - 2 * inset);
        var radius = size * 0.2;
        context.DrawRectangle(new SolidColorBrush(Background), new Pen(new SolidColorBrush(Edge), size / 128.0), new RoundedRect(tile, radius));

        var (x, y, width, height) = (icon.ViewBox[0], icon.ViewBox[1], icon.ViewBox[2], icon.ViewBox[3]);
        var scale = size * ArtworkShare / Math.Max(width, height);
        var offsetX = (size - width * scale) / 2 - x * scale;
        var offsetY = (size - height * scale) / 2 - y * scale;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY)))
        {
            var ink = new SolidColorBrush(Ink);
            for (var i = 0; i < icon.Paths.Count; i++)
            {
                var geometry = Geometry.Parse((icon.EvenOdd ? "F0 " : "F1 ") + icon.Paths[i]);
                if (icon.Transforms?.ElementAtOrDefault(i) is { Length: > 0 } transform)
                {
                    geometry.Transform = new MatrixTransform(Matrix.Parse(transform));
                }

                if (icon.Style == "stroke")
                {
                    context.DrawGeometry(null, new Pen(ink, icon.StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
                }
                else
                {
                    context.DrawGeometry(ink, null, geometry);
                }
            }
        }

        return bitmap;
    }
}

internal sealed class IconToolApp : Application
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<IconToolApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
