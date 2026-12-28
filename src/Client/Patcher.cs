using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Preloader.Core.Patching;

[assembly: SupportedOSPlatform("windows")]

namespace ArcaneSync;

/// <summary>Runs before BepInEx looks for plugins, so synced plugins load in this same start.</summary>
[PatcherPluginInfo("com.narkoshd.arcanesync", "NarkosHD-ArcaneSync", "1.1.1")]
public sealed partial class Patcher : BasePatcher
{
    [GeneratedRegex("""BackendUrl\\?['"]\s*:\s*\\?['"]([^'"\\]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex BackendUrl();

    public override void Initialize()
    {
        // The shell progress dialog needs a single-threaded apartment.
        var thread = new Thread(Run);
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private void Run()
    {
        try
        {
            var match = BackendUrl().Match(Environment.CommandLine);
            if (!match.Success)
            {
                Log.LogWarning("No server address on the command line: sync skipped.");
                return;
            }

            ISyncUi ui = IsHeadless() ? new HeadlessUi() : new WindowsUi();
            var server = new Uri(match.Groups[1].Value);
            using var syncer = new Syncer(Paths.GameRootPath, server, ui, message => Log.LogWarning(message));
            if (ui is WindowsUi windows && ServerUpdates.IsManager(server, Paths.GameRootPath, OwnAddresses())
                && syncer.GetUpdateCount() is > 0 and var count && windows.ConfirmOpenUpdates(count) && OpenUpdatesPage(server))
            {
                Process.GetCurrentProcess().Kill();
            }

            var result = syncer.Run();
            Log.LogInfo($"Sync result: {result}");

            if (result == SyncResult.RestartRequired)
            {
                (ui as WindowsUi)?.TellRestart();
                Process.GetCurrentProcess().Kill();
            }
        }
        catch (OperationCanceledException)
        {
            Log.LogWarning("Sync cancelled or timed out: mods unchanged.");
        }
        catch (Exception ex)
        {
            Log.LogError($"Sync failed, mods unchanged: {ex}");
        }
    }

    private static List<IPAddress> OwnAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().SelectMany(network => network.GetIPProperties().UnicastAddresses).Select(address => address.Address).ToList();
        }
        catch (NetworkInformationException)
        {
            return []; // Only the notice about updates is lost, the sync must still run.
        }
    }

    private bool OpenUpdatesPage(Uri server)
    {
        try
        {
            Process.Start(new ProcessStartInfo(ServerUpdates.PageUrl(server).AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception ex)
        {
            Log.LogError($"The browser could not be opened, go to {ServerUpdates.PageUrl(server)}: {ex.Message}");
            return false;
        }
    }

    // Nobody can answer a window on a Fika headless client.
    private static bool IsHeadless() =>
        Environment.GetCommandLineArgs().Any(arg => arg.ToLowerInvariant() is "-batchmode" or "-nographics")
        || File.Exists(Path.Combine(Paths.GameRootPath, "BepInEx/plugins/Fika/Fika.Headless.dll"));
}

public sealed class HeadlessUi : ISyncUi
{
    public bool ConfirmCertificateChange(string server) => false;
    public bool ConfirmUpdate(SyncPlan plan) => true;
    public void ReportProgress(string file, long done, long total) { }
    public void CloseProgress() { }
}
