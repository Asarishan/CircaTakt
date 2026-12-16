using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using CircaTakt.Models;

namespace CircaTakt.Core;

/// <summary>
/// 后台采样引擎：每 N 秒记录前台客观事实（exe + 路径 + 并行可见进程），
/// 不在日志里写死标签；支持暂停/恢复，以及启动和跨零点自动自然周归档。
/// </summary>
public sealed class ActivityTracker : IDisposable
{
    private static readonly JsonSerializerOptions JsonLineOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ConfigStore _store;
    private readonly Func<List<string>> _autoArchiveCallback;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _logLock = new();
    private readonly object _stateLock = new();
    private Task? _loopTask;

    private volatile bool _paused;
    private string _currentProcess = "";
    private string _currentPath = "";
    private List<string> _currentParallel = new();
    private DateTimeOffset? _currentStart;
    private DateTimeOffset? _lastSampleWall;
    private double _lastSampleUnbiasedSec;
    private string _lastCheckedDay = "";
    private readonly Dictionary<string, DateTimeOffset> _activeBgSessions = new(StringComparer.OrdinalIgnoreCase);

    public bool IsPaused => _paused;
    public IReadOnlyList<string> ActiveBgProcesses
    {
        get { lock (_stateLock) { return _activeBgSessions.Keys.ToList(); } }
    }
    public string LiveProcess { get { lock (_stateLock) { return _paused ? "PAUSED" : _currentProcess; } } }
    public string LivePath { get { lock (_stateLock) { return _paused ? "" : _currentPath; } } }
    public string LiveTagId
    {
        get
        {
            string proc, path;
            List<string> parallel;
            lock (_stateLock)
            {
                if (_paused) return "__paused__";
                if (string.IsNullOrEmpty(_currentProcess)) return "__idle__";
                proc = _currentProcess;
                path = _currentPath;
                parallel = new List<string>(_currentParallel);
            }
            var cfg = _store.Snapshot();
            var sample = new FactEvent
            {
                Process = proc,
                Path = path,
                Parallel = parallel
            };
            return RuleEngine.ResolveFact(sample, cfg).TagId;
        }
    }

    public event Action? StateChanged;

    public ActivityTracker(ConfigStore store, Func<List<string>> autoArchiveCallback)
    {
        _store = store;
        _autoArchiveCallback = autoArchiveCallback;
    }

    public void Start()
    {
        if (_loopTask != null) return;
        _lastCheckedDay = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        try { SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }
        TryAutoArchive();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            lock (_stateLock)
            {
                var now = DateTimeOffset.Now;
                var flushAt = _lastSampleWall.HasValue && (now - _lastSampleWall.Value).TotalSeconds > 120
                    ? _lastSampleWall.Value
                    : now;
                FlushCurrentSpanLocked(flushAt, checkpoint: false);
                FlushAllBgSessionsLocked(flushAt, checkpoint: false);
                ResetCurrentSpanLocked();
            }
        }
        else if (e.Mode == PowerModes.Resume)
        {
            lock (_stateLock)
            {
                ResetCurrentSpanLocked();
            }
        }
    }

    private void ResetCurrentSpanLocked()
    {
        _currentProcess = "";
        _currentPath = "";
        _currentParallel = new();
        _currentStart = null;
        _lastSampleWall = null;
        _lastSampleUnbiasedSec = Win32Interop.GetUnbiasedUptimeSeconds();
    }

    public void SetPaused(bool pause)
    {
        lock (_stateLock)
        {
            if (_paused == pause) return;
            if (pause)
            {
                var now = DateTimeOffset.Now;
                FlushCurrentSpanLocked(now, checkpoint: false);
                FlushAllBgSessionsLocked(now, checkpoint: false);
                ResetCurrentSpanLocked();
            }
            else
            {
                _lastSampleWall = null;
                _lastSampleUnbiasedSec = Win32Interop.GetUnbiasedUptimeSeconds();
            }
            _paused = pause;
        }
        StateChanged?.Invoke();
    }

    public void TogglePaused() => SetPaused(!_paused);

    private void TryAutoArchive()
    {
        try
        {
            var cfg = _store.Snapshot();
            if (cfg.AutoArchiveWeekly)
            {
                _autoArchiveCallback();
            }
        }
        catch
        {
            // 自动归档异常隔离，绝不影响主采样
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var cfg = _store.Snapshot();
            int poll = Math.Clamp(cfg.PollIntervalSeconds, 2, 60);

            try
            {
                var now = DateTimeOffset.Now;
                var today = now.ToString("yyyy-MM-dd");
                if (today != _lastCheckedDay)
                {
                    _lastCheckedDay = today;
                    TryAutoArchive();
                }

                if (!_paused)
                {
                    SampleOnce(now, cfg, poll);
                }
            }
            catch
            {
                // 单次轮询容错，不中断后台探针
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(poll), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        var endNow = DateTimeOffset.Now;
        lock (_stateLock)
        {
            var flushAt = _lastSampleWall.HasValue && (endNow - _lastSampleWall.Value).TotalSeconds > 120
                ? _lastSampleWall.Value
                : endNow;
            FlushCurrentSpanLocked(flushAt, checkpoint: false);
            FlushAllBgSessionsLocked(flushAt, checkpoint: false);
        }
    }

    private void SampleOnce(DateTimeOffset now, AppConfig cfg, int pollSec)
    {
        var ignoreSet = new HashSet<string>(cfg.SystemIgnore, StringComparer.OrdinalIgnoreCase);

        string proc;
        string path;
        var parallel = new List<string>();

        if (Win32Interop.GetIdleSeconds() >= cfg.IdleThresholdSeconds)
        {
            proc = "IDLE";
            path = "";
        }
        else
        {
            var fg = Win32Interop.GetForegroundProcess();
            if (fg == null || ignoreSet.Contains(fg.Value.ExeName))
            {
                proc = "SYSTEM_OR_DESKTOP";
                path = "";
            }
            else
            {
                proc = fg.Value.ExeName;
                path = fg.Value.FullPath;

                // 记录同时可见的非浏览器并行窗口，支撑浏览器并行与全局冲突优先级动态裁决
                foreach (var (exe, fullPath) in Win32Interop.GetVisibleGuiProcesses())
                {
                    if (ignoreSet.Contains(exe)) continue;
                    if (string.Equals(exe, proc, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(fullPath, path, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (cfg.BrowserProcesses.Any(b => string.Equals(b, exe, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    parallel.Add($"{exe}|{fullPath}");
                }
                parallel.Sort(StringComparer.OrdinalIgnoreCase);
            }
        }

        bool notifyChanged = false;
        double curUnbiased = Win32Interop.GetUnbiasedUptimeSeconds();

        lock (_stateLock)
        {
            if (_paused) return;

            // 检测系统休眠/睡眠唤醒或墙钟大幅跳变：绝不把休眠期或跳变时长算给睡眠前最后一个前台进程
            if (_lastSampleWall.HasValue)
            {
                double wallStep = (now - _lastSampleWall.Value).TotalSeconds;
                double unbiasedStep = Math.Max(0, curUnbiased - _lastSampleUnbiasedSec);
                bool clockBackward = wallStep < -2.0;
                bool sleepOrHugeJump = wallStep > Math.Max(120.0, pollSec * 4.0)
                    || (wallStep - unbiasedStep) > Math.Max(30.0, pollSec * 3.0);

                if (clockBackward || sleepOrHugeJump)
                {
                    if (sleepOrHugeJump && _lastSampleWall.Value > DateTimeOffset.MinValue)
                    {
                        FlushCurrentSpanLocked(_lastSampleWall.Value, checkpoint: false, minSec: 1);
                        FlushAllBgSessionsLocked(_lastSampleWall.Value, checkpoint: false);
                    }
                    else
                    {
                        _activeBgSessions.Clear();
                    }
                    _currentProcess = proc;
                    _currentPath = path;
                    _currentParallel = parallel;
                    _currentStart = now;
                    _lastSampleWall = now;
                    _lastSampleUnbiasedSec = curUnbiased;
                    notifyChanged = true;
                    PollLifecycleWatchesLocked(now, cfg);
                    goto AfterState;
                }
            }

            _lastSampleWall = now;
            _lastSampleUnbiasedSec = curUnbiased;

            bool changed = !string.Equals(proc, _currentProcess, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase)
                || !parallel.SequenceEqual(_currentParallel, StringComparer.OrdinalIgnoreCase);

            if (changed)
            {
                FlushCurrentSpanLocked(now, checkpoint: false, minSec: pollSec);
                _currentProcess = proc;
                _currentPath = path;
                _currentParallel = parallel;
                _currentStart = now;
                notifyChanged = true;
            }
            else if (_currentStart.HasValue)
            {
                var elapsed = (int)Math.Round((now - _currentStart.Value).TotalSeconds);
                if (elapsed >= 60)
                {
                    FlushCurrentSpanLocked(now, checkpoint: true, minSec: 1);
                    _currentStart = now;
                }
            }

            // 可选：后台伴随程序开关监控（默认关闭）
            PollLifecycleWatchesLocked(now, cfg);
        }

    AfterState:
        if (notifyChanged) StateChanged?.Invoke();
    }

    private static string NormalizeExeKey(string proc)
    {
        var s = (proc ?? "").Trim();
        if (s.Length == 0) return "";
        return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s : s + ".exe";
    }

    private void PollLifecycleWatchesLocked(DateTimeOffset now, AppConfig cfg)
    {
        if (!cfg.EnableLifecycleMonitor || cfg.LifecycleApps == null || cfg.LifecycleApps.Count == 0)
        {
            if (_activeBgSessions.Count > 0) FlushAllBgSessionsLocked(now, checkpoint: false);
            return;
        }

        var running = Win32Interop.GetRunningProcessNames();
        if (running.Count == 0) return; // 进程枚举异常时保持现状，避免误切分正在运行的伴随会话
        var watchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in cfg.LifecycleApps)
        {
            var key = NormalizeExeKey(rule.Process);
            if (string.IsNullOrEmpty(key)) continue;
            watchedKeys.Add(key);

            bool isUp = running.Contains(key);
            if (isUp)
            {
                if (!_activeBgSessions.TryGetValue(key, out var startTs))
                {
                    _activeBgSessions[key] = now;
                }
                else
                {
                    int elapsed = (int)Math.Round((now - startTs).TotalSeconds);
                    if (elapsed >= 300) // 每 5 分钟落盘检查点，防意外断电丢数据
                    {
                        WriteBgSession(key, startTs, now, checkpoint: true);
                        _activeBgSessions[key] = now;
                    }
                }
            }
            else if (_activeBgSessions.Remove(key, out var startTs))
            {
                WriteBgSession(key, startTs, now, checkpoint: false);
            }
        }

        // 清理已从列表移除但仍在内存跟踪的会话
        foreach (var stale in _activeBgSessions.Keys.Where(k => !watchedKeys.Contains(k)).ToList())
        {
            if (_activeBgSessions.Remove(stale, out var startTs))
                WriteBgSession(stale, startTs, now, checkpoint: false);
        }
    }

    private void FlushAllBgSessionsLocked(DateTimeOffset now, bool checkpoint)
    {
        foreach (var kv in _activeBgSessions.ToList())
        {
            WriteBgSession(kv.Key, kv.Value, now, checkpoint);
        }
        if (!checkpoint) _activeBgSessions.Clear();
    }

    private void WriteBgSession(string procKey, DateTimeOffset startTs, DateTimeOffset endTs, bool checkpoint)
    {
        if (endTs <= startTs) return;
        if ((endTs - startTs).TotalSeconds > 3600) return; // 兜底：5 分钟 checkpoint 模式下单段不可能超过 1 小时
        foreach (var (segStart, segEnd, isFinal) in SplitByMidnight(startTs, endTs))
        {
            int dur = (int)Math.Round((segEnd - segStart).TotalSeconds);
            if (dur < 5) continue;
            WriteEvent(new FactEvent
            {
                Type = "app_session",
                Start = segStart.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                End = segEnd.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                DurationSec = dur,
                Process = procKey,
                Checkpoint = (!isFinal || checkpoint) ? true : null
            }, segStart);
        }
    }

    private void FlushCurrentSpanLocked(DateTimeOffset now, bool checkpoint, int minSec = 1)
    {
        if (!_currentStart.HasValue || string.IsNullOrEmpty(_currentProcess))
            return;

        int totalDur = (int)Math.Round((now - _currentStart.Value).TotalSeconds);
        // 60 秒 checkpoint 模式下正常单段绝不会超过 10 分钟，超过视为异常时钟跳变兜底丢弃
        if (totalDur < minSec || totalDur > 600) return;

        foreach (var (segStart, segEnd, isFinal) in SplitByMidnight(_currentStart.Value, now))
        {
            int dur = (int)Math.Round((segEnd - segStart).TotalSeconds);
            if (dur < 1) continue;
            var ev = new FactEvent
            {
                Type = "focus_span",
                Start = segStart.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                End = segEnd.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                DurationSec = dur,
                Process = _currentProcess,
                Path = _currentPath,
                Parallel = _currentParallel.Count > 0 ? _currentParallel : null,
                Checkpoint = (!isFinal || checkpoint) ? true : null
            };
            WriteEvent(ev, segStart);
        }
    }

    /// <summary>
    /// 若事件跨越本地 00:00 零点，自动按自然日切分落盘，避免跨午夜时长折损或落入错误日期文件。
    /// </summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End, bool IsFinal)> SplitByMidnight(DateTimeOffset startTs, DateTimeOffset endTs)
    {
        var list = new List<(DateTimeOffset, DateTimeOffset, bool)>();
        var cur = startTs;
        int guard = 0;
        while (cur.Date < endTs.Date && guard++ < 7)
        {
            var nextDayLocal = DateTime.SpecifyKind(cur.Date.AddDays(1), DateTimeKind.Local);
            var midnight = new DateTimeOffset(nextDayLocal);
            if (midnight <= cur) break;
            list.Add((cur, midnight, false));
            cur = midnight;
        }
        list.Add((cur, endTs, true));
        return list;
    }

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private void WriteEvent(FactEvent ev, DateTimeOffset ts)
    {
        var file = Path.Combine(_store.LogsDir, $"activity_{ts:yyyy-MM-dd}.jsonl");
        var line = JsonSerializer.Serialize(ev, JsonLineOpts) + Environment.NewLine;
        lock (_logLock)
        {
            Directory.CreateDirectory(_store.LogsDir);
            // 若上次意外断电留下无换行的半行，先补换行再追加，避免新记录被拼接损坏
            if (File.Exists(file))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length > 0)
                    {
                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        fs.Seek(-1, SeekOrigin.End);
                        if (fs.ReadByte() != '\n')
                            line = Environment.NewLine + line;
                    }
                }
                catch { }
            }
            File.AppendAllText(file, line, Utf8NoBom);
        }
    }

    public void Dispose()
    {
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        _cts.Cancel();
        try
        {
            _loopTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // ignore
        }
        _cts.Dispose();
    }
}
