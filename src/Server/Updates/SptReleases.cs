using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Version = SemanticVersioning.Version;

namespace ArcaneSync.Server;

/// <param name="Link">Null if the package cannot be installed from here: only the page is shown then.</param>
public sealed record SptRelease(string Version, Uri Page, string Notes, Uri? Link, long Size, string Sha256);

/// <param name="Latest">Newest patch of the installed series, also when it is the installed one.</param>
/// <param name="NewSeries">A newer series, which needs a new installation.</param>
public sealed record SptCheck(SptRelease? Latest, string? NewSeries);

public sealed partial class SptReleases(HttpClient http)
{
    private const string Repository = "SP-Tushonka/build";

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string Tag,
        [property: JsonPropertyName("body")] string? Notes,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("assets")] GitHubAsset[] Assets);

    private sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("browser_download_url")] Uri Link);

    [GeneratedRegex(@"^SPT-(?<version>[0-9.]+)-(?<build>[0-9]+)-[0-9a-f]+\.7z$")]
    private static partial Regex PackageName();

    [GeneratedRegex("^sha256:(?<hash>[0-9a-f]{64})$")]
    private static partial Regex Sha256Digest();

    /// <param name="gameVersion">The game version SPT was made for; its last part is the build.</param>
    public async Task<SptCheck> CheckAsync(string installed, string gameVersion, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        GitHubRelease[] releases;
        try
        {
            releases = await http.GetFromJsonAsync<GitHubRelease[]>($"https://api.github.com/repos/{Repository}/releases?per_page=30", timeout.Token) ?? [];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("GitHub sent an answer that cannot be read.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("GitHub did not answer in time.", ex);
        }

        var current = new Version(installed);
        var versions = releases
            .Where(release => release is { Draft: false, Prerelease: false })
            .Select(release => (Release: release, Version: Version.TryParse(release.Tag, out var version) ? version : null))
            .Where(entry => entry.Version is { IsPreRelease: false } && entry.Version >= current)
            .OrderByDescending(entry => entry.Version)
            .ToList();
        var latest = versions.Find(entry => entry.Version!.Major == current.Major && entry.Version.Minor == current.Minor).Release;
        var newest = versions.FirstOrDefault().Release;
        return new SptCheck(latest is null ? null : ToRelease(latest, gameVersion), newest == latest ? null : newest?.Tag);
    }

    private static SptRelease ToRelease(GitHubRelease release, string gameVersion)
    {
        var build = gameVersion.Split('.')[^1];
        var page = new Uri($"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(release.Tag)}");
        foreach (var asset in release.Assets)
        {
            var name = PackageName().Match(asset.Name);
            var digest = Sha256Digest().Match(asset.Digest ?? "");
            if (name.Success && digest.Success && name.Groups["version"].Value == release.Tag && name.Groups["build"].Value == build
                && asset.Link.AbsoluteUri.StartsWith($"https://github.com/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase))
                return new SptRelease(release.Tag, page, release.Notes ?? "", asset.Link, asset.Size, digest.Groups["hash"].Value);
        }
        return new SptRelease(release.Tag, page, release.Notes ?? "", null, 0, "");
    }
}
