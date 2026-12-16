using CircaTakt.Models;

namespace CircaTakt.Core;

/// <summary>
/// 三层优先级动态归类引擎：
/// 1) 路径规则 (PathRules) -> 2) 用户手动指定 (ManualRules) -> 3) 可选常见软件预设 (BuiltinPresets) -> 4) 空白未标记 (untagged)
/// 同时支持可选的「浏览器并行上下文覆盖」（当并行存在娱乐/专注进程时自动归属对应角色）。
/// </summary>
public static class RuleEngine
{
    public const string IgnoreTagId = "__ignore__";
    public const string UntaggedId = "untagged";

    private static bool IsValidRuleTarget(string? tagId, AppConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(tagId)) return false;
        if (string.Equals(tagId, IgnoreTagId, StringComparison.OrdinalIgnoreCase)) return true;
        return cfg.Tags.Any(t => string.Equals(t.Id, tagId, StringComparison.OrdinalIgnoreCase));
    }

    public static ResolvedTag ResolveBase(string? process, string? path, AppConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(process))
            return new ResolvedTag { TagId = UntaggedId, Source = "untagged", DisplayName = "" };

        if (string.Equals(process, "IDLE", StringComparison.OrdinalIgnoreCase))
            return new ResolvedTag { TagId = "__idle__", Source = "idle", DisplayName = "IDLE" };

        if (string.Equals(process, "SYSTEM_OR_DESKTOP", StringComparison.OrdinalIgnoreCase))
            return new ResolvedTag { TagId = "__system__", Source = "system", DisplayName = "系统/桌面" };

        if (cfg.SystemIgnore.Any(s => string.Equals(s, process, StringComparison.OrdinalIgnoreCase)))
            return new ResolvedTag { TagId = IgnoreTagId, Source = "ignore", DisplayName = process };

        var procLower = process.ToLowerInvariant();
        var pathLower = (path ?? "").ToLowerInvariant();

        // 1) 高级路径规则（最高优先级，支持同一 exe 按路径分服/分场景）
        foreach (var pr in cfg.PathRules)
        {
            if (pr == null) continue;
            var pm = (pr.ProcessContains ?? "").Trim().ToLowerInvariant();
            var pathm = (pr.PathContains ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(pm)) continue;
            if (procLower.Contains(pm) && (string.IsNullOrEmpty(pathm) || pathLower.Contains(pathm)))
            {
                if (!IsValidRuleTarget(pr.TagId, cfg))
                    continue; // 已删除标签的残留路径规则不阻塞后续回退与未分类展示
                var tid = pr.TagId.Trim();
                bool isIgn = string.Equals(tid, IgnoreTagId, StringComparison.OrdinalIgnoreCase);
                return new ResolvedTag
                {
                    TagId = isIgn ? IgnoreTagId : tid,
                    Source = isIgn ? "ignore" : "path_rule",
                    DisplayName = string.IsNullOrWhiteSpace(pr.Alias) ? process : pr.Alias
                };
            }
        }

        // 2) 用户手动指定规则
        if (cfg.ManualRules.TryGetValue(procLower, out var manualTag) && IsValidRuleTarget(manualTag, cfg))
        {
            var tid = manualTag.Trim();
            bool isIgn = string.Equals(tid, IgnoreTagId, StringComparison.OrdinalIgnoreCase);
            return new ResolvedTag
            {
                TagId = isIgn ? IgnoreTagId : tid,
                Source = isIgn ? "ignore" : "manual",
                DisplayName = process
            };
        }

        // 3) 可选内置常见软件预设
        if (cfg.UseBuiltinPresets && ConfigStore.BuiltinPresets.TryGetValue(procLower, out var presetTag))
        {
            // 若用户删除了该预设指向的标签，则回退为 untagged
            if (cfg.Tags.Any(t => string.Equals(t.Id, presetTag, StringComparison.OrdinalIgnoreCase)))
            {
                return new ResolvedTag
                {
                    TagId = presetTag,
                    Source = "preset",
                    DisplayName = process
                };
            }
        }

        // 4) 空白未标记
        return new ResolvedTag
        {
            TagId = UntaggedId,
            Source = "untagged",
            DisplayName = process
        };
    }

    public static ResolvedTag ResolveFact(FactEvent ev, AppConfig cfg)
    {
        var baseRes = ResolveBase(ev.Process, ev.Path, cfg);
        if (baseRes.Source is "idle" or "system" or "ignore")
            return baseRes;

        var mode = string.IsNullOrWhiteSpace(cfg.ParallelOverrideMode)
            ? (cfg.BrowserContextOverride ? "browser" : "off")
            : cfg.ParallelOverrideMode.ToLowerInvariant();

        if (mode == "off" || ev.Parallel == null || ev.Parallel.Count == 0)
            return baseRes;

        bool isBrowser = cfg.BrowserProcesses.Any(b => string.Equals(b, ev.Process, StringComparison.OrdinalIgnoreCase));

        // browser 模式：仅对未手动锁定的浏览器或未标记进程做并行覆盖；
        // global 模式：对所有前台进程均按冲突优先级裁决。
        if (mode == "browser")
        {
            if (!isBrowser && baseRes.Source != "untagged")
                return baseRes;
            if (isBrowser && baseRes.Source is "manual" or "path_rule")
                return baseRes;
        }

        // 标签数组顺序即冲突优先级（索引越小优先级越高，untagged 固定最低）
        var priorityMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < cfg.Tags.Count; i++)
        {
            var id = cfg.Tags[i].Id;
            priorityMap[id] = string.Equals(id, UntaggedId, StringComparison.OrdinalIgnoreCase)
                ? int.MaxValue - 1
                : i;
        }

        int bestRank = priorityMap.TryGetValue(baseRes.TagId, out var br) ? br : int.MaxValue;
        string bestTagId = baseRes.TagId;
        bool overridden = false;

        foreach (var pEntry in ev.Parallel)
        {
            if (string.IsNullOrWhiteSpace(pEntry)) continue;
            var parts = pEntry.Split('|', 2);
            var pExe = parts[0];
            var pPath = parts.Length > 1 ? parts[1] : "";
            if (string.IsNullOrWhiteSpace(pExe)) continue;
            if (cfg.BrowserProcesses.Any(b => string.Equals(b, pExe, StringComparison.OrdinalIgnoreCase)))
                continue;

            var r = ResolveBase(pExe, pPath, cfg);
            if (r.Source is "idle" or "system" or "ignore" or "untagged")
                continue;

            if (priorityMap.TryGetValue(r.TagId, out var rank) && rank < bestRank)
            {
                bestRank = rank;
                bestTagId = r.TagId;
                overridden = true;
            }
        }

        if (overridden)
        {
            return new ResolvedTag
            {
                TagId = bestTagId,
                Source = mode == "global" ? "parallel_override" : "browser_ctx",
                DisplayName = baseRes.DisplayName
            };
        }

        return baseRes;
    }
}
