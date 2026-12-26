namespace Hub.App;

/// <summary>О чём запись в журнале и чья это работа.</summary>
public enum Topic { Common, Forward, Dedup, Chats }

public static class Topics
{
    public static string Title(this Topic t) => t switch { Topic.Forward => "Пересылка", Topic.Dedup => "Дубликаты", Topic.Chats => "Подписки", _ => "Общее" };
}

/// <summary>Работа одной вкладки: одно действие за раз и свой «Стоп». Вкладки работают одновременно, а подключение (Common) занимает обе.</summary>
public sealed class Lane(Shell shell, Topic topic) : F.IOutput, D.IOutput
{
    private CancellationTokenSource? _stop;

    public Topic Topic => topic;
    public Task Job { get; private set; } = Task.CompletedTask;
    public bool Running => _stop != null;
    /// <summary>Начать новое действие сейчас нельзя.</summary>
    public bool Busy => Running || (topic == Topic.Common ? shell.Forward.Running || shell.Dedup.Running || shell.Chats.Running : shell.Common.Running);
    /// <summary>Последнее сказанное, даже если в журнале оно ещё не показалось.</summary>
    public string LastLine { get; private set; } = "";
    /// <summary>Сделанная часть работы (0 — неизвестна) и строка состояния: их показывает значок в трее.</summary>
    public double Part { get; private set; }
    public string Note { get; private set; } = "";

    /// <summary>Новая строка состояния; в потоке окна.</summary>
    public event Action<string>? Noted;

    /// <summary>Запускает действие в фоне. done вызывается в потоке окна. false — занято, ничего не запущено.</summary>
    public bool Run(string name, Func<CancellationToken, Task> job, Action<bool>? done = null)
    {
        if (Busy || shell.Quitting) return false;
        var stop = _stop = new();
        shell.Window.Refresh();
        (Part, Note) = (0, name);
        shell.Window.SetStatus(topic, null, name);
        Job = Go();
        return true;

        async Task Go()
        {
            var ok = false;
            try
            {
                await Task.Run(() => job(stop.Token));
                ok = true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { Say("Остановлено."); }
            catch (Exception e) { shell.Explain(this, e); }
            _stop = null;
            stop.Dispose();
            if (shell.Quitting) return;
            shell.Window.EndJob(topic);
            done?.Invoke(ok);
        }
    }

    /// <summary>Работа, о конце которой стоит сказать, если окно спрятано.</summary>
    public bool Work(string name, Func<CancellationToken, Task> job, Action<bool>? done = null) => Run(name, job, ok =>
    {
        shell.TellIfHidden(LastLine);
        done?.Invoke(ok);
    });

    public void Stop() => _stop?.Cancel();

    // ---------------------------------------------------------------- вывод (из любого потока)

    public void Say(string text)
    {
        shell.Log(topic, text);
        Show(text);
    }

    private void Show(string text)
    {
        LastLine = text;
        shell.Window.Post(() => shell.Window.Journal.Add(topic, text));
    }

    /// <summary>То, что говорит пересылка: в файл журнала она пишет сама.</summary>
    void F.IOutput.Say(string text) => Show(text);
    void F.IOutput.Progress(double fraction, string note) => Status(fraction, note);
    public void Status(string text) => Status(null, text);
    void F.IOutput.EndProgress() => Status(0, "");
    public void Progress(double? fraction, string note) => Status(fraction, note);
    /// <summary>Общее для обеих частей.</summary>
    public void KeepAwake(bool on) => shell.Window.Post(() => Sleep.Prevent(on));

    private void Status(double? fraction, string text) => shell.Window.Post(() =>
    {
        if (!Running) return;
        (Part, Note) = (fraction ?? Part, text == "" ? Note : text);
        shell.Window.SetStatus(topic, fraction, text);
        Noted?.Invoke(text);
    });
}
