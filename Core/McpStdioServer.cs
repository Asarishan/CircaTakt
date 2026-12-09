using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CircaTakt.Core;

/// <summary>
/// 内置 stdio MCP Server（通过 CircaTakt.exe --mcp 启动）。
/// 绝不启动 GUI、不抢占单实例互斥锁、绝不暴露原始 JSONL 流水；
/// 对外提供 4 个只读节律查询工具 + 2 个软件分类整理工具（仅操作可逆的 config.json 分类规则），供外部伴随 Agent 直连。
/// </summary>
public sealed class McpStdioServer
{
    private const string ServerName = "circatakt";
    private const string ServerVersion = "0.4.0";
    private const string ProtocolVersion = "2024-11-05";

    private readonly ConfigStore _store;
    private readonly ReportEngine _engine;
    private readonly ReportArchiveService _archive;

    public McpStdioServer(ConfigStore store, ReportEngine engine, ReportArchiveService archive)
    {
        _store = store;
        _engine = engine;
        _archive = archive;
    }

    public void Run()
    {
        // 注意：WinExe 在重定向管道下没有控制台句柄，切勿调用 Console.InputEncoding / OutputEncoding，
        // 直接使用 OpenStandardInput/Output + UTF-8 无 BOM 包装即可原生兼容所有 MCP 客户端。
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        using var reader = new StreamReader(stdin, new UTF8Encoding(false));
        using var writer = new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;

            // 兼容 LSP 风格 Content-Length 帧头与标准换行分隔 JSON-RPC
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(line.Substring(15).Trim(), out int len) && len > 0)
                {
                    // 跳过空行
                    string? hdr;
                    while ((hdr = reader.ReadLine()) != null && hdr.Length > 0) { }
                    var buf = new char[len];
                    int read = 0;
                    while (read < len)
                    {
                        int n = reader.Read(buf, read, len - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    line = new string(buf, 0, read);
                }
            }

            string? response = HandleMessage(line);
            if (!string.IsNullOrEmpty(response))
            {
                writer.WriteLine(response);
            }
        }
    }

    private string? HandleMessage(string json)
    {
        JsonNode? idNode = null;
        try
        {
            var root = JsonNode.Parse(json)?.AsObject();
            if (root == null) return null;

            idNode = root["id"]?.DeepClone();
            var method = root["method"]?.GetValue<string>() ?? "";
            var paramsObj = root["params"] as JsonObject;

            // Notifications (no id) require no response
            if (idNode == null) return null;

            return method switch
            {
                "initialize" => Ok(idNode, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false }
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = ServerName,
                        ["version"] = ServerVersion
                    }
                }),
                "ping" => Ok(idNode, new JsonObject()),
                "tools/list" => Ok(idNode, new JsonObject { ["tools"] = BuildToolsList() }),
                "tools/call" => HandleToolCall(idNode, paramsObj),
                _ => Err(idNode, -32601, $"Method not found: {method}")
            };
        }
        catch (Exception ex)
        {
            return idNode != null ? Err(idNode, -32603, ex.Message) : null;
        }
    }

    private static JsonArray BuildToolsList() => new()
    {
        new JsonObject
        {
            ["name"] = "get_live_pulse",
            ["description"] = "Ultra-lightweight (<120 tokens) real-time desktop state pulse for companion agents and desktop pets: returns active/idle status, current app & category (zero window titles/paths), current continuous streak, today's total time, 15-minute switch density, and late-night flag.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject()
            }
        },
        new JsonObject
        {
            ["name"] = "get_rhythm_brief",
            ["description"] = "Get a pre-aggregated, zero-window-title personal time rhythm brief (500–900 tokens) with sleep drift, 5-period rhythm, debounced focus switches, max streak, top apps, companion sessions, notes, and goals gap.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Time range: 'today', '7d', 'month', or 'week:YYYY-Www' (e.g. 'week:2026-W49'). Default '7d'."
                    },
                    ["exclude_incomplete_today"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Exclude today's unfinished day from multi-day daily average calculation. Default true."
                    },
                    ["format"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("markdown", "json"),
                        ["description"] = "Output format: 'markdown' (recommended concise brief) or 'json'."
                    }
                }
            }
        },
        new JsonObject
        {
            ["name"] = "get_day_slices",
            ["description"] = "Get 5-minute contiguous category timeline slices and summary stats for a specific calendar date (YYYY-MM-DD). Zero window titles.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("date"),
                ["properties"] = new JsonObject
                {
                    ["date"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Date in YYYY-MM-DD format (e.g. '2026-12-08')."
                    },
                    ["format"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("concise", "detailed"),
                        ["description"] = "concise merges short gaps into readable text; detailed returns JSON slices."
                    }
                }
            }
        },
        new JsonObject
        {
            ["name"] = "get_app_breakdown",
            ["description"] = "Get pre-aggregated top application usage and companion background sessions for a time range, optionally filtered by category tag_id.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Time range: 'today', '7d', 'month', or 'week:YYYY-Www'. Default '7d'."
                    },
                    ["tag_id"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional category tag id to filter by (e.g. 'focus', 'play', 'work', 'chat')."
                    },
                    ["top_n"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "Number of top apps to return (1–20, default 8)."
                    }
                }
            }
        },
        new JsonObject
        {
            ["name"] = "get_rhythm_goals_gap",
            ["description"] = "Compare actual personal rhythm metrics against the user's configured silent rhythm goals (focus target, entertainment soft cap, target bedtime).",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Time range: 'today', '7d', 'month', or 'week:YYYY-Www'. Default '7d'."
                    }
                }
            }
        },
        new JsonObject
        {
            ["name"] = "list_app_classification",
            ["description"] = "List apps recorded by CircaTakt along with available category tags, existing path rules, and optional non-mandatory classification hints so a companion agent can help organize app categories.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["filter"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("untagged", "all", "manual", "ignored"),
                        ["description"] = "Which apps to list. Default 'untagged' (only unclassified non-browser apps)."
                    },
                    ["include_paths"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Include local executable paths (only set true when splitting same-name exe by install directory). Default false."
                    },
                    ["days"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "Lookback window in days (1–365, default 30)."
                    }
                }
            }
        },
        new JsonObject
        {
            ["name"] = "apply_app_classification",
            ["description"] = "Batch-update reversible app classification rules in config.json (manual_rules and optional path_rules). All historical reports recalculate automatically; raw activity logs are never modified. Confirm ambiguous apps with the user first.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["rules"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "List of { process, tag_id } mappings. tag_id accepts any configured tag id/name, '__auto__' (clear manual override), or '__ignore__'.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["required"] = new JsonArray("process", "tag_id"),
                            ["properties"] = new JsonObject
                            {
                                ["process"] = new JsonObject { ["type"] = "string" },
                                ["tag_id"] = new JsonObject { ["type"] = "string" }
                            }
                        }
                    },
                    ["path_rules"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Optional list of { process_contains, path_contains, tag_id, alias } for splitting same-name executables by directory.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["required"] = new JsonArray("process_contains", "tag_id"),
                            ["properties"] = new JsonObject
                            {
                                ["process_contains"] = new JsonObject { ["type"] = "string" },
                                ["path_contains"] = new JsonObject { ["type"] = "string" },
                                ["tag_id"] = new JsonObject { ["type"] = "string" },
                                ["alias"] = new JsonObject { ["type"] = "string" }
                            }
                        }
                    },
                    ["replace_existing"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "If true, clears existing manual_rules before applying. Default false (merges safely)."
                    }
                }
            }
        }
    };

    private string HandleToolCall(JsonNode idNode, JsonObject? paramsObj)
    {
        var toolName = paramsObj?["name"]?.GetValue<string>() ?? "";
        var args = paramsObj?["arguments"] as JsonObject ?? new JsonObject();

        string text;
        switch (toolName)
        {
            case "get_live_pulse":
            {
                text = JsonSerializer.Serialize(_archive.BuildLivePulse(), new JsonSerializerOptions { WriteIndented = true });
                break;
            }
            case "get_rhythm_brief":
            {
                var range = args["range"]?.GetValue<string>() ?? "7d";
                bool exToday = args["exclude_incomplete_today"]?.GetValue<bool>() ?? true;
                var fmt = args["format"]?.GetValue<string>() ?? "markdown";
                var brief = _archive.BuildAiBrief(range, exToday);
                text = string.Equals(fmt, "json", StringComparison.OrdinalIgnoreCase)
                    ? JsonSerializer.Serialize(brief, new JsonSerializerOptions { WriteIndented = true })
                    : brief.Markdown;
                break;
            }
            case "get_day_slices":
            {
                var date = args["date"]?.GetValue<string>() ?? DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
                var fmt = args["format"]?.GetValue<string>() ?? "concise";
                var day = _engine.BuildSingleDay(date);
                if (day == null)
                    return ToolResult(idNode, $"Invalid date format: {date}. Expected YYYY-MM-DD.", isError: true);

                var cfg = _store.Snapshot();
                var tm = cfg.Tags.ToDictionary(t => t.Id, t => t.Name, StringComparer.OrdinalIgnoreCase);
                if (string.Equals(fmt, "detailed", StringComparison.OrdinalIgnoreCase))
                {
                    text = JsonSerializer.Serialize(new
                    {
                        day = day.Day,
                        weekday = day.Wd,
                        total_minutes = Math.Round(day.Totals.Values.Sum(), 1),
                        switches = day.Switches,
                        max_streak_minutes = day.MaxStreakMinutes,
                        slices = day.Timeline.Select(s => new
                        {
                            start = $"{s.StartMin / 60:D2}:{s.StartMin % 60:D2}",
                            end = $"{Math.Min(1440, s.EndMin) / 60:D2}:{Math.Min(1440, s.EndMin) % 60:D2}",
                            tag_id = s.TagId,
                            tag_name = tm.GetValueOrDefault(s.TagId, "未分类")
                        })
                    }, new JsonSerializerOptions { WriteIndented = true });
                }
                else
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"# {day.Day} ({day.Wd}) 时间切片");
                    sb.AppendLine($"总计 {Math.Round(day.Totals.Values.Sum(), 1)}m · 最长专注 {day.MaxStreakMinutes}m · 有效切窗 {day.Switches} 次");
                    foreach (var s in day.Timeline)
                    {
                        string st = $"{s.StartMin / 60:D2}:{s.StartMin % 60:D2}";
                        string et = $"{Math.Min(1439, s.EndMin) / 60:D2}:{Math.Min(1439, s.EndMin) % 60:D2}";
                        sb.AppendLine($"- {st}–{et} [{tm.GetValueOrDefault(s.TagId, "未分类")}] ({s.EndMin - s.StartMin}m)");
                    }
                    text = sb.ToString();
                }
                break;
            }
            case "get_app_breakdown":
            {
                var range = args["range"]?.GetValue<string>() ?? "7d";
                var tagId = args["tag_id"]?.GetValue<string>();
                int topN = Math.Clamp(args["top_n"]?.GetValue<int>() ?? 8, 1, 20);
                var rep = _engine.BuildReport(range);
                var cfg = _store.Snapshot();
                var tm = cfg.Tags.ToDictionary(t => t.Id, t => t.Name, StringComparer.OrdinalIgnoreCase);

                var agg = new Dictionary<string, (double Min, string Tid)>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in rep.Days)
                {
                    foreach (var p in d.TopProcs)
                    {
                        if (!string.IsNullOrWhiteSpace(tagId) && !string.Equals(p.TagId, tagId, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (agg.TryGetValue(p.Name, out var cur))
                            agg[p.Name] = (cur.Min + p.Minutes, cur.Tid);
                        else
                            agg[p.Name] = (p.Minutes, p.TagId);
                    }
                }
                var top = agg.OrderByDescending(k => k.Value.Min).Take(topN).Select(k => new
                {
                    app = k.Key,
                    tag_id = k.Value.Tid,
                    tag_name = tm.GetValueOrDefault(k.Value.Tid, "未分类"),
                    minutes = Math.Round(k.Value.Min, 1)
                });
                var brief = _archive.BuildAiBrief(range, excludeIncompleteToday: true);
                text = JsonSerializer.Serialize(new
                {
                    range,
                    filter_tag = tagId ?? "all",
                    top_apps = top,
                    companion_sessions = brief.BgSessions
                }, new JsonSerializerOptions { WriteIndented = true });
                break;
            }
            case "get_rhythm_goals_gap":
            {
                var range = args["range"]?.GetValue<string>() ?? "7d";
                var brief = _archive.BuildAiBrief(range, excludeIncompleteToday: true);
                text = JsonSerializer.Serialize(new
                {
                    range,
                    completed_days = brief.CompletedDays,
                    daily_avg_minutes = brief.DailyAvgMinutes,
                    late_night_minutes = brief.LateNightMinutes,
                    late_night_days = brief.LateNightDays,
                    typical_window = $"{brief.TypicalStart} – {brief.TypicalEnd}",
                    goals = brief.Goals,
                    summary = brief.GoalsSummary,
                    notes = brief.Notes
                }, new JsonSerializerOptions { WriteIndented = true });
                break;
            }
            case "list_app_classification":
            {
                var filter = args["filter"]?.GetValue<string>() ?? "untagged";
                bool includePaths = args["include_paths"]?.GetValue<bool>() ?? false;
                int days = args["days"]?.GetValue<int>() ?? 30;
                var payload = _archive.BuildAgentClassificationPayload(filter, includePaths, days);
                text = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                break;
            }
            case "apply_app_classification":
            {
                using var doc = JsonDocument.Parse(args.ToJsonString());
                var result = _archive.ApplyAgentClassification(doc.RootElement);
                text = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
                break;
            }
            default:
                return ToolResult(idNode, $"Unknown tool: {toolName}", isError: true);
        }

        return ToolResult(idNode, text, isError: false);
    }

    private static string ToolResult(JsonNode idNode, string text, bool isError) => Ok(idNode, new JsonObject
    {
        ["content"] = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }
        },
        ["isError"] = isError
    });

    private static string Ok(JsonNode idNode, JsonObject result) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode.DeepClone(),
        ["result"] = result
    }.ToJsonString();

    private static string Err(JsonNode idNode, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    }.ToJsonString();
}
