using System.Security;
using System.Xml;
using System.Xml.Linq;

namespace Hub;

/// <summary>Задачи Планировщика Windows в виде XML. Сам Планировщик здесь не трогаем.</summary>
public static class Schedule
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>Каждый день. Прошедшее сегодня время Windows приняла бы за пропуск и запустила бы задачу сразу, поэтому начало в будущем.</summary>
    /// <param name="wake">разбудить ради этого ПК</param>
    public static string Daily(TimeOnly at, string exe, string args, bool wake, DateTime now) => Xml($"""
        <CalendarTrigger>
          <StartBoundary>{Future(now.Date.Add(at.ToTimeSpan()), TimeSpan.FromDays(1), now):yyyy-MM-ddTHH:mm:ss}</StartBoundary>
          <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
        </CalendarTrigger>
        """, exe, args, wake);

    public static string Hourly(int hours, string exe, string args, DateTime now) => Xml($"""
        <TimeTrigger>
          <Repetition><Interval>PT{hours}H</Interval></Repetition>
          <StartBoundary>{now.AddHours(hours):yyyy-MM-ddTHH:mm:00}</StartBoundary>
        </TimeTrigger>
        """, exe, args, false);

    /// <summary>Задача выполнится и после пропуска (ПК был выключен), и от батареи.</summary>
    private static string Xml(string trigger, string exe, string args, bool wake) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="{Ns}">
          <Triggers>
        {trigger}
          </Triggers>
          <Principals>
            <Principal id="Author"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <StartWhenAvailable>true</StartWhenAvailable>
            <WakeToRun>{(wake ? "true" : "false")}</WakeToRun>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(exe)}</Command>
              <Arguments>{SecurityElement.Escape(args)}</Arguments>
              <WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exe))}</WorkingDirectory>
            </Exec>
          </Actions>
        </Task>
        """;

    private static DateTime Future(DateTime at, TimeSpan step, DateTime now)
    {
        while (at <= now) at += step;
        return at;
    }

    /// <summary>Задача включена и запускает программу из этой папки.</summary>
    public static bool Runs(string xml, string folder)
    {
        if (folder == "" || Parse(xml) is not { } t) return false;
        var command = t.Descendants(Ns + "Command").FirstOrDefault()?.Value.Trim().Trim('"') ?? "";
        return command.StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase)
            && t.Element(Ns + "Settings")?.Element(Ns + "Enabled")?.Value != "false";
    }

    /// <summary>То же расписание, но запускает нашу программу. null — расписание непонятное.</summary>
    public static string? Same(string xml, string exe, string args, bool wake, DateTime now) => When(xml) switch
    {
        (TimeOnly at, _) => Daily(at, exe, args, wake, now),
        (_, int hours) => Hourly(hours, exe, args, now),
        _ => null,
    };

    /// <summary>Расписание словами.</summary>
    public static string Describe(string xml) => When(xml) switch { (TimeOnly at, _) => $"каждый день в {at:HH:mm}", (_, int h) => $"каждые {h} ч", _ => "по расписанию" };

    private static (TimeOnly? At, int? Hours) When(string xml)
    {
        if (Parse(xml)?.Element(Ns + "Triggers")?.Elements().ToList() is not [var trigger]) return default;
        try
        {
            if (trigger.Element(Ns + "Repetition")?.Element(Ns + "Interval")?.Value is { } every)
                return XmlConvert.ToTimeSpan(every) is { TotalHours: >= 1 and <= 23 } t ? (null, (int)t.TotalHours) : default;
            return trigger.Element(Ns + "ScheduleByDay")?.Element(Ns + "DaysInterval")?.Value is "1" or null && trigger.Name == Ns + "CalendarTrigger"
                && DateTime.TryParse(trigger.Element(Ns + "StartBoundary")?.Value, System.Globalization.CultureInfo.InvariantCulture, out var at) ? (TimeOnly.FromDateTime(at), null) : default;
        }
        catch (FormatException) { return default; }
    }

    private static XElement? Parse(string xml)
    {
        try { return XDocument.Parse(xml.Trim()).Root; }
        catch (XmlException) { return null; }
    }
}
