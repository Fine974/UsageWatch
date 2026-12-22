using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AppUsage;

internal static class WebHost
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = null,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpListener? _listener;
    private static string? _indexHtml;
    private static string? _rulesHtml;

    internal static Task WhenReady => _ready.Task;

    internal static int Port { get; private set; } = 5279;

    private static string _host = "127.0.0.1";
    internal static string Url => $"http://{_host}:{Port}";

    internal static async Task RunAsync(int preferredPort, CancellationToken ct)
    {
        Port = FindFreePort(preferredPort);

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");

        try
        {
            _listener.Start();
        }
        catch (HttpListenerException)
        {
            // 127.0.0.1 前缀被占用时退回 localhost 通配
            _listener = new HttpListener();
            _host = "localhost";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
        }

        Store.EnsureRoot();
        try { File.WriteAllText(Path.Combine(Store.Root, "port.txt"), Port.ToString()); } catch { }

        _ready.TrySetResult();

        using var reg = ct.Register(() =>
        {
            try { _listener?.Stop(); } catch { }
        });

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => Handle(ctx));
        }
    }

    private static void Handle(HttpListenerContext ctx)
    {
        try
        {
            var path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (path.Length == 0) path = "/";
            var isPost = ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase);

            if (isPost && ctx.Request.Headers["Origin"] != Url)
            {
                ctx.Response.StatusCode = 403;
                WriteJson(ctx, new { error = "请通过本机看板提交更改。" });
                return;
            }

            switch (path)
            {
                case "/favicon.ico":
                    ctx.Response.StatusCode = 204;
                    break;
                case "/":
                    Write(ctx, "text/html; charset=utf-8", IndexHtml());
                    break;

                case "/api/live":
                    WriteJson(ctx, LivePayload());
                    break;

                case "/api/day":
                    var d = ctx.Request.QueryString["d"];
                    var day = ParseDate(d) ?? DateTime.Today;
                    WriteJson(ctx, Payload.Build(day, SegmentsWithCurrent(day)));
                    break;

                case "/api/dates":
                    WriteJson(ctx, Recorder.Instance?.AvailableDates(DateTime.Now) ?? Store.AvailableDates());
                    break;

                case "/api/baseline":
                    WriteJson(ctx, Baseline.Get(30, ParseDate(ctx.Request.QueryString["d"]) ?? DateTime.Today));
                    break;

                case "/api/week":
                    var wd = ParseDate(ctx.Request.QueryString["d"]) ?? DateTime.Today;
                    WriteJson(ctx, Weekly.Get(wd, SegmentsWithCurrent));
                    break;

                case "/settings":
                    Write(ctx, "text/html; charset=utf-8", Read("AppUsage.Web.settings.html"));
                    break;
                case "/api/settings" when isPost:
                    if (ctx.Request.ContentLength64 is < 1 or > 65536)
                        throw new ArgumentException("设置大小需在 64 KB 以内。");
                    var prefs = JsonSerializer.Deserialize<Preferences>(ReadBody(ctx), Settings.Json)
                        ?? throw new ArgumentException("缺少设置。");
                    if (Recorder.Instance is { } recorder) recorder.SaveSettings(prefs, DateTime.Now);
                    else Settings.Local.Save(prefs);
                    WriteJson(ctx, new { ok = true });
                    break;
                case "/api/settings":
                    WriteJson(ctx, new { settings = Settings.Local.Value, error = Settings.Local.Error,
                        overrides = Recorder.Instance?.Overrides, root = Store.Root });
                    break;
                case "/api/pause" when isPost:
                case "/api/resume" when isPost:
                    var rec = Recorder.Instance ?? throw new InvalidOperationException("仅看板模式未启动采集。");
                    if (path == "/api/resume") rec.Resume();
                    else rec.Pause(int.Parse(ctx.Request.QueryString["minutes"] ?? "0"));
                    WriteJson(ctx, new { paused = rec.Paused, until = rec.Until });
                    break;

                // ---------- 规则管理 ----------
                case "/rules":
                    Write(ctx, "text/html; charset=utf-8", RulesHtml());
                    break;

                case "/api/rules" when isPost:
                    SaveRules(ctx);
                    break;

                case "/api/rules":
                    WriteJson(ctx, RulesApi.Get());
                    break;

                case "/api/rules/test" when isPost:
                    TestRule(ctx);
                    break;

                default:
                    ctx.Response.StatusCode = 404;
                    Write(ctx, "text/plain; charset=utf-8", "not found");
                    break;
            }
        }
        catch (Exception ex)
        {
            try
            {
                ctx.Response.StatusCode = ex is ArgumentException or JsonException or FormatException ? 400 : 500;
                WriteJson(ctx, new { error = ex is JsonException ? "设置格式错误，请检查所有选项。" : ex.Message });
            }
            catch (Exception) { /* 客户端已断开 */ }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static void Write(HttpListenerContext ctx, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteJson(HttpListenerContext ctx, object data)
        => Write(ctx, "application/json; charset=utf-8", JsonSerializer.Serialize(data, JsonOpts));

    private static string ReadBody(HttpListenerContext ctx)
    {
        if (!ctx.Request.HasEntityBody) return "";
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void SaveRules(HttpListenerContext ctx)
    {
        RulesSaveResult res;
        try
        {
            var req = JsonSerializer.Deserialize<RulesSaveRequest>(ReadBody(ctx), JsonOpts);
            if (req is null)
                res = new RulesSaveResult { ok = false, errors = { "请求体无法解析" } };
            else
                res = RulesApi.Save(req);
        }
        catch (Exception ex)
        {
            res = new RulesSaveResult { ok = false };
            res.errors.Add(ex.Message);
        }
        WriteJson(ctx, res);
    }

    private static void TestRule(HttpListenerContext ctx)
    {
        try
        {
            var req = JsonSerializer.Deserialize<RulesTestRequest>(ReadBody(ctx), JsonOpts)
                      ?? new RulesTestRequest();
            WriteJson(ctx, RulesApi.Test(req.proc ?? "", req.title));
        }
        catch (Exception ex)
        {
            WriteJson(ctx, new { error = ex.Message });
        }
    }

    private static string RulesHtml()
    {
        if (_rulesHtml is not null) return _rulesHtml;
        _rulesHtml = Read("AppUsage.Web.rules.html");
        return _rulesHtml;
    }

    private static object LivePayload()
    {
        var today = DateTime.Today;
        var payload = Payload.Build(today, SegmentsWithCurrent(today));
        var rec = Recorder.Instance;
        var cur = rec?.CurrentSegment;
        var last = rec?.LastSnapshot ?? default;

        var proc = cur?.Proc ?? last.Proc ?? "";
        var title = cur?.Title ?? last.Title ?? "";
        var cls = proc.Length > 0 ? Classify.Of(proc, title) : default;

        // 大标题显示站点（知乎 / GitHub / Cursor），比只显示 "Edge" 有用
        var label = !string.IsNullOrWhiteSpace(cls.Site)
            ? cls.Site
            : Store.FriendlyName(proc);

        return new
        {
            now = DateTime.Now.ToString("HH:mm:ss"),
            active = cur is not null,
            paused = rec?.Paused ?? false,
            until = rec?.Until,
            recording = rec != null,
            error = Settings.Local.Error,
            root = Store.Root,
            label,
            app = cls.App ?? "",
            group = cls.Group ?? "",
            title,
            sinceSec = cur is not null ? Math.Round((DateTime.Now - cur.Start).TotalSeconds, 1) : 0,
            todayTotal = payload.totalSec,
            coverage = payload.coverage,
            switches = payload.switches,
            top = payload.sites.Take(6).Select(s => new { l = s.n, c = s.c, sec = s.sec, pct = s.pct, sw = 0 }),
        };
    }

    private static List<Segment> SegmentsWithCurrent(DateTime day)
        => Recorder.Instance?.LoadDay(day, DateTime.Now) ?? Store.Load(day);

    private static DateTime? ParseDate(string? s)
        => DateTime.TryParseExact(s ?? "", "yyyy-MM-dd", null,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    private static int FindFreePort(int start)
    {
        for (var p = start; p < start + 30; p++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, p);
                listener.Start();
                listener.Stop();
                return p;
            }
            catch
            {
                // 端口占用，试下一个
            }
        }
        return start;
    }

    private static string IndexHtml()
    {
        if (_indexHtml is not null) return _indexHtml;

        var html = Read("AppUsage.Web.index.html");
        var js = Read("AppUsage.Web.render.js");
        _indexHtml = html.Replace("<!--RENDER_JS-->", "<script>\n" + js + "\n</script>");
        return _indexHtml;
    }

    private static string Read(string resource)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(resource);
        if (stream is null) return $"<h1>缺少嵌入资源 {resource}</h1>";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
