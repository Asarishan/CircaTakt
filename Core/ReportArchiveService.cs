using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TimeGrid.Models;

namespace TimeGrid.Core;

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
        PropertyNameCaseInsensitive = true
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

    public AiBriefDto BuildAiBrief(string range = "7d", bool excludeIncompleteToday = true)
    {
        var cfg = _store.Snapshot();
        var rep = _engine.BuildReport(range);
        var todayStr = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        var tagMap = cfg.Tags.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

        bool isTodayOnly = string.Equals(range, "today", StringComparison.OrdinalIgnoreCase);
        bool hasIncompleteToday = !isTodayOnly && rep.Days.Count > 1 && rep.Days.Any(d => d.Day == todayStr);
        var todayDto = rep.Days.FirstOrDefault(d => d.Day == todayStr);
        double todayLiveMin = todayDto != null ? Math.Round(todayDto.Totals.Values.Sum(), 1) : 0;

        // 用于日均与节律诊断的有效日期集合（多日视图默认剔除未过完的今天，防凌晨开机拉低均值误导 AI）
        var statDays = rep.Days.Where(d =>
        {
            double s = d.Totals.Values.Sum();
            if (s <= 0) return false;
            if (excludeIncompleteToday && hasIncompleteToday && d.Day == todayStr) return false;
            return true;
        }).ToList();

        if (statDays.Count == 0)
            statDays = rep.Days.Where(d => d.Totals.Values.Sum() > 0).ToList();

        int denomDays = Math.Max(1, statDays.Count);
        double statTotalMin = Math.Round(statDays.Sum(d => d.Totals.Values.Sum()), 1);
        double dailyAvgMin = Math.Round(statTotalMin / denomDays, 1);

        // 计算上一对比周期的日均（环比）
        double prevAvgMin = ComputePreviousPeriodDailyAvg(range, statDays);
        double? deltaPct = prevAvgMin >= 10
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
            string domId = bucketTags.Count > 0 ? bucketTags.OrderByDescending(k => k.Value).First().Key : "";
            string domName = tagMap.TryGetValue(domId, out var td) ? td.Name : (sumM > 0 ? "未分类" : "无活跃");
            string domCol = td?.Color ?? "#636775";
            fivePeriods.Add(new PeriodRhythmDto
            {
                Slot = pd.Slot,
                Label = pd.Label,
                Minutes = Math.Round(sumM, 1),
                DominantTag = domName,
                DominantColor = domCol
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
        double maxStreak = statDays.Count > 0 ? Math.Round(statDays.Max(d => d.MaxStreakMinutes), 1) : 0;

        var browserSet = new HashSet<string>(cfg.BrowserProcesses ?? new(), StringComparer.OrdinalIgnoreCase);

        // Top 软件聚合（浏览器未手动锁定时标记为 browser_ctx，避免与“未分类”时长产生矛盾）
        var procAgg = new Dictionary<string, (double Min, string TagId, string Path)>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in statDays)
        {
            foreach (var p in d.TopProcs)
            {
                string resolvedTag = p.TagId;
                if ((string.IsNullOrEmpty(resolvedTag) || string.Equals(resolvedTag, "untagged", StringComparison.OrdinalIgnoreCase))
                    && browserSet.Contains(p.Name))
                {
                    resolvedTag = "__browser__";
                }
                if (procAgg.TryGetValue(p.Name, out var cur))
                    procAgg[p.Name] = (cur.Min + p.Minutes, cur.TagId, string.IsNullOrEmpty(cur.Path) ? p.Path : cur.Path);
                else
                    procAgg[p.Name] = (p.Minutes, resolvedTag, p.Path);
            }
        }
        var topApps = procAgg
            .OrderByDescending(kv => kv.Value.Min)
            .Take(8)
            .Select(kv => new ProcStatDto
            {
                Name = kv.Key,
                Minutes = Math.Round(kv.Value.Min, 1),
                TagId = kv.Value.TagId,
                Path = kv.Value.Path
            })
            .ToList();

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
        string pEnd = rep.Days.Count > 0 ? rep.Days[^1].Day : todayStr;
        string cleanTitle = BuildFriendlyTitle(range, pStart, pEnd);

        var dto = new AiBriefDto
        {
            Range = range,
            Title = cleanTitle,
            Subtitle = rep.RangeSubtitle,
            PeriodStart = pStart,
            PeriodEnd = pEnd,
            GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            CompletedDays = statDays.Count,
            IncludesIncompleteToday = hasIncompleteToday,
            TodayLiveMinutes = todayLiveMin,
            TotalMinutes = statTotalMin,
            DailyAvgMinutes = dailyAvgMin,
            PrevDailyAvgMinutes = prevAvgMin,
            AvgDeltaPct = deltaPct,
            TotalSwitches = totalSwitches,
            AvgDailySwitches = avgSwitches,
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

        dto.Markdown = RenderCompactAiMarkdown(dto, tagMap);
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

    private static string RenderCompactAiMarkdown(AiBriefDto b, Dictionary<string, TagDef> tagMap)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# TimeGrid 使用总结 · {b.Title}");
        sb.AppendLine($"> 隐私说明：仅记录进程时长，无窗口标题、URL 或截屏 | 生成于 {b.GeneratedAt}");
        sb.AppendLine();
        sb.AppendLine("## 1. 核心数据");
        string deltaTxt = b.AvgDeltaPct.HasValue ? $"（较上周期 {(b.AvgDeltaPct.Value >= 0 ? "+" : "")}{b.AvgDeltaPct.Value:0.#}%）" : "";
        string todayNote = b.IncludesIncompleteToday ? $"；今日进行中已用 {FmtShort(b.TodayLiveMinutes)}（未计入以下统计）" : "";
        string lateDaysNote = b.LateNightDays > 0 ? $"（涉及 {b.LateNightDays} 天）" : "";
        sb.AppendLine($"- **统计周期**：{b.PeriodStart} 至 {b.PeriodEnd}（已完成 {b.CompletedDays} 天{todayNote}）");
        sb.AppendLine($"- **日均使用**：{FmtShort(b.DailyAvgMinutes)}{deltaTxt} · 累计 {FmtShort(b.TotalMinutes)}");
        sb.AppendLine($"- **专注情况**：最长连续专注 **{FmtShort(b.MaxFocusStreakMinutes)}** · 日均切窗（180 秒有效切换）**{b.AvgDailySwitches} 次**");
        sb.AppendLine($"- **活跃时段**：常见 {b.TypicalStart} – {b.TypicalEnd} · 凌晨 00:00–05:00 累计 **{FmtShort(b.LateNightMinutes)}**{lateDaysNote}");
        sb.AppendLine();

        if (b.Categories.Count > 0)
        {
            sb.AppendLine("## 2. 分类构成");
            foreach (var c in b.Categories)
                sb.AppendLine($"- **{c.Name}**：占比 {c.SharePct:0.#}% · 日均 {FmtShort(c.DailyAvgMinutes)}（累计 {FmtShort(c.Minutes)}）");
            sb.AppendLine();
        }

        sb.AppendLine("## 3. 五时段分布");
        foreach (var p in b.FivePeriods)
            sb.AppendLine($"- {p.Label}：{FmtShort(p.Minutes)}（最常：{p.DominantTag}）");
        sb.AppendLine();

        if (b.TopApps.Count > 0)
        {
            sb.AppendLine("## 4. 常用软件与伴随会话");
            foreach (var a in b.TopApps.Take(5))
            {
                string tName = a.TagId == "__browser__"
                    ? "浏览器·按同屏归属"
                    : (tagMap.TryGetValue(a.TagId, out var td) ? td.Name : "未分类");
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
            sb.AppendLine("## 5. 个人节律基线对照");
            foreach (var g in b.GoalsSummary) sb.AppendLine($"- {g}");
            sb.AppendLine();
        }

        if (b.Notes.Count > 0)
        {
            sb.AppendLine("## 6. 个人一句话备注");
            foreach (var n in b.Notes) sb.AppendLine($"- {n.Day}：{n.Text}");
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine("**复盘协作提示**：请基于以上零标题时间节律数据，用冷静克制、非评判的语气给出：① 1 段核心节律与熬夜/专注形态观察；② 3 条明天即可落地的具体时间块微调建议。");
        return sb.ToString();
    }

    // ==================== Agent 协助软件分类（列表读取 + 批量写入 + 可选预设提示） ====================

    public object BuildAgentClassificationPayload(string filter = "untagged", bool includePaths = false, int days = 30)
    {
        var cfg = _store.Snapshot();
        var inv = _engine.BuildProcessInventory(Math.Clamp(days, 1, 365));
        string f = (filter ?? "untagged").Trim().ToLowerInvariant();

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

        var tagDesc = string.Join("、", tagsList.Select(t => $"{t.name}({t.id})"));
        var untaggedPreview = inv.Where(x => x.Source == "untagged" && !x.IsBrowser).Take(25).ToList();
        var promptSb = new StringBuilder();
        promptSb.AppendLine("请帮我整理一下 TimeGrid 的软件分类。");
        promptSb.AppendLine();
        promptSb.AppendLine($"我现有的分类标签：{tagDesc}；此外还可设为 __auto__（恢复自动/浏览器随同屏归属）或 __ignore__（忽略）。");
        promptSb.AppendLine("参考提示（非强制，按你对我的了解灵活判断即可）：");
        promptSb.AppendLine("- 浏览器通常保持 __auto__（随同屏其他软件归属）；启动器/更新器/系统组件可设为 __ignore__；");
        promptSb.AppendLine("- 如果有拿不准或可能和常识不一样的软件（比如我用来兼职或测试的游戏/工具），先列出方案问我确认，再执行修改。");
        promptSb.AppendLine();
        promptSb.AppendLine("如果你已接入 TimeGrid MCP：直接调用 `list_app_classification` 查看待整理列表，确认后调用 `apply_app_classification` 批量写入即可。");
        if (untaggedPreview.Count > 0)
        {
            promptSb.AppendLine("如果未接入 MCP，以下是当前待整理的未分类软件（请按 JSON `{\"rules\":[{\"process\":\"xxx.exe\",\"tag_id\":\"...\"}]}` 返回给我导入）：");
            foreach (var u in untaggedPreview)
                promptSb.AppendLine($"- {u.Process}（近 {days} 天 {FmtShort(u.TotalMinutes)}）");
        }
        else
        {
            promptSb.AppendLine("（当前暂无未分类软件；如需复查全部软件分类，可调用 `list_app_classification(filter=\"all\")`。）");
        }

        return new
        {
            filter = f,
            days,
            untagged_count = inv.Count(x => x.Source == "untagged" && !x.IsBrowser),
            total_apps = inv.Count,
            tags = tagsList,
            special_tag_ids = specialTargets,
            guidance,
            apps = appList,
            existing_path_rules = pathRulesView,
            prompt_template = promptSb.ToString().TrimEnd()
        };
    }

    public object ApplyAgentClassification(JsonElement body)
    {
        var cfgSnap = _store.Snapshot();
        var validTagsById = cfgSnap.Tags.ToDictionary(t => t.Id, t => t.Id, StringComparer.OrdinalIgnoreCase);
        var validTagsByName = cfgSnap.Tags.ToDictionary(t => t.Name, t => t.Id, StringComparer.OrdinalIgnoreCase);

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

        var updatedRules = new List<object>();
        var updatedPathRules = new List<object>();
        var skipped = new List<object>();

        _store.Update(cfg =>
        {
            if (replaceExisting) cfg.ManualRules.Clear();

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

                    if (resolved == "__auto__")
                        cfg.ManualRules.Remove(proc);
                    else
                        cfg.ManualRules[proc] = resolved;

                    updatedRules.Add(new { process = proc, tag_id = resolved });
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
                    updatedPathRules.Add(new { process_contains = procContains, path_contains = pathContains, alias, tag_id = resolved });
                }
            }
        });

        var finalCfg = _store.Snapshot();
        return new
        {
            ok = true,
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

        File.WriteAllText(Path.Combine(dir, "brief.md"), brief.Markdown, Encoding.UTF8);
        File.WriteAllText(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(metaPayload, JsonPretty), Encoding.UTF8);
        File.WriteAllText(Path.Combine(dir, "print.html"), RenderEditorialPrintHtml(brief, rep, cfg.Tags), Encoding.UTF8);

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
        File.WriteAllText(htmlPath, RenderEditorialPrintHtml(brief, rep, cfg.Tags), Encoding.UTF8);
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

    public static string RenderEditorialPrintHtml(AiBriefDto b, DashboardReportDto rep, List<TagDef> tags)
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
        string chartSvg = BuildPrintChartSvg(rep, tags);

        // 24 小时同心圆时段分布图（参考主界面「时间占比」双环：外环 5 时段最常做的事，内环占全天比例）
        string periodRingSvg = BuildPeriodRingSvg(b);
        var periodLegend = new StringBuilder();
        foreach (var p in b.FivePeriods)
        {
            string col = p.Minutes > 0 ? p.DominantColor : "#CBD5E1";
            string dom = p.Minutes > 0 ? p.DominantTag : "无活跃";
            periodLegend.Append($"""
            <div class="p-row">
              <span class="p-slot"><i class="dot" style="background:{H(col)}"></i>{H(p.Label)}</span>
              <span class="p-dom">{H(dom)}</span>
              <span class="p-dur num muted">{FmtShort(p.Minutes)}</span>
            </div>
            """);
        }

        // 常用软件仅列前 5 项，保持一页清爽
        var appRows = new StringBuilder();
        var topList = b.TopApps.Take(5).ToList();
        double maxApp = Math.Max(1, topList.Count > 0 ? topList[0].Minutes : 1);
        int rank = 1;
        foreach (var a in topList)
        {
            bool isBrowserCtx = string.Equals(a.TagId, "__browser__", StringComparison.OrdinalIgnoreCase);
            var td = isBrowserCtx ? null : tagMap.GetValueOrDefault(a.TagId);
            string col = isBrowserCtx ? "#0A84FF" : (td?.Color ?? "#8E8E93");
            string tName = isBrowserCtx ? "浏览器" : (td?.Name ?? "未分类");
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
        string todayTail = b.IncludesIncompleteToday ? $" · 今日实时 {FmtShort(b.TodayLiveMinutes)} 未计入均值" : "";

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="UTF-8" />
<title>{{H(b.Title)}} · TimeGrid</title>
<style>
  @page { size: A4; margin: 10mm 11mm; }
  * { box-sizing: border-box; }
  html, body { height: 100%; }
  body {
    margin: 0;
    background: #FFFFFF;
    color: #181E29;
    font-family: "Segoe UI Variable", "Segoe UI", "Microsoft YaHei UI", "PingFang SC", sans-serif;
    font-size: 12px;
    line-height: 1.45;
    -webkit-print-color-adjust: exact;
    print-color-adjust: exact;
  }
  .num { font-variant-numeric: tabular-nums; }
  .muted { color: #647084; }
  .sheet { max-width: 780px; margin: 0 auto; }

  .masthead {
    display: flex; justify-content: space-between; align-items: flex-end;
    padding-bottom: 10px; margin-bottom: 12px;
    border-bottom: 1.8px solid #181E29;
  }
  .kicker { font-size: 9.5px; font-weight: 700; letter-spacing: 0.12em; color: #0A84FF; text-transform: uppercase; }
  h1 { margin: 2px 0 2px; font-size: 21px; font-weight: 700; letter-spacing: -0.02em; }
  .sub-meta { font-size: 11px; color: #647084; }
  .meta-r { text-align: right; font-size: 10.5px; color: #647084; }
  .privacy-stamp {
    display: inline-block; margin-top: 4px;
    font-size: 9.5px; font-weight: 600; color: #0F5132;
    background: #EAF7EF; border: 1px solid #C2E8CE;
    border-radius: 99px; padding: 1.5px 8px;
  }

  .kpi-grid { display: grid; grid-template-columns: repeat(4, 1fr); gap: 9px; margin-bottom: 12px; }
  .kpi-card {
    background: #F6F8FB; border: 1px solid #E5E9F2; border-radius: 9px; padding: 9px 12px;
  }
  .kpi-lbl { font-size: 10.5px; color: #647084; }
  .kpi-val { font-size: 18px; font-weight: 700; margin-top: 2px; letter-spacing: -0.02em; }
  .kpi-sub { font-size: 10px; color: #647084; margin-top: 1px; }
  .delta { display: inline-block; font-size: 9.5px; font-weight: 600; padding: 1px 6px; border-radius: 99px; margin-left: 5px; }
  .delta.up { background: #EBF3FF; color: #0A84FF; }
  .delta.down { background: #E8F7EE; color: #198754; }

  .sec-head {
    font-size: 11px; font-weight: 700; color: #344054;
    margin-bottom: 7px;
    display: flex; align-items: center; justify-content: space-between;
  }
  .sec-sub { font-size: 10px; font-weight: 400; color: #647084; }
  .panel {
    background: #F8FAFD; border: 1px solid #E5E9F2; border-radius: 11px; padding: 11px 14px;
    margin-bottom: 12px; break-inside: avoid;
  }
  .ribbon { height: 7px; border-radius: 99px; overflow: hidden; display: flex; gap: 2px; background: #E9EEF5; margin: 8px 0 9px; }
  .cat-chips { display: flex; flex-wrap: wrap; gap: 6px 14px; }
  .cat-chip { display: inline-flex; align-items: center; gap: 7px; font-size: 11px; }
  .cat-name { display: inline-flex; align-items: center; gap: 5px; font-weight: 600; color: #1F2937; }
  .dot { width: 7px; height: 7px; border-radius: 99px; display: inline-block; flex-shrink: 0; }

  .lower-grid {
    display: grid; grid-template-columns: 0.96fr 1.04fr; gap: 12px;
    margin-bottom: 10px; break-inside: avoid;
  }
  .lower-card {
    background: #F8FAFD; border: 1px solid #E5E9F2; border-radius: 11px; padding: 11px 14px;
    display: flex; flex-direction: column;
  }
  .ring-wrap { display: flex; justify-content: center; margin: 2px 0 6px; }
  .p-legend { display: flex; flex-direction: column; gap: 4px; margin-top: auto; }
  .p-row {
    display: grid; grid-template-columns: 88px 1fr auto; align-items: center; gap: 6px;
    font-size: 10.5px; padding: 2px 0; border-bottom: 1px dashed #EDF0F6;
  }
  .p-row:last-child { border-bottom: none; }
  .p-slot { display: inline-flex; align-items: center; gap: 5px; color: #475467; font-weight: 500; }
  .p-dom { font-weight: 600; color: #181E29; }
  .p-dur { text-align: right; }

  .apps-stack { display: flex; flex-direction: column; gap: 10px; margin-top: 4px; }
  .app-top { display: flex; justify-content: space-between; align-items: center; gap: 6px; margin-bottom: 4px; }
  .app-left { display: inline-flex; align-items: center; gap: 6px; min-width: 0; }
  .app-rank { width: 14px; font-size: 10.5px; font-weight: 600; }
  .app-name { font-size: 12px; color: #181E29; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; max-width: 150px; }
  .app-dur { font-size: 11.5px; font-weight: 600; color: #181E29; flex-shrink: 0; }
  .bar-track { height: 4.5px; border-radius: 99px; background: #E6EBF3; overflow: hidden; }
  .bar-fill { height: 100%; border-radius: 99px; }
  .pill {
    display: inline-flex; align-items: center; gap: 4px;
    background: #EEF2F8; border-radius: 99px; padding: 1px 7px; font-size: 9.5px; color: #344054;
    white-space: nowrap;
  }
  .sub-strip {
    display: flex; flex-wrap: wrap; align-items: center; gap: 6px;
    margin-top: auto; padding-top: 9px; border-top: 1px solid #E5E9F2; font-size: 10.5px;
  }

  .extra-band {
    display: flex; flex-wrap: wrap; gap: 6px;
    margin-bottom: 8px; padding: 8px 11px;
    background: #F6F8FB; border: 1px solid #E5E9F2; border-radius: 9px;
    break-inside: avoid;
  }
  .note-chip {
    font-size: 10.5px; color: #344054;
    background: #FFFFFF; border: 1px solid #E5E9F2; border-radius: 6px;
    padding: 2px 8px;
  }

  .foot {
    margin-top: 6px; padding-top: 8px; border-top: 1px solid #E5E9F2;
    display: flex; justify-content: space-between; font-size: 10px; color: #647084;
  }
</style>
</head>
<body>
<div class="sheet">
  <header class="masthead">
    <div>
      <div class="kicker">TIMEGRID · 使用总结</div>
      <h1>{{H(b.Title)}}</h1>
      <div class="sub-meta">{{H(b.PeriodStart)}} 至 {{H(b.PeriodEnd)}} · 已完成 {{b.CompletedDays}} 天{{todayTail}} {{deltaBadge}}</div>
    </div>
    <div class="meta-r">
      <div class="num">生成于 {{H(b.GeneratedAt)}}</div>
      <div class="privacy-stamp">仅记录进程 · 本地生成</div>
    </div>
  </header>

  <div class="kpi-grid">
    <div class="kpi-card">
      <div class="kpi-lbl">日均使用</div>
      <div class="kpi-val num">{{FmtShort(b.DailyAvgMinutes)}}</div>
      <div class="kpi-sub num">累计 {{FmtShort(b.TotalMinutes)}}</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">最长专注</div>
      <div class="kpi-val num">{{FmtShort(b.MaxFocusStreakMinutes)}}</div>
      <div class="kpi-sub">单次连续未打断</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">日均切窗</div>
      <div class="kpi-val num">{{b.AvgDailySwitches}} <span style="font-size:11px;font-weight:500">次</span></div>
      <div class="kpi-sub">180 秒有效切换</div>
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
      <div class="sec-head"><span>时段分布</span><span class="sec-sub">各时段最常进行</span></div>
      <div class="ring-wrap">{{periodRingSvg}}</div>
      <div class="p-legend">{{periodLegend}}</div>
    </div>

    <div class="lower-card">
      <div class="sec-head"><span>常用软件</span><span class="sec-sub">前 5 项</span></div>
      <div class="apps-stack">{{appRows}}</div>
      {{bgHtml}}
    </div>
  </div>

  {{extraStripHtml}}

  <footer class="foot">
    <span>TimeGrid · 本机离线生成 · 同目录含 brief.md 供 AI 复盘</span>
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

    private static string ArcStrokePath(double cx, double cy, double r, double startDeg, double endDeg)
    {
        double span = endDeg - startDeg;
        if (span <= 0.2) return "";
        if (span >= 359.5) span = 359.5;
        double eDeg = startDeg + span;
        int large = span > 180 ? 1 : 0;
        var (x1, y1) = Polar(cx, cy, r, startDeg);
        var (x2, y2) = Polar(cx, cy, r, eDeg);
        return string.Create(CultureInfo.InvariantCulture,
            $"M {x1:0.00} {y1:0.00} A {r:0.00} {r:0.00} 0 {large} 1 {x2:0.00} {y2:0.00}");
    }

    /// <summary>
    /// 绘制 24 小时双环时段分布图（外环按 5 个时段着色表示最常做的事，内环显示占全天比例）。
    /// </summary>
    private static string BuildPeriodRingSvg(AiBriefDto b)
    {
        const double cx = 110, cy = 110, rOuter = 78, rInner = 59;
        var pMap = b.FivePeriods.ToDictionary(p => p.Slot, StringComparer.OrdinalIgnoreCase);

        // 24 小时表盘角度：00:00 在正上方 0°，每小时 15°
        var arcs = new (string Slot, double StartDeg, double EndDeg)[]
        {
            ("early",      75, 135),  // 05–09
            ("morning",   135, 180),  // 09–12
            ("afternoon", 180, 270),  // 12–18
            ("evening",   270, 345),  // 18–23
            ("latenight", 345, 435),  // 23–05（跨过顶部 00:00）
        };

        double lifePct = Math.Min(100, (b.DailyAvgMinutes / 1440.0) * 100.0);
        string paceCol = lifePct >= 50 ? "#E5484D" : (lifePct >= 35 ? "#F59E0B" : "#16A34A");

        var sb = new StringBuilder("<svg viewBox=\"0 0 220 220\" style=\"width:170px;height:170px;display:block\">");

        // 外圈 72 格细腻表盘刻度
        for (int i = 0; i < 72; i++)
        {
            double deg = i * 5;
            bool isMajor = i % 18 == 0;
            bool isMid = i % 6 == 0 && !isMajor;
            var (x1, y1) = Polar(cx, cy, isMajor ? 90 : (isMid ? 92 : 94), deg);
            var (x2, y2) = Polar(cx, cy, 98, deg);
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"<line x1=\"{x1:0.0}\" y1=\"{y1:0.0}\" x2=\"{x2:0.0}\" y2=\"{y2:0.0}\" stroke=\"{(isMajor ? "#94A3B8" : "#CBD5E1")}\" stroke-width=\"{(isMajor ? 1.2 : 0.75):0.00}\"/>"));
        }

        // 4 个正点刻度标识（00 / 06 / 12 / 18）
        var cardinals = new (string Txt, double Deg)[] { ("00", 0), ("06", 90), ("12", 180), ("18", 270) };
        foreach (var (txt, deg) in cardinals)
        {
            var (tx, ty) = Polar(cx, cy, 105.5, deg);
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"<text x=\"{tx:0.0}\" y=\"{ty + 3:0.0}\" text-anchor=\"middle\" font-size=\"8.5\" font-weight=\"600\" fill=\"#647084\">{txt}</text>"));
        }

        // 中心静谧底盘 + 外环底轨
        sb.Append($"<circle cx=\"{cx}\" cy=\"{cy}\" r=\"46\" fill=\"#EEF2F8\" opacity=\"0.7\"/>");
        sb.Append($"<circle cx=\"{cx}\" cy=\"{cy}\" r=\"{rOuter}\" fill=\"none\" stroke=\"#E5E9F2\" stroke-width=\"8.5\"/>");

        // 外环：5 个时段最常进行的分类色弧 + 交界空心小圆点
        var nodes = new List<(double X, double Y, string Col)>();
        foreach (var (slot, sRaw, eRaw) in arcs)
        {
            pMap.TryGetValue(slot, out var pd);
            bool active = pd != null && pd.Minutes > 0;
            string col = active ? pd!.DominantColor : "#D8DFE9";
            double sDeg = sRaw + 2.4;
            double eDeg = eRaw - 2.4;
            string d = ArcStrokePath(cx, cy, rOuter, sDeg, eDeg);
            sb.Append($"<path d=\"{d}\" fill=\"none\" stroke=\"{H(col)}\" stroke-width=\"8.5\" stroke-linecap=\"round\" opacity=\"{(active ? "0.95" : "0.55")}\"/>");
            if (active)
            {
                var (nx, ny) = Polar(cx, cy, rOuter, sDeg);
                nodes.Add((nx, ny, col));
            }
        }
        foreach (var (nx, ny, col) in nodes)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"<circle cx=\"{nx:0.0}\" cy=\"{ny:0.0}\" r=\"3.2\" fill=\"#F8FAFD\" stroke=\"{H(col)}\" stroke-width=\"1.8\"/>"));
        }

        // 内环：日均使用占全天 24 小时比例
        sb.Append($"<circle cx=\"{cx}\" cy=\"{cy}\" r=\"{rInner}\" fill=\"none\" stroke=\"#E5E9F2\" stroke-width=\"6\"/>");
        if (lifePct > 0.2)
        {
            double innerDeg = Math.Max(1.0, (lifePct / 100.0) * 360.0);
            string id = ArcStrokePath(cx, cy, rInner, 0, innerDeg);
            sb.Append($"<path d=\"{id}\" fill=\"none\" stroke=\"{paceCol}\" stroke-width=\"6\" stroke-linecap=\"round\"/>");
            var (ex, ey) = Polar(cx, cy, rInner, innerDeg);
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"<circle cx=\"{ex:0.0}\" cy=\"{ey:0.0}\" r=\"3.0\" fill=\"#F8FAFD\" stroke=\"{paceCol}\" stroke-width=\"1.8\"/>"));
        }

        // 中心大字读数
        sb.Append($"<text x=\"{cx}\" y=\"{cy - 12}\" text-anchor=\"middle\" font-size=\"9.5\" fill=\"#647084\">占全天时间</text>");
        sb.Append($"<text x=\"{cx}\" y=\"{cy + 13}\" text-anchor=\"middle\" font-size=\"24\" font-weight=\"700\" fill=\"#181E29\">{Math.Round(lifePct)}<tspan font-size=\"12\" font-weight=\"500\" fill=\"#647084\" dx=\"1\">%</tspan></text>");
        sb.Append($"<text x=\"{cx}\" y=\"{cy + 27}\" text-anchor=\"middle\" font-size=\"9.5\" font-weight=\"600\" fill=\"{paceCol}\">日均 {FmtShort(b.DailyAvgMinutes)}</text>");

        sb.Append("</svg>");
        return sb.ToString();
    }

    private static string BuildPrintChartSvg(DashboardReportDto rep, List<TagDef> tags)
    {
        if (rep.Days.Count == 0) return "";
        if (rep.Days.Count == 1)
        {
            var d = rep.Days[0];
            int W = 720, svgH = 86, pL = 28, pR = 12, pT = 8, pB = 20;
            int cw = W - pL - pR, ch = svgH - pT - pB;
            double sw = cw / 24.0;
            double bw = Math.Max(10, sw * 0.62);
            var sb = new StringBuilder($"<svg viewBox=\"0 0 {W} {svgH}\" style=\"width:100%;height:auto;display:block\">");
            sb.Append($"<line x1=\"{pL}\" y1=\"{pT + ch}\" x2=\"{W - pR}\" y2=\"{pT + ch}\" stroke=\"#DDE3EE\"/>");
            for (int h = 0; h < 24; h++)
            {
                double cx = pL + sw * h + sw / 2, x = cx - bw / 2;
                sb.Append($"<rect x=\"{x:0.0}\" y=\"{pT}\" width=\"{bw:0.0}\" height=\"{ch}\" rx=\"3\" fill=\"#EEF2F8\"/>");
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
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{svgH - 4}\" text-anchor=\"middle\" font-size=\"9.5\" fill=\"#647084\">{h:D2}:00</text>");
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
                sb.Append($"<line x1=\"{pL}\" y1=\"{y:0.0}\" x2=\"{W - pR}\" y2=\"{y:0.0}\" stroke=\"#E4E9F2\" {dash}/>");
                sb.Append($"<text x=\"{pL - 6}\" y=\"{y + 3.5:0.0}\" text-anchor=\"end\" font-size=\"9.5\" fill=\"#647084\">{hr}h</text>");
            }
            for (int i = 0; i < rep.Days.Count; i++)
            {
                var d = rep.Days[i];
                double cx = pL + sw * i + sw / 2, x = cx - bw / 2;
                sb.Append($"<rect x=\"{x:0.0}\" y=\"{pT}\" width=\"{bw:0.0}\" height=\"{ch}\" rx=\"{(dense ? 2.5 : 4.5):0.0}\" fill=\"#EEF2F8\"/>");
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
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{ty:0.0}\" text-anchor=\"middle\" font-size=\"9\" font-weight=\"600\" fill=\"#344054\">{acc:0.1}h</text>");
                }
                if (!dense || i % 7 == 0)
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{svgH - 5}\" text-anchor=\"middle\" font-size=\"9.5\" fill=\"#647084\">{H(dense ? d.Label : d.Wd)}</text>");
            }
            sb.Append("</svg>");
            return sb.ToString();
        }
    }
}
