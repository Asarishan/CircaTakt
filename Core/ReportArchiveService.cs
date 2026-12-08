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
        double rangeAllMin = Math.Round(rep.Days.Sum(d => d.Totals.Values.Sum()), 1);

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
        var startMins = new List<int>();
        var endMins = new List<int>();
        foreach (var d in statDays)
        {
            for (int h = 0; h < 5; h++)
            {
                if (d.Hourly.TryGetValue(h.ToString(), out var hMap))
                    lateNightMin += hMap.Values.Sum();
            }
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

        // Top 软件聚合
        var procAgg = new Dictionary<string, (double Min, string TagId, string Path)>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in statDays)
        {
            foreach (var p in d.TopProcs)
            {
                if (procAgg.TryGetValue(p.Name, out var cur))
                    procAgg[p.Name] = (cur.Min + p.Minutes, cur.TagId, string.IsNullOrEmpty(cur.Path) ? p.Path : cur.Path);
                else
                    procAgg[p.Name] = (p.Minutes, p.TagId, p.Path);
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
            TotalMinutes = rangeAllMin,
            DailyAvgMinutes = dailyAvgMin,
            PrevDailyAvgMinutes = prevAvgMin,
            AvgDeltaPct = deltaPct,
            TotalSwitches = totalSwitches,
            AvgDailySwitches = avgSwitches,
            MaxFocusStreakMinutes = maxStreak,
            LateNightMinutes = lateNightMin,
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
        sb.AppendLine($"# TimeGrid 个人时间节律简报 · {b.Title}");
        sb.AppendLine($"> 隐私声明：零窗口标题、零 URL、零截屏纯进程节律汇总 | 生成于 {b.GeneratedAt}");
        sb.AppendLine();
        sb.AppendLine("## 1. 核心节律指标");
        string deltaTxt = b.AvgDeltaPct.HasValue ? $"（较上周期 {(b.AvgDeltaPct.Value >= 0 ? "+" : "")}{b.AvgDeltaPct.Value:0.#}%）" : "";
        string todayNote = b.IncludesIncompleteToday ? $"；今日进行中已用 {FmtShort(b.TodayLiveMinutes)}（未计入日均）" : "";
        sb.AppendLine($"- **统计周期**：{b.PeriodStart} 至 {b.PeriodEnd}（有效已完成 {b.CompletedDays} 天{todayNote}）");
        sb.AppendLine($"- **日均使用**：{FmtShort(b.DailyAvgMinutes)}{deltaTxt} · 周期累计 {FmtShort(b.TotalMinutes)}");
        sb.AppendLine($"- **专注深度**：最长连续专注块 **{FmtShort(b.MaxFocusStreakMinutes)}** · 日均有效切窗（180s 防抖）**{b.AvgDailySwitches} 次**");
        sb.AppendLine($"- **作息边界**：典型活跃 {b.TypicalStart} – {b.TypicalEnd} · 00:00–05:00 深夜累计 **{FmtShort(b.LateNightMinutes)}**");
        sb.AppendLine();

        if (b.Categories.Count > 0)
        {
            sb.AppendLine("## 2. 分类构成");
            foreach (var c in b.Categories)
                sb.AppendLine($"- **{c.Name}**：占比 {c.SharePct:0.#}% · 日均 {FmtShort(c.DailyAvgMinutes)}（累计 {FmtShort(c.Minutes)}）");
            sb.AppendLine();
        }

        sb.AppendLine("## 3. 五时段节律热区");
        foreach (var p in b.FivePeriods)
            sb.AppendLine($"- {p.Label}：{FmtShort(p.Minutes)}（主导：{p.DominantTag}）");
        sb.AppendLine();

        if (b.TopApps.Count > 0)
        {
            sb.AppendLine("## 4. 高频软件与伴随会话");
            foreach (var a in b.TopApps.Take(6))
            {
                string tName = tagMap.TryGetValue(a.TagId, out var td) ? td.Name : "未分类";
                sb.AppendLine($"- {CleanExe(a.Name)} [{tName}]：{FmtShort(a.Minutes)}");
            }
            if (b.BgSessions.Count > 0)
            {
                var bgLine = string.Join("，", b.BgSessions.Select(x => $"{x.Name} {FmtShort(x.Minutes)}/{x.Sessions}次"));
                sb.AppendLine($"- 后台伴随会话：{bgLine}");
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

    // ==================== 面向人类阅读的高颜值编辑部风 PDF 打印排版 ====================

    public static string RenderEditorialPrintHtml(AiBriefDto b, DashboardReportDto rep, List<TagDef> tags)
    {
        var tagMap = tags.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var catSegs = new StringBuilder();
        foreach (var c in b.Categories)
            catSegs.Append($"<span style=\"width:{c.SharePct:0.0}%;background:{H(c.Color)}\"></span>");

        var catRows = new StringBuilder();
        foreach (var c in b.Categories)
        {
            catRows.Append($"""
            <div class="cat-item">
              <div class="cat-top">
                <span class="cat-name"><i class="dot" style="background:{H(c.Color)}"></i>{H(c.Name)}</span>
                <span class="num"><strong>{FmtShort(c.Minutes)}</strong> <span class="muted">({c.SharePct:0.#}% · 日均 {FmtShort(c.DailyAvgMinutes)})</span></span>
              </div>
              <div class="bar-track"><div class="bar-fill" style="width:{c.SharePct:0.0}%;background:{H(c.Color)}"></div></div>
            </div>
            """);
        }

        // 每日堆叠柱状 SVG（或单日 24 小时条带）
        string chartSvg = BuildPrintChartSvg(rep, tags);

        var periodCards = new StringBuilder();
        double maxPer = Math.Max(1, b.FivePeriods.Max(p => p.Minutes));
        foreach (var p in b.FivePeriods)
        {
            double w = Math.Round((p.Minutes / maxPer) * 100, 1);
            periodCards.Append($"""
            <div class="period-box">
              <div class="period-lbl">{H(p.Label)}</div>
              <div class="period-val num">{FmtShort(p.Minutes)}</div>
              <div class="period-dom"><i class="dot" style="background:{H(p.DominantColor)}"></i>{H(p.DominantTag)}</div>
              <div class="bar-track" style="margin-top:6px"><div class="bar-fill" style="width:{w:0.0}%;background:{H(p.DominantColor)}"></div></div>
            </div>
            """);
        }

        var appRows = new StringBuilder();
        double maxApp = Math.Max(1, b.TopApps.Count > 0 ? b.TopApps[0].Minutes : 1);
        int rank = 1;
        foreach (var a in b.TopApps.Take(8))
        {
            var td = tagMap.GetValueOrDefault(a.TagId);
            string col = td?.Color ?? "#8E8E93";
            string tName = td?.Name ?? "未分类";
            double pct = Math.Round((a.Minutes / maxApp) * 100, 1);
            appRows.Append($"""
            <tr>
              <td class="num muted" style="width:28px">{rank++}</td>
              <td><strong>{H(CleanExe(a.Name))}</strong></td>
              <td><span class="pill"><i class="dot" style="background:{H(col)}"></i>{H(tName)}</span></td>
              <td style="width:160px"><div class="bar-track"><div class="bar-fill" style="width:{pct:0.0}%;background:{H(col)}"></div></div></td>
              <td class="num" style="text-align:right;font-weight:600">{FmtShort(a.Minutes)}</td>
            </tr>
            """);
        }

        string bgHtml = "";
        if (b.BgSessions.Count > 0)
        {
            var pills = string.Join("", b.BgSessions.Select(x =>
                $"<span class=\"pill\"><i class=\"dot\" style=\"background:#30D158\"></i>{H(x.Name)} · {FmtShort(x.Minutes)} ({x.Sessions}次)</span>"));
            bgHtml = $"<div class=\"sub-strip\"><span class=\"muted\">后台伴随会话</span>{pills}</div>";
        }

        string notesGoalsHtml = "";
        if (b.Notes.Count > 0 || b.GoalsSummary.Count > 0)
        {
            var ng = new StringBuilder("<div class=\"section\"><div class=\"sec-title\">04 / 节律基线与个人备注</div><div class=\"two-col\">");
            ng.Append("<div class=\"panel-soft\"><div class=\"sub-head\">个人节律基线对照</div>");
            if (b.GoalsSummary.Count > 0)
            {
                ng.Append("<ul class=\"clean-list\">");
                foreach (var g in b.GoalsSummary) ng.Append($"<li>{H(g)}</li>");
                ng.Append("</ul>");
            }
            else ng.Append("<div class=\"muted\">尚未设定个人节律基线（可在报告堆中静默配置）</div>");
            ng.Append("</div><div class=\"panel-soft\"><div class=\"sub-head\">周期备注</div>");
            if (b.Notes.Count > 0)
            {
                ng.Append("<ul class=\"clean-list\">");
                foreach (var n in b.Notes) ng.Append($"<li><strong class=\"num\">{H(n.Day)}</strong> · {H(n.Text)}</li>");
                ng.Append("</ul>");
            }
            else ng.Append("<div class=\"muted\">本周期暂无手动备注</div>");
            ng.Append("</div></div></div>");
            notesGoalsHtml = ng.ToString();
        }

        string deltaBadge = b.AvgDeltaPct.HasValue
            ? $"<span class=\"delta {(b.AvgDeltaPct.Value >= 0 ? "up" : "down")}\">较上周期 {(b.AvgDeltaPct.Value >= 0 ? "+" : "")}{b.AvgDeltaPct.Value:0.#}%</span>"
            : "";

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="UTF-8" />
<title>{{H(b.Title)}} · TimeGrid</title>
<style>
  @page { size: A4; margin: 12mm; }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    background: #FFFFFF;
    color: #181E29;
    font-family: "Segoe UI Variable", "Segoe UI", "Microsoft YaHei UI", "PingFang SC", sans-serif;
    font-size: 12.5px;
    line-height: 1.55;
    -webkit-print-color-adjust: exact;
    print-color-adjust: exact;
  }
  .num { font-variant-numeric: tabular-nums; }
  .muted { color: #647084; }
  .sheet { max-width: 780px; margin: 0 auto; padding: 6px 4px; }
  .masthead {
    display: flex; justify-content: space-between; align-items: flex-end;
    padding-bottom: 14px; margin-bottom: 18px;
    border-bottom: 2px solid #181E29;
  }
  .kicker { font-size: 10px; font-weight: 700; letter-spacing: 0.14em; color: #0A84FF; text-transform: uppercase; }
  h1 { margin: 4px 0 2px; font-size: 24px; font-weight: 700; letter-spacing: -0.02em; }
  .meta-r { text-align: right; font-size: 11px; color: #647084; }
  .privacy-stamp {
    display: inline-block; margin-top: 4px;
    font-size: 10px; font-weight: 600; color: #0F5132;
    background: #E8F7EE; border: 1px solid #B7E4C7;
    border-radius: 99px; padding: 2px 9px;
  }
  .kpi-grid { display: grid; grid-template-columns: repeat(4, 1fr); gap: 10px; margin-bottom: 18px; }
  .kpi-card {
    background: #F6F8FB; border: 1px solid #E5E9F2; border-radius: 10px; padding: 12px 14px;
  }
  .kpi-lbl { font-size: 11px; color: #647084; }
  .kpi-val { font-size: 20px; font-weight: 700; margin-top: 3px; letter-spacing: -0.02em; }
  .kpi-sub { font-size: 10.5px; color: #647084; margin-top: 2px; }
  .delta { display: inline-block; font-size: 10px; font-weight: 600; padding: 1px 6px; border-radius: 99px; margin-left: 6px; }
  .delta.up { background: #EBF3FF; color: #0A84FF; }
  .delta.down { background: #E8F7EE; color: #198754; }
  .section { margin-bottom: 18px; break-inside: avoid; }
  .sec-title {
    font-size: 11.5px; font-weight: 700; letter-spacing: 0.06em; color: #475467;
    text-transform: uppercase; margin-bottom: 10px;
    display: flex; align-items: center; justify-content: space-between;
  }
  .panel { background: #F8FAFD; border: 1px solid #E5E9F2; border-radius: 12px; padding: 14px 16px; }
  .panel-soft { background: #F8FAFD; border: 1px solid #E5E9F2; border-radius: 10px; padding: 12px 14px; }
  .ribbon { height: 8px; border-radius: 99px; overflow: hidden; display: flex; gap: 2px; background: #E9EEF5; margin-bottom: 12px; }
  .cat-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 10px 18px; }
  .cat-top { display: flex; justify-content: space-between; font-size: 11.5px; margin-bottom: 4px; }
  .cat-name { display: inline-flex; align-items: center; gap: 6px; font-weight: 600; }
  .dot { width: 8px; height: 8px; border-radius: 99px; display: inline-block; flex-shrink: 0; }
  .bar-track { height: 5px; border-radius: 99px; background: #E6EBF3; overflow: hidden; }
  .bar-fill { height: 100%; border-radius: 99px; }
  .period-grid { display: grid; grid-template-columns: repeat(5, 1fr); gap: 8px; }
  .period-box { background: #F8FAFD; border: 1px solid #E5E9F2; border-radius: 10px; padding: 10px 11px; }
  .period-lbl { font-size: 10.5px; color: #647084; }
  .period-val { font-size: 15px; font-weight: 700; margin: 2px 0; }
  .period-dom { font-size: 10.5px; color: #344054; display: flex; align-items: center; gap: 5px; }
  table { width: 100%; border-collapse: collapse; }
  td { padding: 7px 6px; border-bottom: 1px solid #EDF0F6; font-size: 12px; }
  tr:last-child td { border-bottom: none; }
  .pill {
    display: inline-flex; align-items: center; gap: 5px;
    background: #EEF2F8; border-radius: 99px; padding: 2px 8px; font-size: 11px; color: #344054;
  }
  .sub-strip { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-top: 10px; padding-top: 10px; border-top: 1px solid #E5E9F2; font-size: 11px; }
  .two-col { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
  .sub-head { font-size: 11.5px; font-weight: 700; margin-bottom: 6px; color: #181E29; }
  .clean-list { margin: 0; padding-left: 16px; color: #344054; }
  .clean-list li { margin-bottom: 4px; }
  .foot {
    margin-top: 18px; padding-top: 10px; border-top: 1px solid #E5E9F2;
    display: flex; justify-content: space-between; font-size: 10.5px; color: #647084;
  }
</style>
</head>
<body>
<div class="sheet">
  <header class="masthead">
    <div>
      <div class="kicker">TIMEGRID · PERSONAL TELEMETRY DOSSIER</div>
      <h1>{{H(b.Title)}}</h1>
      <div class="muted">{{H(b.PeriodStart)}} 至 {{H(b.PeriodEnd)}} · 有效已完成 {{b.CompletedDays}} 天{{(b.IncludesIncompleteToday ? $"（今日实时 {FmtShort(b.TodayLiveMinutes)} 未计入日均）" : "")}} {{deltaBadge}}</div>
    </div>
    <div class="meta-r">
      <div class="num">生成于 {{H(b.GeneratedAt)}}</div>
      <div class="privacy-stamp">零窗口标题 · 纯本地遥测</div>
    </div>
  </header>

  <div class="kpi-grid">
    <div class="kpi-card">
      <div class="kpi-lbl">日均使用</div>
      <div class="kpi-val num">{{FmtShort(b.DailyAvgMinutes)}}</div>
      <div class="kpi-sub num">周期累计 {{FmtShort(b.TotalMinutes)}}</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">最长连续专注</div>
      <div class="kpi-val num">{{FmtShort(b.MaxFocusStreakMinutes)}}</div>
      <div class="kpi-sub">900s 离开打断口径</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">日均有效切窗</div>
      <div class="kpi-val num">{{b.AvgDailySwitches}} <span style="font-size:12px;font-weight:500">次</span></div>
      <div class="kpi-sub">180s 防抖确认</div>
    </div>
    <div class="kpi-card">
      <div class="kpi-lbl">作息与深夜漂移</div>
      <div class="kpi-val num" style="font-size:16px;margin-top:6px">{{H(b.TypicalStart)}} – {{H(b.TypicalEnd)}}</div>
      <div class="kpi-sub num">00–05 点累计 {{FmtShort(b.LateNightMinutes)}}</div>
    </div>
  </div>

  <div class="section">
    <div class="sec-title"><span>01 / 周期结构与分类构成</span><span class="muted" style="font-weight:400;letter-spacing:0">不含空闲挂机</span></div>
    <div class="panel">
      {{chartSvg}}
      <div class="ribbon" style="margin-top:12px">{{catSegs}}</div>
      <div class="cat-grid">{{catRows}}</div>
    </div>
  </div>

  <div class="section">
    <div class="sec-title"><span>02 / 五时段节律热区</span><span class="muted" style="font-weight:400;letter-spacing:0">各时段累计时长与主导状态</span></div>
    <div class="period-grid">{{periodCards}}</div>
  </div>

  <div class="section">
    <div class="sec-title"><span>03 / 常用软件排行</span><span class="muted" style="font-weight:400;letter-spacing:0">同目录已同步生成 brief.md 供 AI 直读</span></div>
    <div class="panel">
      <table><tbody>{{appRows}}</tbody></table>
      {{bgHtml}}
    </div>
  </div>

  {{notesGoalsHtml}}

  <footer class="foot">
    <span>TimeGrid v0.4.0 · 本报告由本机离线生成，伴随文件 brief.md 可直接用于 AI 复盘</span>
    <span class="num">{{H(b.PeriodStart)}} / {{H(b.PeriodEnd)}}</span>
  </footer>
</div>
</body>
</html>
""";
    }

    private static string BuildPrintChartSvg(DashboardReportDto rep, List<TagDef> tags)
    {
        if (rep.Days.Count == 0) return "";
        if (rep.Days.Count == 1)
        {
            // 单日：绘制 24 小时水平条带
            var d = rep.Days[0];
            int W = 720, svgH = 96, pL = 28, pR = 12, pT = 10, pB = 22;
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
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{svgH - 5}\" text-anchor=\"middle\" font-size=\"10\" fill=\"#647084\">{h:D2}:00</text>");
            }
            sb.Append("</svg>");
            return sb.ToString();
        }
        else
        {
            int W = 720, svgH = 152, pL = 32, pR = 10, pT = 16, pB = 24;
            int cw = W - pL - pR, ch = svgH - pT - pB;
            var totals = rep.Days.Select(d => d.Totals.Values.Sum() / 60.0).ToList();
            double rawMax = Math.Max(totals.DefaultIfEmpty(1).Max(), 1.0);
            int step = rawMax > 10 ? 4 : (rawMax > 4 ? 2 : 1);
            double maxH = Math.Max(step * 2, Math.Ceiling(rawMax / step) * step);
            double sw = cw / (double)rep.Days.Count;
            bool dense = rep.Days.Count > 10;
            double bw = dense ? Math.Max(7, sw * 0.56) : Math.Min(30, sw * 0.38);

            var sb = new StringBuilder($"<svg viewBox=\"0 0 {W} {svgH}\" style=\"width:100%;height:auto;display:block\">");
            for (int hr = 0; hr <= (int)maxH; hr += step)
            {
                double y = pT + ch - (hr / maxH) * ch;
                string dash = hr == 0 ? "" : "stroke-dasharray=\"2 4\"";
                sb.Append($"<line x1=\"{pL}\" y1=\"{y:0.0}\" x2=\"{W - pR}\" y2=\"{y:0.0}\" stroke=\"#E4E9F2\" {dash}/>");
                sb.Append($"<text x=\"{pL - 6}\" y=\"{y + 3.5:0.0}\" text-anchor=\"end\" font-size=\"10\" fill=\"#647084\">{hr}h</text>");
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
                    double ty = Math.Max(10, pT + ch - (acc / maxH) * ch - 4);
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{ty:0.0}\" text-anchor=\"middle\" font-size=\"9.5\" font-weight=\"600\" fill=\"#344054\">{acc:0.1}h</text>");
                }
                if (!dense || i % 7 == 0)
                    sb.Append($"<text x=\"{cx:0.0}\" y=\"{svgH - 6}\" text-anchor=\"middle\" font-size=\"10\" fill=\"#647084\">{H(dense ? d.Label : d.Wd)}</text>");
            }
            sb.Append("</svg>");
            return sb.ToString();
        }
    }
}
