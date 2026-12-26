using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Hub.App;

/// <summary>Шифрование ключей для текущего пользователя Windows (DPAPI).</summary>
public static class Dpapi
{
    public static string Protect(string s) =>
        Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    /// <summary>null — не расшифровалось: файл с другого ПК или от другого пользователя.</summary>
    public static string? Unprotect(string s)
    {
        try { return Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException) { return null; }
    }
}

/// <summary>Самостоятельный запуск прежней программы: задача Планировщика или вход в Windows.</summary>
/// <param name="Xml">задача; null — запуск при входе в Windows</param>
public sealed record OldStart(Topic Topic, string Text, string? Xml);

/// <summary>Запуск по расписанию и вместе с Windows. Имена свои, не как у прежних программ.</summary>
public static class Autorun
{
    private const string ForwardTask = "TelegramHub Forward", DedupTask = "TelegramHub Dedup";
    private const string OldForwardTask = "Telegram forwarder", OldDedupTask = "Telegram Dedup App";
    private const string OldForwardRun = "TelegramForwarder", OldDedupRun = "TelegramDedup";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "TelegramHub";
    private static string Exe => Environment.ProcessPath!;
    private static string Name(Topic t) => t == Topic.Forward ? ForwardTask : DedupTask;
    public static string Args(Topic t) => t == Topic.Forward ? "--auto forward" : "--auto dedup";

    public static (bool Ok, string Text) Daily(Topic t, TimeOnly at) => Create(t, Schedule.Daily(at, Exe, Args(t), t == Topic.Dedup, DateTime.Now));
    public static (bool Ok, string Text) Hourly(Topic t, int hours) => Create(t, Schedule.Hourly(hours, Exe, Args(t), DateTime.Now));

    private static (bool Ok, string Text) Create(Topic t, string xml)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            return Schtasks("/Create", "/F", "/TN", Name(t), "/XML", file);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Расписание словами; null — задачи этой программы нет.</summary>
    public static string? Task(Topic t) => Schtasks("/Query", "/TN", Name(t), "/XML") is (true, var xml) && Schedule.Runs(xml, Program.Dir) ? Schedule.Describe(xml) : null;
    public static (bool Ok, string Text) RemoveTask(Topic t) => Schtasks("/Delete", "/F", "/TN", Name(t));

    public static bool AtLogon
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunName) as string == $"\"{Exe}\" --logon"; }
        set
        {
            if (value == AtLogon) return;
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunName, $"\"{Exe}\" --logon");
            else k.DeleteValue(RunName, false);
        }
    }

    /// <summary>Как сами запускаются прежние программы из этих папок.</summary>
    public static List<OldStart> Old(string forwarder, string dedup)
    {
        var o = new List<OldStart>();
        foreach (var (topic, folder, task, run, what) in ((Topic, string, string, string, string)[])[
            (Topic.Forward, forwarder, OldForwardTask, OldForwardRun, "пересылка"), (Topic.Dedup, dedup, OldDedupTask, OldDedupRun, "дубликаты")])
        {
            if (folder == "") continue;
            if (Schtasks("/Query", "/TN", task, "/XML") is (true, var xml) && Schedule.Runs(xml, folder)) o.Add(new(topic, $"{what}: {Schedule.Describe(xml)}", xml));
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            if (k?.GetValue(run) is string command && command.TrimStart('"').StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase))
                o.Add(new(topic, $"{what}: при входе в Windows", null));
        }
        return o;
    }

    /// <summary>Включает такой же запуск здесь, и только потом отключает прежний. Задача прежней программы остаётся в Планировщике выключенной.</summary>
    public static (bool Ok, string Text) TakeOver(OldStart old)
    {
        if (old.Xml != null)
        {
            if (Schedule.Same(old.Xml, Exe, Args(old.Topic), old.Topic == Topic.Dedup, DateTime.Now) is not { } mine) return (false, "не понял расписание, задайте его в настройках");
            return Create(old.Topic, mine) is (false, var why) ? (false, why) : Schtasks("/Change", "/TN", old.Topic == Topic.Forward ? OldForwardTask : OldDedupTask, "/DISABLE");
        }
        AtLogon = true;
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        k.DeleteValue(old.Topic == Topic.Forward ? OldForwardRun : OldDedupRun, false);
        return (true, "");
    }

    private static (bool Ok, string Text) Schtasks(params string[] args)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var oem = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            var info = new ProcessStartInfo("schtasks.exe") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = oem, StandardErrorEncoding = oem };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = Process.Start(info)!;
            var err = p.StandardError.ReadToEndAsync();
            var text = p.StandardOutput.ReadToEnd() + err.Result;
            if (!p.WaitForExit(20_000)) return (false, "планировщик не ответил");
            return (p.ExitCode == 0, text.Trim());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return (false, e.Message); }
    }
}

/// <summary>Открыты ли прежние программы.</summary>
public static class OldRunning
{
    public static bool Forwarder(string folder)
    {
        var path = Path.Combine(folder, "forwarder.lock");
        if (!File.Exists(path)) return false;
        using var free = FileLock.TryTake(path, create: false);
        return free == null;
    }

    public static bool Dedup(string folder)
    {
        if (!EventWaitHandle.TryOpenExisting(OldPrograms.EventName("TelegramDedup", folder), out var h)) return false;
        h.Dispose();
        return true;
    }

    /// <summary>Пока держим это имя, прежняя программа дубликатов думает, что уже открыта, и не запускается.</summary>
    public static IDisposable? HoldDedup(string folder)
    {
        if (folder == "" || !Directory.Exists(folder)) return null;
        var h = new EventWaitHandle(false, EventResetMode.AutoReset, OldPrograms.EventName("TelegramDedup", folder), out var first);
        if (first) return h;
        h.Dispose();
        throw new D.PythonBusyException("прежняя программа дубликатов");
    }
}

/// <summary>Просьба к Windows не засыпать, пока идёт работа. От закрытой крышки ноутбука не спасает.</summary>
public static class Sleep
{
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    private static int _asked;
    /// <summary>Вызывать всегда из одного потока: просьба живёт, пока жив поток. Просят обе вкладки, поэтому считаем:
    /// закончила одна — вторая ещё работает.</summary>
    public static void Prevent(bool on)
    {
        _asked += on ? 1 : -1;
        SetThreadExecutionState(_asked > 0 ? 0x80000001 : 0x80000000);
    }
}

/// <summary>Значок в трее: виден всегда, пока программа работает.</summary>
public sealed class Tray : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripItem _forward, _dedup;
    public static readonly TimeSpan Step = TimeSpan.FromMilliseconds(150);
    private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = Step };
    private int _frame;
    private IntPtr _handle;
    private (TrayStyle, TrayState, int)? _shown;

    public Tray(Shell shell)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => shell.ShowWindow());
        _forward = menu.Items.Add("Остановить пересылку", null, (_, _) => shell.Forward.Stop());
        _dedup = menu.Items.Add("Остановить работу с дублями", null, (_, _) => shell.Dedup.Stop());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => shell.Quit());
        menu.Opening += (_, _) => (_forward.Enabled, _dedup.Enabled) = (shell.Forward.Running, shell.Dedup.Running);
        _icon = new() { Text = Program.Title, ContextMenuStrip = menu };
        Show(shell);
        _icon.Visible = true;
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) shell.ShowWindow(); };
        _icon.BalloonTipClicked += (_, _) => shell.ShowWindow();
        _timer.Tick += (_, _) => Show(shell);
        _timer.Start();
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

    private void Show(Shell shell)
    {
        // Движется, только пока идёт работа; в паузах меняется лишь отсчёт. Нужен вход — мигает
        var state = shell.TrayState;
        Tip(shell, state);
        if (shell.Working || state.Attention) _frame = (_frame + 1) % TrayArt.Loop;
        else if (!state.Busy) _frame = 0;
        static double? Rough(double? part) => part is { } p ? Math.Ceiling(p * 48) / 48 : null;   // мельче на значке не видно
        var next = (shell.Cfg.TrayStyle, state with { Forward = Rough(state.Forward), Dedup = Rough(state.Dedup) }, _frame);
        if (_shown == next) return;
        _shown = next;
        using var picture = TrayArt.Draw(next.TrayStyle, next.Item2, _frame, Forms.SystemInformation.SmallIconSize.Width);
        var old = _handle;
        _handle = picture.GetHicon();
        _icon.Icon = System.Drawing.Icon.FromHandle(_handle);
        if (old != 0) DestroyIcon(old);
    }

    /// <summary>Подсказка: чем занята каждая вкладка.</summary>
    private void Tip(Shell shell, TrayState state)
    {
        var busy = new[] { shell.Common, shell.Forward, shell.Dedup, shell.Chats }.Where(l => l.Running).ToList();
        var text = busy.Count > 0 ? string.Join("\n", busy.Select(l => Cut(l.Topic == Topic.Common ? l.Note : $"{l.Topic.Title()}: {l.Note}", 124 / busy.Count)))
            : state.Attention ? "Нужен вход в Telegram" : state.Found > 0 ? $"Дубли ждут просмотра: {state.Found}" : "Готово к работе";
        if (_icon.Text != text) _icon.Text = text;
    }

    private static string Cut(string s, int max) => s.Length > max ? s[..(max - 1)] + "…" : s;

    public void Say(string text) => _icon.ShowBalloonTip(8000, Program.Title, text.Length > 250 ? text[..249] + "…" : text, Forms.ToolTipIcon.None);

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        DestroyIcon(_handle);
    }
}
