using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using TimeGrid.Core;

namespace TimeGrid.UI;

/// <summary>
/// Windows 11 Fluent 风格自绘托盘菜单渲染器，与主界面深/浅色外观实时同步。
/// </summary>
internal sealed class FluentMenuRenderer : ToolStripProfessionalRenderer
{
    public bool IsDark { get; set; } = true;

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        var bg = IsDark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249);
        using var brush = new SolidBrush(bg);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var border = IsDark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
        using var pen = new Pen(border, 1f);
        var r = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        e.Graphics.DrawRectangle(pen, r);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(5, 2, e.Item.Width - 10, e.Item.Height - 4);

        if (e.Item.Selected && e.Item.Enabled)
        {
            bool isExit = e.Item.Tag as string == "exit";
            var hover = isExit
                ? (IsDark ? Color.FromArgb(55, 241, 112, 122) : Color.FromArgb(30, 196, 43, 28))
                : (IsDark ? Color.FromArgb(255, 62, 62, 62) : Color.FromArgb(18, 0, 0, 0));
            using var path = BuildRoundRect(rect, 5);
            using var brush = new SolidBrush(hover);
            g.FillPath(brush, path);
        }
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        bool isExit = e.Item.Tag as string == "exit";
        if (isExit && e.Item.Selected)
            e.TextColor = IsDark ? Color.FromArgb(255, 140, 148) : Color.FromArgb(196, 43, 28);
        else
            e.TextColor = IsDark ? Color.FromArgb(243, 243, 243) : Color.FromArgb(26, 26, 26);

        // 为左侧自定义微图标预留 26px 空间
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        DrawGlyph(g, e.Item.Tag as string, e.TextColor, e.Item.Height);

        var textRect = e.TextRectangle;
        textRect.X = 32;
        textRect.Width = Math.Max(40, e.Item.Width - 44);
        e.TextRectangle = textRect;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var color = IsDark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0);
        int y = e.Item.Height / 2;
        using var pen = new Pen(color, 1f);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    private static void DrawGlyph(Graphics g, string? kind, Color color, int itemHeight)
    {
        int cy = itemHeight / 2;
        using var pen = new Pen(color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        switch (kind)
        {
            case "open":
                g.DrawRectangle(pen, 13, cy - 5, 10, 10);
                g.DrawLine(pen, 13, cy - 2, 23, cy - 2);
                break;
            case "pause":
                g.DrawLine(pen, 15, cy - 4, 15, cy + 4);
                g.DrawLine(pen, 20, cy - 4, 20, cy + 4);
                break;
            case "resume":
                g.DrawPolygon(pen, new[] { new Point(15, cy - 5), new Point(22, cy), new Point(15, cy + 5) });
                break;
            case "exit":
                g.DrawLine(pen, 14, cy - 4, 22, cy + 4);
                g.DrawLine(pen, 22, cy - 4, 14, cy + 4);
                break;
        }
    }

    private static GraphicsPath BuildRoundRect(Rectangle b, int r)
    {
        int d = r * 2;
        var p = new GraphicsPath();
        p.AddArc(b.X, b.Y, d, d, 180, 90);
        p.AddArc(b.Right - d, b.Y, d, d, 270, 90);
        p.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
        p.AddArc(b.X, b.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// <summary>
/// 极简系统托盘管理：托管单一无头原生 MainWindow 实例与 Fluent 风格托盘菜单。
/// </summary>
public sealed class TrayAppContext : ApplicationContext
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUNDSMALL = 3;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly ConfigStore _store;
    private readonly ActivityTracker _tracker;
    private readonly LocalServer _server;
    private readonly Control _uiDispatcher;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly FluentMenuRenderer _menuRenderer;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly Icon _activeIcon;
    private readonly Icon _pausedIcon;
    private MainWindow? _mainWindow;
    private Rectangle? _lastWindowBounds;
    private bool _exiting;

    public TrayAppContext(ConfigStore store, ActivityTracker tracker, LocalServer server, bool startMinimized)
    {
        _store = store;
        _tracker = tracker;
        _server = server;
        _activeIcon = CreateSoftGridIcon(paused: false);
        _pausedIcon = CreateSoftGridIcon(paused: true);

        // 轻量隐藏 UI 派发锚点：即使主窗口与 WebView2 完全释放，托盘线程调度依旧安全可用
        _uiDispatcher = new Control();
        _uiDispatcher.CreateControl();

        server.FolderPickerHandler = PickFolderSafe;
        server.RenderPdfHandler = RenderPdfSafeAsync;

        _menuRenderer = new FluentMenuRenderer { IsDark = _store.Snapshot().Theme != "light" };
        _menu = new ContextMenuStrip
        {
            Renderer = _menuRenderer,
            ShowImageMargin = false,
            Padding = new Padding(0, 5, 0, 5),
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular)
        };

        var openItem = CreateMenuItem("打开 TimeGrid", "open", (_, _) => ShowMainWindow());
        _pauseItem = CreateMenuItem("暂停记录", "pause", (_, _) => _tracker.TogglePaused());
        var exitItem = CreateMenuItem("退出 TimeGrid", "exit", (_, _) => ExitApp());

        _menu.Items.Add(openItem);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(new ToolStripSeparator { AutoSize = false, Height = 9 });
        _menu.Items.Add(exitItem);

        _menu.Opening += (_, _) => ApplyMenuTheme();
        _menu.HandleCreated += (_, _) => ApplyMenuDwm();

        _trayIcon = new NotifyIcon
        {
            Icon = _activeIcon,
            Text = "TimeGrid · 正在记录",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowMainWindow();
        };

        _tracker.StateChanged += OnTrackerStateChanged;
        _store.ConfigChanged += OnConfigChanged;

        if (!startMinimized)
        {
            ShowMainWindow();
        }
    }

    private void ShowMainWindow()
    {
        if (_exiting) return;
        if (_mainWindow == null || _mainWindow.IsDisposed)
        {
            var win = new MainWindow(_store, _server, _activeIcon, _lastWindowBounds);
            win.RequestExit += ExitApp;
            win.FormClosing += (_, _) =>
            {
                if (win.WindowState == FormWindowState.Normal)
                    _lastWindowBounds = win.Bounds;
            };
            win.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(_mainWindow, win))
                    _mainWindow = null;
                win.Dispose();
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            };
            _mainWindow = win;
        }
        _mainWindow.ShowAndFocus();
    }

    private string? PickFolderSafe(string initialDir)
    {
        if (_exiting || _uiDispatcher.IsDisposed || !_uiDispatcher.IsHandleCreated) return null;
        string? selected = null;
        _uiDispatcher.Invoke(() =>
        {
            if (_mainWindow != null && !_mainWindow.IsDisposed)
            {
                selected = _mainWindow.PickFolderDialog(initialDir);
                return;
            }
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择存储位置（将自动在所选文件夹内创建 TimeGridData 专属子目录）",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                InitialDirectory = Directory.Exists(initialDir) ? initialDir : _store.DefaultDataDir
            };
            if (dlg.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                selected = dlg.SelectedPath;
        });
        return selected;
    }

    private Task<bool> RenderPdfSafeAsync(string url, string pdfPath)
    {
        if (_exiting || _mainWindow == null || _mainWindow.IsDisposed)
            return Task.FromResult(false);
        return _mainWindow.RenderUrlToPdfAsync(url, pdfPath);
    }

    private static ToolStripMenuItem CreateMenuItem(string text, string tag, EventHandler onClick)
    {
        var item = new ToolStripMenuItem(text, null, onClick)
        {
            Tag = tag,
            AutoSize = false,
            Size = new Size(168, 32),
            TextAlign = ContentAlignment.MiddleLeft
        };
        return item;
    }

    private void ApplyMenuTheme()
    {
        bool dark = _store.Snapshot().Theme != "light";
        _menuRenderer.IsDark = dark;
        _menu.BackColor = dark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249);
        ApplyMenuDwm();
        _menu.Invalidate(true);
    }

    private void ApplyMenuDwm()
    {
        if (!_menu.IsHandleCreated) return;
        try
        {
            int corner = DWMWCP_ROUNDSMALL;
            DwmSetWindowAttribute(_menu.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int useDark = _menuRenderer.IsDark ? 1 : 0;
            DwmSetWindowAttribute(_menu.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
        }
        catch { }
    }

    private void OnConfigChanged()
    {
        try
        {
            if (_exiting || _uiDispatcher.IsDisposed || !_uiDispatcher.IsHandleCreated) return;
            _uiDispatcher.BeginInvoke(ApplyMenuTheme);
        }
        catch { }
    }

    private void OnTrackerStateChanged()
    {
        try
        {
            if (_exiting || _uiDispatcher.IsDisposed || !_uiDispatcher.IsHandleCreated) return;
            _uiDispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (_exiting) return;
                    bool paused = _tracker.IsPaused;
                    _trayIcon.Icon = paused ? _pausedIcon : _activeIcon;
                    var live = paused ? "已暂停" : (string.IsNullOrEmpty(_tracker.LiveProcess) ? "记录中" : _tracker.LiveProcess);
                    var tip = $"TimeGrid · {live}";
                    _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
                    _pauseItem.Text = paused ? "恢复记录" : "暂停记录";
                    _pauseItem.Tag = paused ? "resume" : "pause";
                }
                catch { }
            });
        }
        catch { }
    }

    private static Icon CreateSoftGridIcon(bool paused)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgPath = RoundedRect(new Rectangle(1, 1, 30, 30), 7);
        using var bgBrush = new SolidBrush(Color.FromArgb(32, 32, 32));
        using var borderPen = new Pen(Color.FromArgb(72, 255, 255, 255), 1.2f);
        g.FillPath(bgBrush, bgPath);
        g.DrawPath(borderPen, bgPath);

        if (paused)
        {
            using var gray = new SolidBrush(Color.FromArgb(160, 160, 160));
            using var p1 = RoundedRect(new Rectangle(9, 8, 5, 16), 2);
            using var p2 = RoundedRect(new Rectangle(18, 8, 5, 16), 2);
            g.FillPath(gray, p1);
            g.FillPath(gray, p2);
        }
        else
        {
            FillRounded(g, new Rectangle(6, 6, 9, 9), 2, Color.FromArgb(79, 134, 247));
            FillRounded(g, new Rectangle(17, 6, 9, 9), 2, Color.FromArgb(229, 107, 91));
            FillRounded(g, new Rectangle(6, 17, 9, 9), 2, Color.FromArgb(230, 168, 50));
            FillRounded(g, new Rectangle(17, 17, 9, 9), 2, Color.FromArgb(52, 179, 126));
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static void FillRounded(Graphics g, Rectangle rect, int radius, Color color)
    {
        using var path = RoundedRect(rect, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _tracker.StateChanged -= OnTrackerStateChanged;
        _store.ConfigChanged -= OnConfigChanged;
        try
        {
            if (_mainWindow != null && !_mainWindow.IsDisposed)
                _mainWindow.ForceClose();
        }
        catch { }
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _menu.Dispose();
        _activeIcon.Dispose();
        _pausedIcon.Dispose();
        _uiDispatcher.Dispose();
        ExitThread();
    }
}
