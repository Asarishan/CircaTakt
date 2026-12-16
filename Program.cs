using CircaTakt.Core;
using CircaTakt.UI;

namespace CircaTakt;

internal static class Program
{
    private const string SingleInstanceMutexName = "Local\\CircaTakt_SingleInstance_Mutex_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--export-ico", StringComparison.OrdinalIgnoreCase))
            {
                CircaTaktIconRenderer.SaveMultiResolutionIco(args[i + 1]);
                return;
            }
        }

        bool isMcpReadOnly = args.Any(a => string.Equals(a, "--mcp-readonly", StringComparison.OrdinalIgnoreCase));
        bool isMcpAllowWrite = args.Any(a => string.Equals(a, "--mcp-allow-write", StringComparison.OrdinalIgnoreCase));
        bool isMcp = isMcpReadOnly || isMcpAllowWrite || args.Any(a => string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase));
        if (isMcp)
        {
            // stdio MCP 模式：不启 GUI、不抢单实例锁；默认遵循设置中的 mcp_allow_write（默认 false 即只读）
            var writeMode = isMcpReadOnly
                ? McpWriteMode.ForceReadOnly
                : (isMcpAllowWrite ? McpWriteMode.ForceAllowWrite : McpWriteMode.FollowConfig);
            var mcpStore = new ConfigStore();
            var mcpReports = new ReportEngine(mcpStore);
            var mcpArchive = new ReportArchiveService(mcpStore, mcpReports);
            new McpStdioServer(mcpStore, mcpReports, mcpArchive, writeMode).Run();
            return;
        }

        bool startMinimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        bool headless = args.Any(a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase));
        int? preferredPort = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out var p))
                preferredPort = p;
        }

        using var mutex = new Mutex(true, SingleInstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance && !headless)
        {
            MessageBox.Show(
                "CircaTakt 已在后台运行，请点击右下角系统托盘图标打开主界面。",
                "CircaTakt",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        var store = new ConfigStore();
        var reports = new ReportEngine(store);
        using var tracker = new ActivityTracker(store, () => reports.AutoArchiveCompletedWeeks());
        using var server = new LocalServer(store, tracker, reports);

        server.Start(preferredPort);
        // 仅由持有单实例锁的主实例启动采集器，防止 --headless 与常驻实例双写同一日志目录导致时长翻倍
        if (isFirstInstance)
        {
            tracker.Start();
        }

        if (headless)
        {
            var wait = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; wait.Set(); };
            wait.Wait(TimeSpan.FromSeconds(30));
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, exArgs) =>
        {
            try
            {
                File.AppendAllText(Path.Combine(store.DataDir, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] UI ThreadException:\n{exArgs.Exception}\n\n");
            }
            catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
        {
            try
            {
                File.AppendAllText(Path.Combine(store.DataDir, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] UnhandledException:\n{exArgs.ExceptionObject}\n\n");
            }
            catch { }
        };
        Application.Run(new TrayAppContext(store, tracker, server, startMinimized));
    }
}
