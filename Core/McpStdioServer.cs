using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CircaTakt.Core;

public enum McpWriteMode
{
    FollowConfig,
    ForceReadOnly,
    ForceAllowWrite
}

/// <summary>
/// 内置 stdio MCP Server（通过 CircaTakt.exe --mcp 启动）。
/// 绝不启动 GUI、不抢占单实例互斥锁、绝不暴露原始 JSONL 流水或本机绝对路径（除非显式请求分类目录拆分）；
/// 默认遵循 config.json 中的 mcp_allow_write（默认 false 即只读），写入需用户在设置中显式开启并走两步预览确认。
/// </summary>
public sealed class McpStdioServer
{
    private const string ServerName = "circatakt";
    private const string ServerVersion = "0.5.0";
    private const int MaxFrameBytes = 16 * 1024 * 1024;
    private const string ProtocolVersion = "2024-11-05";
    private const string ServerInstructions =
        "CircaTakt exposes pre-aggregated, zero-window-title desktop rhythm context (process names & durations only; no window titles, URLs, keystrokes, or screenshots). " +
        "By default, writes are disabled (read-only). Classification writes only touch reversible rules in config.json, require the user to enable 'mcp_allow_write' in Settings (or pass --mcp-allow-write), and enforce a two-step preview + confirm_token flow.";

    private static readonly JsonSerializerOptions McpJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class InvalidParamsException : Exception
    {
        public InvalidParamsException(string message) : base(message) { }
    }

    private static readonly Regex WeekRangeRegex = new(@"^week:\d{4}-W\d{2}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConfigStore _store;
    private readonly ReportEngine _engine;
    private readonly ReportArchiveService _archive;
    private readonly McpWriteMode _writeMode;

    public McpStdioServer(ConfigStore store, ReportEngine engine, ReportArchiveService archive, McpWriteMode writeMode = McpWriteMode.FollowConfig)
    {
        _store = store;
        _engine = engine;
        _archive = archive;
        _writeMode = writeMode;
    }

    private bool IsWriteEnabled() => _writeMode switch
    {
        McpWriteMode.ForceReadOnly => false,
        McpWriteMode.ForceAllowWrite => true,
        _ => _store.Snapshot().McpAllowWrite
    };

    public void Run()
    {
        // 注意：WinExe 在重定向管道下没有控制台句柄，切勿调用 Console.InputEncoding / OutputEncoding，
        // 直接使用 OpenStandardInput/Output + 原始字节流读取（兼容标准换行 JSON-RPC 与精确字节计数的 Content-Length 帧头，含中文无截断）。
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        using var writer = new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        try
        {
            while (true)
            {
                string? line = ReadLineUtf8(stdin);
                if (line == null) break;
                line = line.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    bool validLength = int.TryParse(line.Substring(15).Trim(), out int byteLen)
                        && byteLen > 0
                        && byteLen <= MaxFrameBytes;
                    string? hdr;
                    while ((hdr = ReadLineUtf8(stdin)) != null && hdr.Trim().Length > 0) { }
                    if (!validLength)
                    {
                        writer.WriteLine(Err(null, -32600, "Invalid Content-Length header."));
                        continue;
                    }
                    var buf = new byte[byteLen];
                    int read = 0;
                    while (read < byteLen)
                    {
                        int n = stdin.Read(buf, read, byteLen - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read != byteLen) break;
                    line = Encoding.UTF8.GetString(buf, 0, read);
                }

                string? response = HandleMessage(line);
                if (!string.IsNullOrEmpty(response))
                    writer.WriteLine(response);
            }
        }
        catch (IOException) { }
        catch (OutOfMemoryException) { }
    }

    private static string? ReadLineUtf8(Stream stream)
    {
        var bytes = new List<byte>(128);
        int b;
        while ((b = stream.ReadByte()) != -1)
        {
            if (b == '\n') break;
            if (b != '\r') bytes.Add((byte)b);
        }
        if (b == -1 && bytes.Count == 0) return null;
        return Encoding.UTF8.GetString(bytes.ToArray());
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
                    },
                    ["instructions"] = ServerInstructions
                }),
                "ping" => Ok(idNode, new JsonObject()),
                "tools/list" => Ok(idNode, new JsonObject { ["tools"] = BuildToolsList() }),
                "tools/call" => HandleToolCall(idNode, paramsObj),
                _ => Err(idNode, -32601, $"Method not found: {method}")
            };
        }
        catch (InvalidParamsException ex)
        {
            return idNode != null ? Err(idNode, -32602, ex.Message) : null;
        }
        catch (Exception)
        {
            // 统一脱敏，避免将底层 .NET 异常信息或本机文件路径暴露给外部 MCP 客户端
            return idNode != null ? Err(idNode, -32603, "Internal server error.") : null;
        }
    }

    private static JsonObject ReadOnlyAnnotations() => new()
    {
        ["readOnlyHint"] = true,
        ["destructiveHint"] = false,
        ["idempotentHint"] = true,
        ["openWorldHint"] = false
    };

    private static JsonObject WriteRuleAnnotations() => new()
    {
        ["readOnlyHint"] = false,
        ["destructiveHint"] = true,
        ["idempotentHint"] = false,
        ["openWorldHint"] = false
    };

    private JsonArray BuildToolsList()
    {
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "get_live_pulse",
                ["description"] = "Ultra-lightweight (~120-200 tokens, ~280 chars) real-time desktop state pulse for companion agents and desktop pets: returns active/idle/stale status, current app & category (zero window titles/paths), current continuous streak, today's total time, 15-minute switch density, and late-night flag.",
                ["annotations"] = ReadOnlyAnnotations(),
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject()
                }
            },
            new JsonObject
            {
                ["name"] = "get_rhythm_brief",
                ["description"] = "Get a pre-aggregated, zero-window-title, zero-path personal time rhythm brief (~500-900 tokens in markdown) with active window, 5-period rhythm, real app switches & 5-min block switches, max streak, top apps, companion sessions, notes, and goals gap.",
                ["annotations"] = ReadOnlyAnnotations(),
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
                            ["description"] = "Output format: 'markdown' (recommended concise brief) or 'json' (omits markdown field by default to save tokens)."
                        },
                        ["include_markdown"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["description"] = "Only for format='json': include the embedded markdown string. Default false."
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "get_day_slices",
                ["description"] = "Get 5-minute contiguous category timeline slices and summary stats for a calendar date (YYYY-MM-DD, defaults to today). Zero window titles. Prefer 'concise' or get_rhythm_brief to minimize token usage ('detailed' returns full JSON slices).",
                ["annotations"] = ReadOnlyAnnotations(),
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["date"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Optional date in YYYY-MM-DD format (e.g. '2026-12-08'). Defaults to today."
                        },
                        ["format"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("concise", "detailed"),
                            ["description"] = "concise (default, token-efficient readable list) or detailed (full JSON slices)."
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "get_app_breakdown",
                ["description"] = "Get pre-aggregated top application usage (aligned with get_rhythm_brief totals, zero local paths) and companion background sessions for a time range, optionally filtered by category tag_id.",
                ["annotations"] = ReadOnlyAnnotations(),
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
                            ["description"] = "Optional category tag id to filter by (e.g. 'focus', 'play', 'work', 'chat', 'untagged', or 'browser_coactive')."
                        },
                        ["top_n"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "Number of top apps to return (1-20, default 8)."
                        },
                        ["exclude_incomplete_today"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["description"] = "Exclude today's unfinished day in multi-day ranges to match get_rhythm_brief. Default true."
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "get_rhythm_goals_gap",
                ["description"] = "Compare actual personal rhythm metrics against the user's configured silent rhythm goals (focus target, entertainment soft cap, target bedtime).",
                ["annotations"] = ReadOnlyAnnotations(),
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
                ["annotations"] = ReadOnlyAnnotations(),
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
                            ["description"] = "Lookback window in days (1-365, default 30)."
                        },
                        ["include_prompt"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["description"] = "Include the copy-paste human prompt template. Default false to save tokens in MCP calls."
                        }
                    }
                }
            }
        };

        if (_writeMode != McpWriteMode.ForceReadOnly)
        {
            tools.Add(new JsonObject
            {
                ["name"] = "apply_app_classification",
                ["description"] = "Two-step preview & confirm batch update of reversible app classification rules in config.json (disabled by default until the user enables 'mcp_allow_write' in Settings or launches with --mcp-allow-write). First call without confirm_token returns a diff + confirm_token without writing; present the diff to the user and call again with confirm_token to apply.",
                ["annotations"] = WriteRuleAnnotations(),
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
                        },
                        ["confirm_token"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "8-char token returned by the preview call. Omit on first call to preview diff; provide exact token after user confirmation to write config.json."
                        }
                    }
                }
            });
        }

        return tools;
    }

    private static string ValidateRange(string rawRange)
    {
        var r = (rawRange ?? "7d").Trim();
        if (r.Equals("today", StringComparison.OrdinalIgnoreCase)
            || r.Equals("7d", StringComparison.OrdinalIgnoreCase)
            || r.Equals("month", StringComparison.OrdinalIgnoreCase)
            || WeekRangeRegex.IsMatch(r))
            return r;

        throw new InvalidParamsException($"Invalid parameter 'range': '{rawRange}'. Expected 'today', '7d', 'month', or 'week:YYYY-Www'.");
    }

    private static string? GetOptString(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val && val.TryGetValue<string>(out var s)) return s;
        throw new InvalidParamsException($"Invalid parameter '{key}': expected string.");
    }

    private static bool GetOptBool(JsonObject args, string key, bool defaultValue)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null) return defaultValue;
        if (node is JsonValue val && val.TryGetValue<bool>(out var b)) return b;
        throw new InvalidParamsException($"Invalid parameter '{key}': expected boolean.");
    }

    private static int GetOptInt(JsonObject args, string key, int defaultValue)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null) return defaultValue;
        if (node is JsonValue val && val.TryGetValue<int>(out var i)) return i;
        throw new InvalidParamsException($"Invalid parameter '{key}': expected integer.");
    }

    private string HandleToolCall(JsonNode idNode, JsonObject? paramsObj)
    {
        if (paramsObj == null)
            throw new InvalidParamsException("Missing params object for tools/call.");

        var toolName = GetOptString(paramsObj, "name") ?? "";
        JsonObject args;
        if (!paramsObj.TryGetPropertyValue("arguments", out var argsNode) || argsNode == null)
            args = new JsonObject();
        else if (argsNode is JsonObject ao)
            args = ao;
        else
            throw new InvalidParamsException("Invalid parameter 'arguments': expected object.");

        string text;
        switch (toolName)
        {
            case "get_live_pulse":
            {
                text = JsonSerializer.Serialize(_archive.BuildLivePulse(), McpJson);
                break;
            }
            case "get_rhythm_brief":
            {
                var range = ValidateRange(GetOptString(args, "range") ?? "7d");
                bool exToday = GetOptBool(args, "exclude_incomplete_today", true);
                var fmt = GetOptString(args, "format") ?? "markdown";
                bool includeMd = GetOptBool(args, "include_markdown", false);
                if (!fmt.Equals("markdown", StringComparison.OrdinalIgnoreCase)
                    && !fmt.Equals("json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidParamsException($"Invalid parameter 'format': '{fmt}'. Expected 'markdown' or 'json'.");

                var brief = _archive.BuildAiBrief(range, exToday, includeReviewPrompt: false);
                if (string.Equals(fmt, "json", StringComparison.OrdinalIgnoreCase))
                {
                    var node = JsonSerializer.SerializeToNode(brief, McpJson)?.AsObject() ?? new JsonObject();
                    if (!includeMd) node.Remove("markdown");
                    text = node.ToJsonString(McpJson);
                }
                else
                {
                    text = brief.Markdown;
                }
                break;
            }
            case "get_day_slices":
            {
                var date = GetOptString(args, "date") ?? DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
                var fmt = GetOptString(args, "format") ?? "concise";
                if (!fmt.Equals("concise", StringComparison.OrdinalIgnoreCase)
                    && !fmt.Equals("detailed", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidParamsException($"Invalid parameter 'format': '{fmt}'. Expected 'concise' or 'detailed'.");

                var day = _engine.BuildSingleDay(date);
                if (day == null)
                    return ToolResult(idNode, $"Invalid date format: {date}. Expected YYYY-MM-DD.", isError: true);

                var cfg = _store.Snapshot();
                var tm = cfg.Tags.ToDictionary(t => t.Id, t => t.Name, StringComparer.OrdinalIgnoreCase);
                double dayTotalMin = Math.Round(day.Totals.Values.Sum(), 1);
                double dayHourlySw = dayTotalMin >= 5 ? Math.Round(day.Switches / (dayTotalMin / 60.0), 1) : 0;
                if (string.Equals(fmt, "detailed", StringComparison.OrdinalIgnoreCase))
                {
                    text = JsonSerializer.Serialize(new
                    {
                        day = day.Day,
                        weekday = day.Wd,
                        total_minutes = dayTotalMin,
                        switches = day.Switches,
                        hourly_switches = dayHourlySw,
                        block_switches = day.BlockSwitches,
                        max_streak_minutes = day.MaxStreakMinutes,
                        slices = day.Timeline.Select(s => new
                        {
                            start = $"{s.StartMin / 60:D2}:{s.StartMin % 60:D2}",
                            end = $"{Math.Min(1440, s.EndMin) / 60:D2}:{Math.Min(1440, s.EndMin) % 60:D2}",
                            tag_id = s.TagId,
                            tag_name = tm.GetValueOrDefault(s.TagId, "未分类")
                        })
                    }, McpJson);
                }
                else
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"# {day.Day} ({day.Wd}) 时间切片");
                    sb.AppendLine($"总计 {dayTotalMin}m · 最长专注 {day.MaxStreakMinutes}m · 切窗 {day.Switches} 次（约 {dayHourlySw} 次/时 · 场景切换 {day.BlockSwitches} 次）");
                    foreach (var s in day.Timeline)
                    {
                        string st = $"{s.StartMin / 60:D2}:{s.StartMin % 60:D2}";
                        int em = Math.Min(1440, s.EndMin);
                        string et = $"{em / 60:D2}:{em % 60:D2}";
                        sb.AppendLine($"- {st}–{et} [{tm.GetValueOrDefault(s.TagId, "未分类")}] ({s.EndMin - s.StartMin}m)");
                    }
                    text = sb.ToString();
                }
                break;
            }
            case "get_app_breakdown":
            {
                var range = ValidateRange(GetOptString(args, "range") ?? "7d");
                var tagId = GetOptString(args, "tag_id")?.Trim();
                int topN = Math.Clamp(GetOptInt(args, "top_n", 8), 1, 20);
                bool exToday = GetOptBool(args, "exclude_incomplete_today", true);

                if (!string.IsNullOrEmpty(tagId))
                {
                    var cfg = _store.Snapshot();
                    bool known = cfg.Tags.Any(t => string.Equals(t.Id, tagId, StringComparison.OrdinalIgnoreCase))
                        || tagId.Equals("untagged", StringComparison.OrdinalIgnoreCase)
                        || tagId.Equals("browser_coactive", StringComparison.OrdinalIgnoreCase)
                        || tagId.Equals("__browser__", StringComparison.OrdinalIgnoreCase);
                    if (!known)
                    {
                        var validIds = string.Join(", ", cfg.Tags.Select(t => t.Id).Append("browser_coactive"));
                        return ToolResult(idNode, $"Unknown tag_id: '{tagId}'. Valid values: {validIds}.", isError: true);
                    }
                }

                var payload = _archive.BuildAppBreakdown(range, tagId, topN, exToday);
                text = JsonSerializer.Serialize(payload, McpJson);
                break;
            }
            case "get_rhythm_goals_gap":
            {
                var range = ValidateRange(GetOptString(args, "range") ?? "7d");
                var brief = _archive.BuildAiBrief(range, excludeIncompleteToday: true);
                var g = brief.Goals;
                bool configured = g.DailyFocusHours > 0 || g.DailyPlayCapHours > 0 || g.TargetBedtimeHour >= 21;
                text = JsonSerializer.Serialize(new
                {
                    range,
                    configured,
                    stats_days = brief.StatsDays,
                    completed_days = brief.CompletedDays,
                    is_partial_day = brief.IsPartialDay,
                    daily_avg_minutes = brief.DailyAvgMinutes,
                    late_night_minutes = brief.LateNightMinutes,
                    late_night_days = brief.LateNightDays,
                    typical_window = $"{brief.TypicalStart} – {brief.TypicalEnd}",
                    goals = new
                    {
                        daily_focus_hours = g.DailyFocusHours > 0 ? (double?)g.DailyFocusHours : null,
                        daily_play_cap_hours = g.DailyPlayCapHours > 0 ? (double?)g.DailyPlayCapHours : null,
                        target_bedtime_hour = g.TargetBedtimeHour >= 21 ? (int?)g.TargetBedtimeHour : null
                    },
                    summary = brief.GoalsSummary,
                    notes = brief.Notes
                }, McpJson);
                break;
            }
            case "list_app_classification":
            {
                var filter = (GetOptString(args, "filter") ?? "untagged").Trim().ToLowerInvariant();
                if (filter is not ("untagged" or "all" or "manual" or "ignored"))
                    throw new InvalidParamsException($"Invalid parameter 'filter': '{filter}'. Expected one of: untagged, all, manual, ignored.");

                bool includePaths = GetOptBool(args, "include_paths", false);
                int days = GetOptInt(args, "days", 30);
                bool includePrompt = GetOptBool(args, "include_prompt", false);
                var payload = _archive.BuildAgentClassificationPayload(filter, includePaths, days, includePrompt);
                text = JsonSerializer.Serialize(payload, McpJson);
                break;
            }
            case "apply_app_classification":
            {
                if (!IsWriteEnabled())
                {
                    string msg = _writeMode == McpWriteMode.ForceReadOnly
                        ? "This MCP server is locked in read-only mode (--mcp-readonly); classification writes are disabled."
                        : "Classification writes are disabled by default (read-only mode). Ask the user to turn on '允许 MCP 修改软件分类规则' in CircaTakt Settings (or launch with --mcp-allow-write), then retry.";
                    return ToolResult(idNode, msg, isError: true);
                }

                if (args.TryGetPropertyValue("rules", out var rulesNode) && rulesNode != null && rulesNode is not JsonArray)
                    throw new InvalidParamsException("Invalid parameter 'rules': expected array.");
                if (args.TryGetPropertyValue("path_rules", out var prNode) && prNode != null && prNode is not JsonArray)
                    throw new InvalidParamsException("Invalid parameter 'path_rules': expected array.");
                _ = GetOptBool(args, "replace_existing", false);
                var confirmToken = GetOptString(args, "confirm_token");

                using var doc = JsonDocument.Parse(args.ToJsonString(McpJson));
                var result = _archive.ApplyAgentClassification(doc.RootElement, requireConfirm: true, confirmToken: confirmToken);
                text = JsonSerializer.Serialize(result, McpJson);
                using var resDoc = JsonDocument.Parse(text);
                if (resDoc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                    return ToolResult(idNode, text, isError: true);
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
    }.ToJsonString(McpJson);

    private static string Err(JsonNode? idNode, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    }.ToJsonString(McpJson);
}
