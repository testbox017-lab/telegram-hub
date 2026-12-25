namespace Hub.App;

public static class Program
{
    public const string Title = "Telegram: пересылка и дубликаты";
    public static string Version => typeof(Program).Assembly.GetName().Version!.ToString(3);

    /// <summary>Ветка updates открытого хранилища: только готовый .exe и update.json. Переменная среды — для проверки обновления.</summary>
    public static string UpdateSource => Environment.GetEnvironmentVariable("HUB_UPDATE_SOURCE")
        ?? "https://raw.githubusercontent.com/testbox017-lab/telegram-hub/updates/";

    /// <summary>Папка, где лежит .exe: рядом с ним все файлы программы.</summary>
    public static string Dir => Path.GetDirectoryName(Environment.ProcessPath)!;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--selftest", var report]) return SelfTest.Run(report);

        var auto = Array.IndexOf(args, "--auto") is >= 0 and var at ? args.ElementAtOrDefault(at + 1) == "dedup" ? Topic.Dedup : Topic.Forward : (Topic?)null;
        var log = new LogFile(Path.Combine(Dir, "telegram.log"));
        if (args is ["--install", var pid, .. var restart]) return Install.Run(int.Parse(pid), restart, log);
        // Имя зависит от папки: копии в разных папках — разные программы со своими настройками
        var name = OldPrograms.EventName("TelegramHub", Dir);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, name, out var first);
        using var forward = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-forward");
        using var dedup = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-dedup");
        if (!first)
        {
            // Уже открытая программа покажет окно или сама выполнит запуск по расписанию
            if (!args.Contains("--logon")) (auto switch { Topic.Forward => forward, Topic.Dedup => dedup, _ => show }).Set();
            return 2;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Write("Сбой: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { log.Write("Сбой в фоне: " + e.Exception); e.SetObserved(); };
        var app = NewApp();
        app.DispatcherUnhandledException += (_, e) =>
        {
            log.Write("Сбой окна: " + e.Exception);
            e.Handled = true;   // идущая работа важнее одного окна
            MessageBox.Show($"Ошибка: {e.Exception.Message}\n\nПодробности в файле telegram.log.", Title);
        };
        Shell shell;
        try { shell = new Shell(Dir, log); }
        catch (Exception e) when (e is BrokenFileException or SaveException or IOException or UnauthorizedAccessException)
        {
            log.Write("Запуск: " + e.Message);
            if (auto == null) MessageBox.Show(e.Message, Title);
            return 1;
        }
        var waits = ((EventWaitHandle, Action)[])[(show, shell.ShowWindow), (forward, () => shell.AutoWhileOpen(Topic.Forward)), (dedup, () => shell.AutoWhileOpen(Topic.Dedup))];
        var registered = waits.Select(w => ThreadPool.RegisterWaitForSingleObject(w.Item1, (_, _) => app.Dispatcher.BeginInvoke(w.Item2), null, -1, false)).ToList();
        app.SessionEnding += (_, _) => shell.Quit(install: false);   // выключение ПК: сделанное уже записано, а замену .exe могут прервать
        app.Startup += (_, _) => shell.Start(args, auto);
        var code = app.Run();
        foreach (var r in registered) r.Unregister(null);
        return code;
    }

    public static Application NewApp() => new() { ThemeMode = ThemeMode.System, ShutdownMode = ShutdownMode.OnExplicitShutdown };
}
