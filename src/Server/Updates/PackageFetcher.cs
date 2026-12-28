using System.Diagnostics;
using System.Security.Cryptography;

namespace ArcaneSync.Server;

/// <param name="Files">Paths inside <paramref name="Directory"/>, with "/".</param>
public sealed record Package(string Directory, IReadOnlyList<string> Files);

/// <summary>The package or the installed mod does not allow an automatic update.</summary>
public sealed class PackageException(string message) : Exception(message);

public sealed class PackageFetcher(HttpClient http)
{
    private const long MaxSize = 2L * 1024 * 1024 * 1024;

    public async Task<Package> FetchAsync(Uri link, long? expectedSize, string emptyDirectory, CancellationToken ct, string? sha256 = null)
    {
        var archive = Path.Combine(emptyDirectory, "package");
        await DownloadAsync(link, expectedSize, archive, ct);
        if (sha256 is not null)
        {
            await using var stream = File.OpenRead(archive);
            if (!Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new PackageException("The download does not match its published checksum.");
        }

        // Listed before extracting, so a hostile name never reaches the disk.
        var names = await RunTarAsync(["-tf", archive], ct);
        foreach (var name in names.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')))
        {
            // Some zips use "\", which tar prints doubled.
            var path = name.Replace('\\', '/');
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".").ToList();
            if (path.StartsWith('/') || (segments.Count > 0 && !SyncRules.IsSafePath(string.Join('/', segments))))
                throw new PackageException($"The package contains a file name that is not allowed: {name}");
        }

        var directory = Directory.CreateDirectory(Path.Combine(emptyDirectory, "files")).FullName;
        await RunTarAsync(["-xf", archive, "-C", directory], ct);
        File.Delete(archive);

        var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 });
        var files = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new PackageException($"The package contains a link: {entry.Name}");
            if (entry is FileInfo) files.Add(Path.GetRelativePath(directory, entry.FullName).Replace('\\', '/'));
        }
        return new Package(directory, files);
    }

    private async Task DownloadAsync(Uri link, long? expectedSize, string file, CancellationToken ct)
    {
        if (link.Scheme != Uri.UriSchemeHttps) throw new PackageException($"The download address is not https: {link}");
        // Restarted at every block, so it limits stalls and not slow connections.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // HttpClient never follows a redirect from https to http.
            using var response = await http.GetAsync(link, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var target = File.Create(file);
            var buffer = new byte[81920];
            long size = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, stall.Token)) > 0)
            {
                size += read;
                if (size > (expectedSize ?? MaxSize) || size > MaxSize) throw new PackageException("The download is larger than expected.");
                await target.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                stall.CancelAfter(TimeSpan.FromSeconds(30));
            }
            if (expectedSize is not null && size != expectedSize) throw new PackageException("The download is smaller than expected.");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("The download stopped.", ex);
        }
    }

    // Windows ships a tar that also reads zip and 7z, which .NET cannot open.
    private static async Task<string> RunTarAsync(string[] arguments, CancellationToken ct)
    {
        using var tar = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"), arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        })!;
        try
        {
            var output = tar.StandardOutput.ReadToEndAsync(ct);
            var error = tar.StandardError.ReadToEndAsync(ct);
            await tar.WaitForExitAsync(ct);
            return tar.ExitCode == 0 ? await output : throw new PackageException($"The package cannot be opened: {(await error).Trim()}");
        }
        finally
        {
            if (!tar.HasExited) tar.Kill();
        }
    }
}
