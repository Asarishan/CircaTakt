using System.Text.Json;
using TimeGrid.Models;

namespace TimeGrid.Core;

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
    private Task? _loopTask;

    private volatile bool _paused;
    private string _currentProcess = "";
    private string _currentPath = "";
    private List<string> _currentParallel = new();
    private DateTimeOffset? _currentStart;
    private string _lastCheckedDay = "";

    public bool IsPaused => _paused;
    public string LiveProcess => _paused ? "PAUSED" : _currentProcess;
    public string LivePath => _paused ? "" : _currentPath;
    public string LiveTagId
    {
        get
        {
            if (_paused) return "__paused__";
            if (string.IsNullOrEmpty(_currentProcess)) return "__idle__";
            var cfg = _store.Snapshot();
            var sample = new FactEvent
            {
                Process = _currentProcess,
                Path = _currentPath,
                Parallel = _currentParallel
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
        TryAutoArchive();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public void SetPaused(bool pause)
    {
        if (_paused == pause) return;
        if (pause)
        {
            FlushCurrentSpan(DateTimeOffset.Now, checkpoint: false);
            _currentProcess = "";
            _currentPath = "";
            _currentParallel = new();
            _currentStart = null;
        }
        _paused = pause;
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

        FlushCurrentSpan(DateTimeOffset.Now, checkpoint: false);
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

        bool changed = !string.Equals(proc, _currentProcess, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase)
            || !parallel.SequenceEqual(_currentParallel, StringComparer.OrdinalIgnoreCase);

        if (changed)
        {
            FlushCurrentSpan(now, checkpoint: false, minSec: pollSec);
            _currentProcess = proc;
            _currentPath = path;
            _currentParallel = parallel;
            _currentStart = now;
            StateChanged?.Invoke();
        }
        else if (_currentStart.HasValue)
        {
            var elapsed = (int)Math.Round((now - _currentStart.Value).TotalSeconds);
            if (elapsed >= 60)
            {
                FlushCurrentSpan(now, checkpoint: true, minSec: 1);
                _currentStart = now;
            }
        }
    }

    private void FlushCurrentSpan(DateTimeOffset now, bool checkpoint, int minSec = 1)
    {
        if (!_currentStart.HasValue || string.IsNullOrEmpty(_currentProcess))
            return;

        int dur = (int)Math.Round((now - _currentStart.Value).TotalSeconds);
        if (dur < minSec) return;

        var ev = new FactEvent
        {
            Type = "focus_span",
            Start = _currentStart.Value.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            End = now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            DurationSec = dur,
            Process = _currentProcess,
            Path = _currentPath,
            Parallel = _currentParallel.Count > 0 ? _currentParallel : null,
            Checkpoint = checkpoint ? true : null
        };

        WriteEvent(ev, _currentStart.Value);
    }

    private void WriteEvent(FactEvent ev, DateTimeOffset ts)
    {
        var file = Path.Combine(_store.LogsDir, $"activity_{ts:yyyy-MM-dd}.jsonl");
        var line = JsonSerializer.Serialize(ev, JsonLineOpts) + Environment.NewLine;
        lock (_logLock)
        {
            Directory.CreateDirectory(_store.LogsDir);
            File.AppendAllText(file, line);
        }
    }

    public void Dispose()
    {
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
