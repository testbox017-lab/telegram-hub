using System.Text;

namespace Hub.App;

/// <summary>Самопроверка собранного .exe: TelegramHub.exe --selftest файл. Аккаунт и настройки не трогает.</summary>
public static class SelfTest
{
    public static int Run(string report)
    {
        var o = new StringBuilder();
        var ok = true;
        void Step(string name, Action check)
        {
            try { check(); o.AppendLine("OK   " + name); }
            catch (Exception e) { ok = false; o.AppendLine($"FAIL {name}: {e}"); }
        }
        static void Must(bool x) { if (!x) throw new InvalidOperationException("не совпало"); }

        var dir = Directory.CreateTempSubdirectory("dedup").FullName;
        Step("шифрование ключей (DPAPI)", () => { Must(Dpapi.Unprotect(Dpapi.Protect("ключ")) == "ключ"); Must(Dpapi.Unprotect("AAAA") == null); });
        Step("настройки", () =>
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"), Dpapi.Protect, Dpapi.Unprotect);
            store.Save(new() { ApiId = 5, ApiHash = "секрет", Dedup = { Types = [D.Kind.Photo] } });
            Must(store.Load() is { ApiId: 5, ApiHash: "секрет", Dedup.Types: [D.Kind.Photo] } && !File.ReadAllText(Path.Combine(dir, "settings.json")).Contains("секрет"));
            File.Delete(Path.Combine(dir, "settings.json"));
        });
        Step("база сообщений (SQLite из Windows)", () =>
        {
            var store = new D.Store(dir, 72);
            var c = store.Load(-1);
            (c.LastId, c.Files[7]) = (7, new(D.Kind.Photo, 1, 2, 0, "имя", DateTime.UnixEpoch, 3, 4, ulong.MaxValue, "ab", 5));
            store.Save(-1, c);
            Must(store.Load(-1) is { LastId: 7 } b && b.Files[7] == c.Files[7]);
        });
        Step("блокировка второй копии", () =>
        {
            var path = Path.Combine(dir, "dedup.lock");
            using (var first = FileLock.TryTake(path)) { Must(first != null); Must(FileLock.TryTake(path) == null); }
            using var again = FileLock.TryTake(path);
            Must(again != null);
        });
        Step("прежние программы", () =>
        {
            Must(!OldRunning.Forwarder(dir) && !OldRunning.Dedup(dir));
            using (OldRunning.HoldDedup(dir)) Must(OldRunning.Dedup(dir));
            Must(!OldRunning.Dedup(dir));
        });
        Step("задача Планировщика", () => System.Xml.Linq.XDocument.Parse(Schedule.Daily(new(13, 5), @"C:\Папка & имя\TelegramHub.exe", Autorun.Args(Topic.Dedup), true, DateTime.Now)));
        Step("библиотека Telegram", () =>
        {
            using var c = new WTelegram.Client(w => w switch { "api_id" => "1", "api_hash" => new string('0', 32), "session_pathname" => Path.Combine(dir, "t.session"), _ => null });
            Must(c.User == null);
        });
        Step("значки в трее", () =>
        {
            foreach (var (style, _, _) in TrayArt.Styles)
                foreach (var (_, at) in TrayArt.Samples)
                    for (var f = 0; f < TrayArt.Loop; f++) TrayArt.Draw(style, at(f), f, 16).Dispose();
        });
        Step("окно", () => { Program.NewApp(); Must(new Shell(dir, new(Path.Combine(dir, "t.log"))).Window.Content != null); });
        try { Directory.Delete(dir, true); } catch (IOException) { }
        File.WriteAllText(report, o.ToString());
        return ok ? 0 : 1;
    }
}
