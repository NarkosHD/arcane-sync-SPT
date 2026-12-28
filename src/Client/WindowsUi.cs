using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ArcaneSync;

public sealed partial class WindowsUi : ISyncUi
{
    private const uint YesNo = 0x4, Warning = 0x30, Information = 0x40, DefaultNo = 0x100, Foreground = 0x10000, Topmost = 0x40000;
    private const int YesAnswer = 6;
    private const int MaxLines = 15;

    private static readonly bool Italian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
    private IProgressDialog? _progress;

    private static string T(string italian, string english) => Italian ? italian : english;

    public bool ConfirmCertificateChange(string server) => Show(T(
        $"Il certificato del server {server} è cambiato dall'ultima volta.\n\nÈ normale se il server è stato reinstallato. Altrimenti qualcun altro potrebbe rispondere al suo posto e installare file sul tuo PC.\n\nTi fidi del nuovo certificato?",
        $"The certificate of server {server} has changed since last time.\n\nThis is normal if the server was reinstalled. Otherwise someone else could be answering in its place and install files on your PC.\n\nDo you trust the new certificate?"),
        YesNo | Warning | DefaultNo) == YesAnswer;

    public bool ConfirmUpdate(SyncPlan plan)
    {
        var text = new StringBuilder(T("Il server ha mod diverse dalle tue.\n", "The server has different mods from yours.\n"));
        Append(text, T("Nuovi file", "New files"), plan.Added);
        Append(text, T("Da aggiornare", "To update"), plan.Updated);
        Append(text, T("Da rimuovere, perché il server non le ha", "To remove, because the server does not have them"), plan.Removed);
        if (plan.Removed.Count > 0) text.Append(T($"Una copia resta in {Syncer.RemovedFolder}\n", $"A copy stays in {Syncer.RemovedFolder}\n"));
        text.Append(T(
            $"\nDownload: {plan.DownloadSize / 1048576.0:0.0} MB\n\nSì = aggiorna\nNo = salta e avvia il gioco",
            $"\nDownload: {plan.DownloadSize / 1048576.0:0.0} MB\n\nYes = update\nNo = skip and start the game"));
        return Show(text.ToString(), YesNo | Information) == YesAnswer;
    }

    public bool ConfirmOpenUpdates(int count) => Show(T(
        $"{(count == 1 ? "C'è 1 mod" : $"Ci sono {count} mod")} da aggiornare sul server.\n\nSì = chiudi il gioco e apri la pagina degli aggiornamenti\nNo = avvia il gioco",
        $"{(count == 1 ? "1 mod" : $"{count} mods")} on the server can be updated.\n\nYes = close the game and open the updates page\nNo = start the game"),
        YesNo | Information) == YesAnswer;

    public void TellRestart() => Show(T(
        "Mod aggiornate. Una di queste richiede un riavvio: il gioco ora si chiude, riavvialo dal launcher.",
        "Mods updated. One of them needs a restart: the game will now close, start it again from the launcher."), Information);

    private static void Append(StringBuilder text, string title, List<string> files)
    {
        if (files.Count == 0) return;
        // Third segment: the mod's folder, or the file itself when it has none.
        var mods = files.GroupBy(file => file.Split('/')[2], StringComparer.OrdinalIgnoreCase).OrderBy(mod => mod.Key).ToList();
        text.Append($"\n{title}:\n");
        foreach (var mod in mods.Take(MaxLines)) text.Append($"  • {mod.Key} ({mod.Count()} {(Italian || mod.Count() == 1 ? "file" : "files")})\n");
        if (mods.Count > MaxLines) text.Append(T($"  … e altre {mods.Count - MaxLines}\n", $"  … and {mods.Count - MaxLines} more\n"));
    }

    private static int Show(string text, uint flags) => MessageBox(0, text, "Arcane Sync", flags | Foreground | Topmost);

    public void ReportProgress(string file, long done, long total)
    {
        if (_progress is null)
        {
            _progress = (IProgressDialog)new ProgressDialog();
            _progress.SetTitle("Arcane Sync");
            _progress.SetLine(1, T("Scarico le mod dal server…", "Downloading mods from the server…"), false, 0);
            _progress.StartProgressDialog(0, null, 0, 0);
        }
        if (_progress.HasUserCancelled()) throw new OperationCanceledException();
        _progress.SetLine(2, file, true, 0);
        _progress.SetProgress64((ulong)done, (ulong)Math.Max(total, 1));
    }

    public void CloseProgress()
    {
        _progress?.StopProgressDialog();
        _progress = null;
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);

    [ComImport, Guid("F8383852-FCD3-11D1-A6B9-006097DF5BD4")]
    private class ProgressDialog;

    // Method order is the COM vtable order.
    [ComImport, Guid("EBBC7C04-315E-11D2-B62F-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProgressDialog
    {
        void StartProgressDialog(nint parent, [MarshalAs(UnmanagedType.IUnknown)] object? enableModless, uint flags, nint reserved);
        void StopProgressDialog();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetAnimation(nint instance, uint animation);
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool HasUserCancelled();
        void SetProgress(uint completed, uint total);
        void SetProgress64(ulong completed, ulong total);
        void SetLine(uint line, [MarshalAs(UnmanagedType.LPWStr)] string text, [MarshalAs(UnmanagedType.Bool)] bool compactPath, nint reserved);
        void SetCancelMsg([MarshalAs(UnmanagedType.LPWStr)] string message, nint reserved);
        void Timer(uint action, nint reserved);
    }
}
