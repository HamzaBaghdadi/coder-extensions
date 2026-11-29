using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace CSharp.Infrastructure;

/// <summary>A tool the extension downloads on first use (Roslyn's server, netcoredbg): one file at a pinned address and hash.</summary>
/// <param name="Name">For messages ("the C# language server").</param>
/// <param name="Url">The package (a .nupkg or .zip, or a .tar.gz).</param>
/// <param name="Sha256">Its SHA-256 (hex): anything else is refused, so a changed file never runs.</param>
/// <param name="Prefix">Only entries under this folder of the package are kept, without it ("content/LanguageServer/neutral/"); empty for all.</param>
/// <param name="Folder">Where it is unpacked (a versioned folder, so a new version installs beside the old).</param>
/// <param name="Marker">A file (relative to <paramref name="Folder"/>) whose presence means it is installed.</param>
public sealed record DownloadedTool(string Name, string Url, string Sha256, string Prefix, string Folder, string Marker)
{
    public string MarkerPath => Path.Combine(Folder, Marker);

    public bool IsInstalled => File.Exists(MarkerPath);
}

/// <summary>Downloads and unpacks <see cref="DownloadedTool"/>s, one process at a time.</summary>
public static class Download
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// Makes sure the tool is installed: downloads it (reporting percent done), checks its hash, unpacks it
    /// into a temporary folder and moves that into place, so a broken download never looks installed.
    /// Another process installing it at the same time is waited for.
    /// </summary>
    public static async Task EnsureAsync(DownloadedTool tool, Action<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (tool.IsInstalled)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(tool.Folder)!);
        await using var gate = await LockAsync(tool.Folder + ".lock", cancellationToken);
        if (tool.IsInstalled)
        {
            return; // the other process finished it
        }

        RemoveLeftovers(tool.Folder); // unpacked folders from an install that was stopped (Coder closed, the process killed)
        var package = tool.Folder + ".download"; // kept when the download breaks off: the next try continues it
        var staging = tool.Folder + $".{Environment.ProcessId}.tmp";
        try
        {
            await FetchAsync(tool, package, progress, cancellationToken);
            string hash;
            await using (var stream = File.OpenRead(package))
            {
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            }

            if (!hash.Equals(tool.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(package); // corrupt: start over next time
                throw new InvalidDataException($"{tool.Name}: the download doesn't match its expected checksum (got {hash}).");
            }

            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            Unpack(package, tool.Prefix, staging);
            if (!File.Exists(Path.Combine(staging, tool.Marker)))
            {
                throw new InvalidDataException($"{tool.Name}: the package doesn't contain {tool.Marker}.");
            }

            if (Directory.Exists(tool.Folder))
            {
                Directory.Delete(tool.Folder, recursive: true); // a half-installed folder from an older version of this code
            }

            Directory.Move(staging, tool.Folder);
            TryDelete(package);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try
                {
                    Directory.Delete(staging, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    /// <summary>
    /// Downloads to <paramref name="destination"/>, continuing what is already there (HTTP range requests) and
    /// retrying when the connection drops: large files over slow links do get cut off.
    /// </summary>
    private static async Task FetchAsync(DownloadedTool tool, string destination, Action<int>? progress, CancellationToken cancellationToken)
    {
        const int attempts = 6;
        var reported = -1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var have = File.Exists(destination) ? new FileInfo(destination).Length : 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, tool.Url);
                if (have > 0)
                {
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
                }

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    return; // it was complete already
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"{tool.Name}: downloading {tool.Url} failed ({(int)response.StatusCode} {response.ReasonPhrase}).", null, response.StatusCode);
                }

                var resumed = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
                if (!resumed)
                {
                    have = 0; // the server sent the whole file again
                }

                var total = (response.Content.Headers.ContentLength ?? 0) + have;
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var target = new FileStream(destination, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                var done = have;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    done += read;
                    if (total > 0 && (int)(done * 100 / total) is var percent && percent != reported)
                    {
                        reported = percent;
                        progress?.Invoke(percent);
                    }
                }

                return;
            }
            catch (Exception exception) when (attempt < attempts && !cancellationToken.IsCancellationRequested
                                              && (exception is IOException || (exception is HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError })))
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken); // the connection dropped: continue where it stopped
            }
        }
    }

    /// <summary>Unpacks a zip (or .nupkg) or .tar.gz, keeping only entries under <paramref name="prefix"/>; paths that leave the folder are refused.</summary>
    internal static void Unpack(string package, string prefix, string destination)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        string? Target(string entry)
        {
            entry = entry.Replace('\\', '/');
            if (!entry.StartsWith(prefix, StringComparison.Ordinal) || entry.EndsWith('/'))
            {
                return null;
            }

            var path = Path.GetFullPath(Path.Combine(destination, entry[prefix.Length..]));
            return path.StartsWith(root, StringComparison.Ordinal) ? path : throw new InvalidDataException($"A package entry leaves its folder: {entry}");
        }

        if (package.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || IsGzip(package))
        {
            using var file = File.OpenRead(package);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile && Target(entry.Name.TrimStart('.', '/')) is { } path)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, overwrite: true);
                }
            }

            return;
        }

        using var zip = ZipFile.OpenRead(package);
        foreach (var entry in zip.Entries)
        {
            if (Target(Uri.UnescapeDataString(entry.FullName)) is { } path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path, overwrite: true);
            }
        }
    }

    private static bool IsGzip(string path)
    {
        using var file = File.OpenRead(path);
        return file.ReadByte() == 0x1F && file.ReadByte() == 0x8B;
    }

    /// <summary>Holds a lock file open exclusively; another process waits (up to 15 minutes) until it is released.</summary>
    private static async Task<FileStream> LockAsync(string path, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddMinutes(15);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, cancellationToken);
            }
        }
    }

    /// <summary>Partial downloads and unpacked folders other processes left; only called while holding the lock.</summary>
    private static void RemoveLeftovers(string folder)
    {
        var parent = Path.GetDirectoryName(folder)!;
        var name = Path.GetFileName(folder);
        foreach (var directory in Directory.EnumerateDirectories(parent, name + ".*.tmp"))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
