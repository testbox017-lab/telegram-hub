namespace Hub.Dedup;

/// <summary>Версия на Python осталась на ПК и работает по своему расписанию. Её файлы только читаем и копируем,
/// а удаляем, лишь пока она не запущена.</summary>
public static class PythonLink
{
    /// <summary>Блокировка на время удаления. Нет папки — нечего и держать.</summary>
    public static IDisposable? Hold(string folder) =>
        folder == "" || !Directory.Exists(folder) ? null : FileLock.TryTake(Path.Combine(folder, "dedup.lock")) ?? throw new PythonBusyException();

    /// <summary>Id сообщений, которые та версия уже удалила.</summary>
    public static HashSet<int> Deleted(string folder, long chat) => Directory.Exists(folder) ? [.. Stats.Deleted(folder, chat).Select(r => r.Id)] : [];
}

/// <summary>Прежняя программа сейчас работает: удалять одновременно нельзя, иначе могут пропасть обе копии.</summary>
public sealed class PythonBusyException(string what = "версия на Python") : Exception(
    $"Сейчас открыта или работает {what}. Удалять одновременно нельзя: каждая может удалить ту копию, которую оставила другая. Закройте её и повторите");
