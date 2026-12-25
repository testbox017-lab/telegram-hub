using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hub.Dedup;

/// <summary>Настройки поиска и удаления дублей.</summary>
public sealed class Settings
{
    /// <summary>Выбранная группа.</summary>
    public long Chat { get; set; }
    public List<Kind> Types { get; set; } = [Kind.Video, Kind.Round, Kind.Gif];
    /// <summary>false — по ID файла, true — ещё и по размеру, длительности, разрешению и превью (видео, кружки, GIF и фото).</summary>
    public bool Loose { get; set; }
    public Keep Keep { get; set; } = Keep.Earliest;

    /// <summary>Канал-корзина; 0 — выключена.</summary>
    public long Trash { get; set; }

    // Что не удалять
    public bool CaptionCheck { get; set; } = true;
    public bool ProtectPinned { get; set; } = true;
    public bool ProtectReplied { get; set; } = true;
    public bool ProtectReactions { get; set; }
    public List<string> ProtectAuthors { get; set; } = [];
    /// <summary>Стоп-кран: больше стольких за раз — только со вторым вопросом. 0 — выключен.</summary>
    public int MaxDelete { get; set; } = 2000;
    /// <summary>Стоп-кран: доля дублей среди просмотренных файлов, %. 0 — выключен.</summary>
    public double MaxDupShare { get; set; } = 20;

    // Точность и скорость
    public int PhotoHashDist { get; set; } = 3;
    public int VideoHashDist { get; set; } = 8;
    public int PhotoSimilarDist { get; set; } = 3;
    public int TextMinLen { get; set; } = 20;
    /// <summary>Сколько групп показывать на экране за раз.</summary>
    public int MaxGroups { get; set; } = 300;
    public bool SimilarPremark { get; set; }
    public double HistoryWait { get; set; } = 0.3;
    public double DeleteWait { get; set; } = 0.3;
    public double SaveEvery { get; set; } = 60;
    public double RecheckHours { get; set; } = 72;
    public double WatchEvery { get; set; } = 30;
    public bool RemoteCommands { get; set; } = true;

    // Запуск по расписанию и вместе с Windows
    public string AutoAt { get; set; } = "13:00";
    public bool AutoDelete { get; set; }
    public bool AutoNotify { get; set; } = true;
    public bool WatchAtLogon { get; set; }
    public bool WatchDelete { get; set; }

    /// <summary>Папка версии на Python: пока та работает, ничего не удаляем.</summary>
    public string PythonFolder { get; set; } = "";
    /// <summary>Папка прежней программы дубликатов: пока та открыта, ничего не удаляем.</summary>
    public string OldFolder { get; set; } = "";
    /// <summary>Ещё не было ни одной проверки: до неё автоудаление только показывает найденное.</summary>
    public bool LookFirst { get; set; }

    public static JsonSerializerOptions Json => AppSettings.Json;

    [JsonIgnore] public HashSet<Kind> TypeSet => [.. Types];
    [JsonIgnore] public string CompareName => Loose ? "видео и фото — по размеру, разрешению и превью; остальное — по ID файла" : "по ID файла";
    [JsonIgnore] public string KeepName => Name(Keep);
    public static string Name(Keep k) => k switch { Keep.Newest => "самую новую копию", Keep.Largest => "самую большую копию", _ => "самую раннюю копию" };

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, Json), Json)!;
}
