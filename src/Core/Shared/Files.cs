using System.Text;

namespace Hub;

/// <summary>Файл программы не удалось записать (диск, права, антивирус). Не IOException, чтобы не путать с обрывом сети.</summary>
public sealed class SaveException(string message, Exception inner) : Exception(message, inner);

/// <summary>Файл программы испорчен и не читается: продолжать нельзя, иначе потеряются данные.</summary>
public sealed class BrokenFileException(string message) : Exception(message);

public static class Files
{
    /// <summary>Запись через временный файл: при выключении ПК посреди записи остаётся либо старый файл, либо новый,
    /// но никогда не обрезанный. Файл, на миг занятый антивирусом или OneDrive, ждём.</summary>
    public static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        try
        {
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                f.Write(new UTF8Encoding(false).GetBytes(text));
                f.Flush(flushToDisk: true);
            }
            Retry(() => File.Move(tmp, path, overwrite: true));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SaveException($"не удалось записать {Path.GetFileName(path)}: {e.Message}", e);
        }
    }

    /// <summary>Содержимое файла или null, если файла нет. Занятый файл — не пустой: ждём и читаем снова.</summary>
    public static string? Read(string path)
    {
        string? text = null;
        Retry(() => text = File.Exists(path) ? File.ReadAllText(path) : null);
        return text;
    }

    private static void Retry(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 19) { Thread.Sleep(250); }
        }
    }
}

/// <summary>Журнал telegram.log: 5 МБ × 3 прежних файла.</summary>
public sealed class LogFile(string path)
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private const int Backups = 3;
    private readonly Lock _lock = new();

    public string Path => path;

    public void Write(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_lock)
        {
            try
            {
                Rotate();
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text.Trim()}\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // журнал не важнее работы
        }
    }

    private void Rotate()
    {
        if (!File.Exists(path) || new FileInfo(path).Length < MaxBytes) return;
        for (var i = Backups; i > 0; i--)
        {
            var from = i == 1 ? path : $"{path}.{i - 1}";
            if (File.Exists(from)) File.Move(from, $"{path}.{i}", overwrite: true);
        }
    }
}

public static class Fmt
{
    public static string Size(long bytes) => bytes >= 1L << 30 ? $"~{bytes / 1073741824.0:0.0} ГБ" : $"~{bytes / 1048576.0:0} МБ";

    public static string Duration(double seconds)
    {
        var s = (long)Math.Max(0, seconds);
        return s < 60 ? $"{s} с" : s < 3600 ? $"{s / 60} мин {s % 60:00} с" : $"{s / 3600} ч {s % 3600 / 60:00} мин";
    }

    /// <summary>Для обратного отсчёта: секунды видны и тогда, когда ждать часы.</summary>
    public static string Left(double seconds) => seconds < 3600 ? Duration(seconds) : $"{Duration(seconds)} {(long)seconds % 60:00} с";
}

/// <summary>Блокировка одного байта файла: так же, как forwarder.lock и dedup.lock в прежних программах, поэтому программы видят друг друга.</summary>
public sealed class FileLock : IDisposable
{
    private readonly FileStream _file;
    private FileLock(FileStream file) => _file = file;

    /// <param name="create">false — файл чужой программы: только открыть, если он есть</param>
    public static FileLock? TryTake(string path, bool create = true)
    {
        FileStream? f = null;
        try
        {
            f = new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (!OperatingSystem.IsMacOS()) f.Lock(0, 1);
            return new FileLock(f);
        }
        catch (IOException) { f?.Dispose(); return null; }
    }

    public void Dispose() => _file.Dispose();
}
