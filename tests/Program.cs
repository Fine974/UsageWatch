using AppUsage;

var root = Directory.CreateTempSubdirectory("usagewatch-checks-");
Store.Root = root.FullName;
var day = new DateTime(2026, 6, 1, 9, 0, 0);
Snapshot Window(string title, string proc = "msedge") => new(proc, title, "", 0, true, false);
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

try
{
    var rec = new Recorder(new Settings(new TestLogin()));
    for (int i = 0; i < 3900; i += 5)
    {
        var title = i < 1800 ? $"({i}) 文档 - Microsoft Edge" : i < 3600 ? "订单" : "知乎";
        rec.Tick(Window(i == 10 ? "" : title), day.AddSeconds(i));
    }
    rec.Pause(day.AddMinutes(65));
    var rows = Store.Load(day);
    Check(rows.Select(x => x.Seconds).SequenceEqual([1800d, 1800d, 300d]) &&
        rows[0].Title.Contains("文档") && rows[1].Title == "订单" && rows[2].Title == "知乎",
        "browser pages, transient empty title and unread counters");
    Check(Store.LoadState() is null, "pause clears heartbeat");
    var report = Payload.Build(day, rows);
    Check(report.totalSec == 3900 && report.sites.Any(x => x.n == "知乎" && x.sec == 300),
        "daily report attributes only five minutes to Zhihu");

    day = day.AddDays(1);
    rec.Tick(Window("ignored"), day);
    rec.Resume();
    rec.Tick(Window("main.cs - alpha - Cursor", "Cursor"), day.AddSeconds(5));
    rec.Tick(Window("main.cs - beta - Cursor", "cursor"), day.AddSeconds(15));
    rec.Tick(Window("locked") with { IsLockScreen = true }, day.AddSeconds(20));
    Check(Store.Load(day).Select(x => x.Seconds).SequenceEqual([10d, 5d]), "pause, resume, IDE projects and lock");

    var midnight = day.Date.AddDays(2);
    rec.Tick(Window("late"), midnight.AddSeconds(-10));
    rec.Tick(Window("late"), midnight.AddSeconds(5));
    var now = midnight.AddSeconds(10);
    Check(rec.AvailableDates(now).Take(2).SequenceEqual(["2026-06-04", "2026-06-03"]), "live dates across midnight");
    Check(rec.LoadDay(midnight.AddDays(-1), now).Single().Seconds == 10 &&
        rec.LoadDay(midnight, now).Single().Seconds == 10, "live midnight split");
    rec.Pause(now);
    Check(Store.Load(midnight.AddDays(-1)).Single().End == midnight &&
        Store.Load(midnight).Single().Seconds == 10, "persisted midnight split");

    midnight = midnight.AddDays(2);
    Store.SaveState("cursor", midnight.AddSeconds(-20), midnight.AddSeconds(10));
    rec.Recover();
    rec.Recover();
    Check(Store.Load(midnight.AddDays(-1)).Single().Seconds == 20 &&
        Store.Load(midnight).Single().Seconds == 10, "heartbeat recovery across midnight, exactly once");

    day = midnight.AddHours(33);
    rec = new Recorder(new Settings(new TestLogin()), 5, 30, true);
    rec.Tick(Window("secret"), day);
    rec.Tick(Window("private"), day.AddSeconds(5));
    Check(rec.LastSnapshot.Title == "" && rec.CurrentSegment?.Title == "", "no-title live data");
    rec.Tick(Window("secret"), day.AddHours(1));
    rec.Tick(Window("private"), day.AddHours(1).AddSeconds(10));
    rec.Pause(day.AddHours(1).AddSeconds(15));
    rows = Store.Load(day);
    Check(rows.Select(x => x.Seconds).SequenceEqual([5d, 15d]) && rows.All(x => x.Title == ""),
        "sleep gap excluded, no-title records combined");

    day = day.AddDays(1);
    rec.Resume();
    rec.Tick(Window("A"), day);
    for (int i = 10; i <= 40; i += 5)
        rec.Tick(Window("A") with { IdleSeconds = i - 10 }, day.AddSeconds(i));
    Check(Store.Load(day).Single().Seconds == 10 && rec.CurrentSegment is null, "idle backdated to last input");

    day = day.AddDays(1);
    rec.Tick(Window("A"), day);
    rec.Tick(Window("B", "cursor"), day.AddSeconds(5));
    rec.Tick(Window("B", "cursor"), day.AddSeconds(10));
    rec.Pause(day.AddHours(1));
    Check(Store.Load(day).Select(x => x.Seconds).SequenceEqual([5d, 5d]), "process switch and pause after wake");

    Store.Root = root.CreateSubdirectory("v02").FullName;
    var monday = new DateTime(2024, 1, 1);
    void Add(DateTime start, int minutes) => Store.AppendSegment(new Segment {
        Proc = "cursor", Title = "code - project - Cursor", Start = start, End = start.AddMinutes(minutes)
    });
    for (int i = 0; i < 3; i++) Add(monday.AddDays(i).AddHours(10).AddMinutes(-40 - 20*i), 90);
    Add(monday.AddDays(3).AddHours(9), 20);
    Add(monday.AddDays(4).AddHours(9), 80);
    var friday = monday.AddDays(4);
    var reference = Baseline.Get(30, friday, friday.AddHours(10));
    Check(reference.days == 3 && reference.medTotal == 3600 && reference.cutoff == "10:00", "same-time median, short day excluded");
    Check(Baseline.Get(30, friday, friday.AddHours(7)).medTotal == 0, "valid days with zero activity at cutoff");
    Check(Baseline.Get(30, friday).medTotal == 5400 && Baseline.Get(30, monday.AddDays(1)).days == 1,
        "historical baseline excludes future samples");
    var week = Weekly.Get(monday, Store.Load);
    Check(week.totalSec == 370*60 && week.recorded == 3 && week.avgSec == 5400 &&
        !Baseline.IsValidDay(DateTime.Today, 7200), "week totals, effective days and current day");
    Add(monday.AddDays(7).AddHours(11), 20);
    var shortWeek = Weekly.Get(monday.AddDays(7), Store.Load);
    Check(shortWeek.recorded == 0 && double.IsFinite(shortWeek.deltaPct), "no effective days with previous week");
    var legacy = Store.Load(friday);
    var html = Dashboard.BuildHtml(friday, Payload.Build(friday, legacy));
    Check(html.Contains("window.__STATIC__=true") && html.Contains("medTotal") && !html.Contains("<!--RENDER_JS-->"),
        "embedded static report and baseline");
    File.WriteAllText(Path.Combine(Store.Root, "static.html"), html);

    var login = new TestLogin();
    Settings.Local = new Settings(login);
    rec = new Recorder(Settings.Local);
    var settings = new Preferences(8, 120, true, true, new() { ["Chat.exe"] = "duration", ["vault"] = "exclude" });
    day = monday.AddDays(10);
    rec.Tick(Window("before"), day);
    rec.SaveSettings(settings, day.AddSeconds(5));
    Check(login.Read() == Settings.LoginCommand() && Store.Load(day).Single().Seconds == 5, "auto-start and live settings boundary");
    rec.Tick(Window("sensitive", "CHAT"), day.AddSeconds(6));
    Check(rec.LastSnapshot.Title == "" && rec.CurrentSegment?.Title == "", "duration only");
    rec.Tick(Window("sensitive", "vault"), day.AddSeconds(12));
    Check(rec.CurrentSegment == null && string.IsNullOrEmpty(rec.LastSnapshot.Proc) && Store.LoadState() == null &&
        !File.ReadAllText(Store.FileFor(day)).Contains("sensitive"), "excluded app absent from state and history");
    rec.SaveSettings(settings with { autoStart = false, recordTitle = false }, day.AddSeconds(15));
    Check(login.Read() == null && Settings.Local.Value.Filter(Window("sensitive")).Title == "", "global title switch and auto-start off");
    var original = File.ReadAllText(Path.Combine(Store.Root,"settings.json"));
    try { rec.SaveSettings(settings with { idle = 1 }, day); throw new Exception("invalid settings accepted"); }
    catch (ArgumentException) { }
    login.Fail = true;
    try { rec.SaveSettings(settings, day); throw new Exception("login update should fail"); }
    catch (IOException) { }
    login.Fail = false;
    Check(File.ReadAllText(Path.Combine(Store.Root,"settings.json")) == original && !Settings.Local.Value.autoStart, "failed save preserves settings");
    rec.Pause(15);
    var loaded = new Settings(login);
    loaded.Load();
    rec = new Recorder(loaded);
    Check(rec.Paused && rec.Until.HasValue && !loaded.Value.recordTitle, "restart retains timed pause and privacy");
    rec.CheckDeadline(DateTimeOffset.Now.AddMinutes(16));
    Check(!rec.Paused && rec.Until == null, "resume after deadline");
    rec.Pause();
    loaded = new Settings(login);
    loaded.Load();
    rec = new Recorder(loaded);
    Check(rec.Paused && rec.Until == null, "manual pause survives restart");
    rec.Resume();
    File.WriteAllText(Path.Combine(Store.Root, "settings.json"), "{}");
    Settings.Local.Load();
    rec = new Recorder(Settings.Local);
    rec.Tick(Window("sensitive"), day);
    Check(rec.Paused && rec.LastSnapshot.Title == null, "corrupt settings block capture");
    rec.SaveSettings(Preferences.Defaults, day);
    Check(!rec.Paused, "repair settings");
    if (args.Contains("--web") || args.Contains("--render"))
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var server = WebHost.RunAsync(17279, stop.Token);
        await WebHost.WhenReady.WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine($"TEST {WebHost.Url} {Store.Root}");
        if (args.Contains("--render"))
        {
            var node = new System.Diagnostics.ProcessStartInfo("node", "tools/verify-render.js") { UseShellExecute = false };
            node.Environment["UW_TEST_PORT"] = WebHost.Port.ToString();
            using var smoke = System.Diagnostics.Process.Start(node)!;
            await smoke.WaitForExitAsync(stop.Token);
            Check(smoke.ExitCode == 0, "dashboard render checks");
        }
        else
        {
            while (!server.IsCompleted && !File.Exists(Path.Combine(Store.Root, "stop"))) await Task.Delay(200);
        }
        stop.Cancel();
        await server;
    }
}
finally
{
    root.Delete(recursive: true);
}

internal sealed class TestLogin : ILoginEntry
{
    private string? _value;
    public string? Read() => _value;
    public bool Fail { get; set; }
    public void Write(string? value)
    {
        if (Fail) throw new IOException("test");
        _value = value;
    }
}
