# TimeGrid · 时刻构图

纯本地、零联网、零窗口标题采集的**结构主义风格** Windows 轻量时间记录小程序。

## 核心特点

- **绿色免安装**：单 `.exe` 直接双击运行，数据自动保存在同级 `data/` 目录，删文件夹即彻底卸载。
- **采集与标签彻底解耦**：底层日志仅记录客观事实（进程名、路径、并行上下文），不写死分类；随时修改进程标签，历史图表立刻回溯重算。
- **空白标签 / 自动预设自由切换**：
  - 默认内置常见软件预设（VS Code、Office、Steam、微信、QQ 等），朋友零配置开箱即用；
  - 也可在「偏好设置」关闭预设，所有进程保持空白「未标记」，完全由用户手动指定标签或新建自定义标签。
- **极简托盘 + 独立设置界面**：托盘仅留入口与暂停/退出；主界面通过 Edge `--app` 无地址栏独立窗口打开，所有图表、标签管理、偏好设置一目了然。
- **自然周自动归档**：每周一或跨零点自动在 `data/reports/YYYY-Www/` 下生成纯离线 `weekly_report.html` 与 `summary.json`。

## 目录结构

```text
TimeGrid/
├── Program.cs                  # 单实例锁与启动入口
├── Models/Models.cs            # 原始事实事件、标签、规则与报表 DTO
├── Core/
│   ├── Win32Interop.cs         # 纯 Win32 进程与空闲采集（零标题读取）
│   ├── ConfigStore.cs          # 便携配置存储、常见软件预设、注册表开机自启
│   ├── ActivityTracker.cs      # 后台采样与自动自然周归档触发器
│   ├── RuleEngine.cs           # 路径规则 > 手动指定 > 可选预设 > 空白未标记
│   ├── ReportEngine.cs         # 实时重算引擎 + 离线结构主义 HTML 导出
│   └── LocalServer.cs          # 纯 127.0.0.1 本地 HTTP 服务与 REST API
├── UI/
│   ├── TrayAppContext.cs       # 代码绘制包豪斯几何托盘图标 + 独立窗口唤起
│   └── WebAssets/index.html    # 嵌入 exe 的单文件结构主义 UI（零 CDN）
└── build_portable.ps1          # 一键打包绿色单文件版
```

## 运行与打包

```powershell
# 开发直接运行
dotnet run

# 一键打包绿色单文件（输出 dist\portable-lite\TimeGrid.exe）
.\build_portable.ps1
```
