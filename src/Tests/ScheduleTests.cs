namespace Hub.Tests;

public sealed class ScheduleTests
{
    private const string Exe = @"D:\Папка & имя\TelegramHub.exe", Folder = @"D:\Папка & имя";
    private static readonly DateTime Now = new(2026, 12, 25, 14, 30, 0);

    [Fact]
    public void Daily_task_starts_in_the_future()
    {
        var xml = Schedule.Daily(new(13, 0), Exe, "--auto dedup", true, Now);
        Assert.Contains("2026-12-26T13:00:00", xml);
        Assert.Contains("2026-12-25T15:00:00", Schedule.Daily(new(15, 0), Exe, "", false, Now));
        Assert.Equal("каждый день в 13:00", Schedule.Describe(xml));
        Assert.True(Schedule.Runs(xml, Folder));
        Assert.False(Schedule.Runs(xml, @"D:\Папка"));   // похожее начало пути — другая программа
        Assert.False(Schedule.Runs("не задача", Folder));
    }

    /// <summary>Задача, которую сделала schtasks: так её отдаёт прежняя программа пересылки.</summary>
    [Fact]
    public void Old_schedule_is_kept()
    {
        const string old = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><TimeTrigger><Repetition><Interval>PT3H</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition><StartBoundary>2026-11-01T10:15:00</StartBoundary><Enabled>true</Enabled></TimeTrigger></Triggers>
              <Settings><Enabled>true</Enabled></Settings>
              <Actions><Exec><Command>"D:\Старая\TelegramForwarder.exe"</Command><Arguments>--auto</Arguments></Exec></Actions>
            </Task>
            """;
        Assert.True(Schedule.Runs(old, @"D:\Старая\"));
        Assert.False(Schedule.Runs(old.Replace("<Settings><Enabled>true", "<Settings><Enabled>false"), @"D:\Старая"));
        var mine = Schedule.Same(old, Exe, "--auto forward", false, Now)!;
        Assert.Equal("каждые 3 ч", Schedule.Describe(mine));
        Assert.True(Schedule.Runs(mine, Folder));
        Assert.Contains("--auto forward", mine);
        var daily = Schedule.Same(Schedule.Daily(new(9, 5), @"D:\Старая\a.exe", "", true, Now), Exe, "", true, Now)!;
        Assert.Equal("каждый день в 09:05", Schedule.Describe(daily));
        Assert.Null(Schedule.Same(old.Replace("PT3H", "PT5M"), Exe, "", false, Now));   // непонятное не угадываем
    }
}
