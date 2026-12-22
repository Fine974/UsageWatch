using System.Globalization;

namespace AppUsage;

internal sealed class BaseDay
{
    public string d { get; set; } = "";
    public double sec { get; set; }
}

/// <summary>某个星期几的历史水平，用于周视图里画「平时这个星期几有多长」。</summary>
internal sealed class WeekdayBase
{
    public int w { get; set; }
    public string n { get; set; } = "";
    public double medSec { get; set; }
    public int days { get; set; }
}

internal sealed class BaselineInfo
{
    public string? cutoff { get; set; }
    public int window { get; set; }
    public int days { get; set; }
    public double medTotal { get; set; }
    public double avgTotal { get; set; }
    public double p25 { get; set; }
    public double p75 { get; set; }
    public double medCoverage { get; set; }
    public double medSwitches { get; set; }
    public Dictionary<string, double> groupPct { get; set; } = new();
    public List<BaseDay> recent { get; set; } = new();

    /// <summary>24 小时画像：每小时活跃秒数与其中编码秒数的中位数，用来标出个人高效时段。</summary>
    public List<double> hourMed { get; set; } = new();
    public List<double> hourCodeMed { get; set; } = new();

    /// <summary>周一至周日各天的历史中位时长。索引 0 = 周一。</summary>
    public List<WeekdayBase> weekday { get; set; } = new();
}

/// <summary>
/// 历史基线：拿最近若干个有效记录日算中位数，给「今天算多还是算少」一个参照。
/// 少于 1.5 小时的日子不进统计（装环境、只开一会儿机的半天会把中位数拉偏），
/// 但它们在 recent 里照常出现，趋势图才完整。
/// </summary>
internal static class Baseline
{
    internal static bool IsValidDay(DateTime day, double seconds)
        => day.Date < DateTime.Today && seconds >= 90 * 60;

    private static BaselineInfo? _cache;
    private static (DateTime Day, int Window, int Minute, int Revision) _key;
    private static readonly object Gate = new();

    internal static BaselineInfo Get(int window, DateTime day, DateTime? clock = null)
    {
        var now = clock ?? DateTime.Now;
        day = day.Date;
        var minute = day == now.Date ? (int)now.TimeOfDay.TotalMinutes : -1;
        var key = (day, window, minute, Rules.Revision);
        lock (Gate)
        {
            if (_cache is not null && _key == key) return _cache;
            _cache = Compute(window, day, minute);
            _key = key;
            return _cache;
        }
    }

    private static readonly string[] WeekNames = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };

    private static BaselineInfo Compute(int window, DateTime today, int minute)
    {
        var info = new BaselineInfo { window = window, cutoff = minute < 0 ? null : today.AddMinutes(minute).ToString("HH:mm") };

        var dates = new List<DateTime>();
        foreach (var s in Store.AvailableDates())
        {
            if (!DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var d)) continue;
            if (d.Date >= today.Date) continue;
            dates.Add(d.Date);
            if (dates.Count >= window) break;
        }

        var totals = new List<double>();
        var covers = new List<double>();
        var switchCounts = new List<double>();
        var groupPct = new Dictionary<string, List<double>>(StringComparer.Ordinal);

        // 时段画像与星期画像：只有进统计的日子才参与，半天不参与，否则中位数会被拉低
        var hourAll = Enumerable.Range(0, 24).Select(_ => new List<double>()).ToArray();
        var hourCode = Enumerable.Range(0, 24).Select(_ => new List<double>()).ToArray();
        var dowSec = Enumerable.Range(0, 7).Select(_ => new List<double>()).ToArray();

        // recent 按时间正序，趋势图从左到右就是日子往前走
        foreach (var d in Enumerable.Reverse(dates))
        {
            var work = Payload.Prepare(d, Store.Load(d));
            if (work.Count == 0) continue;

            var total = work.Sum(x => x.Sec);
            info.recent.Add(new BaseDay
            {
                d = d.ToString("MM-dd"),
                sec = Math.Round(total, 0),
            });

            if (!IsValidDay(d, total)) continue;

            var (hAll, hCode) = HourSplit(work);
            for (var i = 0; i < 24; i++)
            {
                hourAll[i].Add(hAll[i]);
                hourCode[i].Add(hCode[i]);
            }
            dowSec[((int)d.DayOfWeek + 6) % 7].Add(total);

            if (minute >= 0)
            {
                // 全天判断是否有效，再截取同期。当天尚未开始活动的样本按零计算。
                var stop = d.AddMinutes(minute);
                work = work.Where(x => x.Start < stop)
                    .Select(x => x.End > stop ? x with { End = stop } : x).ToList();
                total = work.Sum(x => x.Sec);
            }
            totals.Add(total);
            switchCounts.Add(Math.Max(0, work.Count - 1));
            if (total == 0) continue;
            var span = Math.Max(1, (work[^1].End - work[0].Start).TotalSeconds);
            covers.Add(Math.Min(100, total / span * 100));
            foreach (var g in work.GroupBy(x => x.Group))
                Append(groupPct, g.Key, g.Sum(x => x.Sec) / total * 100);
        }

        info.days = totals.Count;
        info.medTotal = Math.Round(Median(totals), 0);
        info.avgTotal = Math.Round(totals.Count > 0 ? totals.Average() : 0, 0);
        info.p25 = Math.Round(Percentile(totals, 0.25), 0);
        info.p75 = Math.Round(Percentile(totals, 0.75), 0);
        info.medCoverage = covers.Count >= 3 ? Math.Round(Median(covers), 1) : 0;
        info.medSwitches = Math.Round(Median(switchCounts), 0);

        foreach (var kv in groupPct)
            if (covers.Count >= 3) info.groupPct[kv.Key] = Math.Round(Median(kv.Value.Concat(Enumerable.Repeat(0d, covers.Count - kv.Value.Count)).ToList()), 1);

        info.hourMed = hourAll.Select(x => Math.Round(Median(x), 0)).ToList();
        info.hourCodeMed = hourCode.Select(x => Math.Round(Median(x), 0)).ToList();
        info.weekday = Enumerable.Range(0, 7).Select(i => new WeekdayBase
        {
            w = i + 1,
            n = WeekNames[i],
            medSec = Math.Round(Median(dowSec[i]), 0),
            days = dowSec[i].Count,
        }).ToList();

        return info;
    }

    /// <summary>把一天切成 24 格，分别累加总活跃秒数与其中的编码秒数。</summary>
    private static (double[] All, double[] Code) HourSplit(List<Payload.Work> work)
    {
        var all = new double[24];
        var code = new double[24];
        foreach (var w in work)
        {
            var isCode = w.Group == "编码";
            var t = w.Start;
            while (t < w.End)
            {
                var next = t.Date.AddHours(t.Hour + 1);
                var stop = w.End < next ? w.End : next;
                var span = (stop - t).TotalSeconds;
                all[t.Hour] += span;
                if (isCode) code[t.Hour] += span;
                t = stop;
            }
        }
        return (all, code);
    }

    private static void Append(Dictionary<string, List<double>> map, string key, double v)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<double>();
            map[key] = list;
        }
        list.Add(v);
    }

    internal static double Median(List<double> xs)
    {
        if (xs.Count == 0) return 0;
        var a = xs.OrderBy(x => x).ToList();
        var m = a.Count / 2;
        return a.Count % 2 == 1 ? a[m] : (a[m - 1] + a[m]) / 2;
    }

    private static double Percentile(List<double> xs, double p)
    {
        if (xs.Count == 0) return 0;
        var a = xs.OrderBy(x => x).ToList();
        var i = (int)Math.Round((a.Count - 1) * p);
        return a[Math.Clamp(i, 0, a.Count - 1)];
    }
}
