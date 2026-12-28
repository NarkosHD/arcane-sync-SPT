using System.Security.Cryptography;
using System.Text.Json;

namespace ArcaneSync.Server;

/// <param name="Kept">Edited files that stay as they are.</param>
/// <param name="SavedBeside">Edited files that also changed in the package: the new one is saved as ".nosync".</param>
public sealed record InstallPlan(List<string> Write, List<string> Remove, List<string> Kept, List<string> SavedBeside, bool TouchesServer);

public sealed class ModInstaller(string gameRoot, Action<string> log)
{
    public const string DataFolder = "SPT_Runtime/user/ArcaneSync";
    public const string ServerMods = "SPT_Runtime/user/mods";
    private const string BesideSuffix = ".nosync"; // Never sent to players, see SyncRules.
    private static readonly string[] Allowed = [.. SyncRules.Roots, "BepInEx/config", ServerMods];

    /// <param name="Replaced">Files that move to the backup.</param>
    /// <param name="Added">Files that did not exist before.</param>
    private sealed record Journal(string Backup, List<string> Replaced, List<string> Added);

    private string JournalPath => Full(DataFolder + "/pending.json");

    public bool HasUnfinishedUpdate => File.Exists(JournalPath);

    /// <summary>Decides what happens to each file, without changing anything.</summary>
    /// <param name="otherDlls">DLLs that declare other mods: a package may bundle an older copy, or stop bundling it.</param>
    public InstallPlan Plan(InstalledMod mod, Package newer, Package? older, IEnumerable<string> otherDlls)
    {
        if (mod.Guid.Contains('/') || !SyncRules.IsSafePath(mod.Guid)) throw new PackageException($"The mod's GUID is not valid: {mod.Guid}");
        var newFiles = ModFiles(newer);
        var oldFiles = older is null ? [] : ModFiles(older);
        if (newFiles.Count == 0) throw new PackageException("The package contains no mod files.");
        if (mod.Dlls.FirstOrDefault(dll => !newFiles.ContainsKey(dll) && !oldFiles.ContainsKey(dll)) is { } moved)
            throw new PackageException($"The mod is not in the folder its package uses, so updating it would install it twice: {moved}");

        var others = otherDlls.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = new InstallPlan([], [], [], [], false);
        foreach (var (path, source) in newFiles)
        {
            var installed = Hash(Full(path));
            var oldHash = oldFiles.TryGetValue(path, out var oldSource) ? Hash(oldSource) : null;
            var newHash = Hash(source);
            if (installed == newHash) continue;
            if (older is not null && installed != oldHash && others.Contains(path)) plan.Kept.Add(path);
            else if (installed is null || IsDll(path) || installed == oldHash) plan.Write.Add(path);
            else if (oldHash == newHash) plan.Kept.Add(path);
            else plan.SavedBeside.Add(path);
        }
        foreach (var (path, oldSource) in oldFiles)
        {
            if (newFiles.ContainsKey(path) || Hash(Full(path)) is not { } installed) continue;
            // A DLL left behind would load next to its replacement.
            (!others.Contains(path) && (IsDll(path) || installed == Hash(oldSource)) ? plan.Remove : plan.Kept).Add(path);
        }
        return plan with { TouchesServer = plan.Write.Concat(plan.Remove).Any(path => IsUnder(path, ServerMods)) };
    }

    /// <summary>Throws if it fails; the mod is then as before. Uses up the files of the package.</summary>
    public void Apply(InstalledMod mod, InstallPlan plan, Package newer)
    {
        if (HasUnfinishedUpdate) throw new IOException("An earlier update could not be undone completely: restart the server first.");
        var sources = ModFiles(newer);
        var writes = plan.Write.Select(path => (Target: path, Source: sources[path]))
            .Concat(plan.SavedBeside.Select(path => (Target: path + BesideSuffix, Source: sources[path])))
            .ToList();
        var touched = writes.Select(write => write.Target).Concat(plan.Remove).ToList();
        var backups = $"{DataFolder}/backup/{mod.Guid}";
        var journal = new Journal(
            $"{backups}/{DateTime.UtcNow:yyyyMMddHHmmssfff}",
            touched.Where(path => File.Exists(Full(path))).ToList(),
            touched.Where(path => !File.Exists(Full(path))).ToList());

        Directory.CreateDirectory(Full(journal.Backup));
        File.WriteAllBytes(JournalPath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(journal));
        File.Move(JournalPath + ".tmp", JournalPath, overwrite: true);
        try
        {
            // Loaded DLLs cannot be overwritten or deleted, but Windows lets them be moved.
            // One file at a time, so an interruption leaves as little as possible missing.
            foreach (var (target, source) in writes)
            {
                if (File.Exists(Full(target))) Move(Full(target), Full($"{journal.Backup}/{target}"));
                Move(source, Full(target));
            }
            foreach (var path in plan.Remove) Move(Full(path), Full($"{journal.Backup}/{path}"));
            File.Delete(JournalPath);
        }
        catch
        {
            Recover();
            throw;
        }

        // The update is complete: nothing below may make it look failed.
        foreach (var path in plan.Remove) TryDelete(() => RemoveEmptyDirectories(path));
        foreach (var old in Directory.GetDirectories(Full(backups)).Where(directory => directory != Full(journal.Backup)))
            TryDelete(() => Directory.Delete(old, recursive: true));
    }

    private static void TryDelete(Action delete)
    {
        try { delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Still in use: the next update tries again.
    }

    /// <summary>Undoes an update that was interrupted, for example because the server was closed.</summary>
    /// <returns>True if server mods changed: at start, SPT has already loaded the files that were there before.</returns>
    public bool Recover()
    {
        if (!HasUnfinishedUpdate) return false;
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(JournalPath))!;
        var failed = false;
        void Try(string path, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = true;
                log($"Could not restore {path}, its backup is in {journal.Backup}: {ex.Message}");
            }
        }
        // Moved, not deleted: SPT may have loaded them. The next update deletes them with the old backups.
        var undone = $"{journal.Backup}-undone-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        void MoveAway(string path)
        {
            if (File.Exists(Full(path))) Move(Full(path), Full($"{undone}/{path}"));
        }
        foreach (var path in journal.Added) Try(path, () => MoveAway(path));
        foreach (var path in journal.Replaced)
        {
            var backup = Full($"{journal.Backup}/{path}");
            if (File.Exists(backup)) Try(path, () => { MoveAway(path); Move(backup, Full(path)); });
        }
        if (Directory.Exists(Full(undone))) TryDelete(() => Directory.Delete(Full(undone), recursive: true));
        var touchedServer = journal.Added.Concat(journal.Replaced).Any(path => IsUnder(path, ServerMods));
        if (failed) return touchedServer;
        File.Delete(JournalPath);
        log("An update that did not finish was undone.");
        return touchedServer;
    }

    private string Full(string path) => Path.GetFullPath(Path.Combine(gameRoot, path));

    private Dictionary<string, string> ModFiles(Package package)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in package.Files)
        {
            if (IsDocument(path)) continue;
            if (!Allowed.Any(root => IsUnder(path, root)) || !SyncRules.IsSafePath(path) || SyncRules.IsBaseFile(path))
                throw new PackageException($"The package also changes files outside the mod folders: {path}");
            if (SyncRules.CrossesLink(gameRoot, path)) throw new PackageException($"The mod's folder is a link: {path}");
            files[path] = Path.Combine(package.Directory, path);
        }
        return files;
    }

    private static bool IsDocument(string path) =>
        !path.Contains('/') && (Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" || Path.GetFileNameWithoutExtension(path).Equals("LICENSE", StringComparison.OrdinalIgnoreCase));

    private static bool IsUnder(string path, string root) => path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsDll(string path) => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private static string? Hash(string file)
    {
        if (!File.Exists(file)) return null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);
    }

    private void RemoveEmptyDirectories(string path)
    {
        for (var directory = Path.GetDirectoryName(path)!.Replace('\\', '/');
             Allowed.Any(root => IsUnder(directory, root)) && Directory.Exists(Full(directory)) && !Directory.EnumerateFileSystemEntries(Full(directory)).Any();
             directory = Path.GetDirectoryName(directory)!.Replace('\\', '/'))
            Directory.Delete(Full(directory));
    }
}
