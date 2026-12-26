using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Servers.Http;
using Range = SemanticVersioning.Range;
using Version = SemanticVersioning.Version;

namespace ArcaneSync.Server;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.narkoshd.arcanesync";
    public string Name { get; init; } = "Arcane Sync";
    public string Author { get; init; } = "NarkosHD";
    public List<string>? Contributors { get; init; }
    public Version Version { get; init; } = new("1.0.0");
    public Range SptVersion { get; init; } = new("~5.0.0");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = "https://github.com/NarkosHD/arcane-sync-SPT";
    public string License { get; init; } = "MIT";
}

// Unknown or missing keys are errors: a typo must not publish files the admin meant to exclude.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Config
{
    [JsonPropertyName("exclude")]
    public required string[] Exclude { get; init; }
}

[Injectable(InjectionType = InjectionType.Singleton, TypePriority = OnLoadOrder.Preload + 1)]
public class SyncHttpListener(ISptLogger<SyncHttpListener> logger) : IHttpListener
{
    private static readonly string ModDir = Path.GetDirectoryName(typeof(SyncHttpListener).Assembly.Location)!;

    // <game>/SPT_Runtime/user/mods/ArcaneSync
    private static readonly string GameRoot = Path.GetFullPath(Path.Combine(ModDir, "..", "..", "..", ".."));

    private static readonly JsonSerializerOptions ConfigOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public bool CanHandle(HttpContext context) =>
        context.Request.Method == "GET" && context.Request.Path.StartsWithSegments("/arcanesync");

    public async Task HandleAsync(MongoId sessionId, HttpContext context, CancellationToken cancellationToken)
    {
        try
        {
            // Read on every request, so config changes need no server restart.
            var excludes = await ReadExcludesAsync(cancellationToken);
            switch (context.Request.Path.Value)
            {
                case "/arcanesync/manifest":
                    await context.Response.WriteAsJsonAsync(await BuildManifestAsync(excludes, cancellationToken), JsonSerializerOptions.Web, cancellationToken);
                    break;
                case "/arcanesync/file":
                    await SendFileAsync(context, excludes, cancellationToken);
                    break;
                default:
                    context.Response.StatusCode = 404;
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || context.RequestAborted.IsCancellationRequested)
        {
            // The client went away.
        }
        catch (Exception ex)
        {
            logger.Error($"Arcane Sync: {context.Request.Path} failed: {ex}");
            // Closing the connection is the only way to signal an error once the body has started.
            if (context.Response.HasStarted) context.Abort();
            else context.Response.StatusCode = 500;
        }
    }

    private static async Task<Regex[]> ReadExcludesAsync(CancellationToken cancellationToken)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(ModDir, "config.json"), cancellationToken);
        var config = JsonSerializer.Deserialize<Config>(json, ConfigOptions);
        return (config?.Exclude ?? throw new JsonException("config.json: \"exclude\" must be a list")).Select(SyncRules.ExcludePattern).ToArray();
    }

    private static bool IsServed(string path, Regex[] excludes) =>
        SyncRules.IsSyncable(path) && !excludes.Any(exclude => exclude.IsMatch(path));

    private static async Task<Manifest> BuildManifestAsync(Regex[] excludes, CancellationToken cancellationToken)
    {
        // shortcut: hashes every file on each request, cache by size and date if mods reach several GB
        var files = new Dictionary<string, FileEntry>();
        foreach (var path in SyncRules.EnumerateFiles(GameRoot).Where(path => IsServed(path, excludes)))
        {
            await using var stream = OpenShared(path);
            files[path] = new FileEntry(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)), stream.Length);
        }
        return new Manifest(files);
    }

    private static async Task SendFileAsync(HttpContext context, Regex[] excludes, CancellationToken cancellationToken)
    {
        var path = context.Request.Query["path"].ToString();
        if (!IsServed(path, excludes) || SyncRules.CrossesLink(GameRoot, path) || !File.Exists(Path.Combine(GameRoot, path)))
        {
            context.Response.StatusCode = 404;
            return;
        }
        await using var stream = OpenShared(path);
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = stream.Length;
        await stream.CopyToAsync(context.Response.Body, cancellationToken);
    }

    // The host may be playing from this same folder, with these files in use.
    private static FileStream OpenShared(string path) =>
        new(Path.Combine(GameRoot, path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
}
