using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArcaneSync;

public enum SyncResult { UpToDate, Skipped, Updated, RestartRequired }

public sealed record SyncPlan(List<string> Added, List<string> Updated, List<string> Removed, long DownloadSize)
{
    public IEnumerable<string> Downloads => Added.Concat(Updated);
}

public interface ISyncUi
{
    bool ConfirmCertificateChange(string server);
    bool ConfirmUpdate(SyncPlan plan);

    /// <summary>Throws <see cref="OperationCanceledException"/> when the player cancels.</summary>
    void ReportProgress(string file, long done, long total);

    void CloseProgress();
}

/// <param name="Owned">Installed by Arcane Sync.</param>
public sealed record FileState(string Hash, bool Owned);

public sealed class SyncState
{
    public Dictionary<string, string> Servers { get; init; } = new();
    public Dictionary<string, FileState> Files { get; init; } = new();
}

public sealed class Syncer : IDisposable
{
    private const string PatchersPrefix = "BepInEx/patchers/";
    private const string OwnDll = PatchersPrefix + "ArcaneSync.Patcher.dll";

    /// <summary>Where removed mods go, below the game folder.</summary>
    public const string RemovedFolder = "BepInEx/ArcaneSync/removed";

    private readonly string _root;
    private readonly Uri _server;
    private readonly ISyncUi _ui;
    private readonly Action<string> _log;
    private readonly string _dataDir;
    private readonly string _statePath;
    private readonly string _stagingDir;
    private readonly HttpClient _http;
    private string? _trustedCertificate;
    private string? _seenCertificate;
    private string? _serverId;
    private Regex[] _keep = [];

    public Syncer(string gameRoot, Uri server, ISyncUi ui, Action<string> log)
    {
        if (server.Scheme != Uri.UriSchemeHttps) throw new ArgumentException($"The server address must use https: {server}");
        _root = gameRoot;
        _server = server;
        _ui = ui;
        _log = log;
        _dataDir = Path.Combine(gameRoot, "BepInEx", "ArcaneSync");
        _statePath = Path.Combine(_dataDir, "state.json");
        _stagingDir = Path.Combine(_dataDir, "staging");

        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        // SPT certificates are self-signed, so trust the first one seen and notice when it changes.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            if (certificate is null) return false;
            _seenCertificate = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
            _trustedCertificate ??= _seenCertificate;
            return _seenCertificate == _trustedCertificate;
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = server,
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 16 * 1024 * 1024,
        };
    }

    public void Dispose() => _http.Dispose();

    /// <summary>How many of the server's mods can be updated; 0 if that cannot be found out.</summary>
    public int GetUpdateCount()
    {
        try
        {
            _trustedCertificate = LoadState().Servers.GetValueOrDefault(_server.Authority);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var json = Wait(_http.GetByteArrayAsync("/arcanesync/updates", timeout.Token));
            return Math.Max(0, JsonSerializer.Deserialize<UpdateCount>(json, JsonSerializerOptions.Web)?.Count ?? 0);
        }
        catch (Exception ex)
        {
            // An older server, or a problem that the sync reports by itself.
            _log($"The server's mod updates are not known: {ex.Message}");
            return 0;
        }
    }

    private sealed record UpdateCount(int Count);

    /// <summary>Throws if the sync fails; the installed mods are then unchanged.</summary>
    public SyncResult Run()
    {
        CleanUp();
        var state = LoadState();
        // GetUpdateCount may already have seen the certificate, and its connection is reused.
        _trustedCertificate = state.Servers.GetValueOrDefault(_server.Authority) ?? _trustedCertificate;

        Dictionary<string, FileEntry> remote;
        try
        {
            remote = FetchManifest();
        }
        catch (HttpRequestException) when (_seenCertificate is not null && _seenCertificate != _trustedCertificate)
        {
            if (!_ui.ConfirmCertificateChange(_server.Authority))
            {
                _log("The server certificate changed and was not accepted: sync skipped.");
                return SyncResult.Skipped;
            }
            _trustedCertificate = _seenCertificate;
            remote = FetchManifest();
        }

        var newState = new SyncState { Servers = new(state.Servers) { [_server.Authority] = _trustedCertificate! } };
        var plan = BuildPlan(remote, state.Files, newState.Files);
        if (!plan.Downloads.Any() && plan.Removed.Count == 0)
        {
            SaveState(newState);
            return SyncResult.UpToDate;
        }

        if (!_ui.ConfirmUpdate(plan))
        {
            SaveState(new SyncState { Servers = newState.Servers, Files = state.Files });
            return SyncResult.Skipped;
        }

        try
        {
            Download(plan, remote);
            foreach (var path in plan.Downloads) newState.Files[path] = new FileState(remote[path].Hash, Owned: true);
            Apply(plan, newState);
        }
        finally
        {
            _ui.CloseProgress();
            CleanUp();
        }
        RemoveEmptyDirectories(plan.Removed);

        var restart = plan.Downloads.Concat(plan.Removed).Any(path => path.StartsWith(PatchersPrefix, StringComparison.OrdinalIgnoreCase));
        return restart ? SyncResult.RestartRequired : SyncResult.Updated;
    }

    // Blocks instead of awaiting: the shell progress dialog must always be used from the same thread.
    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private string FullPath(string path) => Path.GetFullPath(Path.Combine(_root, path));

    private Dictionary<string, FileEntry> FetchManifest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var json = Wait(_http.GetByteArrayAsync("/arcanesync/manifest", timeout.Token));
        var manifest = JsonSerializer.Deserialize<Manifest>(json, JsonSerializerOptions.Web);
        if (manifest?.Files is not { } files) throw new InvalidDataException("The server sent an invalid file list.");
        _serverId = manifest.ServerId;
        _keep = (manifest.Keep ?? []).Select(SyncRules.ExcludePattern).ToArray();

        var result = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, entry) in files)
        {
            if (!SyncRules.IsSyncable(path) || entry is not { Hash.Length: 64, Size: >= 0 } || SyncRules.CrossesLink(_root, path))
                _log($"Ignored a file the server may not install here: {path}");
            else if (!result.TryAdd(path, entry))
                _log($"Ignored a file whose name differs only by case: {path}");
        }
        return result;
    }

    private SyncPlan BuildPlan(
        Dictionary<string, FileEntry> remote, Dictionary<string, FileState> known, Dictionary<string, FileState> newKnown)
    {
        var plan = new SyncPlan([], [], [], 0);
        foreach (var (path, entry) in remote)
        {
            var before = known.GetValueOrDefault(path);
            var localHash = Hash(FullPath(path));
            if (localHash is null)
            {
                plan.Added.Add(path);
            }
            else if (SameHash(localHash, entry.Hash) || (SameHash(before?.Hash, entry.Hash) && !IsDll(path)))
            {
                // Identical, or edited here while the server's copy did not change: keep the local file.
                newKnown[path] = new FileState(entry.Hash, before?.Owned ?? false);
            }
            else
            {
                plan.Updated.Add(path);
            }
        }

        foreach (var (path, file) in known)
        {
            if (remote.ContainsKey(path) || !file.Owned || IsKept(path) || SyncRules.CrossesLink(_root, path)) continue;
            var localHash = Hash(FullPath(path));
            if (localHash is not null && (SameHash(localHash, file.Hash) || IsDll(path))) plan.Removed.Add(path);
        }
        plan.Removed.AddRange(FindExtraMods(remote).Except(plan.Removed, StringComparer.OrdinalIgnoreCase));
        plan.Removed.RemoveAll(path => path.Equals(OwnDll, StringComparison.OrdinalIgnoreCase)); // Or the player could never sync again.
        if (remote.Count == 0 && plan.Removed.Count > 0)
            throw new InvalidDataException("The server lists no mods at all: nothing was removed.");
        return plan with { DownloadSize = plan.Downloads.Sum(path => remote[path].Size) };
    }

    /// <summary>Excluded on a server that lets players keep such files.</summary>
    private bool IsKept(string path) => _keep.Any(pattern => pattern.IsMatch(path));

    /// <summary>
    /// Mods the server does not have, whoever installed them. Other files next to the server's mods stay:
    /// they are settings and caches that the mods wrote here.
    /// </summary>
    private IEnumerable<string> FindExtraMods(Dictionary<string, FileEntry> remote)
    {
        // Where the server runs from this same folder, a mod it excludes is missing from the list but must stay.
        if (IsServerFolder()) return [];

        // Third segment: the mod's folder, or the file itself when it has none.
        static string Mod(string path) => string.Join('/', path.Split('/').Take(3));
        var extra = SyncRules.EnumerateFiles(_root).Where(path => SyncRules.IsSyncable(path) && !remote.ContainsKey(path) && !IsKept(path)).ToList();
        var extraMods = extra.Where(IsDll).Select(Mod).ToHashSet(StringComparer.OrdinalIgnoreCase);
        extraMods.ExceptWith(remote.Keys.Select(Mod));
        return extra.Where(path => IsDll(path) || extraMods.Contains(Mod(path)));
    }

    private bool IsServerFolder()
    {
        // Servers before 1.1.1 send no ID.
        if (_serverId is null) return File.Exists(FullPath("SPT_Runtime/user/mods/ArcaneSync/ArcaneSync.Server.dll"));
        var file = FullPath(SyncRules.ServerIdFile);
        return File.Exists(file) && File.ReadAllText(file) == _serverId;
    }

    private static bool IsDll(string path) => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private static bool SameHash(string? a, string? b) => a is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static string? Hash(string file)
    {
        if (!File.Exists(file)) return null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private string StagedPath(int index) => Path.Combine(_stagingDir, index.ToString());

    private void Download(SyncPlan plan, Dictionary<string, FileEntry> remote)
    {
        Directory.CreateDirectory(_stagingDir);
        long done = 0;
        var buffer = new byte[81920];
        foreach (var (index, path) in plan.Downloads.Index())
        {
            _ui.ReportProgress(path, done, plan.DownloadSize);
            var expected = remote[path];
            // Restarted at every block, so it limits stalls and not slow connections.
            using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = Wait(_http.GetAsync("/arcanesync/file?path=" + Uri.EscapeDataString(path), HttpCompletionOption.ResponseHeadersRead, stall.Token));
            response.EnsureSuccessStatusCode();
            using var source = Wait(response.Content.ReadAsStreamAsync(stall.Token));
            using var target = File.Create(StagedPath(index));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            int read;
            while ((read = Wait(source.ReadAsync(buffer, stall.Token).AsTask())) > 0)
            {
                size += read;
                if (size > expected.Size) break;
                hash.AppendData(buffer, 0, read);
                target.Write(buffer, 0, read);
                done += read;
                _ui.ReportProgress(path, done, plan.DownloadSize);
                stall.CancelAfter(TimeSpan.FromSeconds(30));
            }
            if (size != expected.Size || !SameHash(Convert.ToHexString(hash.GetHashAndReset()), expected.Hash))
                throw new InvalidDataException($"The downloaded file does not match the server's list: {path}");
        }
    }

    private void Apply(SyncPlan plan, SyncState newState)
    {
        var undo = new Stack<Action>();
        try
        {
            foreach (var (index, path) in plan.Downloads.Index())
            {
                var target = FullPath(path);
                MoveAside(target, undo);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(StagedPath(index), target);
                undo.Push(() => File.Delete(target));
            }
            foreach (var path in plan.Removed)
            {
                var (target, backup) = (FullPath(path), FullPath($"{RemovedFolder}/{path}"));
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Move(target, backup, overwrite: true);
                undo.Push(() => File.Move(backup, target));
            }
            SaveState(newState);
        }
        catch
        {
            foreach (var action in undo)
            {
                try { action(); }
                catch (Exception ex) { _log($"Could not restore a file: {ex.Message}"); }
            }
            throw;
        }
    }

    // Loaded patcher DLLs cannot be overwritten or deleted, but Windows lets them be renamed.
    private static void MoveAside(string target, Stack<Action> undo)
    {
        if (!File.Exists(target)) return;
        var old = target + SyncRules.OldSuffix;
        File.Move(target, old, overwrite: true);
        undo.Push(() => File.Move(old, target));
    }

    private void CleanUp()
    {
        foreach (var path in SyncRules.EnumerateFiles(_root, "*" + SyncRules.OldSuffix).ToList())
            TryIo(() => File.Delete(FullPath(path)));
        if (Directory.Exists(_stagingDir)) TryIo(() => Directory.Delete(_stagingDir, recursive: true));
    }

    private void RemoveEmptyDirectories(List<string> removed)
    {
        foreach (var path in removed)
        {
            var directory = Path.GetDirectoryName(path)!.Replace('\\', '/');
            while (!SyncRules.Roots.Contains(directory, StringComparer.OrdinalIgnoreCase)
                   && Directory.Exists(FullPath(directory))
                   && !Directory.EnumerateFileSystemEntries(FullPath(directory)).Any())
            {
                if (!TryIo(() => Directory.Delete(FullPath(directory)))) break;
                directory = Path.GetDirectoryName(directory)!.Replace('\\', '/');
            }
        }
    }

    private static bool TryIo(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // Still in use: the next start tries again.
        }
    }

    private SyncState LoadState()
    {
        if (!File.Exists(_statePath)) return new SyncState();
        SyncState? loaded;
        try
        {
            loaded = JsonSerializer.Deserialize<SyncState>(File.ReadAllBytes(_statePath));
        }
        catch (JsonException ex)
        {
            _log($"state.json is damaged, starting over: {ex.Message}");
            return new SyncState();
        }
        var files = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, file) in loaded?.Files ?? [])
        {
            if (file is not null && SyncRules.IsSyncable(path)) files[path] = file;
        }
        return new SyncState { Servers = loaded?.Servers ?? new(), Files = files };
    }

    private void SaveState(SyncState state)
    {
        Directory.CreateDirectory(_dataDir);
        var temporary = _statePath + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(state));
        File.Move(temporary, _statePath, overwrite: true);
    }
}
