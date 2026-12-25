using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hub.Forwarding;

/// <summary>Дополнительный получатель и правило: какие сообщения из источника отправлять и сюда.</summary>
public sealed class Route
{
    public long Chat { get; set; }
    public string Title { get; set; } = "";
    public HashSet<string> Types { get; set; } = MsgTypes.Full();
    public List<string> Include { get; set; } = [];
    public List<string> Exclude { get; set; } = [];
}

/// <summary>Настройки пересылки.</summary>
public sealed class Settings
{
    public long Source { get; set; }
    public long Target { get; set; }
    public string SourceSearch { get; set; } = "";
    /// <summary>Папка Telegram и её чаты для пакета. Пустой список — все чаты папки.</summary>
    public string Folder { get; set; } = "";
    public List<long> FolderChats { get; set; } = [];
    /// <summary>В главном окне выбраны чаты папки, а не один источник.</summary>
    public bool UseFolder { get; set; }

    public int BatchSize { get; set; } = 50;
    public double BatchPause { get; set; } = 30;
    public double ChatPause { get; set; } = 30;
    public bool MarkRead { get; set; }
    public HashSet<string> Types { get; set; } = MsgTypes.Full();
    public bool Copy { get; set; }
    public TextRules Rules { get; set; } = new();
    public bool SkipDuplicates { get; set; }
    public bool KeepReplies { get; set; }
    public DateOnly? DateFrom { get; set; }
    public DateOnly? DateTo { get; set; }
    public List<string> Include { get; set; } = [];
    public List<string> Exclude { get; set; } = [];
    public List<Route> Routes { get; set; } = [];

    public bool Notify { get; set; }
    /// <summary>me — «Избранное», @username или id чата.</summary>
    public string NotifyTo { get; set; } = "me";
    [JsonIgnore] public string BotToken { get; set; } = "";
    public string BotTokenProtected { get; set; } = "";

    public bool AutoFolder { get; set; }
    public bool AutoLive { get; set; }
    public double LiveInterval { get; set; } = 60;
    /// <summary>Не давать компьютеру заснуть и в живом режиме. Обычная пересылка не даёт никогда.</summary>
    public bool LiveAwake { get; set; }
    /// <summary>Запускать пересылку при входе в Windows.</summary>
    public bool AtLogon { get; set; }

    /// <summary>Папка версии на Python, откуда перенесены настройки: следим, чтобы обе программы не работали вместе.</summary>
    public string PythonFolder { get; set; } = "";
    /// <summary>Время файла прогресса той версии, который уже перенесён.</summary>
    public DateTime PythonStateAt { get; set; }
    /// <summary>Папка прежней программы пересылки, откуда перенесён прогресс.</summary>
    public string OldFolder { get; set; } = "";
    /// <summary>Время её файла прогресса, который уже перенесён.</summary>
    public DateTime OldStateAt { get; set; }

    public static JsonSerializerOptions Json => AppSettings.Json;

    public Filter MainFilter() => new([.. Types.Count == 0 ? MsgTypes.Full() : Types], DateFrom, DateTo, Include, Exclude);
    /// <summary>Правило дополнительного получателя: свои типы и слова, даты общие.</summary>
    public Filter RouteFilter(Route r) => new([.. r.Types.Count == 0 ? MsgTypes.Full() : r.Types], DateFrom, DateTo, r.Include, r.Exclude);

    public Settings Clone()
    {
        var c = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, Json), Json)!;
        c.BotToken = BotToken;
        return c;
    }

    /// <summary>Что отличается от обычной пересылки — для шапки окна.</summary>
    public List<string> Summary()
    {
        var o = new List<string>();
        if (Routes.Count > 0) o.Add($"доп. получателей: {Routes.Count}");
        if (Copy) o.Add("копирование без пометки «Переслано из…»");
        var f = MainFilter();
        if (!f.IsEmpty) o.Add("фильтр: " + f.Describe());
        if (SkipDuplicates) o.Add("без дублей");
        if (KeepReplies) o.Add("с ответами");
        return o;
    }
}
