using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CircaTakt.Models;

namespace CircaTakt.Core;

/// <summary>
/// 报告堆与 AI 简报引擎：
/// - 维护每份总结独立文件夹（data/reports/&lt;id&gt;/report.pdf + brief.md + meta.json + print.html）；
/// - 同步维护 data/reports/latest.md 与 latest.json 供外部脚本免端口直读；
/// - 维护 data/notes.jsonl 每日一句话备注，与节律基线一起编织入 500–900 Token 零标题 AI 简报。
/// </summary>
public sealed class ReportArchiveService
{
    private static readonly JsonSerializerOptions JsonPretty = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions JsonLine = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ConfigStore _store;
    private readonly ReportEngine _engine;
    private readonly object _noteLock = new();

    public ReportArchiveService(ConfigStore store, ReportEngine engine)
    {
        _store = store;
        _engine = engine;
    }

    private string NotesFilePath => Path.Combine(_store.DataDir, "notes.jsonl");

    // ==================== 每日一句话备注 ====================

    public Dictionary<string, DailyNoteItem> LoadNotesMap()
    {
        var map = new Dictionary<string, DailyNoteItem>(StringComparer.Ordinal);
        if (!File.Exists(NotesFilePath)) return map;
        lock (_noteLock)
        {
            using var fs = new FileStream(NotesFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<DailyNoteItem>(line, JsonLine);
                    if (item != null && !string.IsNullOrWhiteSpace(item.Day))
                    {
                        if (string.IsNullOrWhiteSpace(item.Text))
                            map.Remove(item.Day);
                        else
                            map[item.Day] = item;
                    }
                }
                catch { }
            }
        }
        return map;
    }

    public DailyNoteItem SaveDailyNote(string day, string text)
    {
        var cleanDay = string.IsNullOrWhiteSpace(day) ? DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd") : day.Trim();
        var item = new DailyNoteItem
        {
            Day = cleanDay,
            Text = (text ?? "").Trim(),
            UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
        };
        lock (_noteLock)
        {
            Directory.CreateDirectory(_store.DataDir);
            File.AppendAllText(NotesFilePath, JsonSerializer.Serialize(item, JsonLine) + Environment.NewLine, Encoding.UTF8);
        }
        return item;
    }

    // ==================== 预聚合 AI 节律简报 ====================

    private static Dictionary<string, TagDef> SafeTagMap(AppConfig cfg) =>
        (cfg.Tags ?? new())
            .Where(t => !string.IsNullOrWhiteSpace(t.Id))
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private static (List<DayReportDto> StatDays, bool IsPartialDay, bool StatsIncludeToday, bool TodayExcludedFromStats, double TodayLiveMin)
        SelectStatDays(DashboardReportDto rep, string range, bool excludeIncompleteToday)
    {
        var todayStr = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        bool isTodayOnly = string.Equals(range, "today", StringComparison.OrdinalIgnoreCase);
        var todayDto = rep.Days.FirstOrDefault(d => d.Day == todayStr);
        double todayLiveMin = todayDto != null ? Math.Round(todayDto.Totals.Values.Sum(), 1) : 0;
        bool hasTodayWithData = todayDto != null && todayLiveMin > 0;
        bool canExcludeToday = !isTodayOnly && excludeIncompleteToday && hasTodayWithData;

        var statDays = rep.Days.Where(d =>
        {
            double s = d.Totals.Values.Sum();
            if (s <= 0) return false;
            if (canExcludeToday && d.Day == todayStr) return false;
            return true;
        }).ToList();

        bool fellBackToToday = false;
        if (statDays.Count == 0 && hasTodayWithData)
        {
            statDays = new List<DayReportDto> { todayDto! };
            fellBackToToday = true;
        }

        bool statsIncludeToday = statDays.Any(d => d.Day == todayStr);
        // 只要统计集合只包含未过完的今天（无论是 today 视图，还是多日视图里仅有今天有数据），均明确标记 isPartialDay=true
        bool isPartialDay = isTodayOnly || (statDays.Count > 0 && statDays.All(d => d.Day == todayStr));
        bool todayExcludedFromStats = canExcludeToday && !fellBackToToday && !statsIncludeToday;
        return (statDays, isPartialDay, statsIncludeToday, todayExcludedFromStats, todayLiveMin);
    }

    private static List<BriefAppDto> AggregateTopApps(
        IEnumerable<DayReportDto> statDays,
        AppConfig cfg,
        Dictionary<string, TagDef> tagMap,
        string? filterTagId = null)
    {
        var browserSet = new HashSet<string>(cfg.BrowserProcesses ?? new(), StringComparer.OrdinalIgnoreCase);
        bool filterBrowserCoactive = !string.IsNullOrWhiteSpace(filterTagId)
            && (string.Equals(filterTagId, "browser_coactive", StringComparison.OrdinalIgnoreCase)
                || string.Equals(filterTagId, "__browser__", StringComparison.OrdinalIgnoreCase));

        var totalMin = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var coactiveMin = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var perTagMin = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in statDays)
        {
            foreach (var p in d.TopProcs)
            {
                bool isCoactiveEntry = string.Equals(p.Attribution, "browser_coactive", StringComparison.OrdinalIgnoreCase)
                    || p.BrowserCoactiveMinutes > 0
                    || ((string.IsNullOrEmpty(p.TagId) || string.Equals(p.TagId, "untagged", StringComparison.OrdinalIgnoreCase))
                        && browserSet.Contains(p.Name));

                if (filterBrowserCoactive)
                {
                    if (!isCoactiveEntry) continue;
                    double cm = p.BrowserCoactiveMinutes > 0 ? p.BrowserCoactiveMinutes : p.Minutes;
                    if (cm <= 0) continue;
                    totalMin[p.Name] = totalMin.GetValueOrDefault(p.Name) + cm;
                    coactiveMin[p.Name] = coactiveMin.GetValueOrDefault(p.Name) + cm;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(filterTagId))
                {
                    double matched = 0;
                    if (p.TagMinutes != null && p.TagMinutes.Count > 0)
                    {
                        foreach (var kv in p.TagMinutes)
                        {
                            if (string.Equals(kv.Key, filterTagId, StringComparison.OrdinalIgnoreCase))
                                matched += kv.Value;
                        }
                    }
                    else if (string.Equals(p.TagId, filterTagId, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = p.Minutes;
                    }
                    if (matched <= 0) continue;
                    totalMin[p.Name] = totalMin.GetValueOrDefault(p.Name) + matched;
                    if (!perTagMin.TryGetValue(p.Name, out var fMap))
                    {
                        fMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        perTagMin[p.Name] = fMap;
                    }
                    fMap[filterTagId] = fMap.GetValueOrDefault(filterTagId) + matched;
                    continue;
                }

                totalMin[p.Name] = totalMin.GetValueOrDefault(p.Name) + p.Minutes;
                if (p.BrowserCoactiveMinutes > 0)
                    coactiveMin[p.Name] = coactiveMin.GetValueOrDefault(p.Name) + p.BrowserCoactiveMinutes;
                else if (isCoactiveEntry)
                    coactiveMin[p.Name] = coactiveMin.GetValueOrDefault(p.Name) + p.Minutes;

                if (!perTagMin.TryGetValue(p.Name, out var tMap))
                {
                    tMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    perTagMin[p.Name] = tMap;
                }
                if (p.TagMinutes != null && p.TagMinutes.Count > 0)
                {
                    foreach (var kv in p.TagMinutes)
                        tMap[kv.Key] = tMap.GetValueOrDefault(kv.Key) + kv.Value;
                }
                else
                {
                    var tid = string.IsNullOrEmpty(p.TagId) ? "untagged" : p.TagId;
                    tMap[tid] = tMap.GetValueOrDefault(tid) + p.Minutes;
                }
            }
        }

        return totalMin
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv =>
            {
                double tot = kv.Value;
                double co = coactiveMin.GetValueOrDefault(kv.Key);
                bool asCoactive = filterBrowserCoactive
                    || (string.IsNullOrWhiteSpace(filterTagId) && co > 0 && co * 2 >= tot);
                if (asCoactive)
                {
                    return new BriefAppDto
                    {
                        Name = kv.Key,
                        Minutes = Math.Round(tot, 1),
                        TagId = null,
                        TagName = "浏览器·按同屏归属",
                        Attribution = "browser_coactive"
                    };
                }

                string mainTag = !string.IsNullOrWhiteSpace(filterTagId)
                    ? (tagMap.TryGetValue(filterTagId, out var ftd) ? ftd.Id : filterTagId)
                    : (perTagMin.TryGetValue(kv.Key, out var tm) && tm.Count > 0
                        ? tm.OrderByDescending(x => x.Value).First().Key
                        : "untagged");
                string tagName = tagMap.TryGetValue(mainTag, out var td) ? td.Name : "未分类";
                return new BriefAppDto
                {
                    Name = kv.Key,
                    Minutes = Math.Round(tot, 1),
                    TagId = td?.Id ?? mainTag,
                    TagName = tagName,
                    Attribution = "direct"
                };
            })
            .ToList();
    }

    public object BuildAppBreakdown(string range = "7d", string? tagId = null, int topN = 8, bool excludeIncompleteToday = true)
    {
        var cfg = _store.Snapshot();
        var rep = _engine.BuildReport(range);
        var tagMap = SafeTagMap(cfg);

        var (statDays, isPartialDay, statsIncludeToday, todayExcludedFromStats, todayLiveMin) =
            SelectStatDays(rep, range, excludeIncompleteToday);

        var apps = AggregateTopApps(statDays, cfg, tagMap, tagId)
            .Take(Math.Clamp(topN, 1, 20))
            .Select(a => new
            {
                app = a.Name,
                tag_id = a.TagId,
                tag_name = a.TagName,
                attribution = a.Attribution,
                minutes = a.Minutes
            })
            .ToList();

        // 伴随后台会话不属于某个具体分类标签：仅在全量视图返回，按 tag_id 过滤时置空避免混算
        var bgList = new List<BgSessionStatDto>();
        if (string.IsNullOrWhiteSpace(tagId))
        {
            var bgAgg = new Dictionary<string, BgSessionStatDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in statDays)
            {
                foreach (var s in d.BgSessions)
                {
                    if (bgAgg.TryGetValue(s.Process, out var cur))
                    {
                        cur.Minutes = Math.Round(cur.Minutes + s.Minutes, 1);
                        cur.Sessions += s.Sessions;
                    }
                    else
                    {
                        bgAgg[s.Process] = new BgSessionStatDto { Name = s.Name, Process = s.Process, Minutes = s.Minutes, Sessions = s.Sessions };
                    }
                }
            }
            bgList = bgAgg.Values.OrderByDescending(x => x.Minutes).ToList();
        }

        return new
        {
            range,
            filter_tag = string.IsNullOrWhiteSpace(tagId) ? "all" : tagId,
            stats_days = statDays.Count,
            is_partial_day = isPartialDay,
            stats_include_today = statsIncludeToday,
            today_excluded_from_stats = todayExcludedFromStats,
            today_live_minutes = todayLiveMin,
            top_apps = apps,
            companion_sessions = bgList
        };
    }

    public AiBriefDto BuildAiBrief(string range = "7d", bool excludeIncompleteToday = true, bool includeReviewPrompt = true)
    {
        var cfg = _store.Snapshot();
        var rep = _engine.BuildReport(range);
        var todayStr = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        var tagMap = SafeTagMap(cfg);

        var (statDays, isPartialDay, statsIncludeToday, todayExcludedFromStats, todayLiveMin) =
            SelectStatDays(rep, range, excludeIncompleteToday);

        int completedDays = statDays.Count(d => d.Day != todayStr);
        int denomDays = Math.Max(1, statDays.Count);
        double statTotalMin = Math.Round(statDays.Sum(d => d.Totals.Values.Sum()), 1);
        double dailyAvgMin = Math.Round(statTotalMin / denomDays, 1);

        // 计算上一对比周期的日均（环比）；今日进行中或本周期无数据时不算环比，避免半天掉幅或 -100% 误导
        double prevAvgMin = ComputePreviousPeriodDailyAvg(range, statDays);
        double? deltaPct = (!isPartialDay && statDays.Count > 0 && statTotalMin > 0 && prevAvgMin >= 10)
            ? Math.Round(((dailyAvgMin - prevAvgMin) / prevAvgMin) * 100.0, 1)
            : null;

        // 分类汇总
        var catMinMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in statDays)
        {
            foreach (var kv in d.Totals)
                catMinMap[kv.Key] = catMinMap.GetValueOrDefault(kv.Key) + kv.Value;
        }

        var categories = cfg.Tags
            .Select(t =>
            {
                double m = Math.Round(catMinMap.GetValueOrDefault(t.Id), 1);
                return new CategoryBriefDto
                {
                    Id = t.Id,
                    Name = t.Name,
                    Color = t.Color,
                    Role = t.Role,
                    Minutes = m,
                    DailyAvgMinutes = Math.Round(m / denomDays, 1),
                    SharePct = statTotalMin > 0 ? Math.Round((m / statTotalMin) * 100.0, 1) : 0
                };
            })
            .Where(c => c.Minutes > 0)
            .OrderByDescending(c => c.Minutes)
            .ToList();

        // 五时段节律分布 + 深夜漂移 (00:00-05:00)
        var periodDefs = new (string Slot, string Label, int[] Hours)[]
        {
            ("early",     "清晨 05–09", new[] { 5, 6, 7, 8 }),
            ("morning",   "上午 09–12", new[] { 9, 10, 11 }),
            ("afternoon", "下午 12–18", new[] { 12, 13, 14, 15, 16, 17 }),
            ("evening",   "晚间 18–23", new[] { 18, 19, 20, 21, 22 }),
            ("latenight", "深夜 23–05", new[] { 23, 0, 1, 2, 3, 4 })
        };

        var fivePeriods = new List<PeriodRhythmDto>();
        foreach (var pd in periodDefs)
        {
            var bucketTags = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            double sumM = 0;
            foreach (var d in statDays)
            {
                foreach (var h in pd.Hours)
                {
                    if (d.Hourly.TryGetValue(h.ToString(), out var hMap))
                    {
                        foreach (var kv in hMap)
                        {
                            bucketTags[kv.Key] = bucketTags.GetValueOrDefault(kv.Key) + kv.Value;
                            sumM += kv.Value;
                        }
                    }
                }
            }
            var topBucket = bucketTags.Count > 0 ? bucketTags.OrderByDescending(k => k.Value).First() : default;
            string domId = bucketTags.Count > 0 ? topBucket.Key : "";
            double domMin = bucketTags.Count > 0 ? topBucket.Value : 0;
            double blockCapMin = pd.Hours.Length * 60.0 * denomDays;
            double domBlockPct = blockCapMin > 0 ? Math.Round((domMin / blockCapMin) * 100.0, 1) : 0;
            string domName = tagMap.TryGetValue(domId, out var td) ? td.Name : (sumM > 0 ? "未分类" : "无活跃");
            string domCol = td?.Color ?? "#636775";
            fivePeriods.Add(new PeriodRhythmDto
            {
                Slot = pd.Slot,
                Label = pd.Label,
                Minutes = Math.Round(sumM, 1),
                DominantTag = domName,
                DominantColor = domCol,
                DominantMinutes = Math.Round(domMin, 1),
                DominantBlockPct = domBlockPct
            });
        }

        double lateNightMin = 0;
        int lateNightDays = 0;
        var startMins = new List<int>();
        var endMins = new List<int>();
        foreach (var d in statDays)
        {
            double dayLate = 0;
            for (int h = 0; h < 5; h++)
            {
                if (d.Hourly.TryGetValue(h.ToString(), out var hMap))
                    dayLate += hMap.Values.Sum();
            }
            lateNightMin += dayLate;
            if (dayLate >= 5) lateNightDays++;
            if (d.Timeline.Count > 0)
            {
                // 过滤凌晨 0-4 点熬夜尾巴以计算日间开机，若全天仅在凌晨则取首片
                var daytime = d.Timeline.Where(s => s.StartMin >= 300).ToList();
                var first = daytime.Count > 0 ? daytime[0] : d.Timeline[0];
                var last = d.Timeline[^1];
                startMins.Add(first.StartMin);
                endMins.Add(last.EndMin);
            }
        }
        lateNightMin = Math.Round(lateNightMin, 1);

        string typicalStart = startMins.Count > 0 ? FmtClockMin((int)Math.Round(startMins.Average())) : "--:--";
        string typicalEnd = endMins.Count > 0 ? FmtClockMin((int)Math.Round(endMins.Average())) : "--:--";

        int totalSwitches = statDays.Sum(d => d.Switches);
        double avgSwitches = Math.Round(totalSwitches / (double)denomDays, 1);
        double avgHourlySwitches = statTotalMin >= 5 ? Math.Round(totalSwitches / (statTotalMin / 60.0), 1) : 0;
        int totalBlockSwitches = statDays.Sum(d => d.BlockSwitches);
        double avgBlockSwitches = Math.Round(totalBlockSwitches / (double)denomDays, 1);
        double maxStreak = statDays.Count > 0 ? Math.Round(statDays.Max(d => d.MaxStreakMinutes), 1) : 0;

        // Top 软件聚合（与 get_app_breakdown 共用底座，且绝不输出本机绝对路径）
        var topApps = AggregateTopApps(statDays, cfg, tagMap).Take(8).ToList();

        // 伴随后台会话聚合
        var bgAgg = new Dictionary<string, BgSessionStatDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in statDays)
        {
            foreach (var s in d.BgSessions)
            {
                if (bgAgg.TryGetValue(s.Process, out var cur))
                {
                    cur.Minutes = Math.Round(cur.Minutes + s.Minutes, 1);
                    cur.Sessions += s.Sessions;
                }
                else
                {
                    bgAgg[s.Process] = new BgSessionStatDto { Name = s.Name, Process = s.Process, Minutes = s.Minutes, Sessions = s.Sessions };
                }
            }
        }
        var bgSessions = bgAgg.Values.OrderByDescending(x => x.Minutes).ToList();

        // 周期内每日备注
        var notesMap = LoadNotesMap();
        var periodDaysSet = new HashSet<string>(rep.Days.Select(d => d.Day));
        var notes = notesMap.Values
            .Where(n => periodDaysSet.Contains(n.Day))
            .OrderBy(n => n.Day)
            .ToList();

        // 个人节律基线对照（静默生成文字，不弹红字焦虑）
        var goals = cfg.RhythmGoals ?? new RhythmGoals();
        var goalsSummary = EvaluateGoalsGap(goals, categories, denomDays, lateNightMin);

        string pStart = rep.Days.Count > 0 ? rep.Days[0].Day : todayStr;
        string rawEnd = rep.Days.Count > 0 ? rep.Days[^1].Day : todayStr;
        string pEnd = string.CompareOrdinal(rawEnd, todayStr) > 0 ? todayStr : rawEnd;
        string cleanTitle = BuildFriendlyTitle(range, pStart, pEnd);

        var dto = new AiBriefDto
        {
            Range = range,
            Title = cleanTitle,
            Subtitle = rep.RangeSubtitle,
            PeriodStart = pStart,
            PeriodEnd = pEnd,
            GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            CompletedDays = completedDays,
            StatsDays = statDays.Count,
            IsPartialDay = isPartialDay,
            StatsIncludeToday = statsIncludeToday,
            TodayExcludedFromStats = todayExcludedFromStats,
            TodayLiveMinutes = todayLiveMin,
            TotalMinutes = statTotalMin,
            DailyAvgMinutes = dailyAvgMin,
            PrevDailyAvgMinutes = prevAvgMin,
            AvgDeltaPct = deltaPct,
            TotalSwitches = totalSwitches,
            AvgDailySwitches = avgSwitches,
            AvgHourlySwitches = avgHourlySwitches,
            TotalBlockSwitches = totalBlockSwitches,
            AvgDailyBlockSwitches = avgBlockSwitches,
            MaxFocusStreakMinutes = maxStreak,
            LateNightMinutes = lateNightMin,
            LateNightDays = lateNightDays,
            TypicalStart = typicalStart,
            TypicalEnd = typicalEnd,
            FivePeriods = fivePeriods,
            Categories = categories,
            TopApps = topApps,
            BgSessions = bgSessions,
            Notes = notes,
            Goals = goals,
            GoalsSummary = goalsSummary
        };

        dto.Markdown = RenderCompactAiMarkdown(dto, tagMap, includeReviewPrompt);
        return dto;
    }

    private double ComputePreviousPeriodDailyAvg(string range, List<DayReportDto> curStatDays)
    {
        if (curStatDays.Count == 0) return 0;
        if (!DateOnly.TryParseExact(curStatDays[0].Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var firstDt))
            return 0;

        int span = string.Equals(range, "today", StringComparison.OrdinalIgnoreCase) ? 1
            : (string.Equals(range, "month", StringComparison.OrdinalIgnoreCase) ? 28 : 7);

        var prevEnd = firstDt.AddDays(-1);
        var prevStart = prevEnd.AddDays(-(span - 1));
        var files = _engine.ListLogFiles().Where(f => f.Date >= prevStart && f.Date <= prevEnd).ToList();
        if (files.Count == 0) return 0;

        double sum = 0;
        int activeDays = 0;
        foreach (var (dt, _) in files)
        {
            var d = _engine.BuildSingleDay(dt.ToString("yyyy-MM-dd"));
            if (d == null) continue;
            double m = d.Totals.Values.Sum();
            if (m > 0) { sum += m; activeDays++; }
        }
        return activeDays > 0 ? Math.Round(sum / activeDays, 1) : 0;
    }

    private static List<string> EvaluateGoalsGap(RhythmGoals g, List<CategoryBriefDto> cats, int denomDays, double lateNightMin)
    {
        var list = new List<string>();
        if (g.DailyFocusHours > 0)
        {
            double focusAvgHr = cats.Where(c => c.Role == "focus").Sum(c => c.DailyAvgMinutes) / 60.0;
            double diff = Math.Round(focusAvgHr - g.DailyFocusHours, 2);
            list.Add($"专注目标 {g.DailyFocusHours:0.#}h/天 → 实际 {focusAvgHr:0.#}h/天（{(diff >= 0 ? "+" : "")}{diff:0.#}h）");
        }
        if (g.DailyPlayCapHours > 0)
        {
            double playAvgHr = cats.Where(c => c.Role == "entertainment").Sum(c => c.DailyAvgMinutes) / 60.0;
            double diff = Math.Round(playAvgHr - g.DailyPlayCapHours, 2);
            list.Add($"娱乐上限 {g.DailyPlayCapHours:0.#}h/天 → 实际 {playAvgHr:0.#}h/天（{(diff <= 0 ? "未超标" : $"超出 +{diff:0.#}h")}）");
        }
        if (g.TargetBedtimeHour >= 21)
        {
            double avgLate = Math.Round(lateNightMin / Math.Max(1, denomDays), 0);
            string bedStr = g.TargetBedtimeHour >= 24 ? $"{g.TargetBedtimeHour - 24:D2}:00" : $"{g.TargetBedtimeHour:D2}:00";
            list.Add($"目标下机 {bedStr} → 00:00–05:00 深夜日均 {FmtShort(avgLate)}");
        }
        return list;
    }

    private static string BuildFriendlyTitle(string range, string pStart, string pEnd)
    {
        string shortRange = pStart == pEnd
            ? ShortDate(pStart)
            : $"{ShortDate(pStart)}–{ShortDate(pEnd)}";

        if (string.Equals(range, "today", StringComparison.OrdinalIgnoreCase))
            return $"今日总结 · {shortRange}";
        if (string.Equals(range, "month", StringComparison.OrdinalIgnoreCase))
            return $"近一月总结 · {shortRange}";
        if (range.StartsWith("week:", StringComparison.OrdinalIgnoreCase))
            return $"周报 · {shortRange}";
        return $"近 7 天总结 · {shortRange}";
    }

    private static string ShortDate(string yyyyMmDd)
        => yyyyMmDd.Length >= 10 ? yyyyMmDd.Substring(5).Replace('-', '/') : yyyyMmDd;

    private static string RenderCompactAiMarkdown(AiBriefDto b, Dictionary<string, TagDef> tagMap, bool includeReviewPrompt = true)
    {
        var sb = new StringBuilder();
        int sec = 1;
        sb.AppendLine($"# CircaTakt 使用总结 · {b.Title}");
        sb.AppendLine($"> 隐私说明：仅记录进程时长，无窗口标题、URL 或截屏 | 生成于 {b.GeneratedAt}");
        sb.AppendLine();
        sb.AppendLine($"## {sec++}. 核心数据");
        string deltaTxt = b.AvgDeltaPct.HasValue ? $"（较上周期 {(b.AvgDeltaPct.Value >= 0 ? "+" : "")}{b.AvgDeltaPct.Value:0.#}%）" : "";
        string lateDaysNote = b.LateNightDays > 0 ? $"（涉及 {b.LateNightDays} 天）" : "";

        if (b.IsPartialDay)
        {
            string cutoff = b.GeneratedAt.Length >= 16 ? b.GeneratedAt.Substring(11, 5) : b.GeneratedAt;
            sb.AppendLine($"- **统计周期**：{b.PeriodStart}（今日进行中，截至 {cutoff}）");
            sb.AppendLine($"- **今日累计**：{FmtShort(b.TotalMinutes)}");
            sb.AppendLine($"- **专注情况**：最长连续专注 **{FmtShort(b.MaxFocusStreakMinutes)}** · 真实切窗 **{b.TotalSwitches} 次**（约 {b.AvgHourlySwitches} 次/时 · 场景切换 {b.TotalBlockSwitches} 次）");
            sb.AppendLine($"- **活跃时段**：{b.TypicalStart} – {b.TypicalEnd} · 凌晨 00:00–05:00 累计 **{FmtShort(b.LateNightMinutes)}**");
        }
        else
        {
            string todayNote = b.TodayExcludedFromStats
                ? $"；今日进行中已用 {FmtShort(b.TodayLiveMinutes)}（未计入以下统计）"
                : (b.StatsIncludeToday ? "（含今日进行中）" : "");
            sb.AppendLine($"- **统计周期**：{b.PeriodStart} 至 {b.PeriodEnd}（统计 {b.StatsDays} 天，已完成 {b.CompletedDays} 天{todayNote}）");
            sb.AppendLine($"- **日均使用**：{FmtShort(b.DailyAvgMinutes)}{deltaTxt} · 累计 {FmtShort(b.TotalMinutes)}");
            sb.AppendLine($"- **专注情况**：最长连续专注 **{FmtShort(b.MaxFocusStreakMinutes)}** · 日均切窗 **{b.AvgDailySwitches} 次**（约 {b.AvgHourlySwitches} 次/时 · 场景切换 {b.AvgDailyBlockSwitches} 次/天）");
            sb.AppendLine($"- **活跃时段**：常见 {b.TypicalStart} – {b.TypicalEnd} · 凌晨 00:00–05:00 累计 **{FmtShort(b.LateNightMinutes)}**{lateDaysNote}");
        }
        sb.AppendLine();

        if (b.Categories.Count > 0)
        {
            sb.AppendLine($"## {sec++}. 分类构成");
            foreach (var c in b.Categories)
            {
                if (b.IsPartialDay)
                    sb.AppendLine($"- **{c.Name}**：占比 {c.SharePct:0.#}% · {FmtShort(c.Minutes)}");
                else
                    sb.AppendLine($"- **{c.Name}**：占比 {c.SharePct:0.#}% · 日均 {FmtShort(c.DailyAvgMinutes)}（累计 {FmtShort(c.Minutes)}）");
            }
            sb.AppendLine();
        }

        sb.AppendLine($"## {sec++}. 五时段分布");
        foreach (var p in b.FivePeriods)
            sb.AppendLine($"- {p.Label}：{FmtShort(p.Minutes)}（最常：{p.DominantTag}）");
        sb.AppendLine();

        if (b.TopApps.Count > 0 || b.BgSessions.Count > 0)
        {
            sb.AppendLine($"## {sec++}. 常用软件与伴随会话");
            foreach (var a in b.TopApps.Take(5))
            {
                string tName = a.Attribution == "browser_coactive"
                    ? "浏览器·按同屏归属"
                    : (a.TagId != null && tagMap.TryGetValue(a.TagId, out var td) ? td.Name : a.TagName);
                sb.AppendLine($"- {CleanExe(a.Name)} [{tName}]：{FmtShort(a.Minutes)}");
            }
            if (b.BgSessions.Count > 0)
            {
                var bgLine = string.Join("，", b.BgSessions.Select(x => $"{x.Name} {FmtShort(x.Minutes)}/{x.Sessions}次"));
                sb.AppendLine($"- 后台伴随：{bgLine}");
            }
            sb.AppendLine();
        }

        if (b.GoalsSummary.Count > 0)
        {
            sb.AppendLine($"## {sec++}. 个人节律基线对照");
            foreach (var g in b.GoalsSummary) sb.AppendLine($"- {g}");
            sb.AppendLine();
        }

        if (b.Notes.Count > 0)
        {
            sb.AppendLine($"## {sec++}. 个人一句话备注");
            foreach (var n in b.Notes) sb.AppendLine($"- {n.Day}：{n.Text}");
            sb.AppendLine();
        }

        if (includeReviewPrompt)
        {
            sb.AppendLine("---");
            sb.AppendLine("**复盘协作提示**：请基于以上零标题时间节律数据，用冷静克制、非评判的语气给出：① 1 段核心节律与熬夜/专注形态观察；② 3 条明天即可落地的具体时间块微调建议。");
        }
        return sb.ToString().TrimEnd();
    }

    // ==================== 实时状态脉搏（专供长期陪伴型 Agent / 桌宠，低 Token 零截屏感知） ====================

    public object BuildLivePulse()
    {
        var now = DateTime.Now;
        var todayStr = DateOnly.FromDateTime(now).ToString("yyyy-MM-dd");
        var cfg = _store.Snapshot();
        var tagMap = SafeTagMap(cfg);

        var todayRep = _engine.BuildSingleDay(todayStr);
        double todayTotalMin = todayRep != null ? Math.Round(todayRep.Totals.Values.Sum(), 1) : 0;

        string logPath = Path.Combine(_store.LogsDir, $"activity_{todayStr}.jsonl");
        var events = new List<(DateTime Start, DateTime End, FactEvent Raw, ResolvedTag Res)>();
        if (File.Exists(logPath))
        {
            try
            {
                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length < 10) continue;
                    try
                    {
                        var ev = JsonSerializer.Deserialize<FactEvent>(line, JsonLine);
                        if (ev == null || !string.Equals(ev.Type, "focus_span", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!DateTimeOffset.TryParse(ev.Start, out var st) || !DateTimeOffset.TryParse(ev.End, out var en)) continue;
                        var res = RuleEngine.ResolveFact(ev, cfg);
                        if (res.Source is "system" or "ignore") continue;
                        events.Add((st.LocalDateTime, en.LocalDateTime, ev, res));
                    }
                    catch { }
                }
            }
            catch { }
        }

        if (events.Count == 0)
        {
            return new
            {
                now = now.ToString("yyyy-MM-dd HH:mm"),
                status = "no_recent_data",
                is_late_night = now.Hour < 5,
                current_app = (string?)null,
                current_tag_id = (string?)null,
                current_tag_name = (string?)null,
                current_role = (string?)null,
                current_streak_minutes = 0.0,
                today_total_minutes = todayTotalMin,
                recent_15m_switches = 0,
                last_event_age_seconds = (int?)null
            };
        }

        var last = events[^1];
        int ageSec = Math.Max(0, (int)Math.Round((now - last.End).TotalSeconds));
        string status = ageSec > 300 ? "stale" : (last.Res.Source == "idle" ? "idle" : "active");

        // 计算当前连续同分类时长（允许中间 <= 120s 的短暂系统/锁屏空隙）
        double streakSec = 0;
        if (status == "active")
        {
            var curTagId = last.Res.TagId;
            var cursorStart = last.End;
            for (int i = events.Count - 1; i >= 0; i--)
            {
                var e = events[i];
                if (e.Res.Source == "idle" || !string.Equals(e.Res.TagId, curTagId, StringComparison.OrdinalIgnoreCase))
                    break;
                if ((cursorStart - e.End).TotalSeconds > 120)
                    break;
                streakSec += Math.Max(0, (e.End - e.Start).TotalSeconds);
                cursorStart = e.Start;
            }
        }

        // 近 15 分钟内有效应用切换次数（帮助伴随 Agent 判断用户是在深度沉浸还是刚切出来透气）
        var win15 = now.AddMinutes(-15);
        int recentSwitches = 0;
        string? prevApp = null;
        foreach (var e in events)
        {
            if (e.End < win15 || e.Res.Source == "idle") continue;
            var appKey = CleanExe(string.IsNullOrWhiteSpace(e.Res.DisplayName) ? e.Raw.Process : e.Res.DisplayName);
            if (prevApp != null && !string.Equals(prevApp, appKey, StringComparison.OrdinalIgnoreCase))
                recentSwitches++;
            prevApp = appKey;
        }

        tagMap.TryGetValue(last.Res.TagId, out var curTagDef);
        string appName = last.Res.Source == "idle"
            ? "IDLE"
            : CleanExe(string.IsNullOrWhiteSpace(last.Res.DisplayName) ? last.Raw.Process : last.Res.DisplayName);

        return new
        {
            now = now.ToString("yyyy-MM-dd HH:mm"),
            status,
            is_late_night = now.Hour < 5,
            current_app = appName,
            current_tag_id = last.Res.Source == "idle" ? "__idle__" : last.Res.TagId,
            current_tag_name = last.Res.Source == "idle" ? "离开/空闲" : (curTagDef?.Name ?? "未分类"),
            current_role = last.Res.Source == "idle" ? "idle" : (curTagDef?.Role ?? "other"),
            current_streak_minutes = Math.Round(streakSec / 60.0, 1),
            today_total_minutes = todayTotalMin,
            recent_15m_switches = recentSwitches,
            last_event_age_seconds = ageSec
        };
    }

    // ==================== Agent 协助软件分类（列表读取 + 批量写入 + 可选预设提示） ====================

    public object BuildAgentClassificationPayload(string filter = "untagged", bool includePaths = false, int days = 30, bool includePrompt = true)
    {
        var cfg = _store.Snapshot();
        int clampedDays = Math.Clamp(days, 1, 365);
        var inv = _engine.BuildProcessInventory(clampedDays);
        string f = (filter ?? "untagged").Trim().ToLowerInvariant();
        if (f is not ("untagged" or "all" or "manual" or "ignored")) f = "untagged";

        IEnumerable<ProcessInventoryItem> filtered = f switch
        {
            "all" => inv,
            "manual" => inv.Where(x => x.Source == "manual"),
            "ignored" => inv.Where(x => x.Source == "ignore"),
            _ => inv.Where(x => x.Source == "untagged" && !x.IsBrowser)
        };

        var appList = filtered.Select(x =>
        {
            var dict = new Dictionary<string, object?>
            {
                ["process"] = x.Process,
                ["total_minutes"] = Math.Round(x.TotalMinutes, 1),
                ["effective_tag_id"] = x.EffectiveTagId,
                ["source"] = x.Source,
                ["is_browser"] = x.IsBrowser
            };
            if (includePaths && !string.IsNullOrWhiteSpace(x.SamplePath))
                dict["sample_path"] = x.SamplePath;
            return dict;
        }).ToList();

        var tagsList = cfg.Tags
            .Where(t => t.Id != "untagged")
            .Select(t => new { id = t.Id, name = t.Name, role = t.Role })
            .ToList();

        var specialTargets = new object[]
        {
            new { id = "__auto__", meaning = "恢复自动判断（浏览器将自动随同屏打开的其他软件动态归属）" },
            new { id = "__ignore__", meaning = "忽略该进程（系统组件、启动器、更新器等不计入时长）" }
        };

        var pathRulesView = cfg.PathRules.Select(r =>
        {
            var d = new Dictionary<string, object?>
            {
                ["id"] = r.Id,
                ["alias"] = r.Alias,
                ["process_contains"] = r.ProcessContains,
                ["tag_id"] = r.TagId
            };
            if (includePaths) d["path_contains"] = r.PathContains;
            return d;
        }).ToList();

        // 可选预设提示（明确标注不强制，尊重长期陪伴型 Agent 对用户的个性化了解）
        var guidance = new
        {
            mandatory = false,
            note = "以下分类建议仅为参考提示，并不强制执行。请优先结合你对用户的了解进行判断；若某些软件用途模糊或存在特殊个人用法（例如某款游戏其实是工作/兼职测试用、某聊天软件主要用于工作沟通），请先向用户确认后再写入。",
            hints = new[]
            {
                "浏览器类进程（is_browser: true，如 msedge.exe / chrome.exe）通常建议保持 __auto__（随同屏打开的软件自动归属），除非用户明确希望固定分类。",
                "系统小工具、游戏启动器/更新器、安装向导等噪音进程可归为 __ignore__。",
                "同一进程若在不同安装目录承担不同用途（如多区服/多环境），可传 include_paths: true 查看路径并写入 path_rules。",
                "默认仅整理尚未分类的软件；对于 source 为 manual 的既有用户手动规则，未经确认建议保留。"
            }
        };

        int untaggedActionable = inv.Count(x => x.Source == "untagged" && !x.IsBrowser);
        int untaggedBrowser = inv.Count(x => x.Source == "untagged" && x.IsBrowser);

        var result = new Dictionary<string, object?>
        {
            ["filter"] = f,
            ["days"] = clampedDays,
            ["untagged_count"] = untaggedActionable,
            ["untagged_actionable_count"] = untaggedActionable,
            ["untagged_browser_count"] = untaggedBrowser,
            ["total_apps"] = inv.Count,
            ["tags"] = tagsList,
            ["special_tag_ids"] = specialTargets,
            ["guidance"] = guidance,
            ["apps"] = appList,
            ["existing_path_rules"] = pathRulesView
        };

        if (includePrompt)
        {
            var tagDesc = string.Join("、", tagsList.Select(t => $"{t.name}({t.id})"));
            var untaggedPreview = inv.Where(x => x.Source == "untagged" && !x.IsBrowser).Take(25).ToList();
            var promptSb = new StringBuilder();
            promptSb.AppendLine("请帮我整理一下 CircaTakt 的软件分类。");
            promptSb.AppendLine();
            promptSb.AppendLine($"我现有的分类标签：{tagDesc}；此外还可设为 __auto__（恢复自动/浏览器随同屏归属）或 __ignore__（忽略）。");
            promptSb.AppendLine("参考提示（非强制，按你对我的了解灵活判断即可）：");
            promptSb.AppendLine("- 浏览器通常保持 __auto__（随同屏其他软件归属）；启动器/更新器/系统组件可设为 __ignore__；");
            promptSb.AppendLine("- 如果有拿不准或可能和常识不一样的软件（比如我用来兼职或测试的游戏/工具），先列出方案问我确认，再执行修改。");
            promptSb.AppendLine();
            promptSb.AppendLine("如果你已接入 CircaTakt MCP：直接调用 `list_app_classification` 查看待整理列表，确认后调用 `apply_app_classification` 批量写入即可。");
            if (untaggedPreview.Count > 0)
            {
                promptSb.AppendLine("如果未接入 MCP，以下是当前待整理的未分类软件（请按 JSON `{\"rules\":[{\"process\":\"xxx.exe\",\"tag_id\":\"...\"}]}` 返回给我导入）：");
                foreach (var u in untaggedPreview)
                    promptSb.AppendLine($"- {u.Process}（近 {clampedDays} 天 {FmtShort(u.TotalMinutes)}）");
            }
            else
            {
                promptSb.AppendLine("（当前暂无未分类软件；如需复查全部软件分类，可调用 `list_app_classification(filter=\"all\")`。）");
            }
            result["prompt_template"] = promptSb.ToString().TrimEnd();
        }

        return result;
    }

    public object ApplyAgentClassification(JsonElement body, bool requireConfirm = false, string? confirmToken = null)
    {
        var cfgSnap = _store.Snapshot();
        var validTagsById = cfgSnap.Tags.ToDictionary(t => t.Id, t => t.Id, StringComparer.OrdinalIgnoreCase);
        var validTagsByName = cfgSnap.Tags
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        bool replaceExisting = body.TryGetProperty("replace_existing", out var repEl)
            && repEl.ValueKind == JsonValueKind.True;

        string? ResolveTagId(string? raw)
        {
            if (raw == null) return null;
            var s = raw.Trim();
            if (s.Length == 0 || s.Equals("__auto__", StringComparison.OrdinalIgnoreCase) || s.Equals("auto", StringComparison.OrdinalIgnoreCase))
                return "__auto__";
            if (s.Equals("__ignore__", StringComparison.OrdinalIgnoreCase) || s.Equals("ignore", StringComparison.OrdinalIgnoreCase) || s == "忽略")
                return "__ignore__";
            if (validTagsById.TryGetValue(s, out var byId)) return byId;
            if (validTagsByName.TryGetValue(s, out var byName)) return byName;
            return null;
        }

        // 1. 先纯内存解析规范化变更与 Diff，不触碰磁盘
        var parsedRules = new List<(string Proc, string TagId)>();
        var parsedPathRules = new List<(string ProcContains, string PathContains, string Alias, string TagId)>();
        var skipped = new List<object>();

        if (body.TryGetProperty("rules", out var rulesEl) && rulesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rulesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string proc = item.TryGetProperty("process", out var pEl) && pEl.ValueKind == JsonValueKind.String
                    ? pEl.GetString()!.Trim().ToLowerInvariant()
                    : "";
                string? rawTag = item.TryGetProperty("tag_id", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : (item.TryGetProperty("tag", out var t2El) && t2El.ValueKind == JsonValueKind.String ? t2El.GetString() : null);

                if (string.IsNullOrEmpty(proc))
                {
                    skipped.Add(new { process = proc, reason = "empty process name" });
                    continue;
                }
                var resolved = ResolveTagId(rawTag);
                if (resolved == null)
                {
                    skipped.Add(new { process = proc, tag_id = rawTag, reason = "unknown tag_id" });
                    continue;
                }
                parsedRules.Add((proc, resolved));
            }
        }

        if (body.TryGetProperty("path_rules", out var prEl) && prEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string procContains = item.TryGetProperty("process_contains", out var pcEl) && pcEl.ValueKind == JsonValueKind.String
                    ? pcEl.GetString()!.Trim() : "";
                string pathContains = item.TryGetProperty("path_contains", out var paEl) && paEl.ValueKind == JsonValueKind.String
                    ? paEl.GetString()!.Trim() : "";
                string alias = item.TryGetProperty("alias", out var alEl) && alEl.ValueKind == JsonValueKind.String
                    ? alEl.GetString()!.Trim() : "";
                string? rawTag = item.TryGetProperty("tag_id", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString() : null;

                var resolved = ResolveTagId(rawTag);
                if (string.IsNullOrEmpty(procContains) || resolved == null || resolved == "__auto__")
                {
                    skipped.Add(new { process_contains = procContains, path_contains = pathContains, reason = "invalid path rule" });
                    continue;
                }
                parsedPathRules.Add((procContains, pathContains, alias, resolved));
            }
        }

        // 模拟应用到当前快照以构建清晰 Diff
        var simRules = new Dictionary<string, string>(cfgSnap.ManualRules, StringComparer.OrdinalIgnoreCase);
        if (replaceExisting) simRules.Clear();
        foreach (var (proc, resolved) in parsedRules)
        {
            if (resolved == "__auto__") simRules.Remove(proc);
            else simRules[proc] = resolved;
        }

        var added = new List<object>();
        var changed = new List<object>();
        var removed = new List<object>();
        int unchanged = 0;

        foreach (var kv in simRules.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!cfgSnap.ManualRules.TryGetValue(kv.Key, out var oldTag))
                added.Add(new { process = kv.Key, tag_id = kv.Value });
            else if (!string.Equals(oldTag, kv.Value, StringComparison.OrdinalIgnoreCase))
                changed.Add(new { process = kv.Key, from = oldTag, to = kv.Value });
        }
        foreach (var kv in cfgSnap.ManualRules.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!simRules.ContainsKey(kv.Key))
                removed.Add(new { process = kv.Key, from = kv.Value });
        }
        foreach (var (proc, resolved) in parsedRules)
        {
            bool existed = cfgSnap.ManualRules.TryGetValue(proc, out var oldTag);
            if ((resolved == "__auto__" && !existed) || (existed && string.Equals(oldTag, resolved, StringComparison.OrdinalIgnoreCase)))
                unchanged++;
        }

        var pathDiff = new List<object>();
        foreach (var (pc, pa, al, tag) in parsedPathRules)
        {
            var existing = cfgSnap.PathRules.FirstOrDefault(r =>
                string.Equals(r.ProcessContains, pc, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.PathContains, pa, StringComparison.OrdinalIgnoreCase));
            pathDiff.Add(new
            {
                action = existing != null ? "update" : "add",
                process_contains = pc,
                alias = string.IsNullOrEmpty(al) ? existing?.Alias ?? "" : al,
                tag_id = tag
            });
        }

        // 计算确定性 8 位 SHA256 confirm_token（仅与本次待落地的规范化变更绑定）
        var canonical = JsonSerializer.Serialize(new
        {
            replace_existing = replaceExisting,
            rules = parsedRules.Select(r => new { r.Proc, r.TagId }).OrderBy(r => r.Proc, StringComparer.OrdinalIgnoreCase).ToList(),
            path_rules = parsedPathRules.Select(p => new { p.ProcContains, p.PathContains, p.Alias, p.TagId })
                .OrderBy(p => p.ProcContains, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.PathContains, StringComparer.OrdinalIgnoreCase)
                .ToList()
        }, JsonLine);
        string expectedToken = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..8].ToLowerInvariant();

        int effectiveChangeCount = added.Count + changed.Count + removed.Count + pathDiff.Count;
        if (requireConfirm)
        {
            if (effectiveChangeCount == 0)
            {
                return new
                {
                    ok = true,
                    applied = false,
                    requires_confirmation = false,
                    message = "No effective changes to apply.",
                    unchanged,
                    skipped
                };
            }

            if (string.IsNullOrWhiteSpace(confirmToken))
            {
                return new
                {
                    ok = true,
                    applied = false,
                    requires_confirmation = true,
                    confirm_token = expectedToken,
                    summary = $"预览变更：新增 {added.Count} 条、修改 {changed.Count} 条、移除 {removed.Count} 条手动规则，路径规则 {pathDiff.Count} 条（{(replaceExisting ? "将清空旧手动规则" : "安全合并")}）。请向用户展示以上变更并获得同意后，携带 confirm_token=\"{expectedToken}\" 与相同参数再次调用本工具以落地。",
                    diff = new
                    {
                        replace_existing = replaceExisting,
                        added,
                        changed,
                        removed,
                        path_rules = pathDiff
                    },
                    unchanged,
                    skipped
                };
            }

            if (!string.Equals(confirmToken.Trim(), expectedToken, StringComparison.OrdinalIgnoreCase))
            {
                return new
                {
                    ok = false,
                    applied = false,
                    error = "invalid_confirm_token",
                    message = $"Invalid confirm_token '{confirmToken.Trim()}'. Re-run without confirm_token to preview the latest diff and obtain a fresh token."
                };
            }
        }

        // 2. 确认通过（或非两步通道），原子写入 config.json
        var updatedRules = new List<object>();
        var updatedPathRules = new List<object>();
        _store.Update(cfg =>
        {
            if (replaceExisting) cfg.ManualRules.Clear();

            foreach (var (proc, resolved) in parsedRules)
            {
                if (resolved == "__auto__")
                    cfg.ManualRules.Remove(proc);
                else
                    cfg.ManualRules[proc] = resolved;
                updatedRules.Add(new { process = proc, tag_id = resolved });
            }

            foreach (var (procContains, pathContains, alias, resolved) in parsedPathRules)
            {
                var existing = cfg.PathRules.FirstOrDefault(r =>
                    string.Equals(r.ProcessContains, procContains, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.PathContains, pathContains, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.TagId = resolved;
                    if (!string.IsNullOrEmpty(alias)) existing.Alias = alias;
                }
                else
                {
                    cfg.PathRules.Add(new PathRule
                    {
                        Id = Guid.NewGuid().ToString("N")[..8],
                        ProcessContains = procContains,
                        PathContains = pathContains,
                        TagId = resolved,
                        Alias = alias
                    });
                }
                updatedPathRules.Add(new { process_contains = procContains, alias, tag_id = resolved });
            }
        });

        // 3. 记录本地轻量审计日志（data/mcp_audit.jsonl），便于事后追溯
        if (requireConfirm)
        {
            try
            {
                var auditLine = JsonSerializer.Serialize(new
                {
                    at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    action = "apply_app_classification",
                    confirm_token = expectedToken,
                    replace_existing = replaceExisting,
                    added = added.Count,
                    changed = changed.Count,
                    removed = removed.Count,
                    path_rules = pathDiff.Count,
                    processes = parsedRules.Select(r => r.Proc).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList()
                }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                File.AppendAllText(Path.Combine(_store.DataDir, "mcp_audit.jsonl"), auditLine + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        var finalCfg = _store.Snapshot();
        return new
        {
            ok = true,
            applied = true,
            confirm_token = expectedToken,
            updated_rules = updatedRules,
            updated_path_rules = updatedPathRules,
            skipped,
            total_manual_rules = finalCfg.ManualRules.Count,
            total_path_rules = finalCfg.PathRules.Count
        };
    }

    // ==================== 报告堆：独立文件夹存取 ====================

    public ReportFolderItem? CreateReportFolder(string range, string? extraNote = null, string? fixedFolderId = null)
    {
        var cfg = _store.Snapshot();
        var rep = _engine.BuildReport(range);
        if (rep.Days.Count == 0 && !string.Equals(range, "today", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!string.IsNullOrWhiteSpace(extraNote))
        {
            var noteDay = rep.Days.Count > 0 ? rep.Days[^1].Day : DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
            SaveDailyNote(noteDay, extraNote);
        }

        var brief = BuildAiBrief(range, excludeIncompleteToday: true);
        string slug = string.Equals(range, "today", StringComparison.OrdinalIgnoreCase) ? "today"
            : (string.Equals(range, "month", StringComparison.OrdinalIgnoreCase) ? "month"
            : (range.StartsWith("week:", StringComparison.OrdinalIgnoreCase) ? SanitizeId(range.Substring(5)) : "7d"));

        string folderId = !string.IsNullOrWhiteSpace(fixedFolderId)
            ? SanitizeId(fixedFolderId)
            : $"{DateTime.Now:yyyy-MM-dd_HHmmss}_{slug}";

        string dir = Path.Combine(_store.ReportsDir, folderId);
        Directory.CreateDirectory(dir);

        var item = new ReportFolderItem
        {
            Id = folderId,
            Title = brief.Title,
            Subtitle = brief.Subtitle,
            Range = range,
            CreatedAt = brief.GeneratedAt,
            TotalMinutes = brief.TotalMinutes,
            DailyAvgMinutes = brief.DailyAvgMinutes,
            CompletedDays = brief.CompletedDays,
            HasPdf = File.Exists(Path.Combine(dir, "report.pdf")),
            HasMd = true,
            FolderPath = dir
        };

        var metaPayload = new
        {
            folder = item,
            brief,
            days_overview = rep.Days.Select(d => new { d.Day, d.Label, d.Wd, total_min = Math.Round(d.Totals.Values.Sum(), 1) }).ToList()
        };

        bool isDark = ConfigStore.ResolveIsDark(cfg.Theme);
        File.WriteAllText(Path.Combine(dir, "brief.md"), brief.Markdown, Encoding.UTF8);
        File.WriteAllText(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(metaPayload, JsonPretty), Encoding.UTF8);
        File.WriteAllText(Path.Combine(dir, "print.html"), RenderEditorialPrintHtml(brief, rep, cfg.Tags, isDark), Encoding.UTF8);

        // 同步维护根目录 latest.md / latest.json，方便外部脚本免遍历直接读取最新处理结果
        try
        {
            File.WriteAllText(Path.Combine(_store.ReportsDir, "latest.md"), brief.Markdown, Encoding.UTF8);
            File.WriteAllText(Path.Combine(_store.ReportsDir, "latest.json"), JsonSerializer.Serialize(brief, JsonPretty), Encoding.UTF8);
        }
        catch { }

        return item;
    }

    public List<ReportFolderItem> ListReportFolders()
    {
        var list = new List<ReportFolderItem>();
        if (!Directory.Exists(_store.ReportsDir)) return list;

        foreach (var dir in Directory.GetDirectories(_store.ReportsDir))
        {
            var id = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(id) || id.StartsWith(".")) continue;
            var metaPath = Path.Combine(dir, "meta.json");
            var pdfPath = Path.Combine(dir, "report.pdf");
            var mdPath = Path.Combine(dir, "brief.md");

            if (!File.Exists(metaPath) && !File.Exists(pdfPath) && !File.Exists(mdPath))
                continue;

            ReportFolderItem? item = null;
            if (File.Exists(metaPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                    if (doc.RootElement.TryGetProperty("folder", out var fEl))
                        item = JsonSerializer.Deserialize<ReportFolderItem>(fEl.GetRawText(), JsonLine);
                }
                catch { }
            }

            item ??= new ReportFolderItem
            {
                Id = id,
                Title = id,
                Range = id.Contains("W") ? $"week:{id}" : "7d",
                CreatedAt = Directory.GetLastWriteTime(dir).ToString("yyyy-MM-dd HH:mm")
            };

            item.Id = id;
            item.HasPdf = File.Exists(pdfPath);
            item.HasMd = File.Exists(mdPath);
            item.FolderPath = dir;
            list.Add(item);
        }

        return list.OrderByDescending(x => x.CreatedAt, StringComparer.Ordinal).ThenByDescending(x => x.Id, StringComparer.Ordinal).ToList();
    }

    public string? GetReportFilePath(string id, string filename)
    {
        var safeId = SanitizeId(id);
        if (string.IsNullOrEmpty(safeId) || safeId != id) return null;
        if (filename is not ("report.pdf" or "brief.md" or "meta.json" or "print.html")) return null;
        return Path.Combine(_store.ReportsDir, safeId, filename);
    }

    public string? GetReportFolderPath(string id)
    {
        var safeId = SanitizeId(id);
        if (string.IsNullOrEmpty(safeId) || safeId != id) return null;
        var dir = Path.Combine(_store.ReportsDir, safeId);
        return Directory.Exists(dir) ? dir : null;
    }

    public bool DeleteReportFolder(string id)
    {
        var dir = GetReportFolderPath(id);
        if (dir == null) return false;
        Directory.Delete(dir, recursive: true);
        return true;
    }

    /// <summary>
    /// 确保某份报告文件夹存在 print.html（用于旧归档补齐 PDF）。
    /// </summary>
    public string? EnsurePrintHtml(string id)
    {
        var htmlPath = GetReportFilePath(id, "print.html");
        if (htmlPath == null) return null;
        var dir = Path.GetDirectoryName(htmlPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        if (File.Exists(htmlPath)) return htmlPath;

        var metaPath = GetReportFilePath(id, "meta.json");
        string range = "7d";
        if (metaPath != null && File.Exists(metaPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("folder", out var fEl) && fEl.TryGetProperty("range", out var rEl))
                    range = rEl.GetString() ?? "7d";
            }
            catch { }
        }
        var cfg = _store.Snapshot();
        var rep = _engine.BuildReport(range);
        var brief = BuildAiBrief(range, excludeIncompleteToday: true);
        File.WriteAllText(htmlPath, RenderEditorialPrintHtml(brief, rep, cfg.Tags, ConfigStore.ResolveIsDark(cfg.Theme)), Encoding.UTF8);
        return htmlPath;
    }

    private static string SanitizeId(string raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in (raw ?? "").Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string CleanExe(string name)
        => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static string FmtShort(double min)
    {
        int m = (int)Math.Round(min);
        if (m <= 0) return "0m";
        if (m < 60) return $"{m}m";
        int h = m / 60, rem = m % 60;
        return rem == 0 ? $"{h}h" : $"{h}h {rem}m";
    }

    private static string FmtClockMin(int m)
    {
        int clamped = Math.Clamp(m, 0, 1439);
        return $"{clamped / 60:D2}:{clamped % 60:D2}";
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    // ==================== 面向人类阅读的精简单页 A4 PDF 排版 ====================

    public static string RenderEditorialPrintHtml(AiBriefDto b, DashboardReportDto rep, List<TagDef> tags, bool isDark = true)
    {
        var tagMap = tags.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

        var catSegs = new StringBuilder();
        foreach (var c in b.Categories)
            catSegs.Append($"<span style=\"width:{c.SharePct:0.0}%;background:{H(c.Color)}\"></span>");

        var catChips = new StringBuilder();
        foreach (var c in b.Categories)
        {
            catChips.Append($"""
            <div class="cat-chip">
              <span class="cat-name"><i class="dot" style="background:{H(c.Color)}"></i>{H(c.Name)}</span>
              <span class="num"><strong>{FmtShort(c.Minutes)}</strong> <span class="muted">{c.SharePct:0.#}%</span></span>
            </div>
            """);
        }

        // 每日堆叠柱状 SVG（或单日 24 小时条带）
        string chartSvg = BuildPrintChartSvg(rep, tags, isDark);

        // 24 小时极坐标玫瑰环图（按 5 个时段切分扇区，半径表示最常行为占该时段平均百分比；无需重复文字图例）
        string periodRoseSvg = BuildPeriodRoseSvg(b, isDark);

        // 常用软件仅列前 5 项，保持一页清爽
        var appRows = new StringBuilder();
        var topList = b.TopApps.Take(5).ToList();
        double maxApp = Math.Max(1, topList.Count > 0 ? topList[0].Minutes : 1);
        int rank = 1;
        foreach (var a in topList)
        {
            bool isBrowserCtx = string.Equals(a.Attribution, "browser_coactive", StringComparison.OrdinalIgnoreCase);
            var td = (!isBrowserCtx && a.TagId != null) ? tagMap.GetValueOrDefault(a.TagId) : null;
            string col = isBrowserCtx ? "#0A84FF" : (td?.Color ?? "#8E8E93");
            string tName = isBrowserCtx ? "浏览器" : (td?.Name ?? a.TagName);
            double pct = Math.Round((a.Minutes / maxApp) * 100, 1);
            appRows.Append($"""
            <div class="app-row">
              <div class="app-top">
                <span class="app-left">
                  <span class="app-rank num muted">{rank++}</span>
                  <strong class="app-name">{H(CleanExe(a.Name))}</strong>
                  <span class="pill"><i class="dot" style="background:{H(col)}"></i>{H(tName)}</span>
                </span>
                <span class="app-dur num">{FmtShort(a.Minutes)}</span>
              </div>
              <div class="bar-track"><div class="bar-fill" style="width:{pct:0.0}%;background:{H(col)}"></div></div>
            </div>
            """);
        }

        string bgHtml = "";
        if (b.BgSessions.Count > 0)
        {
            var pills = string.Join("", b.BgSessions.Take(3).Select(x =>
                $"<span class=\"pill\"><i class=\"dot\" style=\"background:#30D158\"></i>{H(x.Name)} · {FmtShort(x.Minutes)}</span>"));
            bgHtml = $"<div class=\"sub-strip\"><span class=\"muted\">后台伴随</span>{pills}</div>";
        }

        string extraStripHtml = "";
        if (b.Notes.Count > 0 || b.GoalsSummary.Count > 0)
        {
            var bits = new List<string>();
            foreach (var g in b.GoalsSummary.Take(3))
                bits.Add($"<span class=\"note-chip\">{H(g)}</span>");
            foreach (var n in b.Notes.Take(3))
                bits.Add($"<span class=\"note-chip\"><strong class=\"num\">{H(ShortDate(n.Day))}</strong> {H(n.Text)}</span>");
            extraStripHtml = $"<div class=\"extra-band\">{string.Join("", bits)}</div>";
        }

        string deltaBadge = b.AvgDeltaPct.HasValue
            ? $"<span class=\"delta {(b.AvgDeltaPct.Value >= 0 ? "up" : "down")}\">较上周期 {(b.AvgDeltaPct.Value >= 0 ? "+" : "")}{b.AvgDeltaPct.Value:0.#}%</span>"
            : "";
        string lateSub = b.LateNightMinutes > 0
            ? $"凌晨 00–05 共 {FmtShort(b.LateNightMinutes)}{(b.LateNightDays > 0 ? $"（{b.LateNightDays} 天）" : "")}"
            : "凌晨 00–05 无活跃";
        string todayTail = b.TodayExcludedFromStats ? $" · 今日实时 {FmtShort(b.TodayLiveMinutes)} 未计入均值" : "";
        string periodMeta = b.IsPartialDay
            ? $"{H(b.PeriodStart)} · 今日进行中"
            : $"{H(b.PeriodStart)} 至 {H(b.PeriodEnd)} · 已完成 {b.CompletedDays} 天{todayTail} {deltaBadge}";
        string primaryKpiLabel = b.IsPartialDay ? "今日累计" : "日均使用";
        string primaryKpiSub = b.IsPartialDay ? "截至当前实时累计" : $"累计 {FmtShort(b.TotalMinutes)}";
        string switchKpiLabel = b.IsPartialDay ? "今日切窗" : "日均切窗";
        string switchKpiVal = b.IsPartialDay
            ? b.TotalSwitches.ToString(CultureInfo.InvariantCulture)
            : Math.Round(b.AvgDailySwitches).ToString(CultureInfo.InvariantCulture);
        string switchKpiSub = b.IsPartialDay
            ? $"约 {b.AvgHourlySwitches:0.#} 次/时 · 场景切换 {b.TotalBlockSwitches} 次"
            : $"约 {b.AvgHourlySwitches:0.#} 次/时 · 场景切换 {Math.Round(b.AvgDailyBlockSwitches)} 次";

        string themeAttr = isDark ? "dark" : "light";

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN" data-theme="{{themeAttr}}">
<head>
<meta charset="UTF-8" />
<title>{{H(b.Title)}} · CircaTakt</title>
<style>
  @page { size: 210mm 297mm; margin: 0; }
  :root {
    --bg: #FFFFFF;
    --card: #F6F8FB;
    --panel: #F8FAFD;
    --border: #E5E9F2;
    --rule: #181E29;
    --text: #181E29;
    --text-2: #344054;
    --muted: #647084;
    --track: #E6EBF3;
    --pill-bg: #EEF2F8;
    --pill-fg: #344054;
    --chip-bg: #FFFFFF;
    --stamp-bg: #EAF7EF;
    --stamp-bd: #C2E8CE;
    --stamp-fg: #0F5132;
    --delta-up-bg: #EBF3FF;
    --delta-up-fg: #0A84FF;
    --delta-dn-bg: #E8F7EE;
    --delta-dn-fg: #198754;
  }
  :root[data-theme="dark"] {
    --bg: #15171E;
    --card: #1D202A;
    --panel: #1B1E27;
    --border: rgba(255, 255, 255, 0.09);
    --rule: rgba(255, 255, 255, 0.22);
    --text: #F2F4F8;
    --text-2: #D4DBE6;
    --muted: #8E98AB;
    --track: rgba(255, 255, 255, 0.08);
    --pill-bg: rgba(255, 255, 255, 0.07);
    --pill-fg: #D4DBE6;
    --chip-bg: #222633;
    --stamp-bg: rgba(48, 209, 88, 0.14);
    --stamp-bd: rgba(48, 209, 88, 0.30);
    --stamp-fg: #6EE798;
    --delta-up-bg: rgba(10, 132, 255, 0.18);
    --delta-up-fg: #64B5FF;
    --delta-dn-bg: rgba(48, 209, 88, 0.16);
    --delta-dn-fg: #6EE798;
  }
  * { box-sizing: border-box; }
  html { width: 210mm; height: 297mm; margin: 0; padding: 0; background: var(--bg); overflow: hidden; }
  body {
    width: 210mm;
    height: 297mm;
    margin: 0;
    padding: 11mm 12mm;
    background: var(--bg);
    overflow: hidden;
    color: var(--text);
    font-family: "Segoe UI Variable", "Segoe UI", "Microsoft YaHei UI", "PingFang SC", sans-serif;
    font-size: 12px;
    line-height: 1.45;
    -webkit-print-color-adjust: exact;
    print-color-adjust: exact;
  }
  .num { font-variant-numeric: tabular-nums; }
  .muted { color: var(--muted); }
  .sheet { max-width: 780px; margin: 0 auto; }

  .masthead {
    display: flex; justify-content: space-between; align-items: flex-end;
    padding-bottom: 10px; margin-bottom: 12px;
    border-bottom: 1.8px solid var(--rule);
  }
  .kicker { font-size: 9.5px; font-weight: 700; letter-spacing: 0.12em; color: #3A9BFF; text-transform: uppercase; }
  h1 { margin: 2px 0 2px; font-size: 21px; font-weight: 700; letter-spacing: -0.02em; color: var(--text); }
  .sub-meta { font-size: 11px; color: var(--muted); }
  .meta-r { text-align: right; font-size: 10.5px; color: var(--muted); }
  .privacy-stamp {
    display: inline-block; margin-top: 4px;
    font-size: 9.5px; font-weight: 600; color: var(--stamp-fg);
    background: var(--stamp-bg); border: 1px solid var(--stamp-bd);
    border-radius: 99px; padding: 1.5px 8px;
  }

  .kpi-grid { display: grid; grid-template-columns: repeat(4, 1fr); gap: 9px; margin-bottom: 12px; }
  .kpi-card {
    background: var(--card); border: 1px solid var(--border); border-radius: 9px; padding: 9px 12px;
  }
  .kpi-lbl { font-size: 10.5px; color: var(--muted); }
  .kpi-val { font-size: 18px; font-weight: 700; margin-top: 2px; letter-spacing: -0.02em; color: var(--text); }
  .kpi-sub { font-size: 10px; color: var(--muted); margin-top: 1px; }
  .delta { display: inline-block; font-size: 9.5px; font-weight: 600; padding: 1px 6px; border-radius: 99px; margin-left: 5px; }
  .delta.up { background: var(--delta-up-bg); color: var(--delta-up-fg); }
  .delta.down { background: var(--delta-dn-bg); color: var(--delta-dn-fg); }

  .sec-head {
    font-size: 11px; font-weight: 700; color: var(--text-2);
    margin-bottom: 7px;
    display: flex; align-items: center; justify-content: space-between;
  }
  .sec-sub { font-size: 10px; font-weight: 400; color: var(--muted); }
  .panel {
    background: var(--panel); border: 1px solid var(--border); border-radius: 11px; padding: 11px 14px;
    margin-bottom: 12px; break-inside: avoid;
  }
  .ribbon { height: 7px; border-radius: 99px; overflow: hidden; display: flex; gap: 2px; background: var(--track); margin: 8px 0 9px; }
  .cat-chips { display: flex; flex-wrap: wrap; gap: 6px 14px; }
  .cat-chip { display: inline-flex; align-items: center; gap: 7px; font-size: 11px; color: var(--text); }
  .cat-name { display: inline-flex; align-items: center; gap: 5px; font-weight: 600; color: var(--text); }
  .dot { width: 7px; height: 7px; border-radius: 99px; display: inline-block; flex-shrink: 0; }

  .lower-grid {
    display: grid; grid-template-columns: 0.96fr 1.04fr; gap: 12px;
    margin-bottom: 10px; break-inside: avoid;
  }
  .lower-card {
    background: var(--panel); border: 1px solid var(--border); border-radius: 11px; padding: 11px 14px;
    display: flex; flex-direction: column;
  }
  .ring-wrap { flex: 1; display: flex; align-items: center; justify-content: center; padding: 2px 0; }

  .apps-stack { display: flex; flex-direction: column; gap: 11px; margin-top: 4px; }
  .app-top { display: flex; justify-content: space-between; align-items: center; gap: 6px; margin-bottom: 4px; }
  .app-left { display: inline-flex; align-items: center; gap: 6px; min-width: 0; }
  .app-rank { width: 14px; font-size: 10.5px; font-weight: 600; }
  .app-name { font-size: 12px; color: var(--text); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; max-width: 150px; }
  .app-dur { font-size: 11.5px; font-weight: 600; color: var(--text); flex-shrink: 0; }
  .bar-track { height: 4.5px; border-radius: 99px; background: var(--track); overflow: hidden; }
  .bar-fill { height: 100%; border-radius: 99px; }
  .pill {
    display: inline-flex; align-items: center; gap: 4px;
    background: var(--pill-bg); border-radius: 99px; padding: 1px 7px; font-size: 9.5px; color: var(--pill-fg);
    white-space: nowrap;
  }
  .sub-strip {
    display: flex; flex-wrap: wrap; align-items: center; gap: 6px;
    margin-top: auto; padding-top: 9px; border-top: 1px solid var(--border); font-size: 10.5px;
  }

  .extra-band {
    display: flex; flex-wrap: wrap; gap: 6px;
    margin-bottom: 8px; padding: 8px 11px;
    background: var(--card); border: 1px solid var(--border); border-radius: 9px;
    break-inside: avoid;
  }
  .note-chip {
    font-size: 10.5px; color: var(--text-2);
    background: var(--chip-bg); border: 1px solid var(--border); border-radius: 6px;
    padding: 2px 8px;
  }

  .foot {
    margin-top: 6px; padding-top: 8px; border-top: 1px solid var(--border);
    display: flex; justify-content: space-between; font-size: 10px; color: var(--muted);
  }
</style>
</head>
<body>
<div class="sheet">
  <header class="masthead">
    <div>
      <div class="kicker">CIRCATAKT · 使用总结</div>
      <h1>{{H(b.Title)}}</h1>
      <div class="sub-meta">{{periodMeta}}</div>
    </div>
    <div class="meta-r">
      <div class="num">生成于 {{H(b.GeneratedAt)}}</div>
      <div class="privacy-stamp">仅记录进程 · 本地生成</div>
    </div>
  </header>

  <div class="kpi-grid">
    <div class="kpi-card">
      <div class="kpi-lbl">{{primaryKpiLabel}}</div>
      <div class="kpi-val num">{{FmtShort(b.DailyAvgMinutes)}}</div>
      <div class="kpi-sub num">{{primaryKpiSub}}</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">最长专注</div>
      <div class="kpi-val num">{{FmtShort(b.MaxFocusStreakMinutes)}}</div>
      <div class="kpi-sub">单次连续未打断</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">{{switchKpiLabel}}</div>
      <div class="kpi-val num">{{switchKpiVal}} <span style="font-size:11px;font-weight:500">次</span></div>
      <div class="kpi-sub">{{H(switchKpiSub)}}</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">活跃时段</div>
      <div class="kpi-val num" style="font-size:15px;margin-top:4px">{{H(b.TypicalStart)}} – {{H(b.TypicalEnd)}}</div>
      <div class="kpi-sub num">{{H(lateSub)}}</div>
    </div>
  </div>

  <div class="panel">
    <div class="sec-head"><span>每日时长与分布</span><span class="sec-sub">不含空闲挂机</span></div>
    {{chartSvg}}
    <div class="ribbon">{{catSegs}}</div>
    <div class="cat-chips">{{catChips}}</div>
  </div>

  <div class="lower-grid">
    <div class="lower-card">
      <div class="sec-head"><span>时段分布</span><span class="sec-sub">半径为该时段最常行为占比</span></div>
      <div class="ring-wrap">{{periodRoseSvg}}</div>
    </div>

    <div class="lower-card">
      <div class="sec-head"><span>常用软件</span><span class="sec-sub">前 5 项</span></div>
      <div class="apps-stack">{{appRows}}</div>
      {{bgHtml}}
    </div>
  </div>

  {{extraStripHtml}}

  <footer class="foot">
    <span>CircaTakt · 本机离线生成 · 同目录含 brief.md 供 AI 复盘</span>
    <span class="num">{{H(b.PeriodStart)}} / {{H(b.PeriodEnd)}}</span>
  </footer>
</div>
</body>
</html>
""";
    }

    private static (double X, double Y) Polar(double cx, double cy, double r, double deg)
    {
        double rad = (deg - 90.0) * Math.PI / 180.0;
        return (cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
    }

    private static string SectorPath(double cx, double cy, double rIn, double rOut, double startDeg, double endDeg)
    {
        double span = endDeg - startDeg;
        if (span <= 0.2 || rOut <= rIn + 0.5) return "";
        if (span >= 359.5) span = 359.5;
        double eDeg = startDeg + span;
        int large = span > 180 ? 1 : 0;
        var (x1, y1) = Polar(cx, cy, rOut, startDeg);
        var (x2, y2) = Polar(cx, cy, rOut, eDeg);
        var (x3, y3) = Polar(cx, cy, rIn, eDeg);
        var (x4, y4) = Polar(cx, cy, rIn, startDeg);
        return string.Create(CultureInfo.InvariantCulture,
            $"M {x1:0.00} {y1:0.00} A {rOut:0.00} {rOut:0.00} 0 {large} 1 {x2:0.00} {y2:0.00} L {x3:0.00} {y3:0.00} A {rIn:0.00} {rIn:0.00} 0 {large} 0 {x4:0.00} {y4:0.00} Z");
    }

    /// <summary>
    /// 绘制极坐标玫瑰环图（按 5 个时段切分扇区，颜色对应上方分类，半径表示该时段最常行为占该时段平均百分比）。
    /// </summary>
    private static string BuildPeriodRoseSvg(AiBriefDto b, bool isDark)
    {
        const double cx = 132, cy = 122, rIn = 33, rMax = 94;
        var pMap = b.FivePeriods.ToDictionary(p => p.Slot, StringComparer.OrdinalIgnoreCase);

        var slots = new (string Slot, string ShortLbl, double StartDeg, double EndDeg)[]
        {
            ("early",     "05–09",  75, 135),
            ("morning",   "09–12", 135, 180),
            ("afternoon", "12–18", 180, 270),
            ("evening",   "18–23", 270, 345),
            ("latenight", "23–05", 345, 435),
        };

        double maxPct = b.FivePeriods.Count > 0 ? b.FivePeriods.Max(p => p.DominantBlockPct) : 50;
        double scaleCap = Math.Min(100.0, Math.Max(50.0, Math.Ceiling(maxPct / 10.0) * 10.0 + 8.0));
        double lifePct = Math.Min(100, (b.DailyAvgMinutes / 1440.0) * 100.0);

        string gridCol = isDark ? "rgba(255,255,255,0.10)" : "#E2E8F0";
        string gapCol = isDark ? "#1B1E27" : "#F8FAFD";
        string inkCol = isDark ? "#F4F6FA" : "#181E29";
        string mutedCol = isDark ? "#8E98AB" : "#647084";
        string hubTop = isDark ? "#272B38" : "#FFFFFF";
        string hubBot = isDark ? "#1C1F29" : "#E9EEF6";
        string hubStroke = isDark ? "#3A4154" : "#253042";

        var defs = new StringBuilder("<defs>");
        defs.Append($"<radialGradient id=\"roseHubGrad\" cx=\"38%\" cy=\"32%\" r=\"70%\"><stop offset=\"0%\" stop-color=\"{hubTop}\"/><stop offset=\"100%\" stop-color=\"{hubBot}\"/></radialGradient>");
        var body = new StringBuilder();

        foreach (double frac in new[] { 0.35, 0.68, 1.0 })
        {
            double rr = rIn + frac * (rMax - rIn);
            body.Append(string.Create(CultureInfo.InvariantCulture,
                $"<circle cx=\"{cx}\" cy=\"{cy}\" r=\"{rr:0.0}\" fill=\"none\" stroke=\"{gridCol}\" stroke-width=\"0.85\" stroke-dasharray=\"2 3.5\"/>"));
        }

        int idx = 0;
        foreach (var (slot, shortLbl, sRaw, eRaw) in slots)
        {
            idx++;
            pMap.TryGetValue(slot, out var pd);
            double pct = pd?.DominantBlockPct ?? 0;
            bool active = pd != null && pct >= 0.5;
            string col = active ? pd!.DominantColor : (isDark ? "#475569" : "#CBD5E1");

            double sDeg = sRaw + 2.0;
            double eDeg = eRaw - 2.0;
            double midDeg = (sDeg + eDeg) * 0.5;

            double norm = active ? Math.Pow(Math.Clamp(pct / scaleCap, 0.0, 1.0), 0.65) : 0.08;
            double rOut = rIn + 8.0 + norm * (rMax - rIn - 8.0);

            var (gx1, gy1) = Polar(cx, cy, (rIn + rOut) * 0.52, sDeg);
            var (gx2, gy2) = Polar(cx, cy, (rIn + rOut) * 0.52, eDeg);
            string op0 = active ? (isDark ? "0.24" : "0.28") : "0.16";
            string op1 = active ? (isDark ? "0.74" : "0.72") : "0.24";
            string op2 = active ? "0.96" : "0.32";
            defs.Append(string.Create(CultureInfo.InvariantCulture,
                $"<linearGradient id=\"rg{idx}\" gradientUnits=\"userSpaceOnUse\" x1=\"{gx1:0.0}\" y1=\"{gy1:0.0}\" x2=\"{gx2:0.0}\" y2=\"{gy2:0.0}\"><stop offset=\"0%\" stop-color=\"{H(col)}\" stop-opacity=\"{op0}\"/><stop offset=\"48%\" stop-color=\"{H(col)}\" stop-opacity=\"{op1}\"/><stop offset=\"100%\" stop-color=\"{H(col)}\" stop-opacity=\"{op2}\"/></linearGradient>"));

            string pathD = SectorPath(cx, cy, rIn + 1.5, rOut, sDeg, eDeg);
            body.Append($"<path d=\"{pathD}\" fill=\"url(#rg{idx})\" stroke=\"{gapCol}\" stroke-width=\"1.4\"/>");

            int pctInt = (int)Math.Round(pct);
            string pctTxt = active ? $"{pctInt}%" : "0%";
            bool fitsInside = active && (rOut - rIn) >= 28 && (eDeg - sDeg) >= 38;

            if (fitsInside)
            {
                var (px, py) = Polar(cx, cy, rIn + (rOut - rIn) * 0.56, midDeg);
                body.Append(string.Create(CultureInfo.InvariantCulture,
                    $"<text x=\"{px:0.0}\" y=\"{py + 4:0.0}\" text-anchor=\"middle\" font-size=\"12\" font-weight=\"700\" fill=\"{inkCol}\">{pctTxt}</text>"));

                var (lx, ly) = Polar(cx, cy, Math.Min(111, rOut + 12), midDeg);
                body.Append(string.Create(CultureInfo.InvariantCulture,
                    $"<text x=\"{lx:0.0}\" y=\"{ly + 3:0.0}\" text-anchor=\"middle\" font-size=\"9\" font-weight=\"600\" fill=\"{mutedCol}\">{shortLbl}</text>"));
            }
            else
            {
                var (px, py) = Polar(cx, cy, rOut + 16, midDeg);
                body.Append(string.Create(CultureInfo.InvariantCulture,
                    $"<text x=\"{px:0.0}\" y=\"{py - 1:0.0}\" text-anchor=\"middle\" font-size=\"10.5\" font-weight=\"700\" fill=\"{(active ? inkCol : mutedCol)}\">{pctTxt}</text>"));
                body.Append(string.Create(CultureInfo.InvariantCulture,
                    $"<text x=\"{px:0.0}\" y=\"{py + 9.5:0.0}\" text-anchor=\"middle\" font-size=\"8.5\" font-weight=\"500\" fill=\"{mutedCol}\">{shortLbl}</text>"));
            }
        }

        defs.Append("</defs>");

        body.Append(string.Create(CultureInfo.InvariantCulture,
            $"<circle cx=\"{cx}\" cy=\"{cy}\" r=\"{rIn}\" fill=\"url(#roseHubGrad)\" stroke=\"{hubStroke}\" stroke-width=\"2.4\"/>"));
        body.Append(string.Create(CultureInfo.InvariantCulture,
            $"<text x=\"{cx}\" y=\"{cy - 6}\" text-anchor=\"middle\" font-size=\"8.5\" fill=\"{mutedCol}\">占全天</text>"));
        body.Append(string.Create(CultureInfo.InvariantCulture,
            $"<text x=\"{cx}\" y=\"{cy + 12}\" text-anchor=\"middle\" font-size=\"16\" font-weight=\"700\" fill=\"{inkCol}\">{Math.Round(lifePct)}<tspan font-size=\"9.5\" font-weight=\"500\" fill=\"{mutedCol}\">%</tspan></text>"));

        return $"<svg viewBox=\"0 0 264 244\" style=\"width:248px;height:auto;display:block\">{defs}{body}</svg>";
    }

    private static string BuildPrintChartSvg(DashboardReportDto rep, List<TagDef> tags, bool isDark)
    {
        if (rep.Days.Count == 0) return "";
        string axisCol = isDark ? "rgba(255,255,255,0.10)" : "#E4E9F2";
        string slotCol = isDark ? "rgba(255,255,255,0.06)" : "#EEF2F8";
        string lblCol = isDark ? "#8E98AB" : "#647084";
        string valCol = isDark ? "#D4DBE6" : "#344054";

        if (rep.Days.Count == 1)
        {
            var d = rep.Days[0];
            int W = 720, svgH = 86, pL = 28, pR = 12, pT = 8, pB = 20;
            int cw = W - pL - pR, ch = svgH - pT - pB;
            double sw = cw / 24.0;
            double bw = Math.Max(10, sw * 0.62);
            var sb = new StringBuilder($"<svg viewBox=\"0 0 {W} {svgH}\" style=\"width:100%;height:auto;display:block\">");
            sb.Append($"<line x1=\"{pL}\" y1=\"{pT + ch}\" x2=\"{W - pR}\" y2=\"{pT + ch}\" stroke=\"{axisCol}\"/>");
            for (int h = 0; h < 24; h++)
            {
                double cx = pL + sw * h + sw / 2, x = cx - bw / 2;
                sb.Append($"<rect x=\"{x:0.0}\" y=\"{pT}\" width=\"{bw:0.0}\" height=\"{ch}\" rx=\"3\" fill=\"{slotCol}\"/>");
                if (d.Hourly.TryGetValue(h.ToString(), out var hd))
                {
                    double sum = hd.Values.Sum();
                    double sc = sum > 60 ? 60.0 / sum : 1.0;
                    double acc = 0;
                    foreach (var t in tags)
                    {
                        if (!hd.TryGetValue(t.Id, out var v) || v <= 0) continue;
                        double vv = v * sc;
                        double hp = (vv / 60.0) * ch;
                        double y = pT + ch - ((acc + vv) / 60.0) * ch;
                        acc += vv;
                        sb.Append($"<rect x=\"{x:0.0}\" y=\"{y:0.0}\" width=\"{bw:0.0}\" height=\"{Math.Max(1.5, hp):0.0}\" rx=\"2.5\" fill=\"{H(t.Color)}\"/>");
                    }
                }
                if (h % 3 == 0)
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{svgH - 4}\" text-anchor=\"middle\" font-size=\"9.5\" fill=\"{lblCol}\">{h:D2}:00</text>");
            }
            sb.Append("</svg>");
            return sb.ToString();
        }
        else
        {
            int W = 720, svgH = 126, pL = 30, pR = 10, pT = 14, pB = 22;
            int cw = W - pL - pR, ch = svgH - pT - pB;
            var totals = rep.Days.Select(d => d.Totals.Values.Sum() / 60.0).ToList();
            double rawMax = Math.Max(totals.DefaultIfEmpty(1).Max(), 1.0);
            int step = rawMax > 10 ? 4 : (rawMax > 4 ? 2 : 1);
            double maxH = Math.Max(step * 2, Math.Ceiling(rawMax / step) * step);
            double sw = cw / (double)rep.Days.Count;
            bool dense = rep.Days.Count > 10;
            double bw = dense ? Math.Max(7, sw * 0.56) : Math.Min(28, sw * 0.36);

            var sb = new StringBuilder($"<svg viewBox=\"0 0 {W} {svgH}\" style=\"width:100%;height:auto;display:block\">");
            for (int hr = 0; hr <= (int)maxH; hr += step)
            {
                double y = pT + ch - (hr / maxH) * ch;
                string dash = hr == 0 ? "" : "stroke-dasharray=\"2 4\"";
                sb.Append($"<line x1=\"{pL}\" y1=\"{y:0.0}\" x2=\"{W - pR}\" y2=\"{y:0.0}\" stroke=\"{axisCol}\" {dash}/>");
                sb.Append($"<text x=\"{pL - 6}\" y=\"{y + 3.5:0.0}\" text-anchor=\"end\" font-size=\"9.5\" fill=\"{lblCol}\">{hr}h</text>");
            }
            for (int i = 0; i < rep.Days.Count; i++)
            {
                var d = rep.Days[i];
                double cx = pL + sw * i + sw / 2, x = cx - bw / 2;
                sb.Append($"<rect x=\"{x:0.0}\" y=\"{pT}\" width=\"{bw:0.0}\" height=\"{ch}\" rx=\"{(dense ? 2.5 : 4.5):0.0}\" fill=\"{slotCol}\"/>");
                double acc = 0;
                foreach (var t in tags)
                {
                    double hr = d.Totals.GetValueOrDefault(t.Id) / 60.0;
                    if (hr <= 0) continue;
                    double hp = (hr / maxH) * ch;
                    double y = pT + ch - ((acc + hr) / maxH) * ch;
                    acc += hr;
                    sb.Append($"<rect x=\"{x:0.0}\" y=\"{y:0.0}\" width=\"{bw:0.0}\" height=\"{Math.Max(1.5, hp - 0.6):0.0}\" rx=\"{(dense ? 2 : 3.5):0.0}\" fill=\"{H(t.Color)}\"/>");
                }
                if (!dense && acc > 0.05)
                {
                    double ty = Math.Max(10, pT + ch - (acc / maxH) * ch - 3);
                    sb.Append(string.Create(CultureInfo.InvariantCulture,
                        $"<text x=\"{cx:0.0}\" y=\"{ty:0.0}\" text-anchor=\"middle\" font-size=\"9\" font-weight=\"600\" fill=\"{valCol}\">{acc:0.0}h</text>"));
                }
                if (!dense || i % 7 == 0)
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{svgH - 5}\" text-anchor=\"middle\" font-size=\"9.5\" fill=\"{lblCol}\">{H(dense ? d.Label : d.Wd)}</text>");
            }
            sb.Append("</svg>");
            return sb.ToString();
        }
    }
}
