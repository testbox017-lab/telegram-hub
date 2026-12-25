namespace Hub.Forwarding;

/// <summary>Версия на Python осталась на ПК и может работать. Перед каждой пересылкой забираем её прогресс, если он ушёл дальше,
/// и держим её файл блокировки: вместе обе программы прислали бы одно и то же дважды.</summary>
public static class PythonLink
{
    /// <summary>Блокировка на время пересылки. Running — версия на Python сейчас открыта, начинать нельзя.</summary>
    public static (IDisposable? Lock, bool Running) Begin(Settings cfg, State state, Action<string> say, Action saveSettings)
    {
        var folder = cfg.PythonFolder;
        if (folder == "" || !Directory.Exists(folder)) return (null, false);
        if (FileLock.TryTake(Path.Combine(folder, "forwarder.lock")) is not { } hold) return (null, true);
        try { Sync(cfg, state, say, saveSettings); }
        catch { hold.Dispose(); throw; }
        return (hold, false);
    }

    /// <summary>Переносит прогресс, если файл той версии изменился с прошлого раза (иначе «Начать заново» отменилось бы).</summary>
    public static void Sync(Settings cfg, State state, Action<string> say, Action saveSettings)
    {
        var file = new FileInfo(Path.Combine(cfg.PythonFolder, "state.json"));
        if (!file.Exists || file.LastWriteTimeUtc == cfg.PythonStateAt) return;
        var at = file.LastWriteTimeUtc;
        var n = state.Merge(new State(file.FullName));
        if (n > 0) say($"Перенесён прогресс из версии на Python, чатов: {n}.");
        cfg.PythonStateAt = at;
        saveSettings();
    }
}

/// <summary>Прежняя программа пересылки на C#. Её файлы только читаем. Пока эта программа открыта, она держит файл блокировки той,
/// и та не запустится: вместе они прислали бы одно и то же дважды.</summary>
public sealed class OldLink : IDisposable
{
    private FileLock? _hold;

    /// <summary>false — та программа сейчас открыта.</summary>
    public bool Take(string folder)
    {
        if (_hold != null || folder == "") return true;
        var path = Path.Combine(folder, "forwarder.lock");
        return !File.Exists(path) || (_hold = FileLock.TryTake(path, create: false)) != null;
    }

    /// <summary>Забирает то, что та программа переслала с прошлого раза. Без изменений ничего не делает: иначе «Начать заново» отменилось бы.</summary>
    public static void Sync(Settings cfg, State state, SeenMedia seen, ReplyMap replies, Action<string> say, Action saveSettings)
    {
        var file = new FileInfo(Path.Combine(cfg.OldFolder == "" ? "нет" : cfg.OldFolder, "state.json"));
        if (cfg.OldFolder == "" || !file.Exists || file.LastWriteTimeUtc == cfg.OldStateAt) return;
        var at = file.LastWriteTimeUtc;
        // Сначала вспомогательное, потом прогресс: прервут посередине — следующий запуск повторит всё
        seen.Merge(Path.Combine(cfg.OldFolder, "media_seen.json"));
        replies.Merge(Path.Combine(cfg.OldFolder, "reply_map.tsv"));
        var n = state.Merge(new State(file.FullName));
        if (n > 0) say($"Перенесён прогресс из прежней программы пересылки, пар чатов: {n}.");
        cfg.OldStateAt = at;
        saveSettings();
    }

    public void Dispose()
    {
        _hold?.Dispose();
        _hold = null;
    }
}
