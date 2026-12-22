namespace AppUsage;

internal sealed class Recorder
{
    private readonly Settings _settings;
    private readonly int? _intervalOption;
    private readonly int? _idleOption;
    private readonly bool _noTitle;
    private readonly SemaphoreSlim _wake = new(0, 1);
    internal int Interval => _intervalOption ?? _settings.Value.interval;
    internal int IdleLimit => _idleOption ?? _settings.Value.idle;
    internal object Overrides => new { interval = _intervalOption, idle = _idleOption, noTitle = _noTitle };

    private Segment? _current;
    private readonly object _gate = new();
    private DateTime _lastSample;
    private string _titleKey = "";
    private DateTime _lastBeat = DateTime.MinValue;
    private Snapshot _last = default;

    internal static Recorder? Instance { get; private set; }

    internal Recorder(Settings settings, int? interval = null, int? idleLimit = null, bool noTitle = false)
    {
        _settings = settings;
        _intervalOption = interval.HasValue ? Math.Clamp(interval.Value, 1, 86400) : null;
        _idleOption = idleLimit.HasValue ? Math.Clamp(idleLimit.Value, 30, 86400) : null;
        _noTitle = noTitle;
        Instance = this;
    }

    internal bool Paused { get { lock (_gate) return _settings.Paused || _settings.Error != null; } }
    internal DateTimeOffset? Until { get { lock (_gate) return _settings.Until; } }

    internal void SaveSettings(Preferences next, DateTime now)
    {
        lock (_gate)
        {
            next = next.Validate();
            Finish(now);
            _settings.Save(next);
            Wake();
        }
    }

    internal Segment? CurrentSegment { get { lock (_gate) return _current; } }

    internal Snapshot LastSnapshot { get { lock (_gate) return _last; } }

    internal List<string> AvailableDates(DateTime now)
    {
        lock (_gate)
        {
            var dates = Store.AvailableDates();
            if (_current is null) return dates;
            var end = Interrupted(now) ? _lastSample : now;
            for (var d = _current.Start.Date; d < end; d = d.AddDays(1))
            {
                var key = d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (!dates.Contains(key)) dates.Add(key);
            }
            return dates.OrderDescending(StringComparer.Ordinal).ToList();
        }
    }

    internal List<Segment> LoadDay(DateTime day, DateTime now)
    {
        lock (_gate)
        {
            var segments = Store.Load(day);
            if (_current is null) return segments;
            var end = Interrupted(now) ? _lastSample : now;
            var start = _current.Start > day.Date ? _current.Start : day.Date;
            if (end > day.Date.AddDays(1)) end = day.Date.AddDays(1);
            if (end > start)
                segments.Add(new Segment { Proc = _current.Proc, Title = _current.Title, Start = start, End = end });
            return segments;
        }
    }

    private void Finish(DateTime now)
    {
        Flush(Interrupted(now) ? _lastSample : now);
        _last = default;
        _titleKey = "";
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    internal void Pause(int minutes = 0) => Pause(DateTime.Now, minutes);

    internal void Pause(DateTime now, int minutes = 0)
    {
        if (minutes is not (0 or 15 or 30 or 60)) throw new ArgumentException("暂停时长无效。");
        lock (_gate)
        {
            Finish(now);
            _settings.SetPause(true, minutes == 0 ? null : new DateTimeOffset(now).AddMinutes(minutes));
            Wake();
        }
    }

    internal void Resume()
    {
        lock (_gate)
        {
            if (_settings.Error is not null) throw new InvalidOperationException(_settings.Error);
            _settings.SetPause(false);
            Wake();
        }
    }

    internal void CheckDeadline(DateTimeOffset now)
    {
        lock (_gate)
            if (_settings.Until <= now) _settings.SetPause(false);
    }

    internal Task Start(CancellationToken ct)
    {
        Recover();
        return Task.Run(() => LoopAsync(ct));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                lock (_gate)
                {
                    CheckDeadline(DateTimeOffset.Now);
                    if (!Paused)
                    {
                        var snapshot = Collector.Take();
                        Tick(snapshot, DateTime.Now);
                    }
                }
            }
            catch
            {
                // 单次采样失败不应终止采集
            }

            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(Paused ? 1 : Interval), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        lock (_gate) Finish(DateTime.Now);
    }

    private bool Interrupted(DateTime now) => now < _lastSample ||
        (now - _lastSample).TotalSeconds > Math.Max(30, 3d * Interval);

    internal void Tick(Snapshot s, DateTime now)
    {
        if (Paused) return;
        s = _settings.Value.Filter(s);
        if (_noTitle) s = s with { Title = "" };
        _last = s.IsLockScreen || !s.HasWindow || s.IdleSeconds >= IdleLimit ? default : s;
        if (_current is not null && Interrupted(now)) Flush(_lastSample);
        _lastSample = now;

        var active = !s.IsLockScreen && s.HasWindow && s.IdleSeconds < IdleLimit && s.Proc.Length > 0;

        if (!active)
        {
            // 空闲触发的离开：真正最后一次操作在 now - IdleSeconds，
            // 若直接按 now 结算，每次离开都会多记最多 _idleLimit 秒（实测锁屏一段多记 10 分钟）。
            var endAt = now;
            if (!s.IsLockScreen && s.IdleSeconds >= IdleLimit && _current is not null)
            {
                var lastInput = now.AddSeconds(-s.IdleSeconds);
                endAt = lastInput > _current.Start ? lastInput : _current.Start;
            }

            Flush(endAt);
            return;
        }

        var key = Classify.Normalize(s.Title);
        if (_current is null || !_current.Proc.Equals(s.Proc, StringComparison.OrdinalIgnoreCase)
            || (key.Length > 0 && key != _titleKey))
        {
            Flush(now);
            _current = new Segment
            {
                Proc = s.Proc,
                Title = s.Title,
                Start = now,
            };
            _titleKey = key;
            Store.SaveState(_current.Proc, _current.Start, now);
            _lastBeat = now;
            return;
        }

        if ((now - _lastBeat).TotalSeconds >= 30)
        {
            Store.SaveState(_current.Proc, _current.Start, now);
            _lastBeat = now;
        }
    }

    private void Flush(DateTime at)
    {
        if (_current is null) return;
        _current.End = at;
        if (_current.End > _current.Start) Store.AppendSegment(_current);
        _current = null;
        Store.ClearState();
    }

    internal void Recover()
    {
        var st = Store.LoadState();
        if (st is null) return;

        var (proc, start, beat) = st.Value;
        Store.ClearState();
        if (beat <= start || _settings.Error != null || _settings.Value.apps.GetValueOrDefault(proc) == "exclude") return;

        var seg = new Segment { Proc = proc, Start = start, End = beat, Title = "" };
        if (seg.Seconds < 5) return;

        Store.AppendSegment(seg);
    }
}
