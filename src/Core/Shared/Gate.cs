namespace Hub;

/// <summary>Общая очередь запросов к Telegram. Обе вкладки работают через одно подключение: запросы идут по одному,
/// просьбу «подождите N секунд» выполняют обе, а подключается заново только та, что первой заметила обрыв.</summary>
public sealed class Gate(Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly SemaphoreSlim _turn = new(1, 1), _changes = new(1, 1);
    private long _until;        // до какого времени Telegram просил подождать
    private int _connection;    // номер подключения: растёт после каждого переподключения

    private sealed class Release(SemaphoreSlim s) : IDisposable
    {
        private SemaphoreSlim? _s = s;
        public void Dispose() => Interlocked.Exchange(ref _s, null)?.Release();
    }

    /// <summary>Право на один запрос. Connection — номер подключения, через которое он пойдёт.</summary>
    public sealed class Turn : IDisposable
    {
        private readonly IDisposable _release;
        internal Turn(IDisposable release, int connection) => (_release, Connection) = (release, connection);
        public int Connection { get; }
        public void Dispose() => _release.Dispose();
    }

    /// <param name="wait">получает, сколько ещё ждать, если Telegram просил подождать другую вкладку</param>
    public async Task<Turn> Enter(CancellationToken ct, Action<string>? wait = null)
    {
        while (true)
        {
            await _turn.WaitAsync(ct);
            var left = Interlocked.Read(ref _until) - Environment.TickCount64;
            if (left <= 0) return new(new Release(_turn), _connection);
            _turn.Release();
            wait?.Invoke(Fmt.Duration(left / 1000.0));
            await _delay(TimeSpan.FromMilliseconds(Math.Min(left, 1000)), ct);
        }
    }

    /// <summary>Telegram просит подождать. Возвращает метку для Resume.</summary>
    public long Pause(double seconds)
    {
        var until = Environment.TickCount64 + (long)(seconds * 1000);
        for (var now = Interlocked.Read(ref _until); now < until; now = Interlocked.Read(ref _until))
            if (Interlocked.CompareExchange(ref _until, until, now) == now) return until;
        return 0;
    }

    /// <summary>Тот, кто получил просьбу, её выполнил. Более долгую просьбу другой вкладки это не отменяет.</summary>
    public void Resume(long pause) => Interlocked.CompareExchange(ref _until, 0, pause);

    /// <summary>Подключается заново, если другая вкладка этого ещё не сделала. Не удалось — исключение.</summary>
    /// <param name="failed">номер подключения, на котором случился обрыв</param>
    public async Task Reconnect(int failed, Func<Task> connect, CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            if (_connection != failed) return;
            await connect().WaitAsync(TimeSpan.FromSeconds(45), ct);
            _connection++;
        }
        finally { _turn.Release(); }
    }

    /// <summary>Отправка порции и удаление не идут одновременно: одно ждёт конца другого.</summary>
    /// <param name="wait">вызывается, если придётся подождать</param>
    public async Task<IDisposable> Exclusive(CancellationToken ct, Action? wait = null)
    {
        if (!_changes.Wait(0, ct))
        {
            wait?.Invoke();
            await _changes.WaitAsync(ct);
        }
        return new Release(_changes);
    }
}
