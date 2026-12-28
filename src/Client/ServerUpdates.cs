using System.Net;

namespace ArcaneSync;

public static class ServerUpdates
{
    /// <summary>
    /// Only decides who sees the notice, the server checks who may update:
    /// whoever runs the server on this PC, or created the empty file BepInEx/ArcaneSync/admin.
    /// </summary>
    public static bool IsManager(Uri server, string gameRoot, IEnumerable<IPAddress> ownAddresses) =>
        server.IsLoopback
        || (IPAddress.TryParse(server.DnsSafeHost, out var address) && ownAddresses.Contains(address))
        || File.Exists(Path.Combine(gameRoot, "BepInEx", "ArcaneSync", "admin"));

    public static Uri PageUrl(Uri server) => new(server, "/arcanesync/mods");
}
