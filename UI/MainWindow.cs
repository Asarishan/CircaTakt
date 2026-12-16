using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using CircaTakt.Core;

namespace CircaTakt.UI;

/// <summary>
/// 真正的无系统标题栏原生 Windows 11 窗体（Frameless + Win11 原生圆角 + DWM 柔阴影 + 8向缩放 + 标题栏原生拖拽）。
/// 内部全屏承载 WebView2，通过 postMessage 桥接窗口最小化/最大化/关闭/拖拽与主题底色。
/// </summary>
public sealed class MainWindow : Form
{
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;
    private const int WM_NCHITTEST = 0x84;
    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const int ResizeBorder = 6;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

    private readonly ConfigStore _store;
    private readonly LocalServer _server;
    private readonly WebView2 _webView;
    private CoreWebView2Environment? _webViewEnv;
    private bool _allowRealClose;

    public event Action? RequestExit;

    public MainWindow(ConfigStore store, LocalServer server, Icon appIcon, Rectangle? initialBounds = null)
    {
        _store = store;
        _server = server;

        Text = "CircaTakt";
        Icon = (Icon)appIcon.Clone();
        FormBorderStyle = FormBorderStyle.None;
        if (initialBounds.HasValue && initialBounds.Value.Width >= 820 && initialBounds.Value.Height >= 560)
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = initialBounds.Value;
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1160, 760);
        }
        MinimumSize = new Size(820, 560);
        DoubleBuffered = true;

        var snap = _store.Snapshot();
        bool isDark = ConfigStore.ResolveIsDark(snap.Theme);
        bool isEndfield = ConfigStore.NormalizeUiSkin(snap.UiSkin) == "endfield";
        BackColor = isEndfield
            ? (isDark ? Color.FromArgb(17, 17, 17) : Color.FromArgb(233, 234, 228))
            : (isDark ? Color.FromArgb(20, 21, 25) : Color.FromArgb(246, 248, 251));

        // 留 1px 边距供无边框窗体边缘缩放和圆角裁切更干净
        Padding = new Padding(1);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = BackColor
        };
        Controls.Add(_webView);

        Load += async (_, _) => await InitWebViewAsync();
        SizeChanged += (_, _) =>
        {
            NotifyWindowState();
            SyncWebViewSuspendState();
        };
    }

    private bool _isWebViewSuspended;

    private async void SyncWebViewSuspendState()
    {
        try
        {
            var core = _webView.CoreWebView2;
            if (core == null) return;
            if (WindowState == FormWindowState.Minimized && !_isWebViewSuspended)
            {
                _isWebViewSuspended = true;
                await core.TrySuspendAsync();
            }
            else if (WindowState != FormWindowState.Minimized && _isWebViewSuspended)
            {
                core.Resume();
                _isWebViewSuspended = false;
            }
        }
        catch { }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // 保留最小化/任务栏点击还原与 Win11 Snap 能力
            cp.Style |= 0x00020000 | 0x00010000; // WS_MINIMIZEBOX | WS_MAXIMIZEBOX
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDwmChrome(ConfigStore.ResolveIsDark(_store.Snapshot().Theme));
    }

    private void ApplyDwmChrome(bool dark)
    {
        try
        {
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            int useDark = dark ? 1 : 0;
            DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

            var margins = new MARGINS { Left = 1, Right = 1, Top = 1, Bottom = 1 };
            DwmExtendFrameIntoClientArea(Handle, ref margins);
        }
        catch
        {
            // 非 Win11 系统平滑忽略
        }
    }

    private async Task InitWebViewAsync()
    {
        try
        {
            var userDataFolder = Path.Combine(_store.DefaultDataDir, ".webview2");
            Directory.CreateDirectory(userDataFolder);
            _webViewEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await _webView.EnsureCoreWebView2Async(_webViewEnv);

            var settings = _webView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;

            _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            _webView.CoreWebView2.NavigationCompleted += (_, _) => NotifyWindowState();
            _webView.Source = new Uri(_server.BaseUrl);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"初始化内置窗口失败（请确认已安装 Edge WebView2 Runtime）：\n{ex.Message}\n\n将改用系统默认浏览器打开。",
                "CircaTakt",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_server.BaseUrl) { UseShellExecute = true });
            Hide();
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string? cmd;
            string? val = null;
            string? skinVal = null;
            using (var doc = JsonDocument.Parse(e.WebMessageAsJson))
            {
                var root = doc.RootElement;
                cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() : null;
                if (root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                    val = v.GetString();
                if (root.TryGetProperty("skin", out var s) && s.ValueKind == JsonValueKind.String)
                    skinVal = s.GetString();
            }
            if (string.IsNullOrEmpty(cmd)) return;

            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                switch (cmd)
                {
                    case "drag":
                        ReleaseCapture();
                        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                        break;
                    case "min":
                        WindowState = FormWindowState.Minimized;
                        break;
                    case "toggleMax":
                        WindowState = WindowState == FormWindowState.Maximized
                            ? FormWindowState.Normal
                            : FormWindowState.Maximized;
                        NotifyWindowState();
                        break;
                    case "close":
                        if (_store.Snapshot().CloseToTray)
                            CloseToTrayAndRelease();
                        else
                            RequestExit?.Invoke();
                        break;
                    case "theme":
                        bool dark = val != "light";
                        string skin = skinVal != null
                            ? ConfigStore.NormalizeUiSkin(skinVal)
                            : ConfigStore.NormalizeUiSkin(_store.Snapshot().UiSkin);
                        bool isEndfield = skin == "endfield";
                        BackColor = isEndfield
                            ? (dark ? Color.FromArgb(17, 17, 17) : Color.FromArgb(233, 234, 228))
                            : (dark ? Color.FromArgb(20, 21, 25) : Color.FromArgb(246, 248, 251));
                        _webView.DefaultBackgroundColor = BackColor;
                        ApplyDwmChrome(dark);
                        break;
                }
            });
        }
        catch
        {
            // ignore malformed bridge message
        }
    }

    private void NotifyWindowState()
    {
        if (_webView.CoreWebView2 == null) return;
        bool isMax = WindowState == FormWindowState.Maximized;
        Padding = isMax ? new Padding(0) : new Padding(1);
        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "windowState",
            maximized = isMax
        }));
    }

    /// <summary>
    /// 使用共享 WebView2 内核在屏幕外无闪烁将打印页渲染为矢量 PDF（零第三方依赖）。
    /// </summary>
    public Task<bool> RenderUrlToPdfAsync(string url, string pdfPath)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsDisposed || !IsHandleCreated)
        {
            tcs.TrySetResult(false);
            return tcs.Task;
        }

        BeginInvoke(async () =>
        {
            WebView2? offscreen = null;
            try
            {
                if (IsDisposed) { tcs.TrySetResult(false); return; }
                var dir = Path.GetDirectoryName(pdfPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (_webViewEnv == null)
                {
                    var userDataFolder = Path.Combine(_store.DefaultDataDir, ".webview2");
                    Directory.CreateDirectory(userDataFolder);
                    _webViewEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                }

                offscreen = new WebView2
                {
                    Location = new Point(-3200, -3200),
                    Size = new Size(794, 1123),
                    TabStop = false
                };
                Controls.Add(offscreen);
                await offscreen.EnsureCoreWebView2Async(_webViewEnv);

                var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnNav(object? s, CoreWebView2NavigationCompletedEventArgs e)
                {
                    navTcs.TrySetResult(e.IsSuccess);
                }
                offscreen.CoreWebView2.NavigationCompleted += OnNav;
                offscreen.CoreWebView2.Navigate(url);

                var completed = await Task.WhenAny(navTcs.Task, Task.Delay(10000));
                offscreen.CoreWebView2.NavigationCompleted -= OnNav;
                if (completed != navTcs.Task || !navTcs.Task.Result)
                {
                    tcs.TrySetResult(false);
                    return;
                }

                await Task.Delay(80); // 确保字体与 SVG 排版稳定
                var ps = _webViewEnv.CreatePrintSettings();
                ps.ShouldPrintBackgrounds = true;
                ps.ShouldPrintHeaderAndFooter = false;
                ps.PageWidth = 8.27;   // A4 210mm
                ps.PageHeight = 11.69; // A4 297mm
                ps.MarginTop = 0;
                ps.MarginBottom = 0;
                ps.MarginLeft = 0;
                ps.MarginRight = 0;

                bool ok = await offscreen.CoreWebView2.PrintToPdfAsync(pdfPath, ps);
                tcs.TrySetResult(ok && File.Exists(pdfPath));
            }
            catch
            {
                tcs.TrySetResult(false);
            }
            finally
            {
                if (offscreen != null)
                {
                    try { Controls.Remove(offscreen); } catch { }
                    try { offscreen.Dispose(); } catch { }
                }
            }
        });

        return tcs.Task;
    }

    public string? PickFolderDialog(string initialDir)
    {
        if (IsDisposed) return null;
        string? selected = null;
        Invoke(() =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择存储位置（将自动在所选文件夹内创建 CircaTaktData 专属子目录）",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                InitialDirectory = Directory.Exists(initialDir) ? initialDir : _store.DefaultDataDir
            };
            if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                selected = dlg.SelectedPath;
            }
        });
        return selected;
    }

    public void ShowAndFocus()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    public void CloseToTrayAndRelease()
    {
        _allowRealClose = true;
        Close();
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowRealClose && e.CloseReason == CloseReason.UserClosing)
        {
            if (_store.Snapshot().CloseToTray)
            {
                // 默认收进托盘时直接销毁窗口与全部 WebView2 渲染子进程，仅保留轻量托盘后台采样
                _allowRealClose = true;
                base.OnFormClosing(e);
                return;
            }
            e.Cancel = true;
            RequestExit?.Invoke();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try
        {
            if (_webView.CoreWebView2 != null)
                _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            _webView.Dispose();
        }
        catch { }
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
        {
            int x = unchecked((short)((long)m.LParam));
            int y = unchecked((short)((long)m.LParam >> 16));
            var pt = PointToClient(new Point(x, y));
            bool left = pt.X <= ResizeBorder;
            bool right = pt.X >= ClientSize.Width - ResizeBorder;
            bool top = pt.Y <= ResizeBorder;
            bool bottom = pt.Y >= ClientSize.Height - ResizeBorder;

            if (top && left) { m.Result = (IntPtr)HTTOPLEFT; return; }
            if (top && right) { m.Result = (IntPtr)HTTOPRIGHT; return; }
            if (bottom && left) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
            if (bottom && right) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
            if (left) { m.Result = (IntPtr)HTLEFT; return; }
            if (right) { m.Result = (IntPtr)HTRIGHT; return; }
            if (top) { m.Result = (IntPtr)HTTOP; return; }
            if (bottom) { m.Result = (IntPtr)HTBOTTOM; return; }
        }
        base.WndProc(ref m);
    }
}
