using System.Text.Json.Serialization;

namespace CircaTakt.Models;

/// <summary>
/// 底层采集记录：只记录客观事实（进程、路径、并行上下文），不写死分类标签，
/// 从而支持用户随时修改标签并即时回溯重算历史图表。
/// </summary>
public sealed class FactEvent
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "focus_span";

    [JsonPropertyName("start")]
    public string Start { get; set; } = "";

    [JsonPropertyName("end")]
    public string End { get; set; } = "";

    [JsonPropertyName("duration_sec")]
    public int DurationSec { get; set; }

    [JsonPropertyName("process")]
    public string Process { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("parallel")]
    public List<string>? Parallel { get; set; }

    [JsonPropertyName("checkpoint")]
    public bool? Checkpoint { get; set; }
}

/// <summary>
/// 标签定义（支持内置 + 用户自定义）
/// </summary>
public sealed class TagDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("color")]
    public string Color { get; set; } = "#1A4FD6";

    /// <summary>
    /// 语义角色：focus | entertainment | communication | other
    /// 用于计算专注连续块及浏览器并行覆盖优先级。
    /// </summary>
    [JsonPropertyName("role")]
    public string Role { get; set; } = "other";

    [JsonPropertyName("builtin")]
    public bool Builtin { get; set; }
}

/// <summary>
/// 高级路径匹配规则（可选：同一 exe 按不同安装路径拆分不同标签）
/// </summary>
public sealed class PathRule
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("process_contains")]
    public string ProcessContains { get; set; } = "";

    [JsonPropertyName("path_contains")]
    public string PathContains { get; set; } = "";

    [JsonPropertyName("tag_id")]
    public string TagId { get; set; } = "";

    [JsonPropertyName("alias")]
    public string Alias { get; set; } = "";
}

/// <summary>
/// 可选：后台伴随程序开关监控规则（如 ChillWithYou 等不占前台的番茄钟/白噪音软件）
/// </summary>
public sealed class LifecycleWatchRule
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("process")]
    public string Process { get; set; } = "";

    [JsonPropertyName("alias")]
    public string Alias { get; set; } = "";
}

/// <summary>
/// 全局应用配置（保存在 data/config.json）
/// </summary>
public sealed class AppConfig
{
    [JsonPropertyName("poll_interval_seconds")]
    public int PollIntervalSeconds { get; set; } = 5;

    [JsonPropertyName("idle_threshold_seconds")]
    public int IdleThresholdSeconds { get; set; } = 300;

    [JsonPropertyName("use_builtin_presets")]
    public bool UseBuiltinPresets { get; set; } = true;

    [JsonPropertyName("browser_context_override")]
    public bool BrowserContextOverride { get; set; } = true;

    /// <summary>
    /// 并行冲突覆盖模式：browser（默认，覆盖浏览器与未标记） | global（全局严格按冲突优先级） | off（关闭）
    /// </summary>
    [JsonPropertyName("parallel_override_mode")]
    public string ParallelOverrideMode { get; set; } = "browser";

    [JsonPropertyName("auto_archive_weekly")]
    public bool AutoArchiveWeekly { get; set; } = true;

    [JsonPropertyName("auto_start")]
    public bool AutoStart { get; set; } = false;

    [JsonPropertyName("close_to_tray")]
    public bool CloseToTray { get; set; } = true;

    [JsonPropertyName("ambient_clock_bg")]
    public bool AmbientClockBg { get; set; } = true;

    [JsonPropertyName("enable_lifecycle_monitor")]
    public bool EnableLifecycleMonitor { get; set; } = false;

    /// <summary>
    /// 是否允许通过 MCP 写入软件分类规则（默认 false，即 MCP 默认只读；开启后仍需两步确认）。
    /// </summary>
    [JsonPropertyName("mcp_allow_write")]
    public bool McpAllowWrite { get; set; } = false;

    [JsonPropertyName("lifecycle_apps")]
    public List<LifecycleWatchRule> LifecycleApps { get; set; } = new();

    /// <summary>
    /// 可选：GitHub 仓库（如 owner/CircaTakt），仅在用户手动点击“检查更新”时查询 Releases。
    /// </summary>
    [JsonPropertyName("update_repo")]
    public string UpdateRepo { get; set; } = "";

    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "dark"; // dark | light

    [JsonPropertyName("ui_skin")]
    public string UiSkin { get; set; } = "classic"; // classic | endfield

    /// <summary>
    /// 可选：个人节律基线（静默提供给复盘报告与 MCP 对照计划与实际，不在主界面弹刺眼红字）
    /// </summary>
    [JsonPropertyName("rhythm_goals")]
    public RhythmGoals RhythmGoals { get; set; } = new();

    [JsonPropertyName("tags")]
    public List<TagDef> Tags { get; set; } = new();

    /// <summary>
    /// 用户手动指定的进程标签映射：exe名(小写) -> tag_id（若为 "__ignore__" 则统计忽略）
    /// </summary>
    [JsonPropertyName("manual_rules")]
    public Dictionary<string, string> ManualRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("path_rules")]
    public List<PathRule> PathRules { get; set; } = new();

    [JsonPropertyName("browser_processes")]
    public List<string> BrowserProcesses { get; set; } = new()
    {
        "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "arc.exe", "opera.exe"
    };

    [JsonPropertyName("system_ignore")]
    public List<string> SystemIgnore { get; set; } = new()
    {
        "explorer.exe", "ApplicationFrameHost.exe", "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe", "SearchHost.exe", "SearchApp.exe",
        "TextInputHost.exe", "LockApp.exe", "SystemSettings.exe", "Taskmgr.exe",
        "dwm.exe", "csrss.exe", "conhost.exe", "sihost.exe", "ctfmon.exe",
        "dllhost.exe", "RuntimeBroker.exe", "WidgetService.exe", "Widgets.exe",
        "CircaTakt.exe", "TimeGrid.exe"
    };
}

public sealed class ResolvedTag
{
    public string TagId { get; init; } = "untagged";
    public string Source { get; init; } = "untagged"; // manual | path_rule | preset | browser_ctx | untagged | ignore | system | idle
    public string DisplayName { get; init; } = "";
}

public sealed class ProcessInventoryItem
{
    [JsonPropertyName("process")]
    public string Process { get; set; } = "";

    [JsonPropertyName("sample_path")]
    public string SamplePath { get; set; } = "";

    [JsonPropertyName("total_minutes")]
    public double TotalMinutes { get; set; }

    [JsonPropertyName("effective_tag_id")]
    public string EffectiveTagId { get; set; } = "untagged";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "untagged"; // manual | preset | untagged | ignore

    [JsonPropertyName("manual_tag_id")]
    public string? ManualTagId { get; set; }

    [JsonPropertyName("preset_tag_id")]
    public string? PresetTagId { get; set; }

    [JsonPropertyName("is_browser")]
    public bool IsBrowser { get; set; }
}

public sealed class DayReportDto
{
    [JsonPropertyName("day")]
    public string Day { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("wd")]
    public string Wd { get; set; } = "";

    [JsonPropertyName("totals")]
    public Dictionary<string, double> Totals { get; set; } = new();

    [JsonPropertyName("idle_minutes")]
    public double IdleMinutes { get; set; }

    [JsonPropertyName("switches")]
    public int Switches { get; set; }

    [JsonPropertyName("block_switches")]
    public int BlockSwitches { get; set; }

    [JsonPropertyName("max_streak_minutes")]
    public double MaxStreakMinutes { get; set; }

    [JsonPropertyName("hourly")]
    public Dictionary<string, Dictionary<string, double>> Hourly { get; set; } = new();

    [JsonPropertyName("timeline")]
    public List<TimeSliceDto> Timeline { get; set; } = new();

    [JsonPropertyName("bg_sessions")]
    public List<BgSessionStatDto> BgSessions { get; set; } = new();

    [JsonPropertyName("top_procs")]
    public List<ProcStatDto> TopProcs { get; set; } = new();
}

public sealed class BgSessionStatDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("process")]
    public string Process { get; set; } = "";

    [JsonPropertyName("minutes")]
    public double Minutes { get; set; }

    [JsonPropertyName("sessions")]
    public int Sessions { get; set; }
}

public sealed class TimeSliceDto
{
    [JsonPropertyName("start_min")]
    public int StartMin { get; set; }

    [JsonPropertyName("end_min")]
    public int EndMin { get; set; }

    [JsonPropertyName("tag_id")]
    public string TagId { get; set; } = "untagged";
}

public sealed class ProcStatDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("minutes")]
    public double Minutes { get; set; }

    [JsonPropertyName("tag_id")]
    public string TagId { get; set; } = "untagged";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("tag_minutes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? TagMinutes { get; set; }

    [JsonPropertyName("browser_coactive_minutes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double BrowserCoactiveMinutes { get; set; }

    [JsonPropertyName("attribution")]
    public string Attribution { get; set; } = "direct";
}

public sealed class WeekOptionDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("archived")]
    public bool Archived { get; set; }
}

public sealed class DashboardReportDto
{
    [JsonPropertyName("range_label")]
    public string RangeLabel { get; set; } = "";

    [JsonPropertyName("range_subtitle")]
    public string RangeSubtitle { get; set; } = "";

    [JsonPropertyName("days")]
    public List<DayReportDto> Days { get; set; } = new();

    [JsonPropertyName("tag_totals")]
    public Dictionary<string, double> TagTotals { get; set; } = new();

    [JsonPropertyName("untagged_count")]
    public int UntaggedCount { get; set; }

    [JsonPropertyName("untagged_top")]
    public List<ProcessInventoryItem> UntaggedTop { get; set; } = new();

    [JsonPropertyName("available_weeks")]
    public List<string> AvailableWeeks { get; set; } = new();

    [JsonPropertyName("week_options")]
    public List<WeekOptionDto> WeekOptions { get; set; } = new();

    [JsonPropertyName("archived_weeks")]
    public List<string> ArchivedWeeks { get; set; } = new();

    [JsonPropertyName("completed_days_count")]
    public int CompletedDaysCount { get; set; }

    [JsonPropertyName("completed_tag_totals")]
    public Dictionary<string, double> CompletedTagTotals { get; set; } = new();

    [JsonPropertyName("includes_incomplete_today")]
    public bool IncludesIncompleteToday { get; set; }

    [JsonPropertyName("today_minutes")]
    public double TodayMinutes { get; set; }
}

public sealed class RhythmGoals
{
    [JsonPropertyName("daily_focus_hours")]
    public double DailyFocusHours { get; set; } = 0;

    [JsonPropertyName("daily_play_cap_hours")]
    public double DailyPlayCapHours { get; set; } = 0;

    [JsonPropertyName("target_bedtime_hour")]
    public int TargetBedtimeHour { get; set; } = -1; // -1 = unset, 22..26 (24=00:00, 25=01:00)
}

public sealed class DailyNoteItem
{
    [JsonPropertyName("day")]
    public string Day { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = "";
}

public sealed class PeriodRhythmDto
{
    [JsonPropertyName("slot")]
    public string Slot { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("minutes")]
    public double Minutes { get; set; }

    [JsonPropertyName("dominant_tag")]
    public string DominantTag { get; set; } = "";

    [JsonPropertyName("dominant_color")]
    public string DominantColor { get; set; } = "";

    [JsonPropertyName("dominant_minutes")]
    public double DominantMinutes { get; set; }

    [JsonPropertyName("dominant_block_pct")]
    public double DominantBlockPct { get; set; }
}

public sealed class CategoryBriefDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("color")]
    public string Color { get; set; } = "";

    [JsonPropertyName("role")]
    public string Role { get; set; } = "other";

    [JsonPropertyName("minutes")]
    public double Minutes { get; set; }

    [JsonPropertyName("daily_avg_minutes")]
    public double DailyAvgMinutes { get; set; }

    [JsonPropertyName("share_pct")]
    public double SharePct { get; set; }
}

public sealed class BriefAppDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("minutes")]
    public double Minutes { get; set; }

    /// <summary>
    /// 所属分类 tag_id；浏览器处于同屏动态归属时为 null（见 attribution = "browser_coactive"）。
    /// </summary>
    [JsonPropertyName("tag_id")]
    public string? TagId { get; set; }

    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = "未分类";

    /// <summary>
    /// 归属方式：direct（直接按规则归属） | browser_coactive（浏览器按同屏软件动态归属）
    /// </summary>
    [JsonPropertyName("attribution")]
    public string Attribution { get; set; } = "direct";
}

public sealed class AiBriefDto
{
    [JsonPropertyName("range")]
    public string Range { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("subtitle")]
    public string Subtitle { get; set; } = "";

    [JsonPropertyName("period_start")]
    public string PeriodStart { get; set; } = "";

    [JsonPropertyName("period_end")]
    public string PeriodEnd { get; set; } = "";

    [JsonPropertyName("generated_at")]
    public string GeneratedAt { get; set; } = "";

    [JsonPropertyName("completed_days")]
    public int CompletedDays { get; set; }

    [JsonPropertyName("stats_days")]
    public int StatsDays { get; set; }

    [JsonPropertyName("is_partial_day")]
    public bool IsPartialDay { get; set; }

    [JsonPropertyName("stats_include_today")]
    public bool StatsIncludeToday { get; set; }

    [JsonPropertyName("today_excluded_from_stats")]
    public bool TodayExcludedFromStats { get; set; }

    [JsonPropertyName("today_live_minutes")]
    public double TodayLiveMinutes { get; set; }

    [JsonPropertyName("total_minutes")]
    public double TotalMinutes { get; set; }

    [JsonPropertyName("daily_avg_minutes")]
    public double DailyAvgMinutes { get; set; }

    [JsonPropertyName("prev_daily_avg_minutes")]
    public double PrevDailyAvgMinutes { get; set; }

    [JsonPropertyName("avg_delta_pct")]
    public double? AvgDeltaPct { get; set; }

    [JsonPropertyName("total_switches")]
    public int TotalSwitches { get; set; }

    [JsonPropertyName("avg_daily_switches")]
    public double AvgDailySwitches { get; set; }

    [JsonPropertyName("avg_hourly_switches")]
    public double AvgHourlySwitches { get; set; }

    [JsonPropertyName("total_block_switches")]
    public int TotalBlockSwitches { get; set; }

    [JsonPropertyName("avg_daily_block_switches")]
    public double AvgDailyBlockSwitches { get; set; }

    [JsonPropertyName("max_focus_streak_minutes")]
    public double MaxFocusStreakMinutes { get; set; }

    [JsonPropertyName("late_night_minutes")]
    public double LateNightMinutes { get; set; }

    [JsonPropertyName("late_night_days")]
    public int LateNightDays { get; set; }

    [JsonPropertyName("typical_start")]
    public string TypicalStart { get; set; } = "";

    [JsonPropertyName("typical_end")]
    public string TypicalEnd { get; set; } = "";

    [JsonPropertyName("five_periods")]
    public List<PeriodRhythmDto> FivePeriods { get; set; } = new();

    [JsonPropertyName("categories")]
    public List<CategoryBriefDto> Categories { get; set; } = new();

    [JsonPropertyName("top_apps")]
    public List<BriefAppDto> TopApps { get; set; } = new();

    [JsonPropertyName("bg_sessions")]
    public List<BgSessionStatDto> BgSessions { get; set; } = new();

    [JsonPropertyName("notes")]
    public List<DailyNoteItem> Notes { get; set; } = new();

    [JsonPropertyName("goals")]
    public RhythmGoals Goals { get; set; } = new();

    [JsonPropertyName("goals_summary")]
    public List<string> GoalsSummary { get; set; } = new();

    [JsonPropertyName("markdown")]
    public string Markdown { get; set; } = "";
}

public sealed class ReportFolderItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("subtitle")]
    public string Subtitle { get; set; } = "";

    [JsonPropertyName("range")]
    public string Range { get; set; } = "";

    [JsonPropertyName("created_at")]
    public string CreatedAt { get; set; } = "";

    [JsonPropertyName("total_minutes")]
    public double TotalMinutes { get; set; }

    [JsonPropertyName("daily_avg_minutes")]
    public double DailyAvgMinutes { get; set; }

    [JsonPropertyName("completed_days")]
    public int CompletedDays { get; set; }

    [JsonPropertyName("has_pdf")]
    public bool HasPdf { get; set; }

    [JsonPropertyName("has_md")]
    public bool HasMd { get; set; }

    [JsonPropertyName("folder_path")]
    public string FolderPath { get; set; } = "";
}
