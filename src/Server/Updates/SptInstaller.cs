using System.ComponentModel;
using System.Diagnostics;
using System.IO.Hashing;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArcaneSync.Server;

/// <summary>Replaces SPT's own files, as its guide says to do by hand between patches of one series.</summary>
public sealed class SptInstaller(string gameRoot, Action<string> log)
{
    public const string Staging = ModInstaller.DataFolder + "/spt/new";
    public const string Backup = ModInstaller.DataFolder + "/spt/backup";
    private const string ErrorFile = ModInstaller.DataFolder + "/spt/error.txt";
    private const string User = "SPT_Runtime/user/";
    private const string Data = "SPT_Runtime/SPT_Data/";
    private const string Address = Data + "configs/http.json";
    private const string Runtime = "SPT_Runtime/SPT.Server.runtimeconfig.json";
    private static readonly string[] Required = ["SPT_Runtime/SPT.Server.exe", Data + "checks.dat", Address, Runtime];
    private static readonly string[] Game = ["EscapeFromTarkov", "GameAssembly", "UnityPlayer"];

    /// <summary>Why the last update was undone, or null.</summary>
    public string? LastError => File.Exists(Full(ErrorFile)) ? File.ReadAllText(Full(ErrorFile)) : null;

    /// <summary>Everything that can be done while the server runs. The result goes to <see cref="Swap"/>.</summary>
    public async Task<Package> PrepareAsync(PackageFetcher fetcher, SptRelease release, CancellationToken ct)
    {
        CheckClosed();
        // The package, its contents at about twice the size, and some room for the server.
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(gameRoot))!).AvailableFreeSpace < release.Size * 4)
            throw new PackageException($"Not enough free space: {release.Size * 4 / 1073741824.0:0.0} GB are needed.");
        DeleteFolder(Staging);
        try
        {
            var package = await fetcher.FetchAsync(release.Link!, release.Size, Directory.CreateDirectory(Full(Staging)).FullName, ct, release.Sha256);
            Validate(package);
            KeepAddress(package);
            return package;
        }
        catch
        {
            DeleteFolder(Staging);
            throw;
        }
    }

    public void CheckClosed()
    {
        var root = Path.GetFullPath(gameRoot).TrimEnd('\\') + "\\";
        foreach (var process in Process.GetProcessesByName("EscapeFromTarkov").Concat(Process.GetProcessesByName("SPT.Launcher")))
        {
            using (process)
            {
                string? path = null;
                try { path = process.MainModule?.FileName; }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { } // Ended meanwhile, or another user's.
                if (path?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true)
                    throw new PackageException($"Close the game and the launcher first: {Path.GetFileName(path)} is running.");
            }
        }
    }

    public void Validate(Package package)
    {
        if (Required.FirstOrDefault(file => !package.Files.Contains(file, StringComparer.OrdinalIgnoreCase)) is { } missing)
            throw new PackageException($"This is not a complete SPT package: {missing} is missing.");
        if (package.Files.FirstOrDefault(file => Game.Any(name => file.StartsWith(name, StringComparison.OrdinalIgnoreCase))) is { } game)
            throw new PackageException($"The package would replace the game itself: {game}");

        // <dotnet>/shared/Microsoft.NETCore.App/<version>/System.Private.CoreLib.dll
        var shared = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", ".."));
        var options = JsonNode.Parse(File.ReadAllText(Path.Combine(package.Directory, Runtime)))!["runtimeOptions"]!;
        foreach (var framework in options["frameworks"]?.AsArray() ?? [options["framework"]!.DeepClone()])
        {
            var (name, version) = ((string)framework!["name"]!, Version.Parse((string)framework["version"]!));
            var folder = Path.Combine(shared, name);
            var installed = Directory.Exists(folder) ? Directory.GetDirectories(folder).Select(directory => Version.TryParse(Path.GetFileName(directory), out var found) ? found : null) : [];
            if (!installed.Any(found => found?.Major == version.Major && found >= version))
                throw new PackageException($"The new SPT needs {name} {version}, which is not installed.");
        }
    }

    /// <summary>Configs that differ from the ones SPT came with. They go back to the original, except the server address.</summary>
    public List<string> EditedConfigs()
    {
        var checks = Full(Data + "checks.dat");
        if (!File.Exists(checks)) return [];
        using var entries = JsonDocument.Parse(Convert.FromBase64String(File.ReadAllText(checks)));
        return entries.RootElement.EnumerateArray()
            .Select(entry => (Path: Data + entry.GetProperty("Path").GetString(), Hash: entry.GetProperty("Hash").GetString()))
            .Where(entry => entry.Path.StartsWith(Data + "configs/", StringComparison.OrdinalIgnoreCase) && entry.Path != Address && File.Exists(Full(entry.Path)))
            .Where(entry => Convert.ToHexString(XxHash3.Hash(File.ReadAllBytes(Full(entry.Path)))) != entry.Hash)
            .Select(entry => entry.Path)
            .ToList();
    }

    /// <summary>Moves the values of http.json into the new file: without its address, a remote server could not be reached any more.</summary>
    public void KeepAddress(Package package)
    {
        if (!File.Exists(Full(Address))) return;
        var file = Path.Combine(package.Directory, Address);
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        if (JsonNode.Parse(File.ReadAllText(Full(Address)), documentOptions: options) is not JsonObject installed
            || JsonNode.Parse(File.ReadAllText(file), documentOptions: options) is not JsonObject updated) return;
        Merge(installed, updated);
        File.WriteAllText(file, updated.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void Merge(JsonObject from, JsonObject to)
    {
        foreach (var (key, value) in from)
        {
            if (!to.ContainsKey(key)) continue;
            if (value is JsonObject inner && to[key] is JsonObject target) Merge(inner, target);
            else to[key] = value?.DeepClone();
        }
    }

    /// <summary>To call when the server has stopped. Throws if it fails; SPT is then as before.</summary>
    public void Swap(Package package)
    {
        File.Delete(Full(ErrorFile));
        DeleteFolder(Backup);
        var backup = Directory.CreateDirectory(Full(Backup)).FullName;
        // For when SPT does not start any more, and this mod with it. From spt/backup up to the game folder.
        File.WriteAllText(Path.Combine(backup, "restore.cmd"), """
            @echo off
            echo This puts back the SPT files replaced by the last update. Close the game, the launcher and the server first.
            pause
            robocopy "%~dp0files" "%~dp0..\..\..\..\.." /E /IS /IT /R:2 /W:1 /NFL /NDL /NJH
            pause
            """.ReplaceLineEndings("\r\n"));
        CopyProfiles(Path.Combine(backup, "profiles"));

        var undo = new Stack<Action>();
        var current = "";
        try
        {
            foreach (var path in package.Files.Where(path => !path.StartsWith(User, StringComparison.OrdinalIgnoreCase)))
            {
                current = path;
                var target = Full(path);
                // Files in use cannot be overwritten, but Windows lets them be moved.
                if (File.Exists(target))
                {
                    var old = Path.Combine(backup, "files", path);
                    Move(target, old);
                    undo.Push(() => Move(old, target));
                }
                Move(Path.Combine(package.Directory, path), target);
                undo.Push(() => File.Delete(target));
            }
        }
        catch (Exception reason)
        {
            foreach (var action in undo)
            {
                try { action(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"A file could not be put back, run {Backup}/restore.cmd: {ex.Message}"); }
            }
            throw new IOException($"{current}: {reason.Message}", reason);
        }
        finally
        {
            try { DeleteFolder(Staging); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"Temporary files could not be deleted: {ex.Message}"); }
        }
    }

    /// <summary>Kept in a file, because the server that shows it is the next one.</summary>
    public void SaveError(string message)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(ErrorFile))!);
        File.WriteAllText(Full(ErrorFile), message);
    }

    private void CopyProfiles(string target)
    {
        var profiles = Full(User + "profiles");
        if (!Directory.Exists(profiles)) return;
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(profiles, "*.json")) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
    }

    private string Full(string path) => Path.GetFullPath(Path.Combine(gameRoot, path));

    private void DeleteFolder(string path)
    {
        if (Directory.Exists(Full(path))) Directory.Delete(Full(path), recursive: true);
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);
    }
}
