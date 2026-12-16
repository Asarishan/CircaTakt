using System.Text.Json;
using Microsoft.Win32;
using CircaTakt.Models;

namespace CircaTakt.Core;

/// <summary>
/// 便携数据目录、配置持久化、常见软件预设库及开机自启注册表管理。
/// 所有数据均存于程序同级 data/ 目录，删除文件夹即彻底卸载。
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartName = "CircaTakt";
    private const string LegacyAutoStartName = "TimeGrid";

    public string BaseDir { get; }
    public string DefaultDataDir { get; }
    public string PointerPath { get; }
    public string DataDir { get; private set; }
    public string LogsDir { get; private set; }
    public string ReportsDir { get; private set; }
    public string ConfigPath { get; private set; }
    public bool IsCustomDataDir => !string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(DataDir)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(DefaultDataDir)),
        StringComparison.OrdinalIgnoreCase);

    private readonly object _lock = new();
    private AppConfig _config;
    private DateTime _configMtimeUtc = DateTime.MinValue;

    public event Action? ConfigChanged;

    public ConfigStore(string? baseDir = null)
    {
        BaseDir = baseDir ?? AppContext.BaseDirectory;
        DefaultDataDir = Path.Combine(BaseDir, "data");
        PointerPath = Path.Combine(BaseDir, "storage.json");

        var initialDir = ResolveInitialDataDir();
        DataDir = initialDir;
        LogsDir = Path.Combine(DataDir, "logs");
        ReportsDir = Path.Combine(DataDir, "reports");
        ConfigPath = Path.Combine(DataDir, "config.json");

        EnsureDirectories();
        _config = LoadOrCreate();
    }

    private string ResolveInitialDataDir()
    {
        try
        {
            if (File.Exists(PointerPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(PointerPath));
                if (doc.RootElement.TryGetProperty("data_dir", out var el) && el.ValueKind == JsonValueKind.String)
                {
                    var custom = el.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathRooted(custom))
                    {
                        return custom;
                    }
                }
            }
        }
        catch
        {
            // 引导文件异常时回退默认目录
        }
        return DefaultDataDir;
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(ReportsDir);
    }

    /// <summary>
    /// 规范化用户指定的存储位置：
    /// 除非目标目录本身已是 CircaTakt 数据目录（目录名为 CircaTaktData / 兼容旧名 TimeGridData 或已含 config.json），
    /// 否则自动在其下创建专属子目录 CircaTaktData，避免散落文件污染非空文件夹。
    /// </summary>
    public static string NormalizeCustomDataDir(string selectedPath)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedPath.Trim()));
        var folderName = Path.GetFileName(full);
        bool isDedicatedName = string.Equals(folderName, "CircaTaktData", StringComparison.OrdinalIgnoreCase)
            || string.Equals(folderName, "TimeGridData", StringComparison.OrdinalIgnoreCase);
        bool alreadyDataDir = File.Exists(Path.Combine(full, "config.json"))
            && Directory.Exists(Path.Combine(full, "logs"));

        if (isDedicatedName || alreadyDataDir)
            return full;

        return Path.Combine(full, "CircaTaktData");
    }

    /// <summary>
    /// 热切换存储目录（传入 null 或空字符串恢复默认 data/）。
    /// 不删除原目录数据；若目标目录尚无 config.json 则沿用当前规则并落盘。
    /// </summary>
    public string ChangeDataDirectory(string? newDir, bool copyLogsIfTargetEmpty = true)
    {
        lock (_lock)
        {
            var target = string.IsNullOrWhiteSpace(newDir)
                ? DefaultDataDir
                : NormalizeCustomDataDir(newDir);

            if (string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(DataDir)),
                Path.TrimEndingDirectorySeparator(target),
                StringComparison.OrdinalIgnoreCase))
            {
                return DataDir;
            }

            var oldLogsDir = LogsDir;
            var oldConfig = _config;

            Directory.CreateDirectory(target);
            var targetLogs = Path.Combine(target, "logs");
            var targetReports = Path.Combine(target, "reports");
            var targetConfig = Path.Combine(target, "config.json");
            Directory.CreateDirectory(targetLogs);
            Directory.CreateDirectory(targetReports);

            // 若目标目录还没有任何日志且允许迁移，把当前日志安全复制过去（绝不覆盖目标同名文件）
            if (copyLogsIfTargetEmpty
                && Directory.Exists(oldLogsDir)
                && Directory.GetFiles(targetLogs, "activity_*.jsonl").Length == 0)
            {
                foreach (var srcFile in Directory.GetFiles(oldLogsDir, "activity_*.jsonl"))
                {
                    var dstFile = Path.Combine(targetLogs, Path.GetFileName(srcFile));
                    if (!File.Exists(dstFile))
                    {
                        try { File.Copy(srcFile, dstFile, overwrite: false); } catch { }
                    }
                }
            }

            DataDir = target;
            LogsDir = targetLogs;
            ReportsDir = targetReports;
            ConfigPath = targetConfig;

            // 写入或清理引导指针文件
            if (IsCustomDataDir)
            {
                var ptrJson = JsonSerializer.Serialize(new { data_dir = DataDir }, JsonOpts);
                File.WriteAllText(PointerPath, ptrJson);
            }
            else if (File.Exists(PointerPath))
            {
                try { File.Delete(PointerPath); } catch { }
            }

            // 如果目标目录已经有 config.json 则加载它，否则将当前配置带入新目录
            if (File.Exists(ConfigPath))
            {
                _config = LoadOrCreate();
            }
            else
            {
                _config = oldConfig;
                SaveInternal(_config);
            }
        }

        ConfigChanged?.Invoke();
        return DataDir;
    }

    private void ReloadIfExternalModifiedLocked()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            var mtime = File.GetLastWriteTimeUtc(ConfigPath);
            if (mtime > _configMtimeUtc)
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    EnsureRequiredTags(cfg);
                    _config = cfg;
                    _configMtimeUtc = mtime;
                }
            }
        }
        catch
        {
            // 外部正在写入瞬间忽略，保留内存配置
        }
    }

    public AppConfig Snapshot()
    {
        lock (_lock)
        {
            ReloadIfExternalModifiedLocked();
            var json = JsonSerializer.Serialize(_config, JsonOpts);
            var snap = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? CreateDefaultConfig();
            EnsureRequiredTags(snap);
            return snap;
        }
    }

    public void Update(Action<AppConfig> mutator)
    {
        lock (_lock)
        {
            ReloadIfExternalModifiedLocked();
            mutator(_config);
            EnsureRequiredTags(_config);
            SaveInternal(_config);
            SyncAutoStart(_config.AutoStart);
        }
        ConfigChanged?.Invoke();
    }

    public void Replace(AppConfig newConfig)
    {
        lock (_lock)
        {
            EnsureRequiredTags(newConfig);
            newConfig.PollIntervalSeconds = Math.Clamp(newConfig.PollIntervalSeconds, 2, 60);
            newConfig.IdleThresholdSeconds = Math.Clamp(newConfig.IdleThresholdSeconds, 60, 3600);
            _config = newConfig;
            SaveInternal(_config);
            SyncAutoStart(_config.AutoStart);
        }
        ConfigChanged?.Invoke();
    }

    private AppConfig LoadOrCreate()
    {
        if (File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    EnsureRequiredTags(cfg);
                    cfg.AutoStart = ReadAutoStartStatus();
                    _configMtimeUtc = File.GetLastWriteTimeUtc(ConfigPath);
                    return cfg;
                }
            }
            catch
            {
                // 配置文件损坏时回退默认配置
            }
        }
        var def = CreateDefaultConfig();
        SaveInternal(def);
        return def;
    }

    private void SaveInternal(AppConfig cfg)
    {
        Directory.CreateDirectory(DataDir);
        var payload = JsonSerializer.Serialize(cfg, JsonOpts);
        Exception? lastErr = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var tmp = $"{ConfigPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, payload, new System.Text.UTF8Encoding(false));
                File.Move(tmp, ConfigPath, overwrite: true);
                try { _configMtimeUtc = File.GetLastWriteTimeUtc(ConfigPath); } catch { }
                return;
            }
            catch (IOException ex)
            {
                lastErr = ex;
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                Thread.Sleep(25 * (attempt + 1));
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
        if (lastErr != null) throw lastErr;
    }

    private static AppConfig CreateDefaultConfig()
    {
        var cfg = new AppConfig();
        EnsureRequiredTags(cfg);
        return cfg;
    }

    private static void EnsureRequiredTags(AppConfig cfg)
    {
        cfg.Tags ??= new List<TagDef>();
        // 去重（按不区分大小写的 id），避免配置损坏时 ToDictionary 抛异常
        var dedupTags = new List<TagDef>();
        var seenTagIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in cfg.Tags)
        {
            if (t == null || string.IsNullOrWhiteSpace(t.Id)) continue;
            if (seenTagIds.Add(t.Id.Trim()))
            {
                t.Id = t.Id.Trim();
                dedupTags.Add(t);
            }
        }
        cfg.Tags = dedupTags;

        // 反序列化后 System.Text.Json 会生成默认大小写敏感字典，这里统一重建为小写键 + OrdinalIgnoreCase
        var normManual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (cfg.ManualRules != null)
        {
            foreach (var kv in cfg.ManualRules)
            {
                var k = (kv.Key ?? "").Trim().ToLowerInvariant();
                var v = (kv.Value ?? "").Trim();
                if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                    normManual[k] = v;
            }
        }
        cfg.ManualRules = normManual;
        cfg.BrowserProcesses ??= new List<string>();
        cfg.BrowserProcesses = cfg.BrowserProcesses.Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        cfg.SystemIgnore ??= new List<string>();
        cfg.SystemIgnore = cfg.SystemIgnore.Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        cfg.LifecycleApps ??= new List<LifecycleWatchRule>();
        cfg.LifecycleApps = cfg.LifecycleApps
            .Where(rule => rule != null && !string.IsNullOrWhiteSpace(rule.Process)).ToList();
        cfg.PathRules ??= new List<PathRule>();
        cfg.PathRules = cfg.PathRules
            .Where(rule => rule != null && (!string.IsNullOrWhiteSpace(rule.ProcessContains)
                || !string.IsNullOrWhiteSpace(rule.PathContains))).ToList();
        cfg.UiSkin = NormalizeUiSkin(cfg.UiSkin);
        if (cfg.Tags.Count == 0)
        {
            cfg.Tags.AddRange(DefaultTags());
        }
        // 确保 untagged 兜底标签存在
        if (!cfg.Tags.Any(t => string.Equals(t.Id, "untagged", StringComparison.OrdinalIgnoreCase)))
        {
            cfg.Tags.Add(new TagDef
            {
                Id = "untagged",
                Name = "未标记",
                Color = "#9A978E",
                Role = "other",
                Builtin = true
            });
        }
    }

    public static List<TagDef> DefaultTags() => new()
    {
        new TagDef { Id = "play", Name = "娱乐与游戏", Color = "#F25C54", Role = "entertainment", Builtin = true },
        new TagDef { Id = "focus", Name = "专注与学习", Color = "#0A84FF", Role = "focus", Builtin = true },
        new TagDef { Id = "work", Name = "事务与兼职", Color = "#30D158", Role = "other", Builtin = true },
        new TagDef { Id = "chat", Name = "沟通与影音", Color = "#FF9F0A", Role = "communication", Builtin = true },
        new TagDef { Id = "untagged", Name = "未分类", Color = "#545458", Role = "other", Builtin = true }
    };

    /// <summary>
    /// 常见软件默认预设字典（仅在 UseBuiltinPresets = true 且用户未手动指定时生效）。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> BuiltinPresets =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // 专注 / 学习 / 开发 / 办公
            ["code.exe"] = "focus",
            ["devenv.exe"] = "focus",
            ["pycharm64.exe"] = "focus",
            ["idea64.exe"] = "focus",
            ["webstorm64.exe"] = "focus",
            ["goland64.exe"] = "focus",
            ["rider64.exe"] = "focus",
            ["clion64.exe"] = "focus",
            ["cursor.exe"] = "focus",
            ["antigravity.exe"] = "focus",
            ["windowsterminal.exe"] = "focus",
            ["powershell.exe"] = "focus",
            ["pwsh.exe"] = "focus",
            ["wsl.exe"] = "focus",
            ["ubuntu.exe"] = "focus",
            ["obsidian.exe"] = "focus",
            ["notion.exe"] = "focus",
            ["typora.exe"] = "focus",
            ["winword.exe"] = "focus",
            ["excel.exe"] = "focus",
            ["powerpnt.exe"] = "focus",
            ["wps.exe"] = "focus",
            ["docker desktop.exe"] = "focus",
            ["figma.exe"] = "focus",
            ["blender.exe"] = "focus",
            ["photoshop.exe"] = "focus",

            // 娱乐 / 游戏
            ["steam.exe"] = "play",
            ["wegame.exe"] = "play",
            ["league of legends.exe"] = "play",
            ["leagueclientux.exe"] = "play",
            ["valorant-win64-shipping.exe"] = "play",
            ["cs2.exe"] = "play",
            ["dota2.exe"] = "play",
            ["yuanshen.exe"] = "play",
            ["genshinimpact.exe"] = "play",
            ["starrail.exe"] = "play",
            ["endfield.exe"] = "play",
            ["arknights.exe"] = "play",
            ["worldofwarships64.exe"] = "play",
            ["worldofwarships.exe"] = "play",
            ["mumuplayer.exe"] = "play",
            ["mununxmain.exe"] = "play",
            ["mumunxmain.exe"] = "play",
            ["300.exe"] = "play",
            ["cyberpunk2077.exe"] = "play",
            ["eldenring.exe"] = "play",
            ["minecraft.exe"] = "play",

            // 沟通 / 影音
            ["qq.exe"] = "chat",
            ["wechat.exe"] = "chat",
            ["weixin.exe"] = "chat",
            ["wxwork.exe"] = "chat",
            ["dingtalk.exe"] = "chat",
            ["feishu.exe"] = "chat",
            ["lark.exe"] = "chat",
            ["discord.exe"] = "chat",
            ["telegram.exe"] = "chat",
            ["bilibili.exe"] = "chat",
            ["cloudmusic.exe"] = "chat",
            ["qqmusic.exe"] = "chat",
            ["spotify.exe"] = "chat",
            ["potplayermini64.exe"] = "chat",
            ["vlc.exe"] = "chat"
        };

    public static bool ResolveIsDark(string? theme)
    {
        if (string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(theme, "system", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
                var val = key?.GetValue("AppsUseLightTheme");
                if (val is int i) return i == 0;
            }
            catch { }
        }
        return true;
    }

    public static string NormalizeUiSkin(string? skin)
        => string.Equals(skin?.Trim(), "endfield", StringComparison.OrdinalIgnoreCase) ? "endfield" : "classic";

    public static bool ReadAutoStartStatus()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(AutoStartName) != null;
        }
        catch
        {
            return false;
        }
    }

    public static void SyncAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key == null) return;
            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AutoStartName, $"\"{exePath}\" --minimized");
                    key.DeleteValue(LegacyAutoStartName, false);
                }
            }
            else
            {
                key.DeleteValue(AutoStartName, false);
                key.DeleteValue(LegacyAutoStartName, false);
            }
        }
        catch
        {
            // 非致命，忽略注册表写入受限情况
        }
    }
}
