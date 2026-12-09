<p align="left">
  <img src="Assets/circatakt-icon.svg" width="56" height="56" alt="CircaTakt" />
</p>

# CircaTakt

Windows 下的纯本地桌面时间记录与个人节律复盘工具。

只记录进程名与停留时长，**不采集窗口标题、URL、截屏或按键**；内置免编译 `stdio` MCP 服务与单页总结报告，方便直接接入你正在使用的 AI Agent（Claude Code / Cursor / Antigravity 等）做个人作息复盘，而无需事后脱敏。

> **使用边界**：CircaTakt 仅用于个人自我复盘，不做员工考勤监控、无隐蔽进程、无后台静默联网。

---

## 为什么做这个工具

<!-- 这里留给你用自己的话写 2-3 句真实动机：比如为什么不想用全量录屏（占内存、隐私顾虑），也不想每天手动维护复杂正则，只想安安静静看清自己每天的时间轮廓、顺便交给自己的 Agent 复盘。 -->

---

## 界面预览

**今日 24 小时表盘与磨砂粒子背景**

![今日 24 小时表盘](docs/screenshots/today-dial.png)

**多日 24 小时热力分布、分类趋势与全天占比双环**

![近 7 天总览](docs/screenshots/week-overview.png)

**单页 A4 周期总结报告（跟随深/浅色主题，含极坐标玫瑰时段图）**

<p align="center">
  <img src="docs/screenshots/report-dark.png" width="680" alt="单页周期总结报告" />
</p>

---

## 它具体做什么 / 不做什么

### 隐私边界（可直接审计）

采集层全部集中在 [Core/Win32Interop.cs](Core/Win32Interop.cs)，只调用以下 6 个只读接口，从未引入 `GetWindowText`、键盘钩子或任何屏幕读取 API：

| 接口 | 用途 |
| :--- | :--- |
| `GetForegroundWindow` | 获取当前前台窗口句柄 |
| `EnumWindows` | 枚举同屏可见窗口，用于并行上下文归属判断 |
| `GetWindowTextLength` | 仅检查标题长度以跳过无标题系统幽灵窗体，不读取任何字符 |
| `QueryFullProcessImageName` | 获取进程名与可执行路径（支持按安装目录拆分同名程序） |
| `GetLastInputInfo` | 判断是否离开电脑（空闲挂机不计入使用时长） |
| `Process.GetProcesses` | 可选的后台伴随程序开关监控（如番茄钟/白噪音，默认关闭） |

### 核心机制

- **并行可见窗口上下文裁决**：不依赖浏览器扩展。打开浏览器查资料时，若同屏还开着代码编辑器等已分类软件，自动按优先级归入对应分类；
- **事件溯源日志与实时重算**：底层仅追加不可变的按日 `data/logs/activity_YYYY-MM-DD.jsonl`（跨午夜 `00:00` 自动切分），不把分类写死在日志里；修改分类或路径规则后，所有历史图表即时重算；
- **关闭窗口即释放前端渲染进程**：主界面使用原生无边框 Win11 窗体承载系统自带 Edge WebView2，关闭窗口收进托盘时主动销毁 WebView2 进程，仅留轻量托盘后台采样；
- **「报告堆」双格式交付**：点击「总结」自动为该周期生成独立文件夹（`data/reports/<id>/`）：
  - `report.pdf`：跟随当前深/浅色主题的离屏矢量排版单页 A4 报告（含每日柱状分布、极坐标玫瑰时段图与常用 Top 5），软件内无工具栏直接整页阅览；
  - `brief.md` & `meta.json`：500–900 Tokens 零窗口标题摘要（同步更新 `data/reports/latest.md` 供本地脚本直读）。

---

## 接入外部 Agent（内置 `stdio` MCP）

单文件 `CircaTakt.exe` 直接内置 `stdio` MCP 服务端——无需额外编译，运行时不启动 GUI、不抢托盘单实例锁、不暴露原始 JSONL 流水。将下面 3 行加入 Claude Code / Cursor / Claude Desktop / Antigravity 的 MCP 配置即可：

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

提供的 6 个工具：

| 工具名 | 权限 | 说明 |
| :--- | :--- | :--- |
| `get_rhythm_brief` | 只读 | 获取高压缩零标题周期简报（含已完成日均值、熬夜天数、五时段分布、专注块、切窗数） |
| `get_day_slices` | 只读 | 获取指定日期 5 分钟级分类时间切片 |
| `get_app_breakdown` | 只读 | 获取按分类过滤的应用排行与后台伴随会话 |
| `get_rhythm_goals_gap` | 只读 | 对照静默设定的个人基线与每日一句话备注 |
| `list_app_classification` | 只读 | 读取未分类/全部软件列表与非强制分类提示（默认不暴露本机路径） |
| `apply_app_classification` | 仅改规则 | 批量写入可逆的 `config.json` 分类与路径规则（不碰原始日志，运行中界面自动热生效） |

---

## 安装与从源码构建

### 直接使用

前往 [Releases](../../releases) 下载最新 `CircaTakt-Win-x64-*.zip`，解压后直接运行 `CircaTakt.exe`（便携绿色版，所有数据默认存于同级 `data/` 目录，删除目录即彻底卸载）。

运行依赖：Windows 10/11、[.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 与系统内置 Edge WebView2 Runtime。

### 本地复现构建

```powershell
# 环境：Windows 10/11 + .NET 8 SDK
./build_portable.ps1
```

产物输出至 `dist/portable-lite/CircaTakt.exe`。每次发布 Tag 均由 [GitHub Actions](.github/workflows/release.yml) 在云端干净环境自动构建并附带 `SHA256SUMS.txt`。

---

## 已知局限与开发说明

- **单开浏览器语义盲区**：在不借助窗口标题和浏览器插件的前提下，如果全屏只开一个浏览器且没有其他同屏软件，工具无法区分你在查论文还是刷视频。目前的软性解法是在「报告堆 → 备注与基线」里写一句可选的当日备注，不强制、不弹窗打扰。
- **平台范围**：当前主线仅面向 Windows 10/11（依赖 Win32 API 与 WebView2）。
- **关于开发方式**：本项目为个人日常自用驱动，架构决策、隐私边界、视觉交互与真实数据验收由作者主导，具体代码实现过程中大量借助了 AI 辅助编程。核心采集与统计逻辑体量克制，欢迎直接阅读源码审计或提交改进。

---

## 许可协议

基于 [MIT License](LICENSE) 开源。设计规范与交互细则见 [DESIGN.md](DESIGN.md)。
