using System.Collections.Concurrent;
using System.ComponentModel;

namespace ArcaneSync.Server;

/// <param name="SavedBeside">Edited files whose new version was saved as ".nosync".</param>
public sealed record InstallOutcome(string Name, bool Ok, string Message, IReadOnlyList<string> SavedBeside);

public sealed class UpdateService(ForgeClient forge, SptReleases sptReleases, PackageFetcher fetcher, ModInstaller installer, SptInstaller sptInstaller, string gameRoot,
    string sptVersion, string gameVersion, Func<IEnumerable<InstalledMod>> serverMods, Action<string> log)
{
    // SPT keeps reporting the versions it loaded, until it restarts.
    private readonly ConcurrentDictionary<string, string> _updated = new(StringComparer.OrdinalIgnoreCase);
    private int _busy;
    private volatile bool _installing;
    private IReadOnlyList<InstalledMod> _installed = [];
    private int _installs;

    /// <summary>Null until the Forge has answered once.</summary>
    public ForgeReport? Report { get; private set; }
    public string? LastError { get; private set; }

    public string SptVersion => sptVersion;
    public SptCheck? Spt { get; private set; }
    public string? SptError { get; private set; }

    /// <summary>The newer SPT patch, or null.</summary>
    public string? NewSpt => Spt?.Latest is { } latest && latest.Version != sptVersion ? latest.Version : null;

    public bool Busy => _busy != 0;
    public bool RestartNeeded { get; private set; }
    public int Count => Report?.Updates.Count ?? 0;

    /// <summary>Players must not get half-installed mods, nor client mods newer than the running server mods.</summary>
    public bool SyncPaused => _installing || RestartNeeded || installer.HasUnfinishedUpdate;

    /// <summary>Changes when an install starts, so a file list built meanwhile can be discarded.</summary>
    public int Installs => _installs;

    public event Action? Changed;

    /// <summary>To call once at start, before anything else.</summary>
    public void Recover()
    {
        RestartNeeded |= installer.Recover();
        SptError = sptInstaller.LastError;
    }

    public Task CheckAsync(CancellationToken ct) => ExclusiveAsync(async () =>
    {
        try
        {
            await RefreshReportAsync(ct);
            LastError = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            LastError = ex.Message;
            log($"The Forge could not be checked for updates: {ex.Message}");
        }
        await CheckSptAsync(ct);
        return true;
    });

    private async Task CheckSptAsync(CancellationToken ct)
    {
        try
        {
            Spt = await sptReleases.CheckAsync(sptVersion, gameVersion, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
        {
            log($"GitHub could not be checked for a new SPT: {ex.Message}");
        }
    }

    public IReadOnlyList<string> EditedSptConfigs() => sptInstaller.EditedConfigs();

    /// <summary>Downloads and checks SPT. Nothing changes until the restart that uses the result.</summary>
    public Task<Package> PrepareSptAsync(CancellationToken ct) => ExclusiveAsync(() =>
        Spt?.Latest is { Link: not null } release ? sptInstaller.PrepareAsync(fetcher, release, ct) : throw new ArgumentException("No SPT package is available"));

    private async Task RefreshReportAsync(CancellationToken ct)
    {
        var scan = ModScanner.ScanClient(gameRoot);
        var loaded = serverMods().Select(mod => _updated.TryGetValue(mod.Guid, out var version) ? mod with { Version = version } : mod);
        _installed = ModScanner.Merge(scan.Mods, loaded);
        var report = await forge.CheckAsync(_installed, sptVersion, ct);
        Report = report with { Unrecognized = [.. report.Unrecognized, .. scan.Unreadable] };
    }

    public Task<IReadOnlyList<InstallOutcome>> InstallAsync(IReadOnlyCollection<string> guids, CancellationToken ct) => ExclusiveAsync<IReadOnlyList<InstallOutcome>>(async () =>
    {
        var updates = guids.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(guid => Report?.Updates.Find(update => update.Installed.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"No update is available for {guid}"))
            .ToList();
        var outcomes = new List<InstallOutcome>();
        _installing = true;
        Interlocked.Increment(ref _installs);
        try
        {
            foreach (var update in updates) outcomes.Add(await InstallAsync(update, recheck: outcomes.Any(outcome => outcome.Ok), ct));
        }
        finally
        {
            _installing = false;
        }
        return outcomes;
    });

    public async Task<string> GetNotesAsync(ModUpdate update, CancellationToken ct) =>
        (await forge.GetReleaseAsync(update.ModId, update.NewVersion, ct))?.NotesHtml ?? "";

    private async Task<InstallOutcome> InstallAsync(ModUpdate update, bool recheck, CancellationToken ct)
    {
        var mod = update.Installed;
        var staging = Path.Combine(gameRoot, ModInstaller.DataFolder, "staging");
        try
        {
            // The Forge checks each update against the installed mods, not against the other updates.
            if (recheck)
            {
                await RefreshReportAsync(ct);
                update = Report!.Updates.Find(other => other.Installed.Guid.Equals(mod.Guid, StringComparison.OrdinalIgnoreCase) && other.NewVersion == update.NewVersion)
                    ?? throw new PackageException("It no longer fits the mods that were just updated.");
            }
            DeleteStaging(staging);
            var newer = await fetcher.FetchAsync(update.Link, update.Size, Directory.CreateDirectory(Path.Combine(staging, "new")).FullName, ct);
            var older = await FetchInstalledAsync(update, Path.Combine(staging, "old"), ct);
            var plan = installer.Plan(mod, newer, older, _installed.Where(other => !other.Guid.Equals(mod.Guid, StringComparison.OrdinalIgnoreCase)).SelectMany(other => other.Dlls));
            installer.Apply(mod, plan, newer);

            _updated[mod.Guid] = update.NewVersion;
            RestartNeeded |= plan.TouchesServer;
            Report = Report! with { Updates = Report.Updates.Where(other => other != update).ToList() };
            log($"{mod.Name} updated from {update.CurrentVersion} to {update.NewVersion}.");
            return new InstallOutcome(mod.Name, true, "", plan.SavedBeside);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or PackageException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            log($"{mod.Name} was not updated: {ex.Message}");
            return new InstallOutcome(mod.Name, false, ex.Message, []);
        }
        finally
        {
            try { DeleteStaging(staging); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"Temporary files could not be deleted: {ex.Message}"); }
        }
    }

    // Only needed to tell edited files from original ones; without it every different file counts as edited.
    private async Task<Package?> FetchInstalledAsync(ModUpdate update, string directory, CancellationToken ct)
    {
        try
        {
            if (await forge.GetReleaseAsync(update.ModId, update.CurrentVersion, ct) is { } release)
                return await fetcher.FetchAsync(release.Link, release.Size, Directory.CreateDirectory(directory).FullName, ct);
            log($"{update.Installed.Name}: the Forge no longer lists version {update.CurrentVersion}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or PackageException)
        {
            log($"{update.Installed.Name}: the package of version {update.CurrentVersion} is not available: {ex.Message}");
        }
        return null;
    }

    private static void DeleteStaging(string staging)
    {
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
    }

    /// <summary>Keeps checks and updates from starting, for a restart. False if one is running.</summary>
    public bool TryHold()
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) return false;
        Changed?.Invoke();
        return true;
    }

    public void Release()
    {
        _busy = 0;
        Changed?.Invoke();
    }

    private async Task<T> ExclusiveAsync<T>(Func<Task<T>> action)
    {
        if (!TryHold()) throw new InvalidOperationException("Another check or update is running.");
        try
        {
            return await action();
        }
        finally
        {
            Release();
        }
    }
}
