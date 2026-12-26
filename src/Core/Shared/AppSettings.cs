using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hub;

/// <summary>Значок в трее: кольцо хода, меняется весь, два столбика, метка в углу.</summary>
public enum TrayStyle { Ring, Whole, Bars, Badge }

/// <summary>Всё, что хранится в settings.json: общее и по вкладкам.</summary>
public sealed class AppSettings
{
    public int ApiId { get; set; }
    [JsonIgnore] public string ApiHash { get; set; } = "";
    /// <summary>api_hash и токен бота на диске зашифрованы (Windows: DPAPI, ключ пользователя).</summary>
    public string ApiHashProtected { get; set; } = "";
    /// <summary>Размер шрифта журнала в главном окне.</summary>
    public double LogFontSize { get; set; } = 14;
    /// <summary>Ставить новые версии без вопроса.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Каким значком показывать работу в трее.</summary>
    public TrayStyle TrayStyle { get; set; } = TrayStyle.Ring;
    public bool TrayHintShown { get; set; }
    /// <summary>Открыта вкладка «Дубликаты».</summary>
    public bool DedupTab { get; set; }

    /// <summary>Папка Telegram, куда в прошлый раз добавляли подписки.</summary>
    public string SubscriptionsFolder { get; set; } = "";

    public Forwarding.Settings Forward { get; set; } = new();
    public Dedup.Settings Dedup { get; set; } = new();

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() },
    };
}

/// <summary>Чтение и запись settings.json. protect/unprotect — шифрование ключей (в Windows DPAPI).</summary>
public sealed class SettingsStore(string path, Func<string, string> protect, Func<string, string?> unprotect)
{
    private readonly Lock _lock = new();   // записать может и окно, и работа в любой из вкладок
    public bool Exists => File.Exists(path);

    public AppSettings Load()
    {
        var text = Files.Read(path);
        if (text == null) return new();
        AppSettings s;
        try { s = JsonSerializer.Deserialize<AppSettings>(text, AppSettings.Json) ?? new(); }
        catch (JsonException e) { throw new BrokenFileException($"Файл настроек {Path.GetFileName(path)} испорчен: {e.Message}"); }
        s.ApiHash = s.ApiHashProtected == "" ? "" : unprotect(s.ApiHashProtected) ?? "";
        s.Forward.BotToken = s.Forward.BotTokenProtected == "" ? "" : unprotect(s.Forward.BotTokenProtected) ?? "";
        return s;
    }

    public void Save(AppSettings s)
    {
        lock (_lock)
        {
            s.ApiHashProtected = s.ApiHash == "" ? "" : protect(s.ApiHash);
            s.Forward.BotTokenProtected = s.Forward.BotToken == "" ? "" : protect(s.Forward.BotToken);
            Files.WriteAtomic(path, JsonSerializer.Serialize(s, AppSettings.Json));
        }
    }
}
