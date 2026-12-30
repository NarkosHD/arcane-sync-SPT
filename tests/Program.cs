using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ArcaneSync;

const string Dll = "BepInEx/plugins/ModA/ModA.dll";
const string Json = "BepInEx/plugins/ModA/settings.json";

var failures = 0;

Test("path rules", () =>
{
    foreach (var good in new[] { Dll, "bepinex/PLUGINS/x.dll", "BepInEx/patchers/p.dll", "BepInEx/plugins/sptushonka2/x.dll", "BepInEx/plugins/a b/.x/console.txt" })
        Check(SyncRules.IsSyncable(good), good);
    foreach (var bad in new[]
             {
                 "", "x.dll", "BepInEx/config/a.cfg", "BepInEx/core/a.dll", "BepInEx/plugins", "BepInEx/plugins/", "BepInEx/plugins/../core/a.dll",
                 "BepInEx/plugins/./a", "BepInEx/plugins//a", "BepInEx/plugins/..\\..\\a", "BepInEx/plugins/a.dll:s", "BepInEx/plugins/.. /a", "BepInEx/plugins/a.",
                 "BepInEx/plugins/NUL", "BepInEx/plugins/con.txt", "BepInEx/plugins/a\n", "/BepInEx/plugins/a", "C:/BepInEx/plugins/a",
                 "BepInEx/plugins/SPTushonka/x.dll", "BepInEx/patchers/sptushonka-prepatch.dll", "BepInEx/plugins/Fika/Fika.Headless.dll",
                 "BepInEx/plugins/a.log", "BepInEx/plugins/a.dll.arcanesync-old",
             })
        Check(!SyncRules.IsSyncable(bad), bad);
});

Test("exclude patterns", () =>
{
    Check(SyncRules.ExcludePattern("BepInEx/plugins/ModA").IsMatch(Dll), "folder");
    Check(SyncRules.ExcludePattern(@"bepinex\plugins\moda\").IsMatch(Dll), "backslashes and case");
    Check(!SyncRules.ExcludePattern("BepInEx/plugins/Mod").IsMatch(Dll), "name prefix");
    Check(SyncRules.ExcludePattern("BepInEx/plugins/**/*.json").IsMatch(Json), "** with *");
    Check(SyncRules.ExcludePattern("BepInEx/plugins/**/*.json").IsMatch("BepInEx/plugins/a.json"), "** matching no folder");
    Check(!SyncRules.ExcludePattern("BepInEx/plugins/*.json").IsMatch(Json), "* crossing folders");
});

Test("install, no-op, update, remove", () =>
{
    using var t = new Setup();
    t.Write("BepInEx/plugins/Mine/Mine.dll", "personal");
    t.Served[Dll] = "v1";
    t.Served["BepInEx/plugins/with space+&#/è.txt"] = "odd";
    Equal(SyncResult.Updated, t.Sync());
    Equal("v1", t.Read(Dll));
    Equal("odd", t.Read("BepInEx/plugins/with space+&#/è.txt"));
    Equal(1, t.Prompts);
    Equal(SyncResult.UpToDate, t.Sync());
    Equal(1, t.Prompts);
    t.Served[Dll] = "v2";
    Equal(SyncResult.Updated, t.Sync());
    Equal("v2", t.Read(Dll));
    t.Served.Remove(Dll);
    Equal(SyncResult.Updated, t.Sync());
    Check(!Directory.Exists(t.Full("BepInEx/plugins/ModA")), "removed mod's folder still there");
    Equal("personal", t.Read("BepInEx/ArcaneSync/removed/BepInEx/plugins/Mine/Mine.dll"));
    t.NoLeftovers();
});

Test("the player ends up with exactly the server's mods", () =>
{
    using var t = new Setup { AcceptUpdate = false };
    const string removed = "BepInEx/ArcaneSync/removed/";
    t.Served[Dll] = "v1";
    var gone = new[] { "BepInEx/plugins/Mine/Mine.dll", "BepInEx/plugins/Mine/data/mine.json", "BepInEx/plugins/loose.dll", "BepInEx/patchers/mine.dll", "BepInEx/plugins/ModA/extra.dll" };
    var kept = new[]
    {
        Dll, "BepInEx/plugins/ModA/player.cfg", "BepInEx/plugins/Cache/cache.bin", "BepInEx/plugins/notes.txt", "BepInEx/config/mine.cfg",
        "BepInEx/patchers/ArcaneSync.Patcher.dll", "BepInEx/plugins/sptushonka/core.dll", "BepInEx/plugins/Fika/Fika.Headless.dll",
    };
    foreach (var path in gone.Concat(kept)) t.Write(path, "v1");
    Equal(SyncResult.Skipped, t.Sync());
    Check(gone.All(path => File.Exists(t.Full(path))), "removed without asking");
    t.AcceptUpdate = true;
    Equal(SyncResult.RestartRequired, t.Sync()); // Because of the patcher.
    foreach (var path in gone)
    {
        Check(!File.Exists(t.Full(path)), "still there: " + path);
        Equal("v1", t.Read(removed + path));
    }
    foreach (var path in kept) Check(File.Exists(t.Full(path)), "lost: " + path);
    Equal(SyncResult.UpToDate, t.Sync());
    t.NoLeftovers();
});

Test("failed install puts removed mods back", () =>
{
    using var t = new Setup();
    t.Served[Dll] = "v1";
    t.Write("BepInEx/plugins/a.dll", "mine");
    t.Write("BepInEx/plugins/z.dll", "mine");
    using (new FileStream(t.Full("BepInEx/plugins/z.dll"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        Throws<IOException>(() => t.Sync());
    Equal("mine", t.Read("BepInEx/plugins/a.dll"));
    Check(!File.Exists(t.Full(Dll)), "new file left behind");
});

Test("a server without mods does not empty the player's folder", () =>
{
    using var t = new Setup();
    t.Write(Dll, "mine");
    Throws<InvalidDataException>(() => t.Sync());
    Equal("mine", t.Read(Dll));
});

Test("the server's own folder does not lose the mods it excludes", () =>
{
    // An older server sends no ID: then the server part of Arcane Sync decides.
    foreach (var (sent, local, stays) in new[] { ("A", "A", true), ("A", "B", false), ("A", null, false), (null, null, true) })
    {
        using var t = new Setup { ServerId = sent };
        t.Write("SPT_Runtime/user/mods/ArcaneSync/ArcaneSync.Server.dll", "a player may have extracted this too");
        if (local is not null) t.Write(SyncRules.ServerIdFile, local);
        t.Write(Dll, "v1");
        t.Served["BepInEx/plugins/other.dll"] = "x";
        t.Sync();
        Equal(stays, File.Exists(t.Full(Dll)));
    }
});

Test("excluded mods stay when the server says so", () =>
{
    const string mine = "BepInEx/plugins/Mine/Mine.dll", mineData = "BepInEx/plugins/Mine/data.json", patcher = "BepInEx/patchers/mine.dll", other = "BepInEx/plugins/Other/Other.dll";
    foreach (var keep in new[] { null, new[] { "BepInEx/plugins/ModA", mine, "BepInEx/patchers/*.dll" } })
    {
        using var t = new Setup();
        t.Served[Dll] = "v1";
        t.Served["BepInEx/plugins/shared.dll"] = "x";
        t.Sync();
        t.Served.Remove(Dll); // Synced before, excluded now.
        t.Keep = keep;
        foreach (var path in new[] { mine, mineData, patcher, other }) t.Write(path, "personal");
        Equal(keep is null ? SyncResult.RestartRequired : SyncResult.Updated, t.Sync());
        foreach (var path in new[] { Dll, mine, mineData, patcher }) Equal(keep is not null, File.Exists(t.Full(path)));
        Check(!File.Exists(t.Full(other)), "a mod that is not excluded stayed");
        Equal(SyncResult.UpToDate, t.Sync());
    }
});

Test("a server that excludes all its mods removes nothing", () =>
{
    using var t = new Setup { Keep = ["BepInEx/plugins/**"] };
    t.Write(Dll, "mine");
    Equal(SyncResult.UpToDate, t.Sync());
    Equal("mine", t.Read(Dll));
});

Test("local edits kept until the server changes, DLLs repaired", () =>
{
    using var t = new Setup();
    t.Served[Dll] = "v1";
    t.Served[Json] = "default";
    t.Sync();
    t.Write(Json, "edited");
    Equal(SyncResult.UpToDate, t.Sync());
    Equal(SyncResult.UpToDate, t.Sync());
    Equal("edited", t.Read(Json));
    t.Write(Dll, "broken");
    Equal(SyncResult.Updated, t.Sync());
    Equal("v1", t.Read(Dll));
    Equal("edited", t.Read(Json));
    t.Served[Json] = "new default";
    t.Sync();
    Equal("new default", t.Read(Json));
    t.Write(Json, "edited again");
    t.Served.Remove(Json);
    t.Sync();
    Equal("edited again", t.Read(Json));
});

Test("skip changes nothing and asks again", () =>
{
    using var t = new Setup { AcceptUpdate = false };
    t.Served[Dll] = "v1";
    Equal(SyncResult.Skipped, t.Sync());
    Check(!File.Exists(t.Full(Dll)), "installed anyway");
    t.Sync();
    Equal(2, t.Prompts);
});

Test("wrong content changes nothing", () =>
{
    using var t = new Setup();
    t.Write(Dll, "old");
    t.Served[Dll] = "v1";
    t.Served["BepInEx/plugins/z.dll"] = "good";
    foreach (var body in new[] { "vX", "longer than listed", "" })
    {
        t.Tampered["BepInEx/plugins/z.dll"] = body;
        Throws<InvalidDataException>(() => t.Sync());
        Equal("old", t.Read(Dll));
        t.NoLeftovers();
    }
});

Test("cancel during download changes nothing", () =>
{
    using var t = new Setup { CancelDownload = true };
    t.Write(Dll, "old");
    t.Served[Dll] = "v1";
    Throws<OperationCanceledException>(() => t.Sync());
    Equal("old", t.Read(Dll));
    t.NoLeftovers();
});

Test("failed install is rolled back", () =>
{
    using var t = new Setup();
    t.Write(Dll, "old");
    t.Served[Dll] = "v1";
    t.Served["BepInEx/plugins/new.dll"] = "new";
    t.Served["BepInEx/plugins/zz.dll"] = "v1";
    t.Write("BepInEx/plugins/zz.dll", "old");
    // Opened without FileShare.Delete, so it cannot be renamed.
    using (new FileStream(t.Full("BepInEx/plugins/zz.dll"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write))
        Throws<IOException>(() => t.Sync());
    Equal("old", t.Read(Dll));
    Equal("old", t.Read("BepInEx/plugins/zz.dll"));
    Check(!File.Exists(t.Full("BepInEx/plugins/new.dll")), "new file left behind");
    t.NoLeftovers();
    Equal(SyncResult.Updated, t.Sync());
});

Test("hostile paths from the server and in the state are ignored", () =>
{
    using var t = new Setup();
    t.Write("BepInEx/config/keep.cfg", "keep");
    t.Write("BepInEx/ArcaneSync/state.json", """{"Files":{"BepInEx/config/keep.cfg":{"Hash":"H","Owned":true}}}""".Replace("\"H\"", $"\"{Setup.Hash("keep")}\""));
    foreach (var path in new[] { "BepInEx/plugins/../../evil.dll", "../evil.dll", "BepInEx/core/evil.dll", @"BepInEx/plugins/..\..\evil.dll", "BepInEx/plugins/sptushonka/evil.dll" })
        t.Served[path] = "evil";
    Equal(SyncResult.UpToDate, t.Sync());
    Equal(0, Directory.GetFiles(t.Base, "evil.dll", SearchOption.AllDirectories).Length);
    Equal("keep", t.Read("BepInEx/config/keep.cfg"));
});

Test("links out of the game folder are not followed", () =>
{
    using var t = new Setup();
    var outside = Directory.CreateDirectory(Path.Combine(t.Base, "outside")).FullName;
    Directory.CreateDirectory(t.Full("BepInEx/plugins"));
    var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", ["/c", "mklink", "/J", Path.GetFullPath(t.Full("BepInEx/plugins/link")), outside]) { RedirectStandardOutput = true })!;
    link.WaitForExit();
    Equal(0, link.ExitCode);
    t.Served["BepInEx/plugins/link/evil.dll"] = "evil";
    Equal(SyncResult.UpToDate, t.Sync());
    Equal(0, Directory.GetFiles(outside).Length);
    Directory.Delete(t.Full("BepInEx/plugins/link"));
});

Test("empty list from the server removes nothing", () =>
{
    using var t = new Setup();
    t.Served[Dll] = "v1";
    t.Sync();
    t.Served.Clear();
    Throws<InvalidDataException>(() => t.Sync());
    Equal("v1", t.Read(Dll));
});

Test("changed certificate needs approval, then is remembered", () =>
{
    using var t = new Setup();
    t.Served[Dll] = "v1";
    t.Sync();
    t.RestartWithNewCertificate();
    t.Served[Dll] = "v2";
    t.AcceptCertificate = false;
    Equal(SyncResult.Skipped, t.Sync());
    Equal("v1", t.Read(Dll));
    t.AcceptCertificate = true;
    Equal(SyncResult.Updated, t.Sync());
    t.AcceptCertificate = false;
    Equal(SyncResult.UpToDate, t.Sync());
});

Test("server offline changes nothing", () =>
{
    using var t = new Setup();
    t.Served[Dll] = "v1";
    t.Sync();
    t.Stop();
    Throws<HttpRequestException>(() => t.Sync());
    Equal("v1", t.Read(Dll));
});

Test("loaded patcher DLL is replaced and asks for a restart", () =>
{
    using var t = new Setup();
    const string patcher = "BepInEx/patchers/p.dll";
    Directory.CreateDirectory(t.Full("BepInEx/patchers"));
    File.Copy(typeof(SyncRules).Assembly.Location, t.Full(patcher));
    var context = new System.Runtime.Loader.AssemblyLoadContext("patcher");
    context.LoadFromAssemblyPath(t.Full(patcher));
    Throws<Exception>(() => File.Delete(t.Full(patcher)));
    t.Served[patcher] = "v2";
    Equal(SyncResult.RestartRequired, t.Sync());
    Equal("v2", t.Read(patcher));
    Equal(SyncResult.UpToDate, t.Sync());
});

Test("who is told about updates", () =>
{
    using var t = new Setup();
    var own = new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("fe80::1") };
    bool Manager(string server) => ServerUpdates.IsManager(new Uri(server), t.Full(""), own);
    foreach (var local in new[] { "https://127.0.0.1:6969", "https://localhost:6969", "https://192.168.1.20:6969", "https://[fe80::1]:6969" })
        Check(Manager(local), local);
    foreach (var remote in new[] { "https://10.0.0.5:6969", "https://spt.example.test:6969" })
        Check(!Manager(remote), remote);
    t.Write("BepInEx/ArcaneSync/admin", "");
    Check(Manager("https://10.0.0.5:6969"), "admin file ignored");
    Equal("https://10.0.0.5:6969/arcanesync/mods", ServerUpdates.PageUrl(new Uri("https://10.0.0.5:6969")).AbsoluteUri);
});

Test("update count never blocks the game", () =>
{
    using var t = new Setup { Updates = """{"count":3}""" };
    Equal(3, t.UpdateCount());
    foreach (var bad in new[] { null, "", "<html>", "{}", "null", """{"count":-1}""", """{"count":"x"}""" })
    {
        t.Updates = bad; // null: 404, like Arcane Sync 1.0.1.
        Equal(0, t.UpdateCount());
    }
    t.Stop();
    Equal(0, t.UpdateCount());
});

Test("asking for updates leaves the certificate question to the sync", () =>
{
    using var t = new Setup { Updates = """{"count":3}""" };
    t.Served[Dll] = "v1";
    Equal((3, SyncResult.Updated), t.UpdateCountThenSync()); // First contact: the certificate is remembered.
    t.RestartWithNewCertificate();
    Equal((0, SyncResult.Skipped), t.UpdateCountThenSync());
    t.AcceptCertificate = true;
    Equal((0, SyncResult.UpToDate), t.UpdateCountThenSync());
    t.AcceptCertificate = false;
    Equal((3, SyncResult.UpToDate), t.UpdateCountThenSync());
});

UpdateTests.Run(Test);

Console.WriteLine(failures == 0 ? "All tests passed." : $"{failures} test(s) FAILED.");
return failures == 0 ? 0 : 1;

void Test(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"ok    {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL  {name}: {ex}");
    }
}

/// <summary>A game folder plus an HTTPS server with a self-signed certificate, like SPT's.</summary>
sealed class Setup : ISyncUi, IDisposable
{
    public readonly string Base = Directory.CreateTempSubdirectory("arcanesync-test-").FullName;
    public readonly Dictionary<string, string> Served = new();
    public readonly Dictionary<string, string> Tampered = new();
    public bool AcceptUpdate = true, AcceptCertificate, CancelDownload;
    public int Prompts;
    public string? Updates, ServerId;
    public string[]? Keep;
    private WebApplication _app = null!;
    private int _port;

    public Setup() => Start();

    public string Full(string path) => Path.Combine(Base, "game", path);
    public string Read(string path) => File.ReadAllText(Full(path));
    public static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
        File.WriteAllText(Full(path), content);
    }

    public SyncResult Sync()
    {
        using var syncer = NewSyncer();
        return syncer.Run();
    }

    private Syncer NewSyncer() => new(Path.Combine(Base, "game"), new Uri($"https://127.0.0.1:{_port}"), this, _ => { });

    public int UpdateCount()
    {
        using var syncer = NewSyncer();
        return syncer.GetUpdateCount();
    }

    // The game asks both with the same object.
    public (int, SyncResult) UpdateCountThenSync()
    {
        using var syncer = NewSyncer();
        return (syncer.GetUpdateCount(), syncer.Run());
    }

    public void NoLeftovers()
    {
        var left = Directory.GetFiles(Path.Combine(Base, "game"), "*" + SyncRules.OldSuffix, SearchOption.AllDirectories);
        if (left.Length > 0 || Directory.Exists(Full("BepInEx/ArcaneSync/staging"))) throw new Exception("Leftover files");
    }

    public void Stop() => _app.StopAsync().GetAwaiter().GetResult();

    public void RestartWithNewCertificate()
    {
        Stop();
        Start();
    }

    private void Start()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, _port, listen => listen.UseHttps(certificate)));
        _app = builder.Build();
        _app.MapGet("/arcanesync/manifest", () => new Manifest(Served.ToDictionary(file => file.Key, file => new FileEntry(Hash(file.Value), Encoding.UTF8.GetByteCount(file.Value))), ServerId, Keep));
        _app.MapGet("/arcanesync/file", (string path) => Results.Bytes(Encoding.UTF8.GetBytes(Tampered.GetValueOrDefault(path) ?? Served[path])));
        _app.MapGet("/arcanesync/updates", () => Updates is null ? Results.NotFound() : Results.Text(Updates, "application/json"));
        _app.StartAsync().GetAwaiter().GetResult();
        _port = new Uri(_app.Urls.First()).Port;
    }

    bool ISyncUi.ConfirmCertificateChange(string server) => AcceptCertificate;

    bool ISyncUi.ConfirmUpdate(SyncPlan plan)
    {
        Prompts++;
        return AcceptUpdate;
    }

    void ISyncUi.ReportProgress(string file, long done, long total)
    {
        if (CancelDownload && done > 0) throw new OperationCanceledException();
    }

    void ISyncUi.CloseProgress() { }

    public void Dispose()
    {
        Stop();
        try { Directory.Delete(Base, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // The loaded DLL stays locked.
    }
}
