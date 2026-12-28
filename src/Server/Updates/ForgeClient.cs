using System.Net;
using System.Text.Json;
using Version = SemanticVersioning.Version;

namespace ArcaneSync.Server;

/// <param name="CurrentVersion">The installed version as the Forge writes it.</param>
public sealed record ModUpdate(InstalledMod Installed, string ForgeGuid, int ModId, string Slug, string CurrentVersion, string NewVersion, Uri Link, long? Size);

public sealed record BlockedMod(string Name, string Reason, string Detail = "");

/// <param name="Unrecognized">The Forge silently leaves out mods and versions it does not know.</param>
public sealed record ForgeReport(List<ModUpdate> Updates, List<BlockedMod> Blocked, List<string> Unrecognized);

public sealed record Release(string NotesHtml, Uri Link, long? Size);

public sealed class ForgeClient(HttpClient http)
{
    public const string NotInstalled = "not_installed";
    private const int MaxResponse = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private sealed record Envelope<T>(T Data);
    private sealed record UpdateData(UpdateEntry[] Updates, BlockedEntry[] BlockedUpdates, ModEntry[] UpToDate, IncompatibleEntry[] IncompatibleWithSpt);
    private sealed record UpdateEntry(ModEntry CurrentVersion, VersionEntry RecommendedVersion);
    private sealed record BlockedEntry(ModEntry CurrentVersion, string BlockReason);
    private sealed record IncompatibleEntry(string Guid, string Name, string Reason);
    private sealed record Dependency(string Guid, string Name, Dependency[] Dependencies, bool IsOptional = false);
    private sealed record ModEntry(int ModId, string Guid, string Name, string Version, string? Slug = null);
    private sealed record VersionEntry(string Version, Uri Link, long? ContentLength = null, string? Description = null);

    /// <summary>
    /// Mods made for any patch of the installed SPT series count as compatible: 5.0.0 mods work on 5.0.1, but not on 5.1.0.
    /// The Forge only looks at the exact version, so the older patches are asked about the mods it rejects.
    /// </summary>
    public async Task<ForgeReport> CheckAsync(IReadOnlyList<InstalledMod> mods, string sptVersion, CancellationToken ct)
    {
        // These characters separate the entries of the query.
        var known = mods.Where(mod => !(mod.Guid + mod.Version).AsSpan().ContainsAny(',', ':')).ToDictionary(mod => mod.Guid, StringComparer.OrdinalIgnoreCase);
        if (known.Count == 0) return new ForgeReport([], [], mods.Select(mod => mod.Name).ToList());

        var answered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var data = await QueryAsync(known, sptVersion, ct);
        var rejected = data.IncompatibleWithSpt.ToDictionary(entry => entry.Guid, StringComparer.OrdinalIgnoreCase);
        var report = new ForgeReport([], [], []);
        await AddAsync(data, sptVersion, _ => true);

        var installed = new Version(sptVersion);
        for (var patch = installed.Patch - 1; patch >= 0 && rejected.Count > 0; patch--)
        {
            var older = $"{installed.Major}.{installed.Minor}.{patch}";
            try
            {
                data = await QueryAsync(known, older, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                continue; // This patch was never published.
            }
            await AddAsync(data, older, rejected.ContainsKey);
            foreach (var guid in answered) rejected.Remove(guid);
        }

        report.Blocked.AddRange(rejected.Values.Select(entry => new BlockedMod(entry.Name, entry.Reason)));
        answered.UnionWith(rejected.Keys);
        report.Unrecognized.AddRange(mods.Where(mod => !answered.Contains(mod.Guid)).Select(mod => mod.Name));
        return report;

        async Task AddAsync(UpdateData answer, string version, Func<string, bool> wanted)
        {
            var updates = answer.Updates
                .Where(entry => wanted(entry.CurrentVersion.Guid) && known.ContainsKey(entry.CurrentVersion.Guid))
                .Select(entry => new ModUpdate(known[entry.CurrentVersion.Guid], entry.CurrentVersion.Guid, entry.CurrentVersion.ModId, entry.CurrentVersion.Slug ?? "",
                    entry.CurrentVersion.Version, entry.RecommendedVersion.Version, entry.RecommendedVersion.Link, entry.RecommendedVersion.ContentLength))
                .ToList();
            var blocked = answer.BlockedUpdates.Where(entry => wanted(entry.CurrentVersion.Guid)).ToList();
            var missing = await MissingDependenciesAsync(updates, mods, version, ct);
            report.Updates.AddRange(updates.Where(update => missing.All(mod => mod.Update != update)));
            report.Blocked.AddRange(missing.Select(mod => new BlockedMod(mod.Update.Installed.Name, NotInstalled, mod.Names)));
            report.Blocked.AddRange(blocked.Select(entry => new BlockedMod(entry.CurrentVersion.Name, entry.BlockReason)));
            answered.UnionWith(updates.Select(update => update.ForgeGuid)
                .Concat(blocked.Select(entry => entry.CurrentVersion.Guid))
                .Concat(answer.UpToDate.Select(entry => entry.Guid).Where(wanted)));
        }
    }

    private Task<UpdateData> QueryAsync(Dictionary<string, InstalledMod> mods, string sptVersion, CancellationToken ct)
    {
        // shortcut: one request, since splitting would hide dependency conflicts; the address gets too long at several hundred mods
        var list = string.Join(',', mods.Values.Select(mod => $"{mod.Guid}:{mod.Version}"));
        return GetAsync<UpdateData>($"mods/updates?mods={Uri.EscapeDataString(list)}&spt_version={Uri.EscapeDataString(sptVersion)}", ct);
    }

    // The Forge offers updates whose new dependencies are not installed. SPT then loads no server mods at all, this one included.
    private async Task<List<(ModUpdate Update, string Names)>> MissingDependenciesAsync(List<ModUpdate> updates, IReadOnlyList<InstalledMod> mods, string sptVersion, CancellationToken ct)
    {
        if (updates.Count == 0) return [];
        string Key(ModUpdate update) => $"{update.ForgeGuid}:{update.NewVersion}";
        var data = await GetAsync<JsonElement>($"mods/dependencies?mods={Uri.EscapeDataString(string.Join(',', updates.Select(Key)))}&spt_version={Uri.EscapeDataString(sptVersion)}", ct);
        if (data.ValueKind != JsonValueKind.Object) return []; // An empty list when no mod has dependencies.

        var trees = new Dictionary<string, Dependency[]>(data.Deserialize<Dictionary<string, Dependency[]>>(Json)!, StringComparer.OrdinalIgnoreCase);
        var installed = mods.Select(mod => mod.Guid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<Dependency> Required(Dependency[] tree) => tree.Where(node => !node.IsOptional).SelectMany(node => Required(node.Dependencies).Prepend(node));
        return updates
            .Select(update => (update, Names: string.Join(", ", Required(trees.GetValueOrDefault(Key(update)) ?? []).Where(node => !installed.Contains(node.Guid)).Select(node => node.Name).Distinct())))
            .Where(mod => mod.Names != "")
            .ToList();
    }

    public async Task<Release?> GetReleaseAsync(int modId, string version, CancellationToken ct)
    {
        var versions = await GetAsync<VersionEntry[]>($"mod/{modId}/versions?filter[version]={Uri.EscapeDataString(version)}&per_page=50", ct);
        var match = versions.FirstOrDefault(entry => entry.Version == version);
        return match is null ? null : new Release(match.Description ?? "", match.Link, match.ContentLength);
    }

    private async Task<T> GetAsync<T>(string address, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(MaxResponse, timeout.Token);
            var answer = await JsonSerializer.DeserializeAsync<Envelope<T>>(await response.Content.ReadAsStreamAsync(timeout.Token), Json, timeout.Token);
            return answer is null ? throw new InvalidDataException("The Forge sent an empty answer.") : answer.Data;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The Forge sent an answer that cannot be read.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("The Forge did not answer in time.", ex);
        }
    }
}
