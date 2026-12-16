using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CircaTakt.Core;

/// <summary>
/// 纯 Win32 API 封装：仅采集前台/可见 GUI 进程名、完整安装路径与系统空闲时间。
/// 隐私约定：绝不读取任何窗口标题、绝不记录按键、绝不截屏。
/// </summary>
public static class Win32Interop
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("kernel32.dll")]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    /// <summary>
    /// 返回不含系统休眠/睡眠时间的单调运行秒数，用于识别休眠唤醒或墙钟跳变。
    /// </summary>
    public static double GetUnbiasedUptimeSeconds()
    {
        try
        {
            if (QueryUnbiasedInterruptTime(out ulong ticks100ns))
                return ticks100ns / 10_000_000.0;
        }
        catch { }
        return Environment.TickCount64 / 1000.0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(
        IntPtr hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static double GetIdleSeconds()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref lii))
            return 0.0;
        uint elapsedMs = unchecked(GetTickCount() - lii.dwTime);
        return elapsedMs / 1000.0;
    }

    public static string? GetProcessPathByPid(uint pid)
    {
        if (pid == 0) return null;
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            if (QueryFullProcessImageName(handle, 0, sb, ref size))
                return sb.ToString();
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static (string ExeName, string FullPath)? GetForegroundProcess()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        GetWindowThreadProcessId(hwnd, out uint pid);
        var path = GetProcessPathByPid(pid);
        if (string.IsNullOrWhiteSpace(path)) return null;
        return (Path.GetFileName(path), path);
    }

    public static List<(string ExeName, string FullPath)> GetVisibleGuiProcesses()
    {
        var seen = new Dictionary<string, (string ExeName, string FullPath)>(StringComparer.OrdinalIgnoreCase);

        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd)) return true;
                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;
                if (GetWindowTextLength(hwnd) == 0) return true;
                if (GetWindowRect(hwnd, out var rect))
                {
                    if ((rect.Right - rect.Left) < 50 || (rect.Bottom - rect.Top) < 50)
                        return true;
                }
                GetWindowThreadProcessId(hwnd, out uint pid);
                var path = GetProcessPathByPid(pid);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    seen[path] = (Path.GetFileName(path), path);
                }
            }
            catch
            {
                // 忽略无权限读取的系统/特权进程窗口
            }
            return true;
        }, IntPtr.Zero);

        return seen.Values.ToList();
    }

    /// <summary>
    /// 获取当前正在运行的进程名集合（统一小写且补齐 .exe 后缀，供可选的后台伴随程序开关监控使用）。
    /// </summary>
    public static HashSet<string> GetRunningProcessNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var name = p.ProcessName;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            name += ".exe";
                        set.Add(name);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return set;
    }
}
