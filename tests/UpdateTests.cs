using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using ArcaneSync;
using ArcaneSync.Server;

[BepInPlugin("test.mod", "Test", "1.2.0")]
sealed class FakePlugin;

// Same shape as the BepInEx attributes, which are recognised by name.
[AttributeUsage(AttributeTargets.Class)]
sealed class BepInPlugin(string guid, string name, string version) : Attribute
{
    public string All => guid + name + version;
}

[PatcherPluginInfo("test.patcher", "Patcher", "0.3.0")]
sealed class FakePatcher;

[AttributeUsage(AttributeTargets.Class)]
sealed class PatcherPluginInfoAttribute(string guid, string name, string version) : Attribute
{
    public string All => guid + name + version;
}

sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public readonly List<string> Requests = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(Uri.UnescapeDataString(request.RequestUri!.PathAndQuery));
        return Task.FromResult(answer(request));
    }

    public static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
}

/// <summary>An empty game folder that is deleted at the end.</summary>
sealed class GameFolder : IDisposable
{
    public readonly string Root = Directory.CreateTempSubdirectory("arcanesync-updates-").FullName;

    public string Full(string path) => Path.Combine(Root, path);
    public string? Read(string path) => File.Exists(Full(path)) ? File.ReadAllText(Full(path)) : null;

    public void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
        File.WriteAllText(Full(path), content);
    }

    public void CopyTestDll(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
        File.Copy(typeof(FakePlugin).Assembly.Location, Full(path));
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (UnauthorizedAccessException) { } // A loaded DLL stays locked.
    }
}

static class UpdateTests
{
    public static void Run(Action<string, Action> test)
    {
        test("client mods are read without loading them", () =>
        {
            using var game = new GameFolder();
            const string dll = "BepInEx/plugins/T/t.dll";
            game.CopyTestDll(dll);
            game.CopyTestDll("BepInEx/plugins/sptushonka/base.dll");
            game.Write("BepInEx/plugins/Broken.dll", "not a dll");
            var scan = ModScanner.ScanClient(game.Root);
            var mod = scan.Mods.Single(m => m.Guid == "test.mod");
            Equal("1.2.0", mod.Version);
            Equal("Test", mod.Name);
            Equal(dll, mod.Dlls.Single());
            Check(!mod.HasServerPart, "client mod marked as server mod");
            Equal("0.3.0", scan.Mods.Single(m => m.Guid == "test.patcher").Version);
            Check(scan.Unreadable.Contains("Broken.dll"), "broken DLL not reported");
            Check(!scan.Mods.Any(m => m.Dlls.Any(SyncRules.IsBaseFile)), "SPT's own file listed");
            File.Delete(game.Full(dll)); // Must not be locked.
        });

        test("lowest version wins, GUID ignores case", () =>
        {
            var merged = ModScanner.Merge([Mod("A.b", "2.0.0", dll: "BepInEx/plugins/a.dll")], [Mod("a.B", "1.10.0", server: true)]).Single();
            Equal("1.10.0", merged.Version);
            Check(merged.HasServerPart, "server part lost");
            Equal("BepInEx/plugins/a.dll", merged.Dlls.Single());
            Equal("1.9.0", ModScanner.Merge([Mod("x", "1.10.0")], [Mod("x", "1.9.0", server: true)]).Single().Version);
            Equal("1.0.0", ModScanner.Merge([Mod("x", "custom build")], [Mod("x", "1.0.0", server: true)]).Single().Version);
        });

        test("forge answer is sorted into groups", () =>
        {
            var http = new FakeHttp(request => request.RequestUri!.AbsolutePath.EndsWith("/dependencies") ? FakeHttp.Json("""{"data":[]}""") : FakeHttp.Json("""
                {"success":true,"data":{"spt_version":"5.0.0",
                "updates":[{"current_version":{"id":1,"mod_id":7,"guid":"A.B","name":"Alpha","slug":"alpha","version":"1.0.0"},
                  "recommended_version":{"id":2,"version":"1.1.0","link":"https://sp-mod.com/mod/download/7/alpha/1.1.0","content_length":123,"fika_compatibility":"unknown","spt_versions":["5.0.0"]},"update_reason":"newer_version_available"}],
                "blocked_updates":[{"current_version":{"id":3,"mod_id":8,"guid":"c.d","name":"Beta","version":"1.0.0"},"latest_version":{"id":4,"version":"2.0.0","spt_versions":[]},"block_reason":"chain_dependency_conflict"}],
                "up_to_date":[{"id":5,"mod_id":9,"guid":"e.f","name":"Gamma","version":"1.0.0","spt_versions":[]}],
                "incompatible_with_spt":[{"id":6,"mod_id":10,"guid":"g.h","name":"Delta","version":"1.0.0","reason":"no_version_for_spt","latest_compatible_version":null}]}}
                """));
            var report = Forge(http).CheckAsync([Mod("a.b"), Mod("c.d"), Mod("e.f"), Mod("g.h"), Mod("lost"), Mod("bad,guid")], "5.0.0", default).Result;
            var update = report.Updates.Single();
            Equal("a.b", update.Installed.Guid);
            Equal(7, update.ModId);
            Equal("1.1.0", update.NewVersion);
            Equal(123L, update.Size!.Value);
            Equal("Beta: chain_dependency_conflict, Delta: no_version_for_spt", string.Join(", ", report.Blocked.Select(b => $"{b.Name}: {b.Reason}")));
            Equal("lost, bad,guid", string.Join(", ", report.Unrecognized));
            Equal("/api/v0/mods/updates?mods=a.b:1.0.0,c.d:1.0.0,e.f:1.0.0,g.h:1.0.0,lost:1.0.0&spt_version=5.0.0", http.Requests[0]);
            Equal("/api/v0/mods/dependencies?mods=A.B:1.1.0&spt_version=5.0.0", http.Requests[1]);
        });

        test("update that needs a mod you do not have is blocked", () =>
        {
            // SPT loads no server mods at all when one of them lacks a dependency.
            using var forge = new FakeForge("a", "b", "c");
            forge.Dependencies = """{"a:1.1.0":[{"guid":"B","name":"B","dependencies":[{"guid":"lib.x","name":"Lib X","dependencies":[]}]}],"b:1.1.0":[{"guid":"C","name":"C","dependencies":[]}],"c:1.1.0":[]}""";
            forge.Check();
            Equal("b c", string.Join(' ', forge.Service.Report!.Updates.Select(u => u.Installed.Guid)));
            var blocked = forge.Service.Report.Blocked.Single();
            Equal("a not_installed Lib X", $"{blocked.Name} {blocked.Reason} {blocked.Detail}");
            Throws<ArgumentException>(() => forge.Install("a"));
        });

        test("updates that conflict with each other are not combined", () =>
        {
            using var forge = new FakeForge("a", "b", "c") { BlockedByUpdate = ("b", "a") };
            forge.Check();
            Equal("a:True b:False c:True", string.Join(' ', forge.Install("a", "b", "c").Select(o => $"{o.Name}:{o.Ok}")));
            Equal("old", forge.Game.Read("BepInEx/plugins/b/x.dll") ?? "old");
            Equal("b", forge.Service.Report!.Blocked.Single().Name);
        });

        test("another mod's DLL is neither removed nor replaced", () =>
        {
            using var game = new GameFolder();
            const string dll = "BepInEx/plugins/A/a.dll", lib = "BepInEx/plugins/Lib/lib.dll", part = "BepInEx/plugins/A/part.dll";
            void Reset() { game.Write(dll, "A"); game.Write(lib, "lib 2 from its own mod"); game.Write(part, "A"); }
            var older = Pkg(game, "old", (dll, "A"), (lib, "lib 1"), (part, "A"));
            Reset();
            Install(game, Mod("a", dll: dll), Pkg(game, "dropped", (dll, "B")), older, lib);
            Equal("lib 2 from its own mod", game.Read(lib));
            Reset();
            Install(game, Mod("a", dll: dll), Pkg(game, "bundled", (dll, "B"), (lib, "lib 1.1"), (part, "B")), older, lib, part);
            Equal("lib 2 from its own mod", game.Read(lib));
            Equal("B", game.Read(part)); // Declares another GUID, but came with this package.
            game.Write(lib, "lib 1");
            Install(game, Mod("a", dll: dll), Pkg(game, "dropped", (dll, "C")), older, lib);
            Equal("lib 1", game.Read(lib)); // Same content as the bundled copy, still another mod's.
        });

        test("cleanup problems do not turn a finished update into a failure", () =>
        {
            using var game = new GameFolder();
            const string dll = "BepInEx/plugins/M/m.dll", gone = "BepInEx/plugins/M/sub/gone.dll";
            game.Write(dll, "A");
            game.Write(gone, "A");
            using var user = Process.Start(new ProcessStartInfo("cmd", ["/c", "pause"]) { WorkingDirectory = game.Full("BepInEx/plugins/M/sub"), RedirectStandardInput = true, RedirectStandardOutput = true })!;
            try
            {
                Install(game, Mod("m", dll: dll), Pkg(game, "new", (dll, "B")), Pkg(game, "old", (dll, "A"), (gone, "A")));
            }
            finally
            {
                user.Kill(entireProcessTree: true);
                user.WaitForExit();
            }
            Equal("B -", $"{game.Read(dll)} {game.Read(gone) ?? "-"}");
        });

        test("interrupted update is undone although SPT loaded the new DLLs", () =>
        {
            using var game = new GameFolder();
            const string dir = "SPT_Runtime/user/mods/M/", data = "SPT_Runtime/user/ArcaneSync/";
            game.Write(data + "backup/m/1/" + dir + "m.dll", "A");
            game.CopyTestDll(dir + "m.dll");
            game.CopyTestDll(dir + "renamed.dll");
            foreach (var name in new[] { "m.dll", "renamed.dll" })
                new System.Runtime.Loader.AssemblyLoadContext(name).LoadFromAssemblyPath(Path.GetFullPath(game.Full(dir + name)));
            Throws<UnauthorizedAccessException>(() => File.Delete(game.Full(dir + "m.dll")));
            game.Write(data + "pending.json", $$"""{"Backup":"{{data}}backup/m/1","Replaced":["{{dir}}m.dll"],"Added":["{{dir}}renamed.dll"]}""");
            Check(new ModInstaller(game.Root, _ => { }).Recover(), "a server that loaded half an update must restart");
            Equal("A -", $"{game.Read(dir + "m.dll")} {game.Read(dir + "renamed.dll") ?? "-"}");
            Check(game.Read(data + "pending.json") is null, "journal left behind");
        });

        test("a journal that was never finished is ignored", () =>
        {
            using var game = new GameFolder();
            game.Write("SPT_Runtime/user/ArcaneSync/pending.json.tmp", "{\"Bac");
            game.Write("BepInEx/plugins/M/m.dll", "A");
            Check(!new ModInstaller(game.Root, _ => { }).Recover(), "restart requested for nothing");
            Install(game, Mod("m", dll: "BepInEx/plugins/M/m.dll"), Pkg(game, "new", ("BepInEx/plugins/M/m.dll", "B")), null);
            Equal("B", game.Read("BepInEx/plugins/M/m.dll"));
        });

        test("server restarts after recovering server files", () =>
        {
            using var forge = new FakeForge("a");
            const string data = "SPT_Runtime/user/ArcaneSync/", dll = "SPT_Runtime/user/mods/a/a.dll";
            forge.Game.Write(data + "backup/a/1/" + dll, "A");
            forge.Game.Write(data + "pending.json", $$"""{"Backup":"{{data}}backup/a/1","Replaced":["{{dll}}"],"Added":[]}""");
            forge.Service.Recover();
            Check(forge.Service.RestartNeeded && forge.Service.SyncPaused, "sync open with a server that loaded other files");
            Equal("A", forge.Game.Read(dll));
        });

        test("mods for another patch of the same SPT series are compatible", () =>
        {
            // Forge versions of each mod: "same" for 5.0.0, "newer" 1.1.0 for 5.0.1, "old" only for 4.1.
            var http = new FakeHttp(request =>
            {
                var query = Uri.UnescapeDataString(request.RequestUri!.Query);
                if (request.RequestUri.AbsolutePath.EndsWith("/dependencies")) return FakeHttp.Json("""{"data":[]}""");
                string Mod(string guid) => $$"""{"mod_id":1,"guid":"{{guid}}","name":"{{guid}}","slug":"s","version":"1.0.0","reason":"no_version_for_spt"}""";
                string Update(string guid) => $$"""{"current_version":{{Mod(guid)}},"recommended_version":{"version":"1.1.0","link":"https://sp-mod.com/x","content_length":1} }""";
                string Answer(string updates, string current, string incompatible) => $$"""{"data":{"updates":[{{updates}}],"blocked_updates":[],"up_to_date":[{{current}}],"incompatible_with_spt":[{{incompatible}}]} }""";
                return query.Split("spt_version=")[1] switch
                {
                    "5.0.3" => FakeHttp.Json(Answer("", Mod("now"), $"{Mod("same")},{Mod("newer")},{Mod("old")}")),
                    "5.0.2" => new(HttpStatusCode.BadRequest), // Never published.
                    "5.0.1" => FakeHttp.Json(Answer(Update("newer"), "", $"{Mod("same")},{Mod("now")},{Mod("old")}")),
                    "5.0.0" => FakeHttp.Json(Answer(Update("now"), $"{Mod("same")},{Mod("newer")}", Mod("old"))),
                    _ => throw new Exception(query), // 4.x and 5.1 are other series.
                };
            });
            var report = Forge(http).CheckAsync([Mod("now"), Mod("same"), Mod("newer"), Mod("old")], "5.0.3", default).Result;
            Equal("newer", report.Updates.Single().Installed.Guid);
            Equal("old no_version_for_spt", $"{report.Blocked.Single().Name} {report.Blocked.Single().Reason}");
            Equal(0, report.Unrecognized.Count);
        });

        test("older patches are only asked when needed", () =>
        {
            var http = new FakeHttp(_ => FakeHttp.Json("""{"data":{"updates":[],"blocked_updates":[],"up_to_date":[{"mod_id":1,"guid":"a","name":"a","version":"1.0.0"}],"incompatible_with_spt":[]}}"""));
            Forge(http).CheckAsync([Mod("a")], "5.0.3", default).Wait();
            Equal(1, http.Requests.Count);
        });

        test("no mods, no request", () =>
        {
            var http = new FakeHttp(_ => throw new Exception("asked"));
            Equal(0, Forge(http).CheckAsync([], "5.0.0", default).Result.Updates.Count);
            Equal(0, http.Requests.Count);
        });

        test("exact release is picked", () =>
        {
            var http = new FakeHttp(_ => FakeHttp.Json("""
                {"success":true,"data":[
                {"id":1,"version":"1.2.0-beta","description":"beta","link":"https://sp-mod.com/b","content_length":null},
                {"id":2,"version":"1.2.0","description":"<p>notes</p>","link":"https://sp-mod.com/r","content_length":5}]}
                """));
            var release = Forge(http).GetReleaseAsync(7, "1.2.0", default).Result!;
            Equal("<p>notes</p>", release.NotesHtml);
            Equal("https://sp-mod.com/r", release.Link.AbsoluteUri);
            Equal(5L, release.Size!.Value);
            Check(http.Requests.Single().StartsWith("/api/v0/mod/7/versions?filter[version]=1.2.0"), http.Requests.Single());
            Check(Forge(http).GetReleaseAsync(7, "3.0.0", default).Result is null, "found a version that is not there");
        });

        test("forge errors are reported", () =>
        {
            foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
            {
                var http = new FakeHttp(_ => new(status));
                Throws<HttpRequestException>(() => Forge(http).CheckAsync([Mod("a")], "5.0.0", default).GetAwaiter().GetResult());
                Equal(1, http.Requests.Count);
            }
            foreach (var body in new[] { "<html>", "{}", """{"data":{"updates":[{}]}}""", "null" })
                Throws<InvalidDataException>(() => Forge(new(_ => FakeHttp.Json(body))).CheckAsync([Mod("a")], "5.0.0", default).GetAwaiter().GetResult());
        });

        test("zip and 7z give the same files", () =>
        {
            using var game = new GameFolder();
            game.Write("in/BepInEx/plugins/M/m.dll", "dll");
            game.Write("in/SPT_Runtime/user/mods/M/data è.json", "{}");
            ZipFile.CreateFromDirectory(game.Full("in"), game.Full("a.zip"));
            using (var tar = Process.Start(Path.Combine(Environment.SystemDirectory, "tar.exe"), ["-a", "-cf", game.Full("a.7z"), "-C", game.Full("in"), "BepInEx", "SPT_Runtime"])) tar.WaitForExit();
            foreach (var archive in new[] { "a.zip", "a.7z" })
            {
                var bytes = File.ReadAllBytes(game.Full(archive));
                var package = Fetch(bytes, game.Full("out-" + archive), bytes.Length);
                Equal("BepInEx/plugins/M/m.dll, SPT_Runtime/user/mods/M/data è.json", string.Join(", ", package.Files.Order(StringComparer.Ordinal)));
                Equal("dll", File.ReadAllText(Path.Combine(package.Directory, package.Files.Single(f => f.EndsWith(".dll")))));
            }
        });

        test("zip with backslashes is accepted", () =>
        {
            using var game = new GameFolder();
            Equal("BepInEx/plugins/m.dll", Fetch(Zip((@"BepInEx\plugins\m.dll", "x", 0)), game.Full("out")).Files.Single());
        });

        test("hostile archives are refused", () =>
        {
            foreach (var name in new[] { "../evil.dll", "BepInEx/../../evil.dll", @"..\evil.dll", "/evil.dll", "C:/evil.dll", "BepInEx/plugins/NUL", "BepInEx/plugins/evil.dll:x" })
            {
                using var game = new GameFolder();
                Throws<PackageException>(() => Fetch(Zip(("ok.txt", "x", 0), (name, "evil", 0)), game.Full("a/b/out")));
                Equal(0, Directory.GetFiles(game.Root, "evil*", SearchOption.AllDirectories).Length);
            }
            using var other = new GameFolder();
            var link = Zip(("BepInEx/plugins/link", "C:/Windows", unchecked((int)0xA1FF0000)));
            link[link.AsSpan().IndexOf("PK\u0001\u0002"u8) + 5] = 3; // "Made on Unix", or the link would be read as a file.
            Throws<PackageException>(() => Fetch(link, other.Full("out")));
        });

        test("bad downloads are refused", () =>
        {
            using var game = new GameFolder();
            var zip = Zip(("BepInEx/plugins/m.dll", "x", 0));
            Throws<PackageException>(() => Fetch(zip, game.Full("1"), zip.Length + 1));
            Throws<PackageException>(() => Fetch("<html>login</html>"u8.ToArray(), game.Full("2")));
            Throws<PackageException>(() => Fetch(zip, game.Full("3"), link: "http://example.test/a.zip"));
            Throws<HttpRequestException>(() => Fetch(zip, game.Full("4"), status: HttpStatusCode.NotFound));
        });

        test("each file follows the table", () =>
        {
            using var game = new GameFolder();
            const string dir = "BepInEx/plugins/M/";
            foreach (var (name, content) in new[] { ("m.dll", "X"), ("same.json", "A"), ("gone.json", "A"), ("mine.json", "X"), ("both.json", "X"), ("mygone.json", "X"), ("own.txt", "X"), ("old.dll", "X") })
                game.Write(dir + name, content);
            var older = Pkg(game, "old", (dir + "m.dll", "A"), (dir + "same.json", "A"), (dir + "gone.json", "A"), (dir + "mine.json", "A"), (dir + "both.json", "A"), (dir + "mygone.json", "A"), (dir + "old.dll", "A"));
            var newer = Pkg(game, "new", (dir + "m.dll", "B"), (dir + "same.json", "B"), (dir + "mine.json", "A"), (dir + "both.json", "B"), (dir + "new.json", "B"), ("README.md", "docs"), ("LICENSE", "docs"));
            var plan = Install(game, Mod("m", dll: dir + "m.dll"), newer, older);
            Equal("B B - X X B X X B -", string.Join(' ', new[] { "m.dll", "same.json", "gone.json", "mine.json", "both.json", "both.json.nosync", "mygone.json", "own.txt", "new.json", "old.dll" }.Select(name => game.Read(dir + name) ?? "-")));
            Equal(dir + "both.json", plan.SavedBeside.Single());
            Check(!plan.TouchesServer, "client mod asks for a server restart");
            Check(game.Read("README.md") is null, "documentation installed in the game folder");
            Check(game.Read("SPT_Runtime/user/ArcaneSync/pending.json") is null, "journal left behind");
        });

        test("server files ask for a restart", () =>
        {
            using var game = new GameFolder();
            game.Write("SPT_Runtime/user/mods/M/m.dll", "A");
            Check(Install(game, Mod("m", server: true, dll: "SPT_Runtime/user/mods/M/m.dll"), Pkg(game, "new", ("SPT_Runtime/user/mods/M/m.dll", "B")), null).TouchesServer, "no restart");
            Equal("B", game.Read("SPT_Runtime/user/mods/M/m.dll"));
        });

        test("without the old package nothing is removed", () =>
        {
            using var game = new GameFolder();
            game.Write("BepInEx/plugins/M/m.dll", "A");
            game.Write("BepInEx/plugins/M/c.json", "mine");
            var plan = Install(game, Mod("m", dll: "BepInEx/plugins/M/m.dll"), Pkg(game, "new", ("BepInEx/plugins/M/m.dll", "B"), ("BepInEx/plugins/M/c.json", "B")), null);
            Equal(0, plan.Remove.Count);
            Equal("B mine B", $"{game.Read("BepInEx/plugins/M/m.dll")} {game.Read("BepInEx/plugins/M/c.json")} {game.Read("BepInEx/plugins/M/c.json.nosync")}");
        });

        test("paths compare without case", () =>
        {
            using var game = new GameFolder();
            game.Write("BepInEx/plugins/Moda/M.dll", "A");
            Install(game, Mod("m", dll: "BepInEx/plugins/Moda/M.dll"), Pkg(game, "new", ("BepInEx/plugins/ModA/m.dll", "B")), Pkg(game, "old", ("bepinex/plugins/ModA/M.DLL", "A")));
            Equal("B", File.ReadAllText(Directory.GetFiles(game.Full("BepInEx/plugins"), "*", SearchOption.AllDirectories).Single()));
        });

        test("packages and mods that do not fit are refused", () =>
        {
            using var game = new GameFolder();
            const string dll = "BepInEx/plugins/M/m.dll";
            game.Write(dll, "A");
            foreach (var bad in new[] { "BepInEx/core/x.dll", "winhttp.dll", "BepInEx/plugins/sptushonka/x.dll", "user/mods/M/m.dll", "SPT_Runtime/SPT.Server.dll" })
                Throws<PackageException>(() => Install(game, Mod("m", dll: dll), Pkg(game, "bad", (dll, "B"), (bad, "B")), null));
            Throws<PackageException>(() => Install(game, Mod("m", dll: "BepInEx/plugins/Mine/m.dll"), Pkg(game, "new", (dll, "B")), Pkg(game, "old", (dll, "A"))));
            Throws<PackageException>(() => Install(game, Mod("../../x", dll: dll), Pkg(game, "new", (dll, "B")), null));
            Throws<PackageException>(() => Install(game, Mod("m", dll: dll), Pkg(game, "docs", ("README.md", "x")), null));
            Equal("A", game.Read(dll));
        });

        test("updates do not follow links out of the game", () =>
        {
            using var game = new GameFolder();
            var outside = Directory.CreateDirectory(game.Full("outside")).FullName;
            Directory.CreateDirectory(game.Full("BepInEx/plugins"));
            using (var link = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", game.Full("BepInEx/plugins/M").Replace('/', '\\'), outside]) { RedirectStandardOutput = true })!) link.WaitForExit();
            Throws<PackageException>(() => Install(game, Mod("m"), Pkg(game, "new", ("BepInEx/plugins/M/m.dll", "B")), null));
            Equal(0, Directory.GetFiles(outside).Length);
            Directory.Delete(game.Full("BepInEx/plugins/M"));
        });

        test("failed update is rolled back", () =>
        {
            using var game = new GameFolder();
            const string dir = "BepInEx/plugins/M/";
            foreach (var name in new[] { "a.dll", "gone.dll", "z.dll" }) game.Write(dir + name, "A");
            var newer = Pkg(game, "new", (dir + "a.dll", "B"), (dir + "added.dll", "B"), (dir + "z.dll", "B"));
            var older = Pkg(game, "old", (dir + "a.dll", "A"), (dir + "gone.dll", "A"), (dir + "z.dll", "A"));
            using (new FileStream(game.Full(dir + "z.dll"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Throws<IOException>(() => Install(game, Mod("m", dll: dir + "a.dll"), newer, older));
            Equal("A - A A", string.Join(' ', new[] { "a.dll", "added.dll", "gone.dll", "z.dll" }.Select(name => game.Read(dir + name) ?? "-")));
            Install(game, Mod("m", dll: dir + "a.dll"), Pkg(game, "again", (dir + "a.dll", "B"), (dir + "added.dll", "B"), (dir + "z.dll", "B")), older);
            Equal("B B - B", string.Join(' ', new[] { "a.dll", "added.dll", "gone.dll", "z.dll" }.Select(name => game.Read(dir + name) ?? "-")));
        });

        test("interrupted update is undone at start", () =>
        {
            using var game = new GameFolder();
            const string dir = "BepInEx/plugins/M/", data = "SPT_Runtime/user/ArcaneSync/";
            game.Write(data + "backup/m/1/" + dir + "moved.dll", "A"); // Moved away, new one half written.
            game.Write(dir + "moved.dll", "half");
            game.Write(dir + "untouched.dll", "A");
            game.Write(dir + "added.dll", "B");
            game.Write(data + "pending.json", $$"""{"Backup":"{{data}}backup/m/1","Replaced":["{{dir}}moved.dll","{{dir}}untouched.dll"],"Added":["{{dir}}added.dll","{{dir}}never.dll"]}""");
            new ModInstaller(game.Root, _ => { }).Recover();
            Equal("A A - -", string.Join(' ', new[] { "moved.dll", "untouched.dll", "added.dll", "never.dll" }.Select(name => game.Read(dir + name) ?? "-")));
            Check(game.Read(data + "pending.json") is null, "journal left behind");
            new ModInstaller(game.Root, _ => { }).Recover();
        });

        test("only the last backup stays", () =>
        {
            using var game = new GameFolder();
            const string dll = "BepInEx/plugins/M/m.dll";
            game.Write(dll, "A");
            foreach (var content in new[] { "B", "C" }) Install(game, Mod("m", dll: dll), Pkg(game, content, (dll, content)), null);
            Equal("B", File.ReadAllText(Directory.GetFiles(game.Full("SPT_Runtime/user/ArcaneSync/backup"), "*", SearchOption.AllDirectories).Single()));
        });

        test("one failure does not stop the others", () =>
        {
            using var forge = new FakeForge("a", "b", "c");
            forge.Packages["b/1.1.0"] = "not an archive"u8.ToArray();
            forge.Check();
            Equal(3, forge.Service.Count);
            var outcomes = forge.Install("a", "b", "c");
            Equal("a:True b:False c:True", string.Join(' ', outcomes.Select(o => $"{o.Name}:{o.Ok}")));
            Equal("b", forge.Service.Report!.Updates.Single().Installed.Guid);
            Equal("new new", $"{forge.Game.Read("BepInEx/plugins/a/x.dll")} {forge.Game.Read("BepInEx/plugins/c/x.dll")}");
            Check(!Directory.Exists(forge.Game.Full("SPT_Runtime/user/ArcaneSync/staging")), "temporary files left behind");
            Check(!forge.Service.Busy, "still busy");
        });

        test("sync is paused while installing and until restart", () =>
        {
            using var forge = new FakeForge("client", "server");
            forge.Packages["server/1.1.0"] = Zip(("SPT_Runtime/user/mods/server/x.dll", "new", 0));
            forge.Check();
            Check(!forge.Service.SyncPaused, "paused by a check");
            Equal(0, forge.Service.Installs);
            forge.OnDownload = () => Check(forge.Service.SyncPaused, "not paused while installing");
            Check(forge.Install("client").Single().Ok, "client install failed");
            Check(!forge.Service.SyncPaused && !forge.Service.RestartNeeded, "client mod keeps the sync paused");
            Check(forge.Install("server").Single().Ok, "server install failed");
            Check(forge.Service.SyncPaused && forge.Service.RestartNeeded, "server mod does not keep the sync paused");
        });

        test("an update that cannot be undone keeps the sync paused", () =>
        {
            using var forge = new FakeForge("a");
            forge.Game.Write("SPT_Runtime/user/ArcaneSync/pending.json", "{}");
            Check(forge.Service.SyncPaused, "half-installed mods would be sent to players");
        });

        test("updated mod does not come back before the restart", () =>
        {
            using var forge = new FakeForge("a");
            forge.Check();
            forge.Install("a");
            forge.Check(); // SPT still reports 1.0.0.
            Equal(0, forge.Service.Count);
            Check(forge.Http.Requests.Last(request => request.StartsWith("/api/v0")).Contains("mods=a:1.1.0"), "asked with the old version");
        });

        test("only one operation at a time", () =>
        {
            using var forge = new FakeForge("a");
            forge.Check();
            forge.OnDownload = () =>
            {
                Throws<InvalidOperationException>(() => forge.Install("a"));
                Throws<InvalidOperationException>(() => forge.Check());
            };
            Check(forge.Install("a").Single().Ok, "first install failed");
        });

        test("only offered mods can be installed", () =>
        {
            using var forge = new FakeForge("a");
            Throws<ArgumentException>(() => forge.Install("a")); // Nothing checked yet.
            forge.Check();
            var before = forge.Http.Requests.Count;
            Throws<ArgumentException>(() => forge.Install("a", "other"));
            Equal(before, forge.Http.Requests.Count);
        });

        test("edited settings survive, also when the old package is gone", () =>
        {
            foreach (var oldExists in new[] { true, false })
            {
                using var forge = new FakeForge("a");
                forge.Packages["a/1.1.0"] = Zip(("BepInEx/plugins/a/x.dll", "new", 0), ("BepInEx/plugins/a/c.json", "new", 0));
                if (oldExists) forge.Packages["a/1.0.0"] = Zip(("BepInEx/plugins/a/x.dll", "old", 0), ("BepInEx/plugins/a/c.json", "old", 0));
                else forge.Packages.Remove("a/1.0.0");
                forge.Game.Write("BepInEx/plugins/a/c.json", "mine");
                forge.Check();
                var outcome = forge.Install("a").Single();
                Check(outcome.Ok, outcome.Message);
                Equal("BepInEx/plugins/a/c.json", outcome.SavedBeside.Single());
                Equal("mine new", $"{forge.Game.Read("BepInEx/plugins/a/c.json")} {forge.Game.Read("BepInEx/plugins/a/c.json.nosync")}");
            }
        });

        test("forge down keeps the last report", () =>
        {
            using var forge = new FakeForge("a");
            forge.Down = true;
            forge.Check();
            Check(forge.Service.Report is null && forge.Service.LastError is not null, "no error shown");
            Equal(0, forge.Service.Count);
            forge.Down = false;
            forge.Check();
            Check(forge.Service.LastError is null, "old error still shown");
            forge.Down = true;
            forge.Check();
            Equal(1, forge.Service.Count);
            Check(forge.Service.LastError is not null, "no error shown");
        });

        test("unreadable files are listed", () =>
        {
            using var forge = new FakeForge("a");
            forge.Game.Write("BepInEx/plugins/Broken.dll", "x");
            forge.Check();
            Check(forge.Service.Report!.Unrecognized.Contains("Broken.dll"), "not listed");
        });

        test("newest SPT patch of the same series is offered", () =>
        {
            var check = Spt(("5.1.0", false), ("5.0.3", true), ("5.0.2", false), ("5.0.10", false), ("4.1.9", false), ("nightly", false)).Result;
            Equal("5.0.10", check.Latest!.Version);
            Equal(new string('a', 64), check.Latest.Sha256);
            Equal(700L, check.Latest.Size);
            Check(check.Latest.Link is not null, "no download");
            Equal("5.1.0", check.NewSeries);
            Equal("5.0.0", Spt(("5.0.0", false)).Result.Latest!.Version); // Can be reinstalled.
            Check(Spt(("4.1.9", false)).Result is { Latest: null, NewSeries: null }, "older series offered");
        });

        test("SPT packages that cannot be trusted are only linked", () =>
        {
            foreach (var (from, to) in new[] { ("sha256:", "md5:"), ("-48982-", "-50000-"), ("https://github.com/SP", "https://example.test/SP"), (".7z", ".exe"), ("\"digest\":\"sha256:", "\"digest\":null,\"x\":\"") })
            {
                var latest = Spt([("5.0.1", false)], json => json.Replace(from, to)).Result.Latest!;
                Check(latest.Link is null, $"{to} accepted");
                Equal("https://github.com/SP-Tushonka/build/releases/tag/5.0.1", latest.Page.AbsoluteUri);
            }
        });

        test("wrong checksum is refused", () =>
        {
            using var game = new GameFolder();
            var zip = Zip(("a.txt", "x", 0));
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zip)).ToLowerInvariant();
            Fetch(zip, game.Full("ok"), sha256: hash);
            Throws<PackageException>(() => Fetch(zip, game.Full("bad"), sha256: new string('a', 64)));
        });

        test("SPT is replaced, the player's files are not", () =>
        {
            using var game = SptGame();
            game.Write("SPT_Runtime/SPT_Data/configs/http.json", """{"ip":"192.168.1.5","port":6970,"logRequests":true,"web":{"enabled":true,"requireCredentialsOnLocalhost":true}}""");
            game.Write("SPT_Runtime/SPT_Data/configs/core.json", "edited");
            var installer = new SptInstaller(game.Root, _ => { });
            Equal("SPT_Runtime/SPT_Data/configs/core.json", installer.EditedConfigs().Single());
            var package = SptPkg(game, ("SPT_Runtime/user/profiles/p.json", "hostile"), ("SPT_Runtime/SPT_Data/configs/http.json", """{"ip":"127.0.0.1","port":6969,"added":1,"web":{"enabled":true,"requireCredentialsOnLocalhost":false,"new":2}}"""));
            installer.KeepAddress(package);
            installer.Swap(package);
            Equal("new", game.Read("SPT_Runtime/SPT.Server.exe"));
            Equal("new", game.Read("SPT_Runtime/SPT_Data/configs/core.json"));
            Equal("new", game.Read("dotnet/added.dll"));
            Equal("profile", game.Read("SPT_Runtime/user/profiles/p.json"));
            Equal("mod", game.Read("BepInEx/plugins/M/m.dll"));
            Equal("""{"ip":"192.168.1.5","port":6970,"added":1,"web":{"enabled":true,"requireCredentialsOnLocalhost":true,"new":2}}""",
                System.Text.Json.Nodes.JsonNode.Parse(game.Read("SPT_Runtime/SPT_Data/configs/http.json")!)!.ToJsonString());
            Equal("edited", game.Read(SptInstaller.Backup + "/files/SPT_Runtime/SPT_Data/configs/core.json"));
            Equal("profile", game.Read(SptInstaller.Backup + "/profiles/p.json"));
            Check(!Directory.Exists(game.Full(SptInstaller.Staging)), "temporary files left behind");
        });

        test("SPT backup can be restored by hand", () =>
        {
            using var game = SptGame();
            new SptInstaller(game.Root, _ => { }).Swap(SptPkg(game));
            using var restore = Process.Start(new ProcessStartInfo("cmd", ["/c", game.Full(SptInstaller.Backup + "/restore.cmd").Replace('/', '\\')]) { RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetTempPath() })!;
            restore.StandardInput.WriteLine();
            restore.StandardInput.WriteLine();
            restore.StandardOutput.ReadToEnd();
            restore.WaitForExit();
            Equal("old", game.Read("SPT_Runtime/SPT.Server.exe"));
        });

        test("failed SPT update is rolled back", () =>
        {
            using var game = SptGame();
            using (new FileStream(game.Full("winhttp.dll"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                try { new SptInstaller(game.Root, _ => { }).Swap(SptPkg(game)); Check(false, "no error"); }
                catch (IOException ex) { Check(ex.Message.StartsWith("winhttp.dll: "), ex.Message); }
            }
            foreach (var file in new[] { "SPT_Runtime/SPT.Server.exe", "winhttp.dll", "SPT_Runtime/SPT_Data/configs/core.json" }) Equal("old", game.Read(file));
            Check(game.Read("dotnet/added.dll") is null, "new file left behind");
        });

        test("SPT is not updated while the game runs", () =>
        {
            using var game = SptGame();
            var installer = new SptInstaller(game.Root, _ => { });
            installer.CheckClosed();
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), game.Full("EscapeFromTarkov.exe"));
            using var running = Process.Start(new ProcessStartInfo(game.Full("EscapeFromTarkov.exe"), ["/c", "pause"]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
            try
            {
                Throws<PackageException>(installer.CheckClosed);
                new SptInstaller(game.Full("elsewhere"), _ => { }).CheckClosed(); // Another copy of the game does not matter.
            }
            finally
            {
                running.Kill(entireProcessTree: true);
                running.WaitForExit();
            }
        });

        test("new SPT is reported", () =>
        {
            using var forge = new FakeForge("a", "b") { SptReleases = """[{"tag_name":"5.0.1","body":"","draft":false,"prerelease":false,"assets":[]}]""" };
            forge.Check();
            Equal("5.0.1", forge.Service.NewSpt);
            Equal(2, forge.Service.Count);
            Throws<ArgumentException>(() => forge.Service.PrepareSptAsync(default).GetAwaiter().GetResult());
        });

        test("nothing can start once a restart has begun", () =>
        {
            using var forge = new FakeForge("a");
            forge.Check();
            forge.OnDownload = () => Check(!forge.Service.TryHold(), "restart during an install");
            forge.Install("a");
            Check(forge.Service.TryHold(), "restart refused");
            Throws<InvalidOperationException>(() => forge.Check());
            Check(!forge.Service.TryHold(), "two restarts");
            forge.Service.Release();
            forge.Check();
        });

        test("incomplete SPT packages and missing .NET are refused", () =>
        {
            using var game = SptGame();
            var installer = new SptInstaller(game.Root, _ => { });
            installer.Validate(SptPkg(game));
            Throws<PackageException>(() => installer.Validate(Pkg(game, "bad", ("SPT_Runtime/readme.txt", "x"))));
            Throws<PackageException>(() => installer.Validate(SptPkg(game, ("SPT_Runtime/SPT.Server.runtimeconfig.json", Runtime("99.0.0")))));
            Throws<PackageException>(() => installer.Validate(SptPkg(game, ("EscapeFromTarkov.exe", "x"))));
        });
    }

    private static string Runtime(string version) => $$"""{"runtimeOptions":{"frameworks":[{"name":"Microsoft.NETCore.App","version":"{{version}}"}]} }""";

    private static async Task<SptCheck> Spt(params (string Version, bool Prerelease)[] releases) => await Spt(releases, json => json);

    private static async Task<SptCheck> Spt((string Version, bool Prerelease)[] releases, Func<string, string> change)
    {
        var json = "[" + string.Join(',', releases.Select(release => $$"""
            {"tag_name":"{{release.Version}}","html_url":"https://github.com/SP-Tushonka/build/releases/tag/{{release.Version}}","body":"notes","draft":false,"prerelease":{{(release.Prerelease ? "true" : "false")}},
             "assets":[{"name":"SPT-{{release.Version}}-48982-e29211c.7z","size":700,"digest":"sha256:{{new string('a', 64)}}","browser_download_url":"https://github.com/SP-Tushonka/build/releases/download/{{release.Version}}/SPT-{{release.Version}}-48982-e29211c.7z"}]}
            """)) + "]";
        return await new SptReleases(new HttpClient(new FakeHttp(_ => FakeHttp.Json(change(json))))).CheckAsync("5.0.0", "1.3.5.1.48982", default);
    }

    private static GameFolder SptGame()
    {
        var game = new GameFolder();
        foreach (var file in new[] { "SPT_Runtime/SPT.Server.exe", "winhttp.dll", "SPT_Runtime/SPT_Data/configs/core.json", "SPT_Runtime/SPT_Data/configs/http.json" }) game.Write(file, "old");
        game.Write("SPT_Runtime/user/profiles/p.json", "profile");
        game.Write("BepInEx/plugins/M/m.dll", "mod");
        var hash = Convert.ToHexString(System.IO.Hashing.XxHash3.Hash("old"u8));
        game.Write("SPT_Runtime/SPT_Data/checks.dat", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""[{"Path":"configs/core.json","Hash":"{{hash}}"},{"Path":"configs/http.json","Hash":"{{hash}}"}]""")));
        return game;
    }

    private static Package SptPkg(GameFolder game, params (string Path, string Content)[] extra)
    {
        var files = new Dictionary<string, string>
        {
            ["SPT_Runtime/SPT.Server.exe"] = "new", ["SPT_Runtime/SPT_Data/checks.dat"] = "W10=", ["SPT_Runtime/SPT_Data/configs/core.json"] = "new",
            ["SPT_Runtime/SPT_Data/configs/http.json"] = "{}", ["SPT_Runtime/SPT.Server.runtimeconfig.json"] = Runtime("10.0.0"), ["dotnet/added.dll"] = "new", ["winhttp.dll"] = "new",
        };
        foreach (var (path, content) in extra) files[path] = content;
        var source = Pkg(game, "spt", files.Select(file => (file.Key, file.Value)).ToArray());
        var staging = game.Full(SptInstaller.Staging + "/files");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(Path.GetDirectoryName(staging)!);
        Directory.Move(source.Directory, staging);
        return source with { Directory = staging };
    }

    private static InstalledMod Mod(string guid, string version = "1.0.0", bool server = false, string? dll = null) =>
        new(guid, guid, version, server, dll is null ? [] : [dll]);

    private static ForgeClient Forge(FakeHttp http) => new(new HttpClient(http) { BaseAddress = new("https://sp-mod.com/api/v0/") });

    public static byte[] Zip(params (string Name, string Content, int Attributes)[] entries)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content, attributes) in entries)
            {
                var entry = zip.CreateEntry(name);
                entry.ExternalAttributes = attributes;
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return bytes.ToArray();
    }

    private static Package Fetch(byte[] content, string directory, long? size = null, string link = "https://example.test/a", HttpStatusCode status = HttpStatusCode.OK, string? sha256 = null)
    {
        Directory.CreateDirectory(directory);
        var http = new HttpClient(new FakeHttp(request => new(status) { Content = new ByteArrayContent(content), RequestMessage = request }));
        return new PackageFetcher(http).FetchAsync(new Uri(link), size, directory, default, sha256).GetAwaiter().GetResult();
    }

    private static Package Pkg(GameFolder game, string name, params (string Path, string Content)[] files)
    {
        var directory = game.Full("packages/" + Guid.NewGuid().ToString("N") + name);
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory, path))!);
            File.WriteAllText(Path.Combine(directory, path), content);
        }
        return new Package(directory, files.Select(file => file.Path).ToList());
    }

    private static InstallPlan Install(GameFolder game, InstalledMod mod, Package newer, Package? older, params string[] otherDlls)
    {
        var installer = new ModInstaller(game.Root, _ => { });
        var plan = installer.Plan(mod, newer, older, otherDlls);
        installer.Apply(mod, plan, newer);
        return plan;
    }
}

/// <summary>Forge where every mod has version 1.0.0 installed and 1.1.0 available.</summary>
sealed class FakeForge : IDisposable
{
    public readonly GameFolder Game = new();
    public readonly Dictionary<string, byte[]> Packages = [];
    public readonly FakeHttp Http;
    public readonly UpdateService Service;
    public Action? OnDownload;
    public bool Down;
    public string Dependencies = "[]", SptReleases = "[]";
    public (string Mod, string UpdatedMod)? BlockedByUpdate;
    private readonly string[] _mods;

    public FakeForge(params string[] mods)
    {
        _mods = mods;
        foreach (var mod in mods)
        {
            Packages[mod + "/1.0.0"] = UpdateTests.Zip(($"BepInEx/plugins/{mod}/x.dll", "old", 0));
            Packages[mod + "/1.1.0"] = UpdateTests.Zip(($"BepInEx/plugins/{mod}/x.dll", "new", 0));
        }
        Http = new FakeHttp(Answer);
        var http = new HttpClient(Http) { BaseAddress = new("https://sp-mod.com/api/v0/") };
        Service = new UpdateService(new ForgeClient(http), new SptReleases(http), new PackageFetcher(http), new ModInstaller(Game.Root, _ => { }), new SptInstaller(Game.Root, _ => { }), Game.Root, "5.0.0", "1.3.5.1.48982",
            () => mods.Select(mod => new InstalledMod(mod, mod, "1.0.0", true, [])), _ => { });
    }

    public void Check() => Service.CheckAsync(default).GetAwaiter().GetResult();
    public IReadOnlyList<InstallOutcome> Install(params string[] guids) => Service.InstallAsync(guids, default).GetAwaiter().GetResult();
    public void Dispose() => Game.Dispose();

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        if (request.RequestUri!.Host == "api.github.com") return FakeHttp.Json(SptReleases);
        if (Down) return new(HttpStatusCode.ServiceUnavailable);
        var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
        if (path.StartsWith("/dl/"))
        {
            OnDownload?.Invoke();
            return Packages.TryGetValue(path[4..], out var package) ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(package) } : new(HttpStatusCode.NotFound);
        }
        if (path.Contains("/dependencies?")) return FakeHttp.Json($$"""{"data":{{Dependencies}} }""");
        if (path.Contains("/versions?"))
        {
            var mod = _mods[int.Parse(path.Split('/')[4])];
            return FakeHttp.Json($$"""{"data":[{"version":"1.0.0","description":"","link":"https://sp-mod.com/dl/{{mod}}/1.0.0","content_length":null}]}""");
        }
        var installed = path.Split("mods=")[1].Split('&')[0].Split(',').Select(entry => entry.Split(':')).ToList();
        string Current(string[] entry) => $$"""{"mod_id":{{Array.IndexOf(_mods, entry[0])}},"guid":"{{entry[0]}}","name":"{{entry[0]}}","slug":"s","version":"{{entry[1]}}"}""";
        var blocked = installed.Where(entry => entry[0] == BlockedByUpdate?.Mod && installed.Any(other => other[0] == BlockedByUpdate?.UpdatedMod && other[1] == "1.1.0")).ToList();
        var updates = installed.Where(entry => entry[1] == "1.0.0").Except(blocked).Select(entry =>
            $$"""{"current_version":{{Current(entry)}},"recommended_version":{"version":"1.1.0","link":"https://sp-mod.com/dl/{{entry[0]}}/1.1.0","content_length":null} }""");
        return FakeHttp.Json($$"""{"data":{"updates":[{{string.Join(',', updates)}}],"blocked_updates":[{{string.Join(',', blocked.Select(entry => $$"""{"current_version":{{Current(entry)}},"block_reason":"chain_dependency_conflict"}"""))}}],"up_to_date":[{{string.Join(',', installed.Where(entry => entry[1] != "1.0.0").Select(Current))}}],"incompatible_with_spt":[]} }""");
    }
}
