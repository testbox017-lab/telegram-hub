using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hub;

/// <summary>Настройки одной из прежних программ.</summary>
public sealed record OldSettings<T>(string Folder, int ApiId, string ApiHash, T Settings);

/// <summary>Перенос из двух прежних программ на C#. Их папки только читаются. Вход в аккаунт не переносится:
/// две программы с одним входом могут его сбросить.</summary>
public static class OldPrograms
{
    // По этим настройкам видно, чья это папка: .exe могли переименовать
    private const string ForwarderMark = "BatchPause", DedupMark = "MaxDupShare";

    public static bool IsForwarder(string folder) => Has(folder, ForwarderMark);
    public static bool IsDedup(string folder) => Has(folder, DedupMark);

    private static bool Has(string folder, string mark)
    {
        try { return Json(folder)?.ContainsKey(mark) == true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BrokenFileException) { return false; }
    }

    private static JsonObject? Json(string folder)
    {
        try { return Files.Read(Path.Combine(folder, "settings.json")) is { } text ? JsonNode.Parse(text) as JsonObject : null; }
        catch (JsonException e) { throw new BrokenFileException($"Файл настроек в папке {folder} испорчен: {e.Message}"); }
    }

    /// <summary>По этому имени программа из такой папки узнаёт, что она уже открыта. То же правило, что в прежних программах.</summary>
    public static string EventName(string program, string folder) => $@"Local\{program}-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(folder.TrimEnd('\\', '/').ToLowerInvariant())))[..16];

    /// <summary>Ищет прежние программы в соседних папках.</summary>
    public static (string? Forwarder, string? Dedup) Find(string appFolder)
    {
        string[] near;
        try { near = Directory.GetParent(appFolder.TrimEnd('\\', '/')) is { } p ? [.. p.EnumerateDirectories().Select(d => d.FullName).Order()] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null); }
        return (near.FirstOrDefault(IsForwarder), near.FirstOrDefault(IsDedup));
    }

    public static OldSettings<Forwarding.Settings> Forwarder(string folder, Func<string, string?> unprotect)
    {
        var o = Read<Forwarding.Settings>(folder, unprotect);
        o.Settings.BotToken = o.Settings.BotTokenProtected == "" ? "" : unprotect(o.Settings.BotTokenProtected) ?? "";
        o.Settings.OldFolder = folder;
        return o;
    }

    public static OldSettings<Dedup.Settings> Dedup(string folder, Func<string, string?> unprotect)
    {
        var o = Read<Dedup.Settings>(folder, unprotect);
        (o.Settings.OldFolder, o.Settings.LookFirst) = (folder, true);
        return o;
    }

    private static OldSettings<T> Read<T>(string folder, Func<string, string?> unprotect)
    {
        var json = Json(folder) ?? throw new BrokenFileException($"В папке {folder} нет settings.json");
        try
        {
            var hash = json["ApiHashProtected"]?.GetValue<string>() ?? "";
            return new(folder, json["ApiId"]?.GetValue<int>() ?? 0, hash == "" ? "" : unprotect(hash) ?? "", json.Deserialize<T>(AppSettings.Json)!);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BrokenFileException($"Файл настроек в папке {folder} не читается: {e.Message}"); }
    }

    private static readonly string[] DedupFiles = ["scan_*.db", "scan_*.db-journal", "dups_keep_*.json", "restored_*.json", "similar_seen_*.json",
        "deleted_*.csv", "duplicates_report_*.csv", "similar_*.csv", "watch_*.csv", "cross_*.csv"];

    /// <summary>Копирует всё, что прежняя программа дубликатов знает о группах: читать историю заново не придётся.
    /// Вызывать, пока она закрыта. Возвращает, сколько файлов скопировано.</summary>
    /// <param name="overwrite">первый перенос: недокопированное в прошлый раз заменить; иначе свои файлы не трогать</param>
    public static int CopyDedup(string from, string to, bool overwrite)
    {
        var n = 0;
        foreach (var mask in DedupFiles)
            foreach (var f in Directory.GetFiles(from, mask)) n += Copy(f, to, overwrite);
        var archive = Path.Combine(from, "archive");
        if (Directory.Exists(archive))
            foreach (var f in Directory.GetFiles(archive, "deleted_*.csv")) n += Copy(f, Path.Combine(to, "archive"), overwrite);
        return n;
    }

    private static int Copy(string file, string folder, bool overwrite)
    {
        var to = Path.Combine(folder, Path.GetFileName(file));
        if (File.Exists(to) && !overwrite) return 0;
        Directory.CreateDirectory(folder);
        File.Copy(file, to + ".tmp", true);
        File.Move(to + ".tmp", to, true);
        return 1;
    }

    /// <summary>Список чатов прежней пересылки того же вида: загружать его из Telegram заново не нужно.</summary>
    public static void CopyChats(string from, string to)
    {
        if (File.Exists(Path.Combine(from, "chats_cache.json"))) Copy(Path.Combine(from, "chats_cache.json"), to, false);
    }
}
