using System.Text.RegularExpressions;

namespace ArcaneSync;

public sealed record FileEntry(string Hash, long Size);

/// <param name="ServerId">Content of <see cref="SyncRules.ServerIdFile"/>, so a client can tell that it is the server's own folder.</param>
/// <param name="Keep">Exclude entries whose files players keep. Null when they lose them, or from an older server.</param>
public sealed record Manifest(Dictionary<string, FileEntry> Files, string? ServerId = null, string[]? Keep = null);

/// <summary>Which files may be synced. The client applies it to everything the server sends.</summary>
public static partial class SyncRules
{
    public const string OldSuffix = ".arcanesync-old";
    public const string ServerIdFile = "SPT_Runtime/user/ArcaneSync/server-id";
    public static readonly string[] Roots = ["BepInEx/plugins", "BepInEx/patchers"];

    // Part of SPT itself, or only meant for a Fika headless install.
    private static readonly string[] BaseFiles =
    [
        "BepInEx/plugins/sptushonka",
        "BepInEx/patchers/sptushonka-prepatch.dll",
        "BepInEx/plugins/Fika/Fika.Headless.dll",
    ];

    private static readonly string[] SkippedSuffixes = [OldSuffix, ".log", ".nosync"];

    [GeneratedRegex(@"^(con|prn|aux|nul|conin\$|conout\$|com[0-9¹²³]|lpt[0-9¹²³])\s*(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedName();

    public static bool IsSyncable(string path) =>
        Roots.Any(root => path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
        && IsSafePath(path)
        && !IsBaseFile(path)
        && !SkippedSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    public static bool IsSafePath(string path) => path.Split('/').All(IsSafeSegment);

    public static bool IsBaseFile(string path) => BaseFiles.Any(entry => IsAtOrUnder(path, entry));

    private static bool IsSafeSegment(string segment) =>
        segment.Length > 0
        && segment[^1] is not ('.' or ' ')
        && !segment.Any(c => c < ' ' || "\\:*?\"<>|".Contains(c))
        && !ReservedName().IsMatch(segment);

    private static bool IsAtOrUnder(string path, string entry) =>
        path.StartsWith(entry, StringComparison.OrdinalIgnoreCase)
        && (path.Length == entry.Length || path[entry.Length] == '/');

    /// <summary>True if a folder or file below plugins/patchers is a link that could lead outside the game folder.</summary>
    public static bool CrossesLink(string gameRoot, string path)
    {
        var segments = path.Split('/');
        for (var count = 3; count <= segments.Length; count++)
        {
            var info = new FileInfo(Path.Combine(gameRoot, Path.Combine(segments[..count])));
            // Attributes is -1 when nothing exists there.
            if ((int)info.Attributes != -1 && info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        }
        return false;
    }

    public static IEnumerable<string> EnumerateFiles(string gameRoot, string pattern = "*")
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return Roots
            .Select(root => Path.Combine(gameRoot, root))
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, pattern, options))
            .Select(file => Path.GetRelativePath(gameRoot, file).Replace('\\', '/'));
    }

    /// <summary>"*" stays inside one folder, "**" crosses folders; an entry also covers everything below it.</summary>
    public static Regex ExcludePattern(string entry)
    {
        var pattern = Regex.Escape(entry.Replace('\\', '/').Trim('/'))
            .Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*");
        return new Regex($"^{pattern}(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
