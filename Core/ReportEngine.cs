using System.Globalization;
using System.Text;
using System.Text.Json;
using CircaTakt.Models;

namespace CircaTakt.Core;

/// <summary>
/// 动态实时重算引擎 + 进程清单扫描 + 自然周离线结构主义 HTML 自动归档。
/// 任何标签或口径调整都会在下次查询时立即回溯生效到所有历史数据。
/// </summary>
public sealed class ReportEngine
{
    private static readonly string[] WdNames = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ConfigStore _store;

    public ReportEngine(ConfigStore store)
    {
        _store = store;
    }

    public List<(DateOnly Date, string FilePath)> ListLogFiles()
    {
        var result = new List<(DateOnly Date, string FilePath)>();
        if (!Directory.Exists(_store.LogsDir)) return result;

        foreach (var fp in Directory.GetFiles(_store.LogsDir, "activity_*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(fp).Replace("activity_", "");
            if (DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                result.Add((dt, fp));
            }
        }
        result.Sort((a, b) => a.Date.CompareTo(b.Date));
        return result;
    }

    public static string GetIsoWeekId(DateOnly dt)
    {
        var d = dt.ToDateTime(TimeOnly.MinValue);
        int year = ISOWeek.GetYear(d);
        int week = ISOWeek.GetWeekOfYear(d);
        return $"{year}-W{week:D2}";
    }

    public Dictionary<string, List<(DateOnly Date, string FilePath)>> GroupByIsoWeek()
    {
        var map = new SortedDictionary<string, List<(DateOnly, string)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ListLogFiles())
        {
            var wid = GetIsoWeekId(item.Date);
            if (!map.TryGetValue(wid, out var list))
            {
                list = new List<(DateOnly, string)>();
                map[wid] = list;
            }
            list.Add(item);
        }
        return new Dictionary<string, List<(DateOnly, string)>>(map, StringComparer.OrdinalIgnoreCase);
    }

    public List<string> ListArchivedWeeks()
    {
        if (!Directory.Exists(_store.ReportsDir)) return new List<string>();
        var list = new List<string>();
        foreach (var dir in Directory.GetDirectories(_store.ReportsDir))
        {
            if (File.Exists(Path.Combine(dir, "brief.md"))
                || File.Exists(Path.Combine(dir, "report.pdf"))
                || File.Exists(Path.Combine(dir, "weekly_report.html")))
            {
                list.Add(Path.GetFileName(dir));
            }
        }
        list.Sort(StringComparer.Ordinal);
        list.Reverse();
        return list;
    }

    public List<FactEvent> ReadEventsFromFile(string fp)
    {
        var list = new List<FactEvent>();
        if (!File.Exists(fp)) return list;

        // FileShare.ReadWrite 防止与后台追加写入冲突
        using var fs = new FileStream(fp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            try
            {
                var ev = JsonSerializer.Deserialize<FactEvent>(line, JsonOpts);
                if (ev != null
                    && (ev.Type == "focus_span" || ev.Type == "app_session")
                    && ev.DurationSec > 0
                    && !string.IsNullOrWhiteSpace(ev.Process)
                    && DateTimeOffset.TryParse(ev.Start, out _))
                {
                    if (ev.Parallel != null)
                        ev.Parallel = ev.Parallel.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
                    list.Add(ev);
                }
            }
            catch
            {
                // 跳过单行损坏数据
            }
        }
        return list;
    }

    public DashboardReportDto BuildReport(string range = "7d")
    {
        var cfg = _store.Snapshot();
        var allFiles = ListLogFiles();
        var weeksMap = GroupByIsoWeek();
        var today = DateOnly.FromDateTime(DateTime.Now);

        List<(DateOnly Date, string FilePath)> selected;
        string rangeLabel;
        string rangeSub;

        if (string.Equals(range, "today", StringComparison.OrdinalIgnoreCase))
        {
            selected = allFiles.Where(f => f.Date == today).ToList();
            rangeLabel = $"今日实时 · {today:yyyy-MM-dd}";
            rangeSub = $"单日实时动态重算 · {WdNames[(int)today.DayOfWeek]}";
        }
        else if (string.Equals(range, "month", StringComparison.OrdinalIgnoreCase)
              || string.Equals(range, "28d", StringComparison.OrdinalIgnoreCase))
        {
            // 4 complete Mon–Sun calendar weeks ending with the current week
            int diffFromMonday = ((int)today.DayOfWeek + 6) % 7;
            var thisMonday = today.AddDays(-diffFromMonday);
            var startMonday = thisMonday.AddDays(-21); // 4 weeks = 28 days
            var fileMap = allFiles.ToDictionary(f => f.Date, f => f.FilePath);
            selected = new List<(DateOnly Date, string FilePath)>();
            for (int i = 0; i < 28; i++)
            {
                var d = startMonday.AddDays(i);
                selected.Add((d, fileMap.GetValueOrDefault(d, "")));
            }
            var displayEnd = startMonday.AddDays(27) > today ? today : startMonday.AddDays(27);
            rangeLabel = "近一个月（4 周）";
            rangeSub = $"{startMonday:yyyy-MM-dd} 至 {displayEnd:yyyy-MM-dd} · 共 4 周";
        }
        else if (range.StartsWith("week:", StringComparison.OrdinalIgnoreCase))
        {
            var wid = range.Substring(5).Trim().ToUpperInvariant();
            selected = weeksMap.TryGetValue(wid, out var wf) ? wf : new List<(DateOnly, string)>();
            rangeLabel = $"自然周 · {wid}";
            rangeSub = selected.Count > 0
                ? $"{selected[0].Date:yyyy-MM-dd} 至 {selected[^1].Date:yyyy-MM-dd} · 共 {selected.Count} 天日志"
                : "该周暂无日志数据";
        }
        else
        {
            var cutoff = today.AddDays(-6);
            selected = allFiles.Where(f => f.Date >= cutoff).ToList();
            if (selected.Count == 0 && allFiles.Count > 0)
            {
                selected = allFiles.TakeLast(7).ToList();
            }
            rangeLabel = "近 7 天总览";
            rangeSub = selected.Count > 0
                ? $"{selected[0].Date:yyyy-MM-dd} 至 {selected[^1].Date:yyyy-MM-dd} · 共 {selected.Count} 天实时重算"
                : "暂无采集日志（后台正在记录中）";
        }

        var tagRoleMap = cfg.Tags
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Role, StringComparer.OrdinalIgnoreCase);
        var validTagIds = cfg.Tags
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        var days = new List<DayReportDto>();
        var totalByTag = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in cfg.Tags) totalByTag[t.Id] = 0;

        foreach (var (dt, fp) in selected)
        {
            var dayDto = string.IsNullOrEmpty(fp)
                ? CreateEmptyDay(dt, cfg)
                : AnalyzeDay(dt, fp, cfg, tagRoleMap, validTagIds);
            days.Add(dayDto);
            foreach (var kv in dayDto.Totals)
            {
                totalByTag[kv.Key] = Math.Round(totalByTag.GetValueOrDefault(kv.Key) + kv.Value, 1);
            }
        }

        var inventory = BuildProcessInventory(30, cfg);
        // 仅将真正未匹配任何规则且非浏览器的常用软件计入导航红点，避免误扰
        var untagged = inventory.Where(i => i.Source == "untagged" && !i.IsBrowser && i.TotalMinutes >= 1.0).ToList();
        var archived = ListArchivedWeeks();
        var curWeekId = GetIsoWeekId(today);
        var weekOpts = weeksMap.Reverse().Select(kv =>
        {
            var first = kv.Value[0].Date;
            var last = kv.Value[^1].Date;
            var prefix = kv.Key == curWeekId ? "本周" : $"{first:MM/dd} – {last:MM/dd}";
            return new WeekOptionDto
            {
                Id = kv.Key,
                Label = kv.Key == curWeekId ? $"本周 ({first:MM/dd}–{last:MM/dd})" : prefix,
                Archived = archived.Contains(kv.Key)
            };
        }).ToList();

        var todayStr = today.ToString("yyyy-MM-dd");
        var todayDay = days.FirstOrDefault(d => d.Day == todayStr);
        double todayMins = todayDay != null ? Math.Round(todayDay.Totals.Values.Sum(), 1) : 0;
        bool includesIncompleteToday = days.Any(d => d.Day == todayStr);

        // 仅统计已完整结束的非今日记录；若周期内只有今天有数据，则 CompletedDaysCount 保持 0，不把半天当完整一天
        var completedRecorded = days.Where(d =>
        {
            if (d.Day == todayStr) return false;
            return d.Totals.Values.Sum() > 0;
        }).ToList();

        var completedTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in cfg.Tags) completedTotals[t.Id] = 0;
        foreach (var d in completedRecorded)
        {
            foreach (var kv in d.Totals)
                completedTotals[kv.Key] = Math.Round(completedTotals.GetValueOrDefault(kv.Key) + kv.Value, 1);
        }

        return new DashboardReportDto
        {
            RangeLabel = rangeLabel,
            RangeSubtitle = rangeSub,
            Days = days,
            TagTotals = totalByTag,
            UntaggedCount = untagged.Count,
            UntaggedTop = untagged.Take(6).ToList(),
            AvailableWeeks = weeksMap.Keys.Reverse().ToList(),
            WeekOptions = weekOpts,
            ArchivedWeeks = archived,
            CompletedDaysCount = completedRecorded.Count,
            CompletedTagTotals = completedTotals,
            IncludesIncompleteToday = includesIncompleteToday,
            TodayMinutes = todayMins
        };
    }

    private static DayReportDto CreateEmptyDay(DateOnly dt, AppConfig cfg)
    {
        var totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in cfg.Tags) totals[t.Id] = 0;
        return new DayReportDto
        {
            Day = dt.ToString("yyyy-MM-dd"),
            Label = dt.ToString("MM-dd"),
            Wd = WdNames[(int)dt.DayOfWeek],
            Totals = totals,
            IdleMinutes = 0,
            Switches = 0,
            BlockSwitches = 0,
            MaxStreakMinutes = 0,
            Hourly = new Dictionary<string, Dictionary<string, double>>(),
            Timeline = new List<TimeSliceDto>(),
            TopProcs = new List<ProcStatDto>()
        };
    }

    private DayReportDto AnalyzeDay(
        DateOnly dt,
        string fp,
        AppConfig cfg,
        Dictionary<string, string> tagRoleMap,
        Dictionary<string, string> validTagIds)
    {
        var events = ReadEventsFromFile(fp);
        var tagSec = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hourlySec = new Dictionary<int, Dictionary<string, int>>();
        // 288 x 5-minute slots for high-resolution 24h clock dial
        var slotSec = new Dictionary<string, int>?[288];
        var procSec = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var procTagSec = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var procCoactiveSec = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var procPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bgSec = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var bgCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var browserSet = new HashSet<string>(cfg.BrowserProcesses ?? new(), StringComparer.OrdinalIgnoreCase);
        int idleSec = 0;
        int consecutiveIdleSec = 0;
        DateTimeOffset? lastActiveEnd = null;

        string? prevAppKey = null;
        int switches = 0;
        int maxStreak = 0;
        int curStreak = 0;

        foreach (var ev in events)
        {
            try
            {
                if (ev.Type == "app_session")
                {
                    if (!string.IsNullOrWhiteSpace(ev.Process))
                    {
                        bgSec[ev.Process] = bgSec.GetValueOrDefault(ev.Process) + ev.DurationSec;
                        if (ev.Checkpoint != true)
                            bgCount[ev.Process] = bgCount.GetValueOrDefault(ev.Process) + 1;
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(ev.Process)) continue;
                var res = RuleEngine.ResolveFact(ev, cfg);
                int dur = ev.DurationSec;

                bool parsedStart = DateTimeOffset.TryParse(ev.Start, out var startTs);
                DateTimeOffset clampedStart = startTs;
                DateTimeOffset clampedEnd = startTs;
                if (parsedStart)
                {
                    var endTs = DateTimeOffset.TryParse(ev.End, out var parsedEnd) && parsedEnd > startTs
                        ? parsedEnd
                        : startTs.AddSeconds(dur);
                    // 按文件所属自然日边界 [00:00, 24:00) 裁剪，兼容早期未跨午夜切分的历史日志
                    var dayStart = new DateTimeOffset(dt.ToDateTime(TimeOnly.MinValue), startTs.Offset);
                    var dayEnd = dayStart.AddDays(1);
                    clampedStart = startTs < dayStart ? dayStart : startTs;
                    clampedEnd = endTs > dayEnd ? dayEnd : endTs;
                    if (clampedEnd <= clampedStart) continue;
                    int spanSec = (int)Math.Round((clampedEnd - clampedStart).TotalSeconds);
                    if (spanSec < dur) dur = spanSec;
                    if (dur <= 0) continue;
                }

                if (res.Source == "idle")
                {
                    idleSec += dur;
                    consecutiveIdleSec += dur;
                    if (consecutiveIdleSec >= 900)
                    {
                        curStreak = 0;
                        prevAppKey = null; // 连续空闲 >=15 分钟后重新坐回电脑，打断专注块且不计切窗
                    }
                    continue;
                }
                if (res.Source is "system" or "ignore")
                    continue;

                consecutiveIdleSec = 0;
                if (parsedStart)
                {
                    // 休眠/关机/重启造成 >=15 分钟的记录空白同样断开专注块与切窗链
                    if (lastActiveEnd.HasValue && (clampedStart - lastActiveEnd.Value).TotalSeconds >= 900)
                    {
                        curStreak = 0;
                        prevAppKey = null;
                    }
                    lastActiveEnd = clampedEnd;
                }

                var tid = validTagIds.TryGetValue(res.TagId, out var canonicalTid) ? canonicalTid : RuleEngine.UntaggedId;
                tagSec[tid] = tagSec.GetValueOrDefault(tid) + dur;

                if (parsedStart)
                {
                    int startSecOfDay = clampedStart.Hour * 3600 + clampedStart.Minute * 60 + clampedStart.Second;

                    // 按起止秒数精确跨小时分配，确保 hourly / 五时段与 totals 口径一致
                    int hRem = dur;
                    int hCur = startSecOfDay;
                    while (hRem > 0 && hCur < 86400)
                    {
                        int hIdx = hCur / 3600;
                        int hEnd = (hIdx + 1) * 3600;
                        int chunk = Math.Min(hRem, hEnd - hCur);
                        if (!hourlySec.TryGetValue(hIdx, out var hMap))
                        {
                            hMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            hourlySec[hIdx] = hMap;
                        }
                        hMap[tid] = hMap.GetValueOrDefault(tid) + chunk;
                        hCur += chunk;
                        hRem -= chunk;
                    }

                    // Distribute duration across 5-minute clock slots accurately
                    int rem = dur;
                    int cur = startSecOfDay;
                    while (rem > 0 && cur < 86400)
                    {
                        int slotIdx = cur / 300;
                        int slotEnd = (slotIdx + 1) * 300;
                        int chunk = Math.Min(rem, slotEnd - cur);
                        slotSec[slotIdx] ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        slotSec[slotIdx]![tid] = slotSec[slotIdx]!.GetValueOrDefault(tid) + chunk;
                        cur += chunk;
                        rem -= chunk;
                    }
                }

                var disp = string.IsNullOrWhiteSpace(res.DisplayName) ? ev.Process : res.DisplayName;
                // 真实切窗：统计全部有效采样中的前台软件切换（排除系统/忽略/空闲，5 秒采样间隔已自然过滤 1-2 秒瞬时误触）
                if (prevAppKey != null && !string.Equals(prevAppKey, disp, StringComparison.OrdinalIgnoreCase))
                    switches++;
                prevAppKey = disp;

                procSec[disp] = procSec.GetValueOrDefault(disp) + dur;
                if (!string.IsNullOrWhiteSpace(ev.Path) && !procPath.ContainsKey(disp))
                    procPath[disp] = ev.Path;
                if (!procTagSec.TryGetValue(disp, out var ptMap))
                {
                    ptMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    procTagSec[disp] = ptMap;
                }
                ptMap[tid] = ptMap.GetValueOrDefault(tid) + dur;
                if (res.Source is "browser_ctx" or "parallel_override")
                    procCoactiveSec[disp] = procCoactiveSec.GetValueOrDefault(disp) + dur;

                var role = tagRoleMap.GetValueOrDefault(tid, "other");
                if (role == "focus")
                {
                    curStreak += dur;
                    if (curStreak > maxStreak) maxStreak = curStreak;
                }
                else if (role == "entertainment")
                {
                    curStreak = 0;
                }
            }
            catch
            {
                // 单条异常记录跳过，不拖垮整日统计
            }
        }

        var totalsMin = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in cfg.Tags)
        {
            totalsMin[t.Id] = Math.Round(tagSec.GetValueOrDefault(t.Id) / 60.0, 1);
        }

        var hourlyOut = new Dictionary<string, Dictionary<string, double>>();
        foreach (var kv in hourlySec.OrderBy(k => k.Key))
        {
            var m = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var inner in kv.Value)
            {
                if (inner.Value > 0)
                {
                    double mins = Math.Round(inner.Value / 60.0, 2);
                    if (mins > 0) m[inner.Key] = mins;
                }
            }
            if (m.Count > 0)
                hourlyOut[kv.Key.ToString()] = m;
        }

        var topProcs = procSec
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv =>
            {
                var pt = procTagSec[kv.Key];
                var mainTag = pt.OrderByDescending(x => x.Value).First().Key;
                int coSec = procCoactiveSec.GetValueOrDefault(kv.Key);
                bool isBrowserUnpinned = browserSet.Contains(kv.Key)
                    && !cfg.ManualRules.ContainsKey(kv.Key.ToLowerInvariant());
                string attr = (coSec > 0 && (coSec * 2 >= kv.Value || isBrowserUnpinned))
                    || (isBrowserUnpinned && string.Equals(mainTag, RuleEngine.UntaggedId, StringComparison.OrdinalIgnoreCase))
                    ? "browser_coactive"
                    : "direct";
                var tagMins = pt
                    .Where(x => x.Value > 0)
                    .ToDictionary(x => x.Key, x => Math.Round(x.Value / 60.0, 2), StringComparer.OrdinalIgnoreCase);
                return new ProcStatDto
                {
                    Name = kv.Key,
                    Minutes = Math.Round(kv.Value / 60.0, 1),
                    TagId = mainTag,
                    Path = procPath.GetValueOrDefault(kv.Key, ""),
                    TagMinutes = tagMins,
                    BrowserCoactiveMinutes = Math.Round(coSec / 60.0, 1),
                    Attribution = attr
                };
            })
            .ToList();

        var timeline = new List<TimeSliceDto>();
        for (int s = 0; s < 288; s++)
        {
            var map = slotSec[s];
            if (map == null || map.Count == 0) continue;
            int totalSlot = 0;
            string domTag = RuleEngine.UntaggedId;
            int bestVal = -1;
            foreach (var kv in map)
            {
                totalSlot += kv.Value;
                if (kv.Value > bestVal)
                {
                    bestVal = kv.Value;
                    domTag = kv.Key;
                }
            }
            if (totalSlot < 30) continue;
            int sm = s * 5;
            int em = sm + 5;
            if (timeline.Count > 0 && timeline[^1].EndMin == sm && string.Equals(timeline[^1].TagId, domTag, StringComparison.OrdinalIgnoreCase))
            {
                timeline[^1].EndMin = em;
            }
            else
            {
                timeline.Add(new TimeSliceDto { StartMin = sm, EndMin = em, TagId = domTag });
            }
        }

        int blockSwitches = 0;
        for (int i = 1; i < timeline.Count; i++)
        {
            if (!string.Equals(timeline[i].TagId, timeline[i - 1].TagId, StringComparison.OrdinalIgnoreCase))
                blockSwitches++;
        }

        var aliasMap = (cfg.LifecycleApps ?? new())
            .Where(r => !string.IsNullOrWhiteSpace(r.Process))
            .GroupBy(r => r.Process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? r.Process : r.Process + ".exe", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Alias, StringComparer.OrdinalIgnoreCase);

        var bgSessions = bgSec
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new BgSessionStatDto
            {
                Process = kv.Key,
                Name = aliasMap.TryGetValue(kv.Key, out var al) && !string.IsNullOrWhiteSpace(al) ? al : Path.GetFileNameWithoutExtension(kv.Key),
                Minutes = Math.Round(kv.Value / 60.0, 1),
                Sessions = Math.Max(1, bgCount.GetValueOrDefault(kv.Key, 0))
            })
            .ToList();

        return new DayReportDto
        {
            Day = dt.ToString("yyyy-MM-dd"),
            Label = dt.ToString("MM-dd"),
            Wd = WdNames[(int)dt.DayOfWeek],
            Totals = totalsMin,
            IdleMinutes = Math.Round(idleSec / 60.0, 1),
            Switches = switches,
            BlockSwitches = blockSwitches,
            MaxStreakMinutes = Math.Round(maxStreak / 60.0, 1),
            Hourly = hourlyOut,
            Timeline = timeline,
            BgSessions = bgSessions,
            TopProcs = topProcs
        };
    }

    public List<ProcessInventoryItem> BuildProcessInventory(int lookbackDays = 30, AppConfig? cfgOverride = null)
    {
        var cfg = cfgOverride ?? _store.Snapshot();
        var cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-lookbackDays);
        var files = ListLogFiles().Where(f => f.Date >= cutoff).ToList();
        if (files.Count == 0) files = ListLogFiles();

        var secMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var pathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var originalName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (_, fp) in files)
        {
            foreach (var ev in ReadEventsFromFile(fp))
            {
                if (ev.Type != "focus_span") continue;
                if (string.IsNullOrWhiteSpace(ev.Process)) continue;
                if (string.Equals(ev.Process, "IDLE", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ev.Process, "SYSTEM_OR_DESKTOP", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (cfg.SystemIgnore.Any(s => string.Equals(s, ev.Process, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var key = ev.Process.ToLowerInvariant();
                secMap[key] = secMap.GetValueOrDefault(key) + ev.DurationSec;
                originalName.TryAdd(key, ev.Process);
                if (!string.IsNullOrWhiteSpace(ev.Path) && !pathMap.ContainsKey(key))
                    pathMap[key] = ev.Path;
            }
        }

        // 把用户已手动配置的进程也纳入列表，方便管理
        foreach (var kv in cfg.ManualRules)
        {
            var key = kv.Key.ToLowerInvariant();
            if (!secMap.ContainsKey(key))
            {
                secMap[key] = 0;
                originalName[key] = kv.Key;
            }
        }

        var items = new List<ProcessInventoryItem>();
        foreach (var kv in secMap.OrderByDescending(x => x.Value))
        {
            var proc = originalName[kv.Key];
            var samplePath = pathMap.GetValueOrDefault(kv.Key, "");
            var resolved = RuleEngine.ResolveBase(proc, samplePath, cfg);
            cfg.ManualRules.TryGetValue(kv.Key, out var manualTag);
            ConfigStore.BuiltinPresets.TryGetValue(kv.Key, out var presetTag);
            bool isBrowser = cfg.BrowserProcesses.Any(b => string.Equals(b, proc, StringComparison.OrdinalIgnoreCase));

            items.Add(new ProcessInventoryItem
            {
                Process = proc,
                SamplePath = samplePath,
                TotalMinutes = Math.Round(kv.Value / 60.0, 1),
                EffectiveTagId = resolved.TagId,
                Source = resolved.Source,
                ManualTagId = manualTag,
                PresetTagId = presetTag,
                IsBrowser = isBrowser
            });
        }

        return items;
    }

    /// <summary>
    /// 按单日获取精确分析结果（供 MCP get_day_slices 与简报引擎复用）。
    /// </summary>
    public DayReportDto? BuildSingleDay(string dayStr)
    {
        if (!DateOnly.TryParseExact(dayStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return null;
        var cfg = _store.Snapshot();
        var fp = Path.Combine(_store.LogsDir, $"activity_{dt:yyyy-MM-dd}.jsonl");
        if (!File.Exists(fp)) return CreateEmptyDay(dt, cfg);
        var tagRoleMap = cfg.Tags
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Role, StringComparer.OrdinalIgnoreCase);
        var validTagIds = cfg.Tags
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        return AnalyzeDay(dt, fp, cfg, tagRoleMap, validTagIds);
    }

    public List<string> AutoArchiveCompletedWeeks(bool force = false)
    {
        var curWeekId = GetIsoWeekId(DateOnly.FromDateTime(DateTime.Now));
        var created = new List<string>();
        var archive = new ReportArchiveService(_store, this);

        foreach (var kv in GroupByIsoWeek())
        {
            var wid = kv.Key;
            if (string.CompareOrdinal(wid, curWeekId) >= 0)
                continue;

            var outDir = Path.Combine(_store.ReportsDir, wid);
            if (File.Exists(Path.Combine(outDir, "brief.md")) && !force)
                continue;

            var item = archive.CreateReportFolder($"week:{wid}", fixedFolderId: wid);
            if (item != null)
                created.Add(item.FolderPath);
        }
        return created;
    }

}
