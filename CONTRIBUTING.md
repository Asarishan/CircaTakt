# Contributing to CircaTakt

感谢你有兴趣参与 CircaTakt。本项目体量很小，欢迎提交 Issue、Bug 修复或文档改进。

## 本地运行与构建

环境要求：Windows 10/11、[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)、系统内置 Edge WebView2 Runtime。

```powershell
# 调试构建
dotnet build CircaTakt.csproj -c Release

# 打包单文件便携版（输出到 dist/portable-lite/CircaTakt.exe）
./build_portable.ps1
```

## 不可动摇的设计边界（PR 红线）

提 PR 前请确认不破坏以下四条底线：

1. **绝不采集窗口标题、URL、截屏或按键**：`Core/Win32Interop.cs` 禁止引入 `GetWindowText`、键盘钩子或任何屏幕读取接口。
2. **绝不静默后台联网**：除用户手动点击「检查更新」外，程序不发起任何外部网络请求。
3. **只服务于个人自我复盘**：不接受面向雇主/团队的隐蔽监控、无托盘隐身或远程上报功能。
4. **保持轻量与可审计**：不把重型本地模型塞进客户端，保持事件溯源 JSONL 日志与可逆的 `config.json` 规则。
