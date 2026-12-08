using System.Globalization;
using System.Text;
using System.Text.Json;
using TimeGrid.Models;

namespace TimeGrid.Core;

/// <summary>
/// 动态实时重算引擎 + 进程清单扫描 + 自然周离线结构主义 HTML 自动归档。
/// 任何标签或口径调整都会在下次查询时立即回溯生效到所有历史数据。
/// </summary>
public sealed class ReportEngine
{
    private static readonly string[] WdNames = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
    private const int ModeConfirmSec = 180;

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
        var map = new SortedDictionary<string, List<(DateOnly, string)>>(StringComparer.Ordinal);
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
        return new Dictionary<string, List<(DateOnly, string)>>(map);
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
                if (ev != null && (ev.Type == "focus_span" || ev.Type == "app_session") && ev.DurationSec > 0)
                {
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
            rangeLabel = "近一个月（4 周）";
            rangeSub = $"{startMonday:yyyy-MM-dd} 至 {startMonday.AddDays(27):yyyy-MM-dd} · 共 4 周";
        }
        else if (range.StartsWith("week:", StringComparison.OrdinalIgnoreCase))
        {
            var wid = range.Substring(5).Trim();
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

        var tagRoleMap = cfg.Tags.ToDictionary(t => t.Id, t => t.Role, StringComparer.OrdinalIgnoreCase);
        var validTagIds = new HashSet<string>(cfg.Tags.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);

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
        bool includesIncompleteToday = days.Count > 1 && days.Any(d => d.Day == todayStr);
        var todayDay = days.FirstOrDefault(d => d.Day == todayStr);
        double todayMins = todayDay != null ? Math.Round(todayDay.Totals.Values.Sum(), 1) : 0;

        var completedRecorded = days.Where(d =>
        {
            double s = d.Totals.Values.Sum();
            if (s <= 0) return false;
            return !includesIncompleteToday || d.Day != todayStr;
        }).ToList();

        var completedTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in cfg.Tags) completedTotals[t.Id] = 0;
        if (completedRecorded.Count > 0)
        {
            foreach (var d in completedRecorded)
            {
                foreach (var kv in d.Totals)
                    completedTotals[kv.Key] = Math.Round(completedTotals.GetValueOrDefault(kv.Key) + kv.Value, 1);
            }
        }
        else
        {
            foreach (var kv in totalByTag) completedTotals[kv.Key] = kv.Value;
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
            CompletedDaysCount = completedRecorded.Count > 0 ? completedRecorded.Count : Math.Max(1, days.Count(d => d.Totals.Values.Sum() > 0)),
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
        HashSet<string> validTagIds)
    {
        var events = ReadEventsFromFile(fp);
        var tagSec = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hourlySec = new Dictionary<int, Dictionary<string, int>>();
        // 288 x 5-minute slots for high-resolution 24h clock dial
        var slotSec = new Dictionary<string, int>?[288];
        var procSec = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var procTagSec = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var procPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bgSec = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var bgCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int idleSec = 0;

        string? confirmedMode = null;
        string? pendingMode = null;
        int pendingSec = 0;
        int switches = 0;
        int maxStreak = 0;
        int curStreak = 0;

        foreach (var ev in events)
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

            var res = RuleEngine.ResolveFact(ev, cfg);
            int dur = ev.DurationSec;

            if (res.Source == "idle")
            {
                idleSec += dur;
                if (dur >= 900) curStreak = 0;
                continue;
            }
            if (res.Source is "system" or "ignore")
                continue;

            var tid = validTagIds.Contains(res.TagId) ? res.TagId : RuleEngine.UntaggedId;
            tagSec[tid] = tagSec.GetValueOrDefault(tid) + dur;

            if (DateTimeOffset.TryParse(ev.Start, out var startTs))
            {
                int h = startTs.Hour;
                if (!hourlySec.TryGetValue(h, out var hMap))
                {
                    hMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    hourlySec[h] = hMap;
                }
                hMap[tid] = hMap.GetValueOrDefault(tid) + dur;

                // Distribute duration across 5-minute clock slots accurately
                int startSecOfDay = startTs.Hour * 3600 + startTs.Minute * 60 + startTs.Second;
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
            procSec[disp] = procSec.GetValueOrDefault(disp) + dur;
            if (!string.IsNullOrWhiteSpace(ev.Path) && !procPath.ContainsKey(disp))
                procPath[disp] = ev.Path;
            if (!procTagSec.TryGetValue(disp, out var ptMap))
            {
                ptMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                procTagSec[disp] = ptMap;
            }
            ptMap[tid] = ptMap.GetValueOrDefault(tid) + dur;

            var role = tagRoleMap.GetValueOrDefault(tid, "other");
            string? mode = role == "focus" ? "FOCUS" : (role == "entertainment" ? "PLAY" : null);

            if (mode != null)
            {
                if (mode == confirmedMode)
                {
                    pendingMode = null;
                    pendingSec = 0;
                }
                else
                {
                    if (mode == pendingMode) pendingSec += dur;
                    else { pendingMode = mode; pendingSec = dur; }

                    if (pendingSec >= ModeConfirmSec)
                    {
                        if (confirmedMode != null) switches++;
                        confirmedMode = mode;
                        pendingMode = null;
                        pendingSec = 0;
                    }
                }
            }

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
                if (inner.Value >= 30)
                    m[inner.Key] = Math.Round(inner.Value / 60.0, 1);
            }
            if (m.Count > 0)
                hourlyOut[kv.Key.ToString()] = m;
        }

        var topProcs = procSec
            .OrderByDescending(kv => kv.Value)
            .Take(8)
            .Select(kv =>
            {
                var mainTag = procTagSec[kv.Key].OrderByDescending(x => x.Value).First().Key;
                return new ProcStatDto
                {
                    Name = kv.Key,
                    Minutes = Math.Round(kv.Value / 60.0, 1),
                    TagId = mainTag,
                    Path = procPath.GetValueOrDefault(kv.Key, "")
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
        var tagRoleMap = cfg.Tags.ToDictionary(t => t.Id, t => t.Role, StringComparer.OrdinalIgnoreCase);
        var validTagIds = new HashSet<string>(cfg.Tags.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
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

    public string ExportStandaloneHtml(string range, string? targetDir = null)
    {
        var cfg = _store.Snapshot();
        var report = BuildReport(range);
        if (report.Days.Count == 0) return "";

        string folderName = range.StartsWith("week:", StringComparison.OrdinalIgnoreCase)
            ? range.Substring(5).Trim()
            : $"export_{DateTime.Now:yyyy-MM-dd_HHmm}";

        var outDir = targetDir ?? Path.Combine(_store.ReportsDir, folderName);
        Directory.CreateDirectory(outDir);

        var htmlPath = Path.Combine(outDir, "weekly_report.html");
        var jsonPath = Path.Combine(outDir, "summary.json");

        var payload = new
        {
            generated_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            tags = cfg.Tags,
            report
        };

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        File.WriteAllText(htmlPath, RenderStandaloneConstructivistHtml(payload, cfg.Theme), Encoding.UTF8);
        return htmlPath;
    }

    private static string RenderStandaloneConstructivistHtml(object payloadObj, string defaultTheme)
    {
        var dataJson = JsonSerializer.Serialize(payloadObj);
        var themeAttr = defaultTheme == "dark" ? "dark" : "light";
        return $$"""
<!DOCTYPE html>
<html lang="zh-CN" data-theme="{{themeAttr}}">
<head>
<meta charset="UTF-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<title>TimeGrid · 离线结构主义时刻报告</title>
<style>
  :root {
    --bg:#F4F2EC; --panel:#FAF9F5; --ink:#141413; --muted:#68665E; --rule:#D8D4CA; --accent:#EAE6DC;
  }
  :root[data-theme="dark"] {
    --bg:#111110; --panel:#191917; --ink:#F2EFE9; --muted:#928F86; --rule:#2E2D29; --accent:#24231F;
  }
  * { box-sizing:border-box; }
  body { margin:0; background:var(--bg); color:var(--ink); font-family:"Segoe UI","PingFang SC","Microsoft YaHei",sans-serif; font-size:13px; line-height:1.5; }
  .wrap { max-width:1040px; margin:0 auto; padding:28px 20px 44px; }
  .tabnum { font-variant-numeric:tabular-nums; font-family:ui-monospace,"Cascadia Mono","Consolas",monospace; }
  header { display:flex; flex-wrap:wrap; justify-content:space-between; align-items:flex-end; gap:14px; border-bottom:2px solid var(--ink); padding-bottom:14px; margin-bottom:20px; }
  h1 { margin:4px 0 0; font-size:24px; font-weight:700; letter-spacing:-0.02em; }
  .kicker { font-size:11px; letter-spacing:0.12em; text-transform:uppercase; color:var(--muted); }
  .btn { background:var(--panel); color:var(--ink); border:1px solid var(--ink); padding:5px 12px; font-size:12px; cursor:pointer; }
  .btn:hover { background:var(--ink); color:var(--bg); }
  .grid4 { display:grid; grid-template-columns:repeat(4,1fr); border-top:1px solid var(--ink); border-left:1px solid var(--ink); margin-bottom:20px; }
  @media(max-width:760px){ .grid4 { grid-template-columns:repeat(2,1fr); } }
  .kpi { background:var(--panel); border-right:1px solid var(--ink); border-bottom:1px solid var(--ink); padding:14px 16px; }
  .kpi-num { font-size:26px; font-weight:700; margin-top:6px; }
  .block { background:var(--panel); border:1px solid var(--ink); padding:16px 18px; margin-bottom:18px; }
  .block-head { display:flex; justify-content:space-between; align-items:center; flex-wrap:wrap; gap:8px; border-bottom:1px solid var(--rule); padding-bottom:10px; margin-bottom:14px; }
  .legend { display:flex; flex-wrap:wrap; gap:12px; font-size:12px; }
  .swatch { width:10px; height:10px; display:inline-block; vertical-align:middle; margin-right:5px; }
  .dna { display:grid; grid-template-columns:76px repeat(24,minmax(20px,1fr)); gap:3px; min-width:660px; }
  .cell { height:32px; background:var(--bg); border:1px solid var(--rule); display:flex; flex-direction:column-reverse; overflow:hidden; }
  .scroll { overflow-x:auto; }
  footer { margin-top:20px; font-size:11px; color:var(--muted); display:flex; justify-content:space-between; border-top:1px solid var(--rule); padding-top:10px; }
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div>
      <div class="kicker">TIMEGRID / CONSTRUCTIVIST TELEMETRY REPORT</div>
      <h1 id="r-title"></h1>
      <div id="r-sub" style="color:var(--muted);font-size:12px;margin-top:2px"></div>
    </div>
    <button class="btn" onclick="document.documentElement.dataset.theme=document.documentElement.dataset.theme==='dark'?'light':'dark'">明暗切换</button>
  </header>
  <div id="legend" class="legend" style="margin-bottom:14px"></div>
  <div id="kpis" class="grid4"></div>
  <div class="block">
    <div class="block-head"><strong>01 / 24 小时作息构图矩阵</strong><span style="color:var(--muted);font-size:12px">每格高度 = 60 分钟真实占比</span></div>
    <div class="scroll"><div id="dna" class="dna"></div></div>
  </div>
  <div class="block">
    <div class="block-head"><strong>02 / 每日时间结构（小时）</strong><span style="color:var(--muted);font-size:12px">不含离开/挂机</span></div>
    <div class="scroll"><div id="bars"></div></div>
  </div>
  <footer><span>纯本地离线导出 · 零联网 · 零窗口标题采集</span><span id="gen-at" class="tabnum"></span></footer>
</div>
<script>
const P = {{dataJson}};
const R = P.report;
const TAGS = P.tags;
const tagMap = Object.fromEntries(TAGS.map(t => [t.id, t]));
document.getElementById('r-title').textContent = R.range_label;
document.getElementById('r-sub').textContent = R.range_subtitle;
document.getElementById('gen-at').textContent = 'GENERATED ' + P.generated_at;
document.getElementById('legend').innerHTML = TAGS.map(t => `<span><span class="swatch" style="background:${t.color}"></span>${t.name}</span>`).join('');

const topTags = TAGS.slice(0, 4);
document.getElementById('kpis').innerHTML = topTags.map(t => {
  const mins = R.tag_totals[t.id] || 0;
  return `<div class="kpi" style="border-top:4px solid ${t.color}">
    <div style="font-size:12px;color:var(--muted)">${t.name}</div>
    <div class="kpi-num tabnum">${(mins/60).toFixed(2)}<span style="font-size:12px;font-weight:400;margin-left:4px;color:var(--muted)">H</span></div>
  </div>`;
}).join('');

let dnaHtml = '<div></div>' + Array.from({length:24}, (_,h)=>`<div class="tabnum" style="text-align:center;font-size:11px;color:var(--muted)">${h%3===0?String(h).padStart(2,'0'):''}</div>`).join('');
R.days.forEach(d => {
  dnaHtml += `<div class="tabnum" style="font-size:12px;display:flex;align-items:center;justify-content:space-between;padding-right:6px"><span>${d.label}</span><span style="color:var(--muted)">${d.wd}</span></div>`;
  for (let h=0; h<24; h++) {
    const hd = d.hourly[String(h)] || {};
    const entries = Object.entries(hd).filter(([,v])=>v>0);
    const sum = entries.reduce((a,[,b])=>a+b,0);
    const scale = sum > 60 ? 60/sum : 1;
    const segs = entries.map(([tid,v])=>`<div style="height:${(v*scale/60*100).toFixed(1)}%;background:${(tagMap[tid]||{}).color||'#9A978E'}"></div>`).join('');
    dnaHtml += `<div class="cell" title="${d.label} ${String(h).padStart(2,'0')}:00">${segs}</div>`;
  }
});
document.getElementById('dna').innerHTML = dnaHtml;

const W=760,H=210,pL=38,pR=14,pT=18,pB=28,cw=W-pL-pR,ch=H-pT-pB;
const maxH = Math.max(8, Math.ceil(Math.max(...R.days.map(d=>Object.values(d.totals).reduce((a,b)=>a+b,0)/60))/4)*4);
const sw = cw / Math.max(1, R.days.length), bw = Math.min(44, sw*0.52);
let svg = `<svg viewBox="0 0 ${W} ${H}" style="width:100%;height:auto">`;
for (let hr=0; hr<=maxH; hr+=4) {
  const y = pT + ch - (hr/maxH)*ch;
  svg += `<line x1="${pL}" y1="${y}" x2="${W-pR}" y2="${y}" stroke="var(--rule)"/>`;
  svg += `<text x="${pL-6}" y="${y+4}" text-anchor="end" font-size="11" fill="var(--muted)">${hr}h</text>`;
}
R.days.forEach((d,i)=>{
  const cx = pL + sw*i + sw/2, x = cx - bw/2;
  let acc = 0;
  TAGS.forEach(t=>{
    const hr = (d.totals[t.id]||0)/60;
    if (hr <= 0) return;
    const hPx = (hr/maxH)*ch, y = pT + ch - ((acc+hr)/maxH)*ch;
    acc += hr;
    svg += `<rect x="${x}" y="${y}" width="${bw}" height="${Math.max(1,hPx)}" fill="${t.color}"/>`;
  });
  const topY = pT + ch - (acc/maxH)*ch - 5;
  svg += `<text x="${cx}" y="${topY}" text-anchor="middle" font-size="11" fill="var(--ink)">${acc.toFixed(1)}h</text>`;
  svg += `<text x="${cx}" y="${H-8}" text-anchor="middle" font-size="11" fill="var(--muted)">${d.label}</text>`;
});
svg += '</svg>';
document.getElementById('bars').innerHTML = svg;
</script>
</body>
</html>
""";
    }
}
