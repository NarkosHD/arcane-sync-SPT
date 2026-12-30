using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Servers.Http;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Web;
using Range = SemanticVersioning.Range;
using Version = SemanticVersioning.Version;

namespace ArcaneSync.Server;

public record ModMetadata : IModMetadata, IModBlazorMetadata
{
    public string ModGuid { get; init; } = "com.narkoshd.arcanesync";
    public string Name { get; init; } = "ArcaneSync";
    public string Author { get; init; } = "NarkosHD";
    public List<string>? Contributors { get; init; }
    public Version Version { get; init; } = new("1.1.3");
    public Range SptVersion { get; init; } = new("~5.0.0");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = "https://github.com/NarkosHD/arcane-sync-SPT";
    public string License { get; init; } = "MIT";
    public string? WWWRootUrl { get; init; }
    public string? HomePage { get; init; } = "/arcanesync/mods";
    public string? HomePageDescription { get; init; } = "Update the server's mods from the Forge";
}

// Unknown or missing keys are errors: a typo must not publish files the admin meant to exclude.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Config
{
    [JsonPropertyName("exclude")]
    public required string[] Exclude { get; init; }
}

public static class Folders
{
    public static readonly string Mod = Path.GetDirectoryName(typeof(Folders).Assembly.Location)!;

    // <game>/SPT_Runtime/user/mods/ArcaneSync
    public static readonly string GameRoot = Path.GetFullPath(Path.Combine(Mod, "..", "..", "..", ".."));
}

/// <summary>What the admin sets on the page. Not in config.json, which every new version of the mod replaces.</summary>
public static class Settings
{
    private static readonly string ExtraModsFile = Path.Combine(Folders.GameRoot, "SPT_Runtime/user/ArcaneSync/allow-extra-mods");

    /// <summary>Players may keep client mods that the server does not have. On while the file exists.</summary>
    public static bool AllowExtraMods
    {
        get => File.Exists(ExtraModsFile);
        set
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ExtraModsFile)!);
            if (value) File.WriteAllBytes(ExtraModsFile, []);
            else File.Delete(ExtraModsFile);
        }
    }
}

/// <summary>Connects the update service to SPT and checks the Forge once the server is up.</summary>
[Injectable(InjectionType = InjectionType.Singleton, TypePriority = OnLoadOrder.PostLoad)]
public class Updates : IOnLoad
{
    private readonly ISptLogger<Updates> _logger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly HostOptions _host;
    private readonly SaveServer _profiles;
    private readonly SptInstaller _spt;
    private readonly string _page;

    public Updates(IReadOnlyList<SptMod> mods, ISptLogger<Updates> logger, HttpConfig config, CoreConfig core, SaveServer profiles, IHostApplicationLifetime lifetime, IOptions<HostOptions> host)
    {
        _lifetime = lifetime;
        _host = host.Value;
        _profiles = profiles;
        // "Any address" is not one a browser can open.
        _page = $"https://{(config.Ip is "0.0.0.0" or "::" ? "127.0.0.1" : config.Ip)}:{config.Port}/arcanesync/mods";
        void Log(string message) => logger.Info($"Arcane Sync: {message}");
        var http = new HttpClient { BaseAddress = new Uri("https://sp-mod.com/api/v0/"), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"ArcaneSync/{new ModMetadata().Version}");
        _logger = logger;
        _spt = new SptInstaller(Folders.GameRoot, Log);
        Service = new UpdateService(new ForgeClient(http), new SptReleases(http), new PackageFetcher(http), new ModInstaller(Folders.GameRoot, Log), _spt, Folders.GameRoot,
            ProgramStatics.SPT_VERSION().ToString(), core.CompatibleTarkovVersion, () => mods.Select(ToInstalledMod), Log);
    }

    public UpdateService Service { get; }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        // Neither the Forge nor a damaged file may stop the server from starting.
        _ = Task.Run(async () =>
        {
            try
            {
                Service.Recover();
                await Service.CheckAsync(cancellationToken);
                if (Service.Count == 0 && Service.NewSpt is null) return;
                _logger.Info($"Arcane Sync: {Service.Count} mod updates{(Service.NewSpt is { } spt ? $" and SPT {spt}" : "")} available, see {_page}");
                ServerWindow.OfferUpdates(Service.Count, Service.NewSpt, _page);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Error($"Arcane Sync: the update check failed: {ex}");
            }
        }, cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>Saves the profiles and starts the server again. Throws if they cannot be saved; the server then keeps running.</summary>
    /// <param name="spt">SPT files to put in place while the server is stopped.</param>
    public async Task RestartAsync(Package? spt = null)
    {
        if (!Service.TryHold()) throw new PackageException("Another check or update is running.");
        try
        {
            if (spt is not null) _spt.CheckClosed(); // The game may have been started during the download.
            // SPT saves every minute, but not when it stops.
            await _profiles.SaveAsync();
        }
        catch
        {
            Service.Release();
            throw;
        }
        _lifetime.ApplicationStopped.Register(() =>
        {
            // Again, for what players did while the server was stopping.
            try { _profiles.SaveAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { _logger.Error($"Arcane Sync: the profiles could not be saved again before the restart: {ex}"); }

            if (spt is not null)
            {
                try
                {
                    _spt.Swap(spt);
                    _logger.Info("Arcane Sync: SPT was updated.");
                }
                catch (Exception ex)
                {
                    _logger.Error($"Arcane Sync: SPT was not updated, the previous files are back: {ex}");
                    _spt.SaveError(ex.Message);
                }
            }

            // The port is free by now. The new server gets its own window.
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, WorkingDirectory = Environment.CurrentDirectory };
            foreach (var argument in Environment.GetCommandLineArgs().Skip(1)) start.ArgumentList.Add(argument);
            Process.Start(start)?.Dispose();
        });
        _logger.Info("Arcane Sync: restarting the server.");
        _host.ShutdownTimeout = TimeSpan.FromSeconds(5); // Open pages and games would otherwise hold it for 30.
        // Not from the page's own context: a mod that waits for its async cleanup here, as APBS does, would lock up with it.
        await Task.Run(_lifetime.StopApplication);
    }

    private static InstalledMod ToInstalledMod(SptMod mod)
    {
        var metadata = mod.ModMetadata;
        var dll = Path.GetRelativePath(Folders.GameRoot, metadata.GetType().Assembly.Location).Replace('\\', '/');
        return new InstalledMod(metadata.ModGuid, metadata.Name, metadata.Version.ToString(), true, [dll]);
    }
}

[Injectable(InjectionType = InjectionType.Singleton, TypePriority = OnLoadOrder.Preload + 1)]
public class SyncHttpListener(ISptLogger<SyncHttpListener> logger, Updates updates) : IHttpListener
{
    private static readonly JsonSerializerOptions ConfigOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public bool CanHandle(HttpContext context) =>
        // Exact paths only: /arcanesync/mods is a page of SPT's web panel.
        context.Request.Method == "GET" && context.Request.Path.Value is "/arcanesync/manifest" or "/arcanesync/file" or "/arcanesync/updates";

    public async Task HandleAsync(MongoId sessionId, HttpContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (context.Request.Path.Value == "/arcanesync/updates")
            {
                // From memory: a player must not be able to make the server call the Forge.
                await context.Response.WriteAsJsonAsync(new { updates.Service.Count }, JsonSerializerOptions.Web, cancellationToken);
                return;
            }
            if (updates.Service.SyncPaused)
            {
                context.Response.StatusCode = 503; // The client then keeps its mods and starts the game.
                return;
            }
            // Read on every request, so config changes need no server restart.
            var excludes = await ReadExcludesAsync(cancellationToken);
            switch (context.Request.Path.Value)
            {
                case "/arcanesync/manifest":
                    var installs = updates.Service.Installs;
                    var manifest = await BuildManifestAsync(excludes, cancellationToken);
                    // An install that ran meanwhile may have hidden files, which players would then lose.
                    if (updates.Service.SyncPaused || updates.Service.Installs != installs) context.Response.StatusCode = 503;
                    else await context.Response.WriteAsJsonAsync(manifest, JsonSerializerOptions.Web, cancellationToken);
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
        var json = await File.ReadAllTextAsync(Path.Combine(Folders.Mod, "config.json"), cancellationToken);
        var config = JsonSerializer.Deserialize<Config>(json, ConfigOptions);
        return (config?.Exclude ?? throw new JsonException("config.json: \"exclude\" must be a list")).Select(SyncRules.ExcludePattern).ToArray();
    }

    private static bool IsServed(string path, Regex[] excludes) =>
        SyncRules.IsSyncable(path) && !excludes.Any(exclude => exclude.IsMatch(path));

    private static async Task<Manifest> BuildManifestAsync(Regex[] excludes, CancellationToken cancellationToken)
    {
        // shortcut: hashes every file on each request, cache by size and date if mods reach several GB
        var files = new Dictionary<string, FileEntry>();
        foreach (var path in SyncRules.EnumerateFiles(Folders.GameRoot).Where(path => IsServed(path, excludes)))
        {
            await using var stream = OpenShared(path);
            files[path] = new FileEntry(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)), stream.Length);
        }
        return new Manifest(files, ReadServerId(), Settings.AllowExtraMods);
    }

    // Read every time: if the file is lost, a client in this folder must not mistake itself for a player.
    private static string ReadServerId()
    {
        lock (ConfigOptions)
        {
            var file = Path.Combine(Folders.GameRoot, SyncRules.ServerIdFile);
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, Guid.NewGuid().ToString("N"));
            }
            return File.ReadAllText(file);
        }
    }

    private static async Task SendFileAsync(HttpContext context, Regex[] excludes, CancellationToken cancellationToken)
    {
        var path = context.Request.Query["path"].ToString();
        if (!IsServed(path, excludes) || SyncRules.CrossesLink(Folders.GameRoot, path) || !File.Exists(Path.Combine(Folders.GameRoot, path)))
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
        new(Path.Combine(Folders.GameRoot, path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
}
