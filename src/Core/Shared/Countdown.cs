namespace Hub;

/// <summary>Пауза с обратным отсчётом, общая для обеих вкладок.</summary>
public static class Countdown
{
    /// <param name="show">получает, сколько осталось: сразу и потом раз в секунду</param>
    public static async Task Wait(double seconds, Action<string> show, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        show(Fmt.Left(seconds));
        var started = Environment.TickCount64;
        // await using ждёт конца последнего вызова: отсчёт не перепишет то, что появится в строке состояния после паузы
        await using var tick = new Timer(_ =>
        {
            var left = Math.Ceiling(seconds - (Environment.TickCount64 - started) / 1000.0 - 0.1);   // запоздавший вызов не съест последнюю секунду
            if (left > 0) show(Fmt.Left(left));
        }, null, 1000, 1000);
        await delay(TimeSpan.FromSeconds(seconds), ct);
    }
}
