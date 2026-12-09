<p align="left">
  <img src="Assets/timegrid-icon.svg" width="56" height="56" alt="TimeGrid Icon" />
</p>

# TimeGrid

> **Windows 零内容隐私个人时间遥测与 AI 节律底座**  
> Zero-Title Personal Telemetry & AI Rhythm Base for Windows

TimeGrid 是一款面向**个人理智复盘**的纯本地桌面时间分析工具。从操作系统 API 调用层彻底拒绝采集窗口标题、URL、截屏与按键——因此你的周期复盘简报**无需任何事后脱敏**，即可安全、直接地交由 Claude / Gemini / Cursor / Claude Code 等 AI 助手进行深度作息与专注诊断。

> 明确边界：TimeGrid 仅用于个人自我复盘，**绝不做员工考勤监控、隐蔽进程或后台静默联网**。

---

## 核心特性

### 1. 源头零内容隐私（可 10 分钟审计的采集层）
`Core/Win32Interop.cs` 仅调用以下 6 项只读 Win32 / .NET 接口，**自始至终未引入 `GetWindowText`、键盘钩子或任何屏幕截图 API**：
- `GetForegroundWindow` / `EnumWindows` / `GetWindowTextLength`（仅用长度过滤无标题幽灵窗体，不读字符）
- `QueryFullProcessImageName`（仅记录进程名与可执行路径）
- `GetLastInputInfo`（空闲挂机判定）
- `Process.GetProcesses`（可选的后台伴随软件会话开关监控，默认关闭）

### 2. 并行可见窗口上下文裁决 & 事件溯源重算
- 无需安装脆弱的浏览器插件：当你在编辑器写代码的同时开浏览器查文档，系统自动结合同屏可见窗口与冲突优先级动态裁决归属；
- 底层只追加不可变 `logs/activity_YYYY-MM-DD.jsonl`（跨午夜 `00:00` 自动切分），支持按安装路径拆分同名程序，任何分类或规则调整瞬间回溯重算全周期图表；
- 多日统计（`近 7 天` / `近一个月`）自动区分「已完成自然日日均」与「今日实时进度」，避免凌晨开机拉低均值。

### 3. 冷静克制的原生 Win11 桌面体验
- **极致轻量化**：`.NET 8` + 原生无边框 Win11 圆角窗体 + 内嵌单文件 WebView2（无外部 CDN），关闭窗口收进托盘时主动销毁 WebView2 渲染进程；
- **今日表盘 & 单日聚焦滑窗**：纯平哑光倾斜 24 小时表盘（实时交互模拟光照 + 00:00 顺时针染色扫过 + 40/60 指针半盘特写），多日视图点击任意一天支持单柱/单行聚焦与弹性滑出时钟详情窗；
- **统一磨砂粒子与空间转场**：今日页为随秒呼吸的磨砂三针粒子时钟，其余页面平滑散开为满屏磨砂微粒流光（支持轻柔鼠标推开与阻尼归位），全站高通透轻磨砂玻璃卡片。

### 4. 「报告堆」双格式交付（人类看 PDF，AI 读 Markdown / MCP）
点击「使用时间」右上角 **「总结」**，自动在 `data/reports/<folder>/` 生成独立报告文件夹：
- **`report.pdf`**：通过内置 WebView2 离屏矢量排版生成编辑部风格 PDF，在 **「报告堆」** 标签页中点击卡片直接左侧聚焦 + 右侧纯净 PDF 阅览（配顶部月历胶囊日期筛选器）；
- **`brief.md` & `meta.json`**：同目录同步产出 `500–900 Tokens` 高压缩零标题 AI 简报（含熬夜漂移、五时段热区、180s 防抖有效切窗、最长连续专注块、环比变化、个人一句话备注与静默节律基线对照），并自动刷新 `data/reports/latest.md` 供本地脚本直读。

---

## 3 行配置直连 AI Agent（内置只读 `stdio` MCP）

单文件 `TimeGrid.exe` 直接内置只读 MCP 服务端（免编译、不启界面、不抢托盘单实例锁、绝不暴露原始 JSONL 流水），将以下配置添加到 **Claude Code / Cursor / Claude Desktop / Antigravity** 即可：

```json
{
  "mcpServers": {
    "timegrid": {
      "command": "C:\\Path\\To\\TimeGrid.exe",
      "args": ["--mcp"]
    }
  }
}
```

内置 6 个预聚合工具（绝不暴露原始日志与窗口标题）：
- `get_rhythm_brief(range, exclude_incomplete_today?, format?)` — 获取高压缩零标题周期简报
- `get_day_slices(date, format?)` — 获取指定日期 5 分钟级分类时间切片
- `get_app_breakdown(range, tag_id?, top_n?)` — 获取高频软件排行与后台伴随会话
- `get_rhythm_goals_gap(range)` — 对照静默个人目标与每日备注
- `list_app_classification(filter?, include_paths?, days?)` — 读取软件分类状态与非强制参考提示，方便伴随 Agent 协助整理分类
- `apply_app_classification(rules, path_rules?, replace_existing?)` — 批量写入可逆的 `config.json` 分类/路径规则（历史图表实时自动重算，绝不修改原始日志）

---

## 本地构建

环境要求：Windows 10/11 + [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（运行时依赖系统内置 Edge WebView2 Runtime）。

```powershell
# 构建单文件便携版（需本机已装 .NET 8 Desktop Runtime）
dotnet publish -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None `
  -o dist/portable-lite
```

> Linux 用户（Wayland / X11：Hyprland / Sway / Niri / KDE / GNOME / X11）可使用仓库中的纯 Python 3 零依赖版 `TimeGrid-Linux`。

## 设计规范

界面美学、交互红线与版本演进记录详见 [DESIGN.md](DESIGN.md)。
