using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CircaTakt.Models;

namespace CircaTakt.Core;

/// <summary>
/// 纯本机环回 (127.0.0.1) 轻量 HTTP 服务，负责提供内嵌的结构主义 UI 与本地配置/统计 REST API。
/// 零外网暴露、零额外第三方 Web 框架依赖。
/// </summary>
public sealed class LocalServer : IDisposable
{
    private const string AppVersion = "0.5.0";
    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ConfigStore _store;
    private readonly ActivityTracker _tracker;
    private readonly ReportEngine _reports;
    private readonly ReportArchiveService _archive;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _indexHtmlBytes;
    private readonly byte[] _endfieldCssBytes;
    private readonly byte[] _endfieldJsBytes;
    private readonly ConcurrentDictionary<string, byte[]?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private Task? _loopTask;

    public Func<string, string?>? FolderPickerHandler { get; set; }
    public Func<string, string, Task<bool>>? RenderPdfHandler { get; set; }
    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";

    public LocalServer(ConfigStore store, ActivityTracker tracker, ReportEngine reports)
    {
        _store = store;
        _tracker = tracker;
        _reports = reports;
        _archive = new ReportArchiveService(store, reports);
        _indexHtmlBytes = LoadEmbeddedAsset("index.html", "<html><body><h1>CircaTakt UI resource missing</h1></body></html>");
        _endfieldCssBytes = LoadEmbeddedAsset("endfield-hud.css", "/* Endfield HUD stylesheet */");
        _endfieldJsBytes = LoadEmbeddedAsset("endfield-hud.js", "/* Endfield HUD script */");
    }

    public void Start(int? preferredPort = null)
    {
        Port = preferredPort.HasValue && preferredPort.Value > 0 ? preferredPort.Value : PickFreePort();
        _listener.Prefixes.Add(BaseUrl);
        _listener.Start();
        _loopTask = Task.Run(() => ServeLoopAsync(_cts.Token));
    }

    private static int PickFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static byte[] LoadEmbeddedAsset(string fileName, string fallback)
    {
        var asm = Assembly.GetExecutingAssembly();
        var resName = $"CircaTakt.UI.WebAssets.{fileName}";
        using var stream = asm.GetManifestResourceStream(resName);
        if (stream != null)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        // 开发兜底：从磁盘相对路径加载
        var diskPath = Path.Combine(AppContext.BaseDirectory, "UI", "WebAssets", fileName);
        if (File.Exists(diskPath))
            return File.ReadAllBytes(diskPath);

        return Encoding.UTF8.GetBytes(fallback);
    }

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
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
            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["Cache-Control"] = "no-store";

        try
        {
            var expectedHost = $"127.0.0.1:{Port}";
            var expectedLocalhost = $"localhost:{Port}";
            var host = req.Headers["Host"];
            if (!string.IsNullOrEmpty(host)
                && !string.Equals(host, expectedHost, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(host, expectedLocalhost, StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 403;
                await WriteJsonAsync(res, new { error = "Forbidden" });
                return;
            }

            var origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin)
                && !string.Equals(origin, $"http://127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(origin, $"http://localhost:{Port}", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 403;
                await WriteJsonAsync(res, new { error = "Forbidden" });
                return;
            }

            var path = req.Url?.AbsolutePath ?? "/";
            var method = req.HttpMethod.ToUpperInvariant();

            if (method == "GET" && (path == "/" || path == "/index.html"))
            {
                await WriteBytesAsync(res, _indexHtmlBytes, "text/html; charset=utf-8");
                return;
            }

            if (method == "GET" && path == "/endfield-hud.css")
            {
                await WriteBytesAsync(res, _endfieldCssBytes, "text/css; charset=utf-8");
                return;
            }

            if (method == "GET" && path == "/endfield-hud.js")
            {
                await WriteBytesAsync(res, _endfieldJsBytes, "application/javascript; charset=utf-8");
                return;
            }

            if (method == "GET" && path == "/api/icon")
            {
                var exePath = req.QueryString["path"] ?? "";
                var png = GetExeIconPng(exePath);
                if (png == null || png.Length == 0)
                {
                    res.StatusCode = 404;
                    res.Close();
                    return;
                }
                res.Headers["Cache-Control"] = "public, max-age=3600";
                await WriteBytesAsync(res, png, "image/png");
                return;
            }

            if (method == "GET" && path == "/api/status")
            {
                await WriteJsonAsync(res, new
                {
                    paused = _tracker.IsPaused,
                    live_process = _tracker.LiveProcess,
                    live_path = _tracker.LivePath,
                    live_tag_id = _tracker.LiveTagId,
                    active_bg_processes = _tracker.ActiveBgProcesses,
                    data_dir = _store.DataDir,
                    default_data_dir = _store.DefaultDataDir,
                    is_custom_data_dir = _store.IsCustomDataDir,
                    reports_dir = _store.ReportsDir,
                    exe_path = Environment.ProcessPath ?? "",
                    version = AppVersion
                });
                return;
            }

            if (method == "GET" && path == "/api/running-processes")
            {
                var cfg = _store.Snapshot();
                var ignore = new HashSet<string>(cfg.SystemIgnore, StringComparer.OrdinalIgnoreCase);
                var running = Win32Interop.GetVisibleGuiProcesses()
                    .Select(p => p.ExeName)
                    .Where(e => !string.IsNullOrWhiteSpace(e) && !ignore.Contains(e))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                await WriteJsonAsync(res, running);
                return;
            }

            if (method == "POST" && path == "/api/lifecycle-apps")
            {
                var body = await ReadJsonBodyAsync<LifecycleWatchRule>(req);
                if (body != null && !string.IsNullOrWhiteSpace(body.Process))
                {
                    var procName = body.Process.Trim();
                    if (!procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) procName += ".exe";
                    var alias = string.IsNullOrWhiteSpace(body.Alias) ? Path.GetFileNameWithoutExtension(procName) : body.Alias.Trim();
                    _store.Update(cfg =>
                    {
                        cfg.LifecycleApps ??= new();
                        cfg.LifecycleApps.RemoveAll(r => string.Equals(r.Process, procName, StringComparison.OrdinalIgnoreCase));
                        cfg.LifecycleApps.Add(new LifecycleWatchRule
                        {
                            Id = Guid.NewGuid().ToString("N")[..8],
                            Process = procName,
                            Alias = alias
                        });
                    });
                }
                await WriteJsonAsync(res, _store.Snapshot().LifecycleApps);
                return;
            }

            if (method == "DELETE" && path == "/api/lifecycle-apps")
            {
                var id = req.QueryString["id"] ?? "";
                _store.Update(cfg => cfg.LifecycleApps?.RemoveAll(r => r.Id == id));
                await WriteJsonAsync(res, _store.Snapshot().LifecycleApps);
                return;
            }

            if (method == "POST" && path == "/api/check-update")
            {
                var cfg = _store.Snapshot();
                var repo = (cfg.UpdateRepo ?? "").Trim().Trim('/');
                if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
                {
                    await WriteJsonAsync(res, new
                    {
                        ok = true,
                        configured = false,
                        current_version = AppVersion,
                        has_update = false,
                        message = $"当前版本 v{AppVersion}（尚未配置更新仓库，未发起联网）"
                    });
                    return;
                }
                try
                {
                    using var reqMsg = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
                    reqMsg.Headers.TryAddWithoutValidation("User-Agent", $"CircaTakt/{AppVersion}");
                    reqMsg.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                    using var resp = await UpdateHttp.SendAsync(reqMsg);
                    if (!resp.IsSuccessStatusCode)
                    {
                        await WriteJsonAsync(res, new
                        {
                            ok = false,
                            configured = true,
                            current_version = AppVersion,
                            has_update = false,
                            message = $"检查失败（HTTP {(int)resp.StatusCode}），请确认仓库地址或稍后再试"
                        });
                        return;
                    }
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    var tag = doc.RootElement.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "").TrimStart('v', 'V') : AppVersion;
                    var url = doc.RootElement.TryGetProperty("html_url", out var uEl) ? (uEl.GetString() ?? "") : $"https://github.com/{repo}/releases";
                    bool newer = Version.TryParse(tag, out var vNew) && Version.TryParse(AppVersion, out var vCur) && vNew > vCur;
                    await WriteJsonAsync(res, new
                    {
                        ok = true,
                        configured = true,
                        current_version = AppVersion,
                        latest_version = tag,
                        has_update = newer,
                        release_url = url,
                        message = newer ? $"发现新版本 v{tag}" : $"当前已是最新版本 v{AppVersion}"
                    });
                }
                catch
                {
                    await WriteJsonAsync(res, new
                    {
                        ok = false,
                        configured = true,
                        current_version = AppVersion,
                        has_update = false,
                        message = "无法连接更新服务器，请检查网络或仓库地址"
                    });
                }
                return;
            }

            if (method == "POST" && path == "/api/data-dir")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                string? newPath = body.ValueKind == JsonValueKind.Object
                    && body.TryGetProperty("path", out var pEl)
                    && pEl.ValueKind == JsonValueKind.String
                    ? pEl.GetString()
                    : null;
                bool copyExisting = !(body.ValueKind == JsonValueKind.Object
                    && body.TryGetProperty("copy_existing", out var cEl)
                    && cEl.ValueKind == JsonValueKind.False);

                var applied = _store.ChangeDataDirectory(newPath, copyExisting);
                await WriteJsonAsync(res, new
                {
                    ok = true,
                    data_dir = applied,
                    is_custom_data_dir = _store.IsCustomDataDir
                });
                return;
            }

            if (method == "POST" && path == "/api/pick-data-dir")
            {
                if (FolderPickerHandler == null)
                {
                    await WriteJsonAsync(res, new { ok = false, cancelled = true, error = "当前模式不支持图形文件夹选择" });
                    return;
                }
                var picked = FolderPickerHandler(_store.DataDir);
                if (string.IsNullOrWhiteSpace(picked))
                {
                    await WriteJsonAsync(res, new { ok = true, cancelled = true, data_dir = _store.DataDir });
                    return;
                }
                var applied = _store.ChangeDataDirectory(picked, copyLogsIfTargetEmpty: true);
                await WriteJsonAsync(res, new
                {
                    ok = true,
                    cancelled = false,
                    data_dir = applied,
                    is_custom_data_dir = _store.IsCustomDataDir
                });
                return;
            }

            if (method == "POST" && path == "/api/pause")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("paused", out var pEl))
                    _tracker.SetPaused(pEl.GetBoolean());
                else
                    _tracker.TogglePaused();

                await WriteJsonAsync(res, new { paused = _tracker.IsPaused });
                return;
            }

            if (method == "GET" && path == "/api/config")
            {
                await WriteJsonAsync(res, _store.Snapshot());
                return;
            }

            if (method == "POST" && path == "/api/config")
            {
                var patch = await ReadJsonBodyAsync<JsonElement>(req);
                _store.Update(cfg =>
                {
                    if (patch.TryGetProperty("poll_interval_seconds", out var v)) cfg.PollIntervalSeconds = Math.Clamp(v.GetInt32(), 2, 60);
                    if (patch.TryGetProperty("idle_threshold_seconds", out var v2)) cfg.IdleThresholdSeconds = Math.Clamp(v2.GetInt32(), 60, 3600);
                    if (patch.TryGetProperty("use_builtin_presets", out var v3)) cfg.UseBuiltinPresets = v3.GetBoolean();
                    if (patch.TryGetProperty("browser_context_override", out var v4))
                    {
                        cfg.BrowserContextOverride = v4.GetBoolean();
                        if (!patch.TryGetProperty("parallel_override_mode", out _))
                            cfg.ParallelOverrideMode = cfg.BrowserContextOverride ? "browser" : "off";
                    }
                    if (patch.TryGetProperty("parallel_override_mode", out var pmEl))
                    {
                        var pm = pmEl.GetString()?.ToLowerInvariant() ?? "browser";
                        cfg.ParallelOverrideMode = pm is "global" or "browser" or "off" ? pm : "browser";
                        cfg.BrowserContextOverride = cfg.ParallelOverrideMode != "off";
                    }
                    if (patch.TryGetProperty("auto_archive_weekly", out var v5)) cfg.AutoArchiveWeekly = v5.GetBoolean();
                    if (patch.TryGetProperty("auto_start", out var v6)) cfg.AutoStart = v6.GetBoolean();
                    if (patch.TryGetProperty("close_to_tray", out var v8)) cfg.CloseToTray = v8.GetBoolean();
                    if (patch.TryGetProperty("ambient_clock_bg", out var v11)) cfg.AmbientClockBg = v11.GetBoolean();
                    if (patch.TryGetProperty("enable_lifecycle_monitor", out var v9)) cfg.EnableLifecycleMonitor = v9.GetBoolean();
                    if (patch.TryGetProperty("mcp_allow_write", out var v12)) cfg.McpAllowWrite = v12.GetBoolean();
                    if (patch.TryGetProperty("update_repo", out var v10) && v10.ValueKind == JsonValueKind.String) cfg.UpdateRepo = v10.GetString()?.Trim() ?? "";
                    if (patch.TryGetProperty("theme", out var v7))
                    {
                        var th = v7.GetString()?.Trim().ToLowerInvariant();
                        cfg.Theme = th is "light" or "system" ? th : "dark";
                    }
                    if (patch.TryGetProperty("ui_skin", out var vSkin) && vSkin.ValueKind == JsonValueKind.String)
                    {
                        cfg.UiSkin = ConfigStore.NormalizeUiSkin(vSkin.GetString());
                    }
                    if (patch.TryGetProperty("rhythm_goals", out var rgEl) && rgEl.ValueKind == JsonValueKind.Object)
                    {
                        cfg.RhythmGoals ??= new RhythmGoals();
                        if (rgEl.TryGetProperty("daily_focus_hours", out var df) && df.ValueKind == JsonValueKind.Number)
                            cfg.RhythmGoals.DailyFocusHours = Math.Clamp(df.GetDouble(), 0, 24);
                        if (rgEl.TryGetProperty("daily_play_cap_hours", out var dp) && dp.ValueKind == JsonValueKind.Number)
                            cfg.RhythmGoals.DailyPlayCapHours = Math.Clamp(dp.GetDouble(), 0, 24);
                        if (rgEl.TryGetProperty("target_bedtime_hour", out var tb) && tb.ValueKind == JsonValueKind.Number)
                            cfg.RhythmGoals.TargetBedtimeHour = Math.Clamp(tb.GetInt32(), -1, 27);
                    }
                });
                await WriteJsonAsync(res, _store.Snapshot());
                return;
            }

            if (method == "GET" && path == "/api/report")
            {
                var range = req.QueryString["range"] ?? "7d";
                await WriteJsonAsync(res, _reports.BuildReport(range));
                return;
            }

            if (method == "GET" && path == "/api/processes")
            {
                int days = int.TryParse(req.QueryString["days"], out var d) ? Math.Clamp(d, 1, 365) : 30;
                await WriteJsonAsync(res, _reports.BuildProcessInventory(days));
                return;
            }

            if (method == "POST" && path == "/api/rules/manual")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                var proc = body.GetProperty("process").GetString()?.Trim().ToLowerInvariant() ?? "";
                string? tagId = body.TryGetProperty("tag_id", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()?.Trim()
                    : null;

                if (!string.IsNullOrEmpty(proc))
                {
                    bool invalidTag = false;
                    _store.Update(cfg =>
                    {
                        if (string.IsNullOrEmpty(tagId) || tagId == "__auto__")
                        {
                            cfg.ManualRules.Remove(proc);
                        }
                        else if (string.Equals(tagId, RuleEngine.IgnoreTagId, StringComparison.OrdinalIgnoreCase)
                            || cfg.Tags.Any(t => string.Equals(t.Id, tagId, StringComparison.OrdinalIgnoreCase)))
                        {
                            var canonical = cfg.Tags.FirstOrDefault(t => string.Equals(t.Id, tagId, StringComparison.OrdinalIgnoreCase))?.Id ?? RuleEngine.IgnoreTagId;
                            cfg.ManualRules[proc] = canonical;
                        }
                        else
                        {
                            invalidTag = true;
                        }
                    });
                    if (invalidTag)
                    {
                        res.StatusCode = 400;
                        await WriteJsonAsync(res, new { ok = false, error = "unknown_tag_id" });
                        return;
                    }
                }
                await WriteJsonAsync(res, new { ok = true });
                return;
            }

            if (method == "GET" && path == "/api/rules/agent-guide")
            {
                var filter = req.QueryString["filter"] ?? "untagged";
                bool includePaths = string.Equals(req.QueryString["include_paths"], "true", StringComparison.OrdinalIgnoreCase);
                int days = int.TryParse(req.QueryString["days"], out var d) ? Math.Clamp(d, 1, 365) : 30;
                await WriteJsonAsync(res, _archive.BuildAgentClassificationPayload(filter, includePaths, days));
                return;
            }

            if (method == "POST" && path == "/api/rules/batch")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                if (body.ValueKind != JsonValueKind.Object)
                {
                    res.StatusCode = 400;
                    await WriteJsonAsync(res, new { error = "Expected JSON object with rules array" });
                    return;
                }
                await WriteJsonAsync(res, _archive.ApplyAgentClassification(body));
                return;
            }

            if (method == "POST" && path == "/api/rules/path")
            {
                var body = await ReadJsonBodyAsync<PathRule>(req);
                if (body != null && !string.IsNullOrWhiteSpace(body.ProcessContains) && !string.IsNullOrWhiteSpace(body.TagId))
                {
                    bool invalidTag = false;
                    body.Id = string.IsNullOrWhiteSpace(body.Id) ? Guid.NewGuid().ToString("N")[..8] : body.Id;
                    _store.Update(cfg =>
                    {
                        bool valid = string.Equals(body.TagId, RuleEngine.IgnoreTagId, StringComparison.OrdinalIgnoreCase)
                            || cfg.Tags.Any(t => string.Equals(t.Id, body.TagId, StringComparison.OrdinalIgnoreCase));
                        if (!valid)
                        {
                            invalidTag = true;
                            return;
                        }
                        body.TagId = cfg.Tags.FirstOrDefault(t => string.Equals(t.Id, body.TagId, StringComparison.OrdinalIgnoreCase))?.Id ?? RuleEngine.IgnoreTagId;
                        cfg.PathRules.RemoveAll(r => r.Id == body.Id);
                        cfg.PathRules.Add(body);
                    });
                    if (invalidTag)
                    {
                        res.StatusCode = 400;
                        await WriteJsonAsync(res, new { ok = false, error = "unknown_tag_id" });
                        return;
                    }
                }
                await WriteJsonAsync(res, _store.Snapshot().PathRules);
                return;
            }

            if (method == "DELETE" && path == "/api/rules/path")
            {
                var id = req.QueryString["id"] ?? "";
                _store.Update(cfg => cfg.PathRules.RemoveAll(r => r.Id == id));
                await WriteJsonAsync(res, _store.Snapshot().PathRules);
                return;
            }

            if (method == "POST" && path == "/api/tags")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                if (body.ValueKind == JsonValueKind.Object)
                {
                    var id = body.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()?.Trim() : null;
                    var name = body.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString()?.Trim() : null;
                    var color = body.TryGetProperty("color", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString()?.Trim() : null;
                    var role = body.TryGetProperty("role", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString()?.Trim() : null;

                    _store.Update(cfg =>
                    {
                        var existing = !string.IsNullOrWhiteSpace(id)
                            ? cfg.Tags.FirstOrDefault(t => t.Id == id)
                            : null;
                        if (existing != null)
                        {
                            if (!string.IsNullOrWhiteSpace(name)) existing.Name = name;
                            if (!string.IsNullOrWhiteSpace(color)) existing.Color = color;
                            if (!string.IsNullOrWhiteSpace(role)) existing.Role = role;
                        }
                        else if (!string.IsNullOrWhiteSpace(name))
                        {
                            var newId = "tag_" + Guid.NewGuid().ToString("N")[..6];
                            // 插在 untagged 之前
                            int idx = cfg.Tags.FindIndex(t => t.Id == "untagged");
                            var def = new TagDef
                            {
                                Id = newId,
                                Name = name,
                                Color = string.IsNullOrWhiteSpace(color) ? "#BF5AF2" : color,
                                Role = string.IsNullOrWhiteSpace(role) ? "other" : role,
                                Builtin = false
                            };
                            if (idx >= 0) cfg.Tags.Insert(idx, def);
                            else cfg.Tags.Add(def);
                        }
                    });
                }
                await WriteJsonAsync(res, _store.Snapshot().Tags);
                return;
            }

            if (method == "POST" && path == "/api/tags/reorder")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("order", out var ordEl) && ordEl.ValueKind == JsonValueKind.Array)
                {
                    var desired = ordEl.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? "")
                        .Where(s => !string.IsNullOrEmpty(s) && s != "untagged")
                        .ToList();

                    _store.Update(cfg =>
                    {
                        var map = cfg.Tags.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
                        var reordered = new List<TagDef>();
                        foreach (var id in desired)
                        {
                            if (map.Remove(id, out var tag))
                                reordered.Add(tag);
                        }
                        foreach (var remain in map.Values.Where(t => t.Id != "untagged"))
                            reordered.Add(remain);
                        if (map.TryGetValue("untagged", out var untagged))
                            reordered.Add(untagged);
                        cfg.Tags = reordered;
                    });
                }
                await WriteJsonAsync(res, _store.Snapshot().Tags);
                return;
            }

            if (method == "DELETE" && path == "/api/tags")
            {
                var id = req.QueryString["id"] ?? "";
                if (!string.IsNullOrEmpty(id) && id != "untagged")
                {
                    _store.Update(cfg =>
                    {
                        var target = cfg.Tags.FirstOrDefault(t => t.Id == id);
                        if (target != null && !target.Builtin)
                        {
                            cfg.Tags.Remove(target);
                            foreach (var k in cfg.ManualRules.Where(kv => string.Equals(kv.Value, id, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
                                cfg.ManualRules.Remove(k);
                            cfg.PathRules.RemoveAll(r => string.Equals(r.TagId, id, StringComparison.OrdinalIgnoreCase));
                        }
                    });
                }
                await WriteJsonAsync(res, _store.Snapshot().Tags);
                return;
            }

            if (method == "GET" && path == "/api/ai-brief")
            {
                var range = req.QueryString["range"] ?? "7d";
                var fmt = req.QueryString["format"] ?? "json";
                bool exToday = !string.Equals(req.QueryString["exclude_today"], "false", StringComparison.OrdinalIgnoreCase);
                var brief = _archive.BuildAiBrief(range, exToday);
                if (string.Equals(fmt, "md", StringComparison.OrdinalIgnoreCase) || string.Equals(fmt, "markdown", StringComparison.OrdinalIgnoreCase))
                {
                    var bytes = Encoding.UTF8.GetBytes(brief.Markdown);
                    await WriteBytesAsync(res, bytes, "text/markdown; charset=utf-8");
                    return;
                }
                await WriteJsonAsync(res, brief);
                return;
            }

            if (method == "GET" && path == "/api/notes")
            {
                var map = _archive.LoadNotesMap();
                await WriteJsonAsync(res, map.Values.OrderByDescending(n => n.Day).ToList());
                return;
            }

            if (method == "POST" && path == "/api/notes")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                var day = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("day", out var dEl) ? (dEl.GetString() ?? "") : "";
                var text = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("text", out var tEl) ? (tEl.GetString() ?? "") : "";
                var saved = _archive.SaveDailyNote(day, text);
                await WriteJsonAsync(res, new { ok = true, note = saved });
                return;
            }

            if (method == "GET" && path == "/api/reports")
            {
                await WriteJsonAsync(res, _archive.ListReportFolders());
                return;
            }

            if (method == "POST" && (path == "/api/reports/generate" || path == "/api/export"))
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                var range = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("range", out var rEl)
                    ? rEl.GetString() ?? "7d"
                    : "7d";
                var note = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("note", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString()
                    : null;

                var item = _archive.CreateReportFolder(range, note);
                if (item == null)
                {
                    await WriteJsonAsync(res, new { ok = false, error = "该时间范围内暂无可总结的记录" });
                    return;
                }

                var pdfPath = _archive.GetReportFilePath(item.Id, "report.pdf");
                if (pdfPath != null && RenderPdfHandler != null)
                {
                    var printUrl = $"{BaseUrl}api/reports/{Uri.EscapeDataString(item.Id)}/print-view";
                    item.HasPdf = await RenderPdfHandler(printUrl, pdfPath);
                }

                await WriteJsonAsync(res, new { ok = true, report = item, path = item.FolderPath });
                return;
            }

            if (path.StartsWith("/api/reports/", StringComparison.OrdinalIgnoreCase))
            {
                var parts = path.Substring("/api/reports/".Length).Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 1)
                {
                    var id = Uri.UnescapeDataString(parts[0]);
                    var sub = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "";

                    if (method == "GET" && sub == "print-view")
                    {
                        var htmlPath = _archive.EnsurePrintHtml(id);
                        if (htmlPath == null || !File.Exists(htmlPath))
                        {
                            res.StatusCode = 404; res.Close(); return;
                        }
                        var bytes = await File.ReadAllBytesAsync(htmlPath);
                        await WriteBytesAsync(res, bytes, "text/html; charset=utf-8");
                        return;
                    }

                    if (method == "GET" && sub == "pdf")
                    {
                        var pdfPath = _archive.GetReportFilePath(id, "report.pdf");
                        if (pdfPath == null) { res.StatusCode = 404; res.Close(); return; }
                        if (!File.Exists(pdfPath) && RenderPdfHandler != null && _archive.EnsurePrintHtml(id) != null)
                        {
                            var printUrl = $"{BaseUrl}api/reports/{Uri.EscapeDataString(id)}/print-view";
                            await RenderPdfHandler(printUrl, pdfPath);
                        }
                        if (!File.Exists(pdfPath))
                        {
                            res.StatusCode = 404; res.Close(); return;
                        }
                        var bytes = await File.ReadAllBytesAsync(pdfPath);
                        res.ContentType = "application/pdf";
                        res.Headers["Content-Disposition"] = $"inline; filename=\"{id}.pdf\"";
                        res.ContentLength64 = bytes.Length;
                        await res.OutputStream.WriteAsync(bytes);
                        res.Close();
                        return;
                    }

                    if (method == "GET" && sub == "md")
                    {
                        var mdPath = _archive.GetReportFilePath(id, "brief.md");
                        if (mdPath == null || !File.Exists(mdPath)) { res.StatusCode = 404; res.Close(); return; }
                        var bytes = await File.ReadAllBytesAsync(mdPath);
                        await WriteBytesAsync(res, bytes, "text/markdown; charset=utf-8");
                        return;
                    }

                    if (method == "POST" && sub == "open")
                    {
                        var dir = _archive.GetReportFolderPath(id);
                        if (dir == null) { res.StatusCode = 404; res.Close(); return; }
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                        await WriteJsonAsync(res, new { ok = true, path = dir });
                        return;
                    }

                    if (method == "DELETE" && string.IsNullOrEmpty(sub))
                    {
                        bool del = _archive.DeleteReportFolder(id);
                        await WriteJsonAsync(res, new { ok = del });
                        return;
                    }
                }
            }

            if (method == "POST" && path == "/api/open-folder")
            {
                var body = await ReadJsonBodyAsync<JsonElement>(req);
                var which = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("target", out var tEl)
                    ? tEl.GetString() ?? "data"
                    : "data";
                var dir = which == "reports" ? _store.ReportsDir : _store.DataDir;
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                await WriteJsonAsync(res, new { ok = true, path = dir });
                return;
            }

            res.StatusCode = 404;
            await WriteJsonAsync(res, new { error = "Not Found" });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            res.StatusCode = 500;
            await WriteJsonAsync(res, new { error = "Internal server error" });
        }
    }

    private byte[]? GetExeIconPng(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        return _iconCache.GetOrAdd(exePath, p =>
        {
            try
            {
                if (!File.Exists(p)) return null;
                using var ico = Icon.ExtractAssociatedIcon(p);
                if (ico == null) return null;
                using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    g.DrawIcon(ico, new Rectangle(0, 0, 32, 32));
                }
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
            catch
            {
                return null;
            }
        });
    }

    private static async Task<T?> ReadJsonBodyAsync<T>(HttpListenerRequest req)
    {
        var contentType = req.Headers["Content-Type"];
        if (!string.IsNullOrEmpty(contentType)
            && !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            return default;

        using var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        var raw = await sr.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(raw)) return default;
        return JsonSerializer.Deserialize<T>(raw, JsonOpts);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, object obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        await WriteBytesAsync(res, bytes, "application/json; charset=utf-8");
    }

    private static async Task WriteBytesAsync(HttpListenerResponse res, byte[] bytes, string contentType)
    {
        res.ContentType = contentType;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _cts.Dispose();
    }
}
