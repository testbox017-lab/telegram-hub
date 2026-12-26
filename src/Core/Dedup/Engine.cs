using System.Text.Json;
using TL;

namespace Hub.Dedup;

/// <summary>Куда программа пишет о ходе работы. В окне это журнал, полоса и строка состояния.</summary>
public interface IOutput
{
    void Say(string text);
    /// <summary>fraction от 0 до 1; null — сколько осталось, неизвестно.</summary>
    void Progress(double? fraction, string note);
    /// <summary>Не давать компьютеру заснуть от бездействия.</summary>
    void KeepAwake(bool on);
}

/// <summary>Вопрос перед удалением или возвратом.</summary>
/// <param name="Pairs">случайные пары «оставить / удалить», чтобы открыть и сравнить</param>
/// <param name="Alarm">сработал стоп-кран: спросить строже</param>
public sealed record Question(string Title, string Text, string Yes, IReadOnlyList<(string Keep, string Delete)> Pairs, bool Alarm = false);

/// <summary>Вопрос человеку. null вместо самой функции — спросить некого (расписание, команда с телефона).</summary>
public delegate Task<bool> Ask(Question q);

/// <summary>Вся работа программы: проверка, отчёты, удаление, наблюдение. Окон не знает.</summary>
public sealed partial class Engine(ITelegram tg, Settings cfg, string dir, IOutput output, Action<string> log, Action saveSettings)
{
    private readonly ITelegram _tg = tg;
    private readonly IOutput _out = output;
    private readonly Action<string> _log = log;
    private readonly string _dir = dir;
    /// <summary>Очередь запросов, общая с пересылкой.</summary>
    public Gate Gate { get => field ??= new(Delay); init; }
    /// <summary>Список чатов, общий с пересылкой.</summary>
    public ChatBook Book { get; init; } = new(Path.Combine(dir, "chats_cache.json"));
    /// <summary>Не даёт прежней программе на C# открыться, пока идёт удаление. Открыта — PythonBusyException.</summary>
    public Func<IDisposable?>? HoldOld { get; init; }

    public Settings Cfg { get; set; } = cfg;
    /// <summary>Пауза между запросами; в тестах — без ожидания.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    public Random Random { get; init; } = Random.Shared;
    /// <summary>Часы; в тестах их переводят вперёд.</summary>
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    private Store Store => new(_dir, Cfg.RecheckHours, Random);
    private List<string>? _heard;   // строки одного действия: для ответа в «Избранное»
    private void Say(string text)
    {
        _heard?.Add(text);
        _out.Say(text);
    }
    private Entry? EntryOf(MessageBase? m) => MessageInfo.Of(m, Cfg.TextMinLen);
    private string File(string name) => Path.Combine(_dir, name);

    private sealed class OnDispose(Action action) : IDisposable { public void Dispose() => action(); }

    private int _awake;
    private IDisposable Awake()
    {
        if (_awake++ == 0) _out.KeepAwake(true);
        return new OnDispose(() => { if (--_awake == 0) _out.KeepAwake(false); });
    }

    // ---------------------------------------------------------------- запросы к Telegram

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Запрос на чтение: при обрыве сети ждём её и повторяем, при сбоях Telegram — с нарастающей паузой.</summary>
    private Task<T> Call<T>(Func<Task<T>> request, CancellationToken ct) => Repeat(() => request().WaitAsync(CallTimeout, ct), ct);

    /// <summary>Действие, которое что-то меняет. «Стоп» не обрывает уже ушедший запрос: сначала узнаём итог, чтобы записать его.</summary>
    private Task<T> Act<T>(Func<Task<T>> request, CancellationToken ct) => Repeat(() =>
    {
        ct.ThrowIfCancellationRequested();
        return request().WaitAsync(CallTimeout);
    }, ct);

    private sealed class Requests(Engine e, CancellationToken ct) : IRequests { public Task<T> Call<T>(Func<Task<T>> request) => e.Call(request, ct); }

    private async Task<T> Repeat<T>(Func<Task<T>> attempt, CancellationToken ct)
    {
        for (var (trouble, drops) = (0, 0); ;)
        {
            Exception error;
            var turn = await Gate.Enter(ct, left => _out.Progress(null, $"Жду ещё {left}: так попросил Telegram"));
            try
            {
                var answer = await attempt();
                if (drops >= ManyDrops) Say("Telegram снова отвечает, продолжаю.");
                return answer;
            }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested) && Errors.Kind(e) != Trouble.None) { error = e; }
            finally { turn.Dispose(); }
            switch (Errors.Kind(error))
            {
                case Trouble.Flood:
                    var wait = ((RpcException)error).X + 1;
                    if (wait > 5) Say($"Telegram ограничил частоту запросов, пауза {Fmt.Duration(wait)}…");
                    var pauseAll = Gate.Pause(wait);
                    if (wait > 5) await Wait(wait, "Telegram ограничил частоту запросов, продолжу через", ct);
                    else await Delay(TimeSpan.FromSeconds(wait), ct);
                    Gate.Resume(pauseAll);
                    break;
                case Trouble.Network:
                    if (++drops == ManyDrops) Say($"Подключиться удаётся, но Telegram не отвечает на запрос, попыток: {drops}. Продолжаю пробовать, но реже.");
                    await WaitNetwork(error, turn.Connection, drops, ct);
                    break;
                default:
                    var pause = Math.Min(15 * Math.Pow(2, trouble++), 600);
                    _log($"Сбой Telegram: {error.Message}");
                    Say($"У Telegram временные неполадки, повторю через {Fmt.Duration(pause)}.");
                    await Wait(pause, "Неполадки у Telegram, повторю через", ct);
                    break;
            }
        }
    }

    /// <summary>Пауза с обратным отсчётом в строке состояния.</summary>
    private async Task Wait(double seconds, string what, CancellationToken ct)
    {
        await Countdown.Wait(seconds, left => _out.Progress(null, $"{what} {left}"), Delay, ct);
        _out.Progress(null, "Продолжаю…");
    }

    private const int ManyDrops = 5;   // столько обрывов подряд на одном запросе — уже не случайность

    /// <summary>Связь пропала: ждём сколько угодно, пока не вернётся, и подключаемся заново.</summary>
    /// <param name="drops">какой это обрыв подряд у одного запроса: с каждым разом ждём дольше</param>
    private async Task WaitNetwork(Exception error, int connection, int drops, CancellationToken ct)
    {
        _log($"Обрыв: {error.GetType().Name}: {error.Message}");
        var started = Environment.TickCount64;
        var said = false;
        for (var pause = Math.Min(Math.Pow(2, drops), 60); ; pause = Math.Min(pause * 2, 60))
        {
            await Delay(TimeSpan.FromSeconds(pause), ct);
            try
            {
                await Gate.Reconnect(connection, _tg.Reconnect, ct);
                if (said) Say($"Связь восстановлена (не было {Fmt.Duration((Environment.TickCount64 - started) / 1000.0)}), продолжаю.");
                return;
            }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested) && Errors.Kind(e) != Trouble.None)
            {
                _log($"Переподключение не удалось: {e.GetType().Name}: {e.Message}");
                if (!said) Say("Нет связи с Telegram. Жду, пока появится интернет…");
                said = true;
            }
        }
    }

    // ---------------------------------------------------------------- чаты

    public ChatList? SavedChats => Book.List;

    public async Task<ChatList> Chats(bool refresh, CancellationToken ct)
    {
        if (!refresh && SavedChats is { } saved) return saved;
        Say("Загружаю из Telegram список групп и каналов…");
        var list = await _tg.LoadChats(new Requests(this, ct));
        Book.Replace(list);
        Say($"Загружено групп и каналов: {list.Chats.Count(c => !c.IsBot)}.");
        return list;
    }

    /// <summary>Группа со свежими правами. null — не открылась (причина в журнале).</summary>
    public async Task<Chat?> Open(long id, CancellationToken ct)
    {
        if (id == 0) return null;
        var saved = (await Chats(false, ct)).ById(id) ?? (await Chats(true, ct)).ById(id);
        if (saved == null) { Say($"Группа {id} не найдена в вашем списке. Выберите её заново."); return null; }
        return await Open(saved.Peer, saved.Name, ct);
    }

    /// <summary>Та же группа со свежими правами: их могли дать или забрать, а саму группу преобразовать. Не открылась — прежние сведения.</summary>
    public async Task<Chat> Refresh(Chat chat, CancellationToken ct) => await Open(chat.Peer, chat.Title, ct) ?? chat;

    private async Task<Chat?> Open(InputPeer peer, string name, CancellationToken ct)
    {
        try
        {
            if (await Call(() => _tg.Open(peer), ct) is not { } chat) Say($"Не удалось открыть «{name}»: Telegram её не нашёл.");
            else return chat.MovedTo != null && await Call(() => _tg.Open(chat.MovedTo), ct) is { } moved ? Moved(chat, moved) : chat;
        }
        catch (RpcException e) when (!Errors.NeedsLogin(e)) { Say($"Не удалось открыть «{name}»: {Errors.Text(e)}."); }
        return null;
    }

    /// <summary>Обычную группу Telegram мог преобразовать в супергруппу: у неё новый id и своя история. Переходим на новую.</summary>
    private Chat Moved(Chat old, Chat now)
    {
        if (Cfg.Chat == old.Id) Cfg.Chat = now.Id;
        if (Cfg.Trash == old.Id) Cfg.Trash = now.Id;
        Book.Moved(old.Id, new(now.Id, now.Title, now.KindName, now.RawId, now.AccessHash));
        saveSettings();
        Say($"Группа «{old.Title}» стала супергруппой. Переключаюсь на неё: Telegram ведёт её историю заново, поэтому отчёт тоже нужен новый.");
        return now;
    }

    /// <summary>Сообщение себе в «Избранное». Сбой не останавливает работу.</summary>
    public async Task Notify(string text, CancellationToken ct)
    {
        var random = Random.NextInt64();
        try { await Act(async () => { await _tg.SendToSelf(MessageInfo.Cut(text, 4000), random); return true; }, ct); }
        catch (RpcException e) when (!Errors.NeedsLogin(e)) { if (e.Message != "RANDOM_ID_DUPLICATE") Say($"Не удалось написать в «Избранное»: {Errors.Text(e)}."); }
    }

    // ---------------------------------------------------------------- списки id в файлах

    /// <summary>Копии, с которых сняли «удалить». Не удаляются и после новых проверок.</summary>
    public HashSet<int> LoadKept(long chat) => LoadIds($"dups_keep_{chat}.json");
    public void SaveKept(long chat, IEnumerable<int> ids) => SaveIds($"dups_keep_{chat}.json", ids);

    private HashSet<int> LoadIds(string name)
    {
        try { return JsonSerializer.Deserialize<HashSet<int>>(Files.Read(File(name)) ?? "[]") ?? []; }
        // Молча считать список пустым нельзя: удалилось бы то, что человек просил оставить
        catch (JsonException e) { throw new BrokenFileException($"Файл {name} испорчен: {e.Message}"); }
    }

    private void SaveIds(string name, IEnumerable<int> ids) => Files.WriteAtomic(File(name), JsonSerializer.Serialize(ids.Order()));
}
