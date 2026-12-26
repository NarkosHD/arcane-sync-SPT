using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Preloader.Core.Patching;

[assembly: SupportedOSPlatform("windows")]

namespace ArcaneSync;

/// <summary>Runs before BepInEx looks for plugins, so synced plugins load in this same start.</summary>
[PatcherPluginInfo("com.narkoshd.arcanesync.patcher", "Arcane Sync", "1.0.0")]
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
            using var syncer = new Syncer(Paths.GameRootPath, new Uri(match.Groups[1].Value), ui, message => Log.LogWarning(message));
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
