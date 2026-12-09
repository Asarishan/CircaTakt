<p align="left">
  <img src="Assets/circatakt-icon.svg" width="52" height="52" alt="CircaTakt" />
</p>

# CircaTakt

一个跑在 Windows 端的轻量本地时间记录工具，顺手给 Agent 提供低消耗的桌面上下文记录。

只记录进程名、路径和停留时长，**不读窗口标题、URL、截屏或按键**；自带免编译的 `stdio` MCP 接口和单页总结报告，可以直接挂到 Codex、Antigravity、DeepSeek Harness、Claude Code 等客户端上让 Agent 做复盘，不用担心具体隐私喂到云端。

> 仅用于个人复盘和使用，通常情况下默认不联网。

## 为什么做这个工具

大量成块时间坐在电脑前，但切屏又多又杂，自己干了什么也没记忆，普通番茄钟软件又没有自控力每次都去填写用时和目的，因此做了这个。后来发现把这些本地算好的事件统计喂给平时养的 Agent，既能把观测成本压下来，也省得模型自己读日志算错数，似乎也不是那么鸡肋。

## 界面预览

**多日 24 小时热力图与分类趋势**

![近 7 天总览](docs/screenshots/week-overview.png)

<details>
<summary>展开查看更多预览（今日 24 小时表盘 & 深色单页总结报告）</summary>

<br />

**今日 24 小时表盘与磨砂粒子背景**

![今日 24 小时表盘](docs/screenshots/today-dial.png)

**单页 A4 周期总结报告（跟随深/浅色主题，含极坐标时段图）**

<p align="center">
  <img src="docs/screenshots/report-dark.png" width="640" alt="单页周期总结报告" />
</p>

</details>

## 采集方式与主要特点

所有采集代码都在 [Core/Win32Interop.cs](Core/Win32Interop.cs) 里，调用了 6 个只读接口，没有包括窗口标题，键盘输入读取和截屏：

| 接口 | 用途 |
| :--- | :--- |
| `GetForegroundWindow` | 获取当前前台窗口 |
| `EnumWindows` | 获取同屏可见窗口，用来判断浏览器当前的归属场景 |
| `GetWindowTextLength` | 只判断窗口有没有标题（用来过滤系统空窗体），不读取任何文字 |
| `QueryFullProcessImageName` | 获取进程名和完整路径（支持按目录拆分同名 `.exe`） |
| `GetLastInputInfo` | 判断是否离开电脑，空闲挂机不计入时长 |
| `Process.GetProcesses` | 可选的后台伴随程序监控（如番茄钟、白噪音软件，默认关闭） |

几个主要设计：

- **不用浏览器插件也能区分大部分浏览器时间**：开着浏览器查资料时，如果同屏还开着工作学习用的软件或游戏，会按优先级归到对应分类。
- **原始日志与分类解耦**：每天的原始记录只追加到 `data/logs/activity_YYYY-MM-DD.jsonl`（到零点自动切换新的一天），标签原始保留。随时改分类或路径规则，历史记录的图表可重新计算。
- **关窗就释放前端进程**：主界面用无边框 Win11 窗体套系统自带的 Edge WebView2；失焦自动暂停粒子画布，最小化挂起渲染进程，关掉窗口收进托盘后直接销毁全部 WebView2 子进程并回收工作集内存，后台只留轻量托盘采样。
- **「报告堆」总结导出**：点「总结」会在 `data/reports/<id>/` 生成一份周期归档：
  - `report.pdf`：跟随当前深/浅色主题的单页 A4 总结（含每日柱状图、极坐标时段图和常用软件 Top 5），软件内可以直接翻看；
  - `brief.md` 与 `meta.json`：约 500–900 Tokens 的零标题文本摘要，同时覆盖更新 `data/reports/latest.md`，方便本地脚本直接读取。

## 接入 AI Agent（内置 `stdio` MCP）

`CircaTakt.exe` 本身就内置了 `stdio` MCP 服务端，不用另外编译。以 `--mcp` 启动时不会弹窗口、不抢托盘单实例锁，也不会把原始 JSONL 记录直接丢给模型。

### 为什么适合长期陪伴型 Agent / 桌宠

相比让 Agent 靠高频截屏或直接吞几 MB 原始日志来猜你正在干嘛，本地预聚合的节律上下文更适合作为长期陪伴型 Agent 的**低功耗感知层**——它不会让模型变聪明，但能稳定做好三件事：

- **压低观测成本、减少上下文噪声**：单张 720p/1080p 屏幕截图往往消耗 1,200–2,500 Tokens，读一周 2 MB 原始日志更是几十万字符；而调一次 `get_live_pulse` 只有约 **280 字符（≈120–190 Tokens）**，一次完整的 7 天复盘链（`pulse` + `brief` + `goals_gap`）合计约 **1,600 字符（≈1.1k Tokens）**。纯文本易命中缓存，也减少无关视觉/流水干扰，真正需要看屏幕具体内容时再按需触发视觉工具即可。
- **把计算留在确定性代码里**：时长汇总、切窗去抖、浏览器同屏归属和最常时段统计全由本地代码算完再交出去，避免让 LLM 直接对着成千上万行日志心算出错；省 Token 其实是这件事的副产品。
- **固定口径、结论可复现**：同一个时间窗口永远输出同一套口径的摘要，不会因为 Agent 每次读日志划的重点不同而前后矛盾。
- **免手动维护分类规则**：通过 `list_app_classification` 与 `apply_app_classification`，熟悉你习惯的长期伴随 Agent 可以代为整理未分类软件或按路径拆分多场景程序，改完后运行中的界面自动重算生效。

把下面这段加到 Agent harness 的 MCP 配置里即可：

```json
{
  "mcpServers": {
    "circatakt": {
      "command": "C:\\Path\\To\\CircaTakt.exe",
      "args": ["--mcp"]
    }
  }
}
```

> **默认只读与服务层护栏**：
> - `CircaTakt.exe --mcp` **默认处于只读模式**，不会写入任何本地配置；
> - 如需让伴随 Agent 帮整理分类，在软件「设置 → AI / MCP 接入」里打开**允许 MCP 修改软件分类规则**即可热生效（无需重启 Agent；命令行也支持 `--mcp-allow-write` 显式放开或 `--mcp-readonly` 强制锁死）；
> - 协议层已内置 `initialize.instructions` 边界说明与全工具标准 `annotations`（只读工具标 `readOnlyHint: true`，写入工具标 `destructiveHint: true`）；
> - 即使开启写入，`apply_app_classification` 仍强制走**两步确认**：首次调用只返回变更 Diff 与 8 位 `confirm_token`（不写盘），确认后携 `confirm_token` 再次调用才原子落盘，并追加记录到本地 `data/mcp_audit.jsonl`。
> - **权限边界说明**：MCP 约束的是**纯协议接入的 Agent**；如果你接的是本身自带本机全盘读写权限的编码 Agent，实际文件读取边界取决于宿主工具的权限授权。

提供的 7 个工具（`--mcp-readonly` 下不注册写入工具；默认 `--mcp` 下写入工具被拦截直到在设置中开启）：

| 工具名 | 权限 | 说明与典型体量 |
| :--- | :--- | :--- |
| `get_live_pulse` | 只读 | 实时桌面脉搏：活跃/空闲、当前应用与分类、当前连续专注时长、今日总时长、近 15 分钟切窗次数、是否深夜（~280 字符，≈120–190 Tokens） |
| `get_rhythm_brief` | 只读 | 压缩后的周期摘要：日均时长、熬夜天数、五时段分布、最长专注块、切窗次数、常用软件（Markdown 版 ~1,000 字符，≈650–750 Tokens） |
| `get_day_slices` | 只读 | 获取指定日期（默认今天）的 5 分钟级分类时间切片（优先用 `concise`，单日 ~900 字符） |
| `get_app_breakdown` | 只读 | 按分类查看应用耗时排行与后台伴随会话（与简报口径对齐，不含路径） |
| `get_rhythm_goals_gap` | 只读 | 读取设定的个人目标基线与每日一句话备注（~310 字符） |
| `list_app_classification` | 只读 | 查看软件列表与当前分类状态（默认隐藏本机路径） |
| `apply_app_classification` | 显式开启 + 两步确认 | 先返回 Diff 与 `confirm_token`，确认后才批量写入 `config.json` 规则（不碰原始日志，写入记录在 `data/mcp_audit.jsonl`） |

### 统计口径说明（给人与 Agent 对齐）

为避免 Agent 对数字做出误读，所有图表、PDF 报告与 MCP 接口统一使用以下口径：

- **有效切窗（180 秒去抖）**：指在不同分类间停留超过防抖阈值的有效上下文切换，而非每一次 `Alt+Tab`（临时切去回一句消息或查个词很快切回不会计入切窗）；实时脉搏里的 `recent_15m_switches` 则是近 15 分钟内按进程计数的切换次数。
- **浏览器动态归属**：未手动锁定分类的浏览器进程默认随同屏可见的其他软件按角色优先级动态归属；JSON 接口里标记为 `attribution: "browser_coactive"`（`tag_id: null`），其时长已在分类汇总中按场景摊入对应分类。
- **多日日均与未过完的今天**：多日视图（`7d` / `month` / 含今日的周报）默认剔除未过完的今天，防止刚开机拉低均值（JSON 返回 `stats_include_today` 与 `today_excluded_from_stats`）；单日 `today` 视图标为 `is_partial_day: true`，不与前一日满天时长计算环比。
- **月视图周期（`month`）**：固定对齐最近 4 个以周一为起点的完整自然周（28 天），便于跨周对比；未到来的日期不计入日均分母。
- **空闲判定**：连续无键鼠输入达到空闲阈值（默认 300 秒）记为 `IDLE`，不计入有效使用时长。

## 下载与本地构建

### 直接使用

在 [Releases](https://github.com/Asarishan/CircaTakt/releases) 下载最新的 `CircaTakt-Win-x64-*.zip`，解压后双击 `CircaTakt.exe` 即可。数据默认放在同级 `data/` 目录下，删掉文件夹就是彻底卸载。

运行环境：Windows 10/11、[.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 和系统自带的 Edge WebView2 Runtime。

应该不会有在线更新，但是我保留了更新的接口。

### 从源码构建

```powershell
# 需要 Windows 10/11 + .NET 8 SDK
./build_portable.ps1
```

打包结果在 `dist/portable-lite/CircaTakt.exe`。每个 Release 均通过 [GitHub Actions](.github/workflows/release.yml) 从源码自动编译，并附带 `SHA256SUMS.txt` 校验文件。

## 已知局限与说明

- **单开浏览器无法区分内容**：因为不读窗口标题、不装浏览器插件，如果全屏只开着浏览器且没有其他同屏软件，工具分不清你在看文档还是刷视频。目前的折中办法是在「报告堆 → 备注与基线」里留了一行可选的当日备注，不强制也不弹窗。
- **仅支持 Windows 系统**：底层直接调了 Win32 API 和 WebView2，目前仅支持 Windows 10/11。
- **开发说明**：这是我平时自用写的小工具，开发过程中用了不少 AI 辅助编码，但架构和功能主体部分由我决定和验收。采集和统计部分代码不多，欢迎直接翻源码或提 Issue。

## 许可协议

采用 [MIT License](LICENSE) 开源。界面和交互规范记录在 [DESIGN.md](DESIGN.md)。
