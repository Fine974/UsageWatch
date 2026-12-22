using Microsoft.Win32;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppUsage;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Preferences(int interval, int idle, bool recordTitle, bool autoStart,
    Dictionary<string, string> apps)
{
    internal static Preferences Defaults => new(5, 600, true, false, new(StringComparer.OrdinalIgnoreCase));

    internal Preferences Validate()
    {
        if (interval is < 1 or > 300 || idle is < 30 or > 86400 || interval > idle)
            throw new ArgumentException("采样间隔应为 1–300 秒，空闲阈值应为 30–86400 秒且不小于采样间隔。");
        if (apps is null) throw new ArgumentException("缺少应用隐私设置。");
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, mode) in apps)
        {
            var proc = name.Trim();
            if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) proc = proc[..^4];
            if (proc.Length is 0 or > 255 || proc is "." or ".." ||
                proc.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                mode is not ("normal" or "duration" or "exclude") || !map.TryAdd(proc, mode))
                throw new ArgumentException("请检查进程名和记录方式。进程名不能重复或包含路径。");
        }
        return this with { apps = map };
    }

    internal Snapshot Filter(Snapshot s)
    {
        var mode = apps.GetValueOrDefault(s.Proc);
        if (mode == "exclude") return new Snapshot("", "", "", 0, false, false);
        return !recordTitle || mode == "duration" ? s with { Title = "" } : s;
    }
}

internal interface ILoginEntry
{
    string? Read();
    void Write(string? value);
}

internal sealed class WindowsLoginEntry : ILoginEntry
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "UsageWatch";
    public string? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return key?.GetValue(Name) as string;
    }

    public void Write(string? value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        if (value is null) key.DeleteValue(Name, false);
        else key.SetValue(Name, value);
    }
}

internal sealed class Settings(ILoginEntry login)
{
    internal static Settings Local { get; set; } = new(new WindowsLoginEntry());
    internal static readonly JsonSerializerOptions Json = new() { RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false };
    internal Preferences Value { get; private set; } = Preferences.Defaults;
    internal string? Error { get; private set; }
    internal bool Paused { get; private set; }
    internal DateTimeOffset? Until { get; private set; }
    private static string FileName => Path.Combine(Store.Root, "settings.json");
    private static string PauseFile => Path.Combine(Store.Root, "pause.json");
    private readonly object _gate = new();

    internal void Load()
    {
        try
        {
            Value = (JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FileName), Json)
                    ?? throw new JsonException()).Validate();
            Error = null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Value = Preferences.Defaults;
            Error = null;
        }
        catch (Exception)
        {
            Error = "设置无法读取，已停止采集。请检查 settings.json 或重新配置并保存。";
        }
        Paused = false;
        Until = null;
        try
        {
            Paused = true;
            Until = JsonSerializer.Deserialize<DateTimeOffset?>(File.ReadAllText(PauseFile));
            if (Until <= DateTimeOffset.Now) SetPause(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { Paused = false; }
        catch { Until = null; } // 暂停文件受损时保持暂停，等待手动恢复。
    }

    internal static string LoginCommand()
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !File.Exists(exe) || Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请通过 UsageWatch 可执行文件设置登录自启。");
        return $"\"{exe}\" --silent";
    }

    internal void Save(Preferences next)
    {
        lock (_gate)
        {
            next = next.Validate();
            Store.EnsureRoot();
            var temp = FileName + ".tmp";
            var updateLogin = next.autoStart || Value.autoStart;
            var previous = updateLogin ? login.Read() : null;
            var command = next.autoStart ? LoginCommand() : null;
            File.WriteAllText(temp, JsonSerializer.Serialize(next, Json));
            try
            {
                if (previous != command) login.Write(command);
                try { File.Move(temp, FileName, true); }
                catch
                {
                    if (previous != command) login.Write(previous);
                    throw;
                }
                Value = next;
                Error = null;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    internal void SetPause(bool paused, DateTimeOffset? until = null)
    {
        if (paused)
        {
            Store.EnsureRoot();
            File.WriteAllText(PauseFile + ".tmp", JsonSerializer.Serialize(until));
            File.Move(PauseFile + ".tmp", PauseFile, true);
        }
        else File.Delete(PauseFile);
        Until = paused ? until : null;
        Paused = paused;
    }
}
