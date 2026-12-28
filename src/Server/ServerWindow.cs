using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ArcaneSync.Server;

/// <summary>What the server shows on its own PC.</summary>
public static class ServerWindow
{
    private const uint YesNo = 0x4, Information = 0x40, Foreground = 0x10000, Topmost = 0x40000;
    private const int YesAnswer = 6;

    private static readonly bool Italian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";

    public static string T(string italian, string english) => Italian ? italian : english;

    /// <summary>Asks and opens the page. Waits for the answer, so call it from a background thread.</summary>
    public static void OfferUpdates(int count, string? spt, string address)
    {
        // Nobody can answer on a service or on Linux.
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return;
        var text = "";
        if (spt is not null) text += T($"È uscito SPT {spt}.\n", $"SPT {spt} is available.\n");
        if (count > 0) text += T($"{(count == 1 ? "C'è 1 mod" : $"Ci sono {count} mod")} da aggiornare sul server.\n", $"{(count == 1 ? "1 mod" : $"{count} mods")} on the server can be updated.\n");
        text += T("\nAprire la pagina degli aggiornamenti nel browser?", "\nOpen the updates page in the browser?");
        if (MessageBox(0, text, "Arcane Sync", YesNo | Information | Foreground | Topmost) == YesAnswer)
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose();
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string text, string caption, uint type);
}
