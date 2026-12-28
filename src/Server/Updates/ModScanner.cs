using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Version = SemanticVersioning.Version;

namespace ArcaneSync.Server;

/// <param name="Dlls">Client DLLs that declare the mod, relative to the game folder.</param>
public sealed record InstalledMod(string Guid, string Name, string Version, bool HasServerPart, IReadOnlyList<string> Dlls);

public sealed record ScanResult(List<InstalledMod> Mods, List<string> Unreadable);

public static class ModScanner
{
    /// <summary>Reads the BepInEx attributes from the files, without loading or locking them.</summary>
    public static ScanResult ScanClient(string gameRoot)
    {
        var result = new ScanResult([], []);
        foreach (var path in SyncRules.EnumerateFiles(gameRoot, "*.dll").Where(path => !SyncRules.IsBaseFile(path)))
        {
            try
            {
                result.Mods.AddRange(ReadPlugins(gameRoot, path));
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                result.Unreadable.Add(Path.GetFileName(path));
            }
        }
        return result;
    }

    /// <summary>One entry per GUID. The lowest version counts, so a half-updated mod is offered again.</summary>
    public static List<InstalledMod> Merge(IEnumerable<InstalledMod> client, IEnumerable<InstalledMod> server) =>
        client.Concat(server)
            .GroupBy(mod => mod.Guid, StringComparer.OrdinalIgnoreCase)
            .Select(parts => parts.First() with
            {
                Version = parts.Select(part => part.Version).OrderBy(Parse, Comparer<Version?>.Create(CompareUnknownLast)).First(),
                HasServerPart = parts.Any(part => part.HasServerPart),
                Dlls = parts.SelectMany(part => part.Dlls).ToList(),
            })
            .ToList();

    private static Version? Parse(string text) => Version.TryParse(text, loose: true, out var version) ? version : null;

    private static int CompareUnknownLast(Version? a, Version? b) =>
        a is null || b is null ? (a is null).CompareTo(b is null) : a.CompareTo(b);

    private static List<InstalledMod> ReadPlugins(string gameRoot, string path)
    {
        using var stream = new FileStream(Path.Combine(gameRoot, path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var file = new PEReader(stream);
        var mods = new List<InstalledMod>();
        if (!file.HasMetadata) return mods;
        var reader = file.GetMetadataReader();
        foreach (var handle in reader.CustomAttributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (AttributeName(reader, attribute.Constructor) is not ("BepInPlugin" or "PatcherPluginInfoAttribute")) continue;
            var value = reader.GetBlobReader(attribute.Value);
            value.ReadUInt16(); // Prolog
            var (guid, name, version) = (value.ReadSerializedString(), value.ReadSerializedString(), value.ReadSerializedString());
            if (guid is not null && version is not null) mods.Add(new InstalledMod(guid, name ?? guid, version, false, [path]));
        }
        return mods;
    }

    private static string? AttributeName(MetadataReader reader, EntityHandle constructor)
    {
        var type = constructor.Kind == HandleKind.MemberReference
            ? reader.GetMemberReference((MemberReferenceHandle)constructor).Parent
            : reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();
        return type.Kind switch
        {
            HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)type).Name),
            HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)type).Name),
            _ => null, // Generic attribute
        };
    }
}
