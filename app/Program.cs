using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CountdownApp;

static class Program
{
    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint SHCNF_PATHW = 0x0005;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    // 覆盖安装后 Explorer 可能仍缓存旧快捷方式图标，主动通知刷新图标缓存
    private static void RefreshExplorerIcons()
    {
        try
        {
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            var exe = Application.ExecutablePath;
            var ico = Path.Combine(Path.GetDirectoryName(exe)!, "countdown.ico");
            foreach (var p in new[] { exe, ico })
            {
                if (!File.Exists(p)) continue;
                var ptr = Marshal.StringToHGlobalUni(p);
                try { SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, ptr, IntPtr.Zero); }
                finally { Marshal.FreeHGlobal(ptr); }
            }
        }
        catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        RefreshExplorerIcons();
        var startMinimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        var noSandboxFlag = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopCountdown", "wv2-no-sandbox.flag");
        var noSandbox = args.Any(a => string.Equals(a, "--no-sandbox", StringComparison.OrdinalIgnoreCase));
        if (!noSandbox && File.Exists(noSandboxFlag))
        {
            // 降级标记 30 天后自动失效，若系统 WebView2 已修复可恢复默认沙箱
            try
            {
                if ((DateTime.Now - File.GetLastWriteTime(noSandboxFlag)).TotalDays > 30)
                    File.Delete(noSandboxFlag);
                else
                    noSandbox = true;
            }
            catch { }
        }
        Application.Run(new CountdownForm(startMinimized, noSandbox));
    }
}

internal sealed class CountdownForm : Form
{
    private const string AppVersion = "2.0.2";
    private const string Repo = "Zorrocybertech/desktop-countdown";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DesktopCountdown";
    private const string ApiLatest = "https://api.github.com/repos/" + Repo + "/releases/latest";
    private static readonly string UpdateStatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DesktopCountdown", "last-update-check.txt");

    private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly HttpClient _downloadHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    private static string _pendingUpdateTag = "";
    private static CancellationTokenSource? _downloadCts;

    static CountdownForm()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("desktop-countdown/" + AppVersion);
        _downloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd("desktop-countdown/" + AppVersion);
    }

    private WebView2 _webView;
    private readonly NotifyIcon _tray;
    private TrayMenuForm? _trayMenu;
    private readonly bool _startMinimized;
    private bool _noSandbox;
    private readonly System.Windows.Forms.Timer _readyWatchdog;
    private bool _allowClose;
    private bool _webReady;

    // 窗口尺寸（与 HTML 卡片一致，无边框）
    private const int WinW = 364;
    private const int WinH = 305;

    // 原生标题栏拖动：让 Windows DWM 直接平移窗口，避免逐帧 postMessage 造成滞后与阴影抖动
    private const uint WM_NCLBUTTONDOWN = 0x00A1;
    private const uint WM_WINDOWPOSCHANGING = 0x0046;
    private const uint WM_SIZE = 0x0005;
    private const int HTCAPTION = 2;
    private const int SnapThreshold = 18;    // 期望位置距屏幕边缘多少像素内短暂磁吸
    private const int ReleaseThreshold = 28; // 脱离后离该边缘多远才允许重新吸附

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    // 关闭系统最小化/最大化过渡动画：网页端已有平滑收起动画，
    // 禁用系统自带的窗口过渡可避免最小化时出现黑色阴影拖影
    private const int DWMWA_TRANSITIONS_FORCEDISABLE = 3;
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    private bool _dragging;
    // 拖动起点与短暂磁吸状态：吸附只在边缘带内生效，光标拖出即自然脱离，不使用锁
    private Point _dragStartCursor, _dragStartWindow;
    private readonly HashSet<int> _releasedEdgesX = new(), _releasedEdgesY = new(); // 本轮拖动中刚脱离的边缘线
    private int _activeEdgeX = int.MinValue, _activeEdgeY = int.MinValue;           // 当前吸附到的边缘线
    // 最小化淡出 / 恢复淡入：由宿主对整窗做透明度动画，避免只缩放网页时露出窗体深色底板形成黑影
    private readonly System.Windows.Forms.Timer _minTimer;
    private readonly System.Windows.Forms.Timer _restoreTimer;
    private int _minStep;
    private int _restoreStep;
    private bool _wasMinimized;

    public CountdownForm(bool startMinimized, bool noSandbox)
    {
        _startMinimized = startMinimized;
        _noSandbox = noSandbox;

        Text = "倒计时";
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Color.FromArgb(11, 16, 32); // 与默认主题底色一致，避免缩放/最小化露出黑底
        ShowInTaskbar = true;
        ClientSize = new Size(WinW, WinH);
        AutoScaleMode = AutoScaleMode.None;

        // 让窗体本身成为圆角，裁掉卡片圆角外露出的直角背景
        ApplyRoundedRegion();

        // 图标：与 exe 图标一致
        Icon? appIcon = null;
        var icoPath = Path.Combine(AppContext.BaseDirectory, "countdown.ico");
        if (File.Exists(icoPath))
        {
            try { appIcon = new Icon(icoPath); Icon = appIcon; } catch { }
        }

        // 任务栏通知区图标：程序一运行就显示，点击/双击恢复窗口
        _tray = new NotifyIcon
        {
            Icon = appIcon ?? SystemIcons.Application,
            Text = "桌面倒计时",
            Visible = true
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        // 自定义同风格托盘右键菜单（替代系统白色 ContextMenuStrip）
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            ShowTrayMenu();
        };

        if (_startMinimized) WindowState = FormWindowState.Minimized;

        Load += CountdownForm_Load;
        Shown += CountdownForm_Shown;
        FormClosing += CountdownForm_FormClosing;
        FormClosed += (_, _) => { _tray.Visible = false; _tray.Dispose(); };

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            DefaultBackgroundColor = Color.FromArgb(11, 16, 32)
        };
        Controls.Add(_webView);

        _minTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _minTimer.Tick += MinimizeTick;
        _restoreTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _restoreTimer.Tick += RestoreTick;

        // 某些 WebView2 运行时/系统组合下 renderer 沙箱会静默失效（页面永远不 ready），
        // 超时后在当前进程内以 --no-sandbox 重建 WebView2 并写降级标志；正常环境不触发。
        _readyWatchdog = new System.Windows.Forms.Timer { Interval = 3500 };
        _readyWatchdog.Tick += ReadyWatchdogTick;
    }

    private void ReadyWatchdogTick(object? sender, EventArgs e)
    {
        _readyWatchdog.Stop();
        if (_webReady || _noSandbox || IsDisposed) return;
        try
        {
            var flag = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopCountdown", "wv2-no-sandbox.flag");
            File.WriteAllText(flag, DateTime.Now.ToString("o"));
        }
        catch { }
        _noSandbox = true;
        _webReady = false;
        try { Controls.Remove(_webView); _webView.Dispose(); } catch { }
        var retry = new System.Windows.Forms.Timer { Interval = 800 };
        retry.Tick += (_, _) =>
        {
            retry.Stop();
            if (IsDisposed || !IsHandleCreated) return;
            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                Margin = Padding.Empty,
                DefaultBackgroundColor = Color.FromArgb(11, 16, 32)
            };
            Controls.Add(_webView);
            _ = LoadWebViewAsync();
        };
        retry.Start();
    }

    // 整窗淡出（约 200ms）：窗体、WebView2 与网页内容同步变透明，不露出深色底板
    private void StartMinimizeFade()
    {
        if (_minTimer.Enabled || WindowState == FormWindowState.Minimized) return;
        _restoreTimer.Stop();
        _minStep = 0;
        _minTimer.Start();
    }

    private void MinimizeTick(object? sender, EventArgs e)
    {
        _minStep++;
        double t = Math.Min(1.0, _minStep / 12.0);
        double ease = 1 - Math.Pow(1 - t, 2);
        Opacity = Math.Max(0.02, 1 - ease * 0.98);
        if (t >= 1)
        {
            _minTimer.Stop();
            WindowState = FormWindowState.Minimized;
            Opacity = 1.0; // 最小化后恢复，避免下次从托盘还原时仍半透明
        }
    }

    // 从托盘恢复：整窗约 200ms 平滑淡入，与最小化淡出对称，避免突然显示
    private void RestoreFromTray()
    {
        _minTimer.Stop();
        _restoreTimer.Stop();
        WindowState = FormWindowState.Normal;
        PlaceAtBottomRight();
        Opacity = 0.02;
        Show();
        _restoreStep = 0;
        _restoreTimer.Start();
        Activate();
        try { _ = _webView.ExecuteScriptAsync("window.onResume && window.onResume();"); } catch { }
    }

    private void RestoreTick(object? sender, EventArgs e)
    {
        _restoreStep++;
        double t = Math.Min(1.0, _restoreStep / 12.0);
        Opacity = Math.Max(0.02, 1 - Math.Pow(1 - t, 2));
        if (t >= 1)
        {
            _restoreTimer.Stop();
            Opacity = 1.0;
        }
    }

    // 在托盘图标附近弹出与程序同风格的深色圆角菜单
    private void ShowTrayMenu()
    {
        if (!IsHandleCreated || IsDisposed) return;
        // 关闭已打开的旧菜单，避免重复弹出叠加
        _trayMenu?.Close();
        var menu = new TrayMenuForm(
            RestoreFromTray,
            () => _ = CheckForUpdateAsync(force: true),
            ExitApp);
        _trayMenu = menu;
        menu.FormClosed += (_, _) => { if (ReferenceEquals(_trayMenu, menu)) _trayMenu = null; };
        var cursor = Cursor.Position;
        var wa = Screen.FromPoint(cursor).WorkingArea;
        int x = Math.Clamp(cursor.X - menu.Width / 2, wa.Left + 4, Math.Max(wa.Left + 4, wa.Right - menu.Width - 4));
        int y = Math.Clamp(cursor.Y - menu.Height - 6, wa.Top + 4, Math.Max(wa.Top + 4, wa.Bottom - menu.Height - 4));
        menu.Location = new Point(x, y);
        var filter = new OutsideClickFilter(menu);
        menu.FormClosed += (_, _) => Application.RemoveMessageFilter(filter);
        Application.AddMessageFilter(filter);
        menu.ShowFade();
    }

    private void ExitApp()
    {
        _allowClose = true;
        _tray.Visible = false;
        Close();
    }

    private void CountdownForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        _minTimer.Stop();
        _restoreTimer.Stop();
        _readyWatchdog.Stop();
        if (_allowClose) return;
        if (e.CloseReason is CloseReason.ApplicationExitCall or CloseReason.WindowsShutDown) return;

        // 页面已就绪时由 HTML 弹出与程序同风格的居中确认框，用户选择后回传 closeChoice
        if (_webReady)
        {
            e.Cancel = true;
            try { _ = _webView.ExecuteScriptAsync("window.showCloseDialog();"); } catch { }
        }
        else
        {
            // 页面尚未加载完成时的兜底，避免窗口关不掉
            var r = MessageBox.Show(
                "要退出程序吗？\n\n选择“是”：退出程序\n选择“否”：隐藏到任务栏托盘，程序继续运行\n选择“取消”：返回",
                "桌面倒计时",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question);
            if (r == DialogResult.Yes) { _allowClose = true; _tray.Visible = false; }
            else if (r == DialogResult.No) { e.Cancel = true; Hide(); }
            else e.Cancel = true;
        }
    }

    // 把窗体本身裁成圆角，去掉卡片圆角外露出的直角背景。
    // 半径 20 物理像素与 HTML 卡片 24px CSS（zoom .82 → 约 19.7px）对齐，避免双层圆角错位。
    private void ApplyRoundedRegion()
    {
        int r = 20;
        var path = new GraphicsPath();
        path.AddArc(0, 0, r, r, 180, 90);
        path.AddArc(WinW - r, 0, r, r, 270, 90);
        path.AddArc(WinW - r, WinH - r, r, r, 0, 90);
        path.AddArc(0, WinH - r, r, r, 90, 90);
        path.CloseFigure();
        Region = new Region(path);
    }

    // 贴到工作区右下角
    private void PlaceAtBottomRight()
    {
        var screen = Screen.FromHandle(Handle);
        if (screen == null) return;
        var wa = screen.WorkingArea;
        var x = wa.Right - Width;
        var y = wa.Bottom - Height;
        Location = new Point(Math.Max(wa.Left, x), Math.Max(wa.Top, y));
    }

    // 所有屏幕工作区的联合外接矩形：跨屏拖动时允许在屏幕之间自由通行，只限制最外圈
    private static Rectangle GetCombinedWorkingArea()
    {
        var rect = Rectangle.Empty;
        foreach (var s in Screen.AllScreens)
            rect = rect.IsEmpty ? s.WorkingArea : Rectangle.Union(rect, s.WorkingArea);
        return rect;
    }

    // 收集所有屏幕在该轴上的边缘线（含屏幕分界线与多屏最外圈），去重排序
    private static int[] CollectEdges(bool vertical, Rectangle outer)
    {
        var lines = new HashSet<int>();
        foreach (var s in Screen.AllScreens)
        {
            var wa = s.WorkingArea;
            if (vertical) { lines.Add(wa.Left); lines.Add(wa.Right); }
            else { lines.Add(wa.Top); lines.Add(wa.Bottom); }
        }
        if (vertical) { lines.Add(outer.Left); lines.Add(outer.Right); }
        else { lines.Add(outer.Top); lines.Add(outer.Bottom); }
        var arr = lines.ToArray();
        Array.Sort(arr);
        return arr;
    }

    // 单轴短暂磁吸：仅当期望位置落在边缘线 ±SnapThreshold 内才贴合；光标拖出该带即自然跟手，
    // 没有锁定状态，因此绝不会「吸上后拖不动」。刚脱离的边缘线短暂抑制重吸，避免跨屏时被拉回。
    private static int SnapAxis(int desired, int size, int[] edges, int outerMin, int outerMax,
        HashSet<int> released, int activeEdge, out int newActiveEdge)
    {
        if (activeEdge != int.MinValue &&
            Math.Abs(desired - activeEdge) > SnapThreshold &&
            Math.Abs(desired + size - activeEdge) > SnapThreshold)
        {
            released.Add(activeEdge);
            activeEdge = int.MinValue;
        }
        foreach (var e in released.ToArray())
            if (Math.Abs(desired - e) > ReleaseThreshold &&
                Math.Abs(desired + size - e) > ReleaseThreshold)
                released.Remove(e);

        int best = SnapThreshold + 1, snapped = desired, hit = int.MinValue;
        foreach (int e in edges)
        {
            if (released.Contains(e)) continue;
            int d1 = Math.Abs(desired - e);        // 窗口前缘贴线
            int d2 = Math.Abs(desired + size - e); // 窗口后缘贴线
            if (d1 < best) { best = d1; snapped = e; hit = e; }
            if (d2 < best) { best = d2; snapped = e - size; hit = e; }
        }
        if (best <= SnapThreshold)
        {
            newActiveEdge = hit;
            return snapped;
        }
        newActiveEdge = int.MinValue;
        return Math.Clamp(desired, outerMin, Math.Max(outerMin, outerMax - size));
    }

    // 按光标 1:1 期望位置做边缘短暂磁吸，并禁止窗口被拖出多屏可见区域
    private void ApplyDragSnap(int desiredX, int desiredY, out int x, out int y)
    {
        var outer = GetCombinedWorkingArea();
        var edgesX = CollectEdges(true, outer);
        var edgesY = CollectEdges(false, outer);
        int ax = _activeEdgeX, ay = _activeEdgeY;
        x = SnapAxis(desiredX, Width, edgesX, outer.Left, outer.Right, _releasedEdgesX, ax, out ax);
        y = SnapAxis(desiredY, Height, edgesY, outer.Top, outer.Bottom, _releasedEdgesY, ay, out ay);
        _activeEdgeX = ax;
        _activeEdgeY = ay;
    }

    // 拖动过程中根据光标位移计算位置，做短暂吸附并防止窗口被拖出多屏可见区域
    protected override void WndProc(ref Message m)
    {
        // 覆盖任务栏/Alt+Tab 等外部还原路径：从最小化恢复时同样走平滑淡入
        if (m.Msg == WM_SIZE)
        {
            int sizeType = m.WParam.ToInt32();
            if (sizeType == 1) _wasMinimized = true; // SIZE_MINIMIZED
            else if (_wasMinimized && !_restoreTimer.Enabled)
            {
                _wasMinimized = false;
                Opacity = 0.02;
                _restoreStep = 0;
                _restoreTimer.Start();
            }
        }
        if (m.Msg == WM_WINDOWPOSCHANGING && _dragging && WindowState == FormWindowState.Normal
            && m.LParam != IntPtr.Zero)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
            const uint SWP_NOMOVE = 0x0002;
            if ((wp.flags & SWP_NOMOVE) == 0)
            {
                var cursor = Cursor.Position;
                int desiredX = _dragStartWindow.X + (cursor.X - _dragStartCursor.X);
                int desiredY = _dragStartWindow.Y + (cursor.Y - _dragStartCursor.Y);
                ApplyDragSnap(desiredX, desiredY, out int x, out int y);
                int w = Width, h = Height;

                // 阻止系统拖动时触发 Aero Snap 改变窗口尺寸
                if (x != wp.x || y != wp.y || wp.cx != w || wp.cy != h)
                {
                    wp.x = x;
                    wp.y = y;
                    wp.cx = w;
                    wp.cy = h;
                    Marshal.StructureToPtr(wp, m.LParam, false);
                }
            }
        }
        base.WndProc(ref m);
    }

    private void CountdownForm_Shown(object? sender, EventArgs e)
    {
        // 最小化启动时不要因为定位而闪现/还原
        if (_startMinimized)
        {
            WindowState = FormWindowState.Minimized;
            return;
        }
        if (WindowState != FormWindowState.Minimized) PlaceAtBottomRight();
    }

    // 处理网页发来的窗口控制消息（消息可能不在 UI 线程，统一 Invoke 回去）
    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var raw = e.WebMessageAsJson.Trim();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var type = root.GetProperty("type").GetString();

            if (type == "dragStart")
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    ReleaseCapture();
                    GetCursorPos(out var pt);
                    var lParam = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
                    _dragStartCursor = new Point(pt.X, pt.Y);
                    _dragStartWindow = Location;
                    _releasedEdgesX.Clear();
                    _releasedEdgesY.Clear();
                    _activeEdgeX = _activeEdgeY = int.MinValue;
                    _dragging = true;
                    try { SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, lParam); }
                    finally { _dragging = false; }
                }));
                return;
            }

            // 兼容旧版网页的增量拖拽消息（不再使用）
            if (type == "drag") return;

            if (type == "openUrl")
            {
                var url = root.GetProperty("url").GetString();
                if (!string.IsNullOrEmpty(url))
                    BeginInvoke(new Action(() => OpenUrl(url!)));
                return;
            }

            if (type == "setAutoStart")
            {
                var enabled = root.GetProperty("enabled").GetBoolean();
                BeginInvoke(new Action(() => SetAutoStart(enabled)));
                return;
            }

            if (type == "ready")
            {
                BeginInvoke(new Action(async () =>
                {
                    _readyWatchdog.Stop();
                    _webReady = true;
                    await _webView.ExecuteScriptAsync("window.setAppVersion(" + JsonSerializer.Serialize(AppVersion) + ");");
                    var autoStart = IsAutoStartEnabled() ? "true" : "false";
                    await _webView.ExecuteScriptAsync("window.setAutoStartState(" + autoStart + ");");
                    await CheckForUpdateAsync();
                }));
                return;
            }

            if (type == "closeChoice")
            {
                var choice = root.GetProperty("choice").GetString();
                BeginInvoke(new Action(() =>
                {
                    if (choice == "exit")
                    {
                        _allowClose = true;
                        _tray.Visible = false;
                        Close();
                    }
                    else if (choice == "hide")
                    {
                        Hide();
                    }
                    // cancel：HTML 已关闭弹窗，窗口保持原样
                }));
                return;
            }

            if (type == "shutdown")
            {
                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        // 10 秒缓冲：给出系统关机提示，也允许用户用 shutdown /a 撤销
                        var p = Process.Start(new ProcessStartInfo("shutdown", "/s /t 10")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (p == null) throw new Exception("无法启动关机命令");
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            _ = _webView.ExecuteScriptAsync("window.showToast(" +
                                JsonSerializer.Serialize("关机失败：" + ex.Message) + ");");
                        }
                        catch { }
                    }
                }));
                return;
            }

            if (type == "checkUpdate")
            {
                BeginInvoke(new Action(async () => { await CheckForUpdateAsync(force: true); }));
                return;
            }

            if (type == "downloadUpdate")
            {
                var url = root.GetProperty("url").GetString();
                if (!string.IsNullOrEmpty(url))
                {
                    _downloadCts?.Cancel();
                    var cts = new CancellationTokenSource();
                    _downloadCts = cts;
                    _ = Task.Run(() => DownloadUpdateAsync(url!, cts.Token));
                }
                return;
            }

            if (type == "cancelDownload")
            {
                _downloadCts?.Cancel();
                return;
            }

            BeginInvoke(new Action(() =>
            {
                switch (type)
                {
                    case "close": Close(); break; // FormClosing 里询问“退出/隐藏到托盘”
                    case "min": StartMinimizeFade(); break;
                    case "max":
                        WindowState = WindowState == FormWindowState.Maximized
                            ? FormWindowState.Normal
                            : FormWindowState.Maximized;
                        break;
                }
            }));
        }
        catch { }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // ===== 开机自启：与应用内开关、安装时选项共用同一个 HKCU Run 项 =====
    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            var value = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrEmpty(value)
                && value.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }

    private static void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key == null) return;
            if (enabled)
            {
                var exe = Application.ExecutablePath;
                key.SetValue(RunValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(RunValueName, false);
            }
        }
        catch { }
    }

    // ===== 自动更新：检查 Release，发现新版后由用户确认下载安装（不跳转 Release 页） =====
    private async Task CheckForUpdateAsync(bool force = false)
    {
        try
        {
            if (!force && !ShouldCheckUpdate()) return;

            var json = await _http.GetStringAsync(ApiLatest);
            MarkChecked();

            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";

            // 从 Release assets 中找到安装包直链
            var assetUrl = "";
            if (doc.RootElement.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (name.StartsWith("desktop-countdown-setup-", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        assetUrl = asset.GetProperty("browser_download_url").GetString() ?? "";
                        break;
                    }
                }
            }

            if (!string.IsNullOrEmpty(tag) && IsNewer(tag, AppVersion))
            {
                _pendingUpdateTag = tag;
                var auto = force ? "true" : "false";
                var script = "window.showUpdateAvailable(" +
                             JsonSerializer.Serialize(tag) + "," +
                             JsonSerializer.Serialize(assetUrl) + "," + auto + ");";
                await _webView.ExecuteScriptAsync(script);
            }
            else if (force)
            {
                await _webView.ExecuteScriptAsync("window.showNoUpdate();");
            }
        }
        catch { /* 离线或接口失败时静默 */ }
    }

    private void ReportDownloadProgress(int pct, string text)
    {
        try
        {
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                try
                {
                    _ = _webView.ExecuteScriptAsync("window.updateDownloadProgress(" + pct + "," +
                        JsonSerializer.Serialize(text) + ");");
                }
                catch { }
            }));
        }
        catch { }
    }

    private void ReportDownloadCancelled()
    {
        try
        {
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                try { _ = _webView.ExecuteScriptAsync("window.updateDownloadCancelled();"); }
                catch { }
            }));
        }
        catch { }
    }

    private void ReportDownloadFailed(string msg)
    {
        try
        {
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                try
                {
                    _ = _webView.ExecuteScriptAsync("window.updateDownloadFailed(" +
                        JsonSerializer.Serialize(msg) + ");");
                }
                catch { }
            }));
        }
        catch { }
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return Math.Round(bytesPerSec) + " B/s";
        if (bytesPerSec < 1024 * 1024) return (bytesPerSec / 1024).ToString("0.#") + " KB/s";
        return (bytesPerSec / (1024 * 1024)).ToString("0.##") + " MB/s";
    }

    private async Task DownloadUpdateAsync(string url, CancellationToken ct)
    {
        var tag = string.IsNullOrEmpty(_pendingUpdateTag) ? "latest" : _pendingUpdateTag;
        var path = Path.Combine(Path.GetTempPath(), "desktop-countdown-setup-" + tag + ".exe");
        try
        {
            ReportDownloadProgress(0, "正在连接…");

            long readTotal = 0;
            using (var response = await _downloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? 0;
                await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[81920];
                var lastSample = Environment.TickCount64;
                long sampleBytes = 0;
                double smoothSpeed = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), ct);
                    if (read == 0) break;
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    sampleBytes += read;

                    var now = Environment.TickCount64;
                    var elapsed = now - lastSample;
                    if (elapsed >= 300)
                    {
                        var inst = sampleBytes * 1000.0 / elapsed;
                        smoothSpeed = smoothSpeed <= 0 ? inst : smoothSpeed * 0.45 + inst * 0.55;
                        sampleBytes = 0;
                        lastSample = now;
                        var pct = total > 0 ? (int)Math.Min(100, readTotal * 100 / total) : 0;
                        var speed = FormatSpeed(smoothSpeed);
                        ReportDownloadProgress(pct, total > 0
                            ? "正在下载… " + pct + "% · " + speed
                            : "正在下载… " + speed);
                    }
                }
                await fs.FlushAsync(ct);
            }

            if (readTotal < 1024 * 1024) throw new Exception("下载文件过小，请重试");
            var sig = new byte[2];
            using (var check = File.OpenRead(path))
            {
                if (check.Read(sig, 0, 2) != 2) throw new Exception("下载文件不完整");
            }
            if (sig[0] != (byte)'M' || sig[1] != (byte)'Z') throw new Exception("下载文件不是有效的安装程序");

            ReportDownloadProgress(100, "下载完成，正在启动安装…");
            await Task.Delay(400, ct);
            _allowClose = true;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            BeginInvoke(new Action(() => Close()));
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            ReportDownloadCancelled();
        }
        catch (Exception ex)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            ReportDownloadFailed(ex.Message);
        }
    }

    private static bool ShouldCheckUpdate()
    {
        try
        {
            if (!File.Exists(UpdateStatePath)) return true;
            var last = long.Parse(File.ReadAllText(UpdateStatePath));
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - last > 24L * 3600 * 1000;
        }
        catch { return true; }
    }

    private static void MarkChecked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UpdateStatePath)!);
            File.WriteAllText(UpdateStatePath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
        }
        catch { }
    }

    private static bool IsNewer(string remoteTag, string local)
    {
        static string Norm(string s) => s.TrimStart('v', 'V');
        var a = Norm(remoteTag).Split('.');
        var b = Norm(local).Split('.');
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            int.TryParse(i < a.Length ? a[i] : "0", out var x);
            int.TryParse(i < b.Length ? b[i] : "0", out var y);
            if (x != y) return x > y;
        }
        return false;
    }

    // 递归复制目录（用于首次迁移旧 profile 到 LocalAppData）
    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
        {
            var name = Path.GetFileName(f);
            try { File.Copy(f, Path.Combine(dst, name), true); } catch { }
        }
        foreach (var d in Directory.GetDirectories(src))
        {
            var name = Path.GetFileName(d);
            try { CopyDirectory(d, Path.Combine(dst, name)); } catch { }
        }
    }

    private void CountdownForm_Load(object? sender, EventArgs e)
    {
        // 句柄已创建，这里再设一次，避免 WinForms 在 Show 时把构造阶段的最小化状态还原
        if (_startMinimized) WindowState = FormWindowState.Minimized;
        int disableTransitions = 1;
        try { DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLE, ref disableTransitions, sizeof(int)); }
        catch { }
        _ = LoadWebViewAsync();
    }

    private async Task LoadWebViewAsync()
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var htmlPath = Path.Combine(baseDir, "countdown.html");
            if (!File.Exists(htmlPath))
            {
                MessageBox.Show("未找到 countdown.html，请确认它与程序在同一目录。", "倒计时",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Close();
                return;
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userData = Path.Combine(localAppData, "DesktopCountdown", "profile-countdown");
            if (!Directory.Exists(userData))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(userData)!);
                var oldProfile = Path.Combine(baseDir, "profile-countdown");
                if (Directory.Exists(oldProfile)) CopyDirectory(oldProfile, userData);
            }

            _readyWatchdog.Start();
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = _noSandbox ? "--no-sandbox" : ""
            };
            var env = await CoreWebView2Environment.CreateAsync(
                userDataFolder: userData, options: options);
            await _webView.EnsureCoreWebView2Async(env);

            var settings = _webView.CoreWebView2.Settings;
            settings.IsStatusBarEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsZoomControlEnabled = false;

            _webView.CoreWebView2.WebMessageReceived += OnWebMessage;
            // 页面就绪由 JS 主动发 ready 消息确认（NavigationCompleted 的 IsSuccess 在 file:// 下可能为 false）
            _webView.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
        }
        catch (Exception ex)
        {
            MessageBox.Show("启动失败：" + ex.Message, "倒计时",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

// 与程序同风格的深色圆角托盘菜单，替代系统白色右键菜单
internal sealed class TrayMenuForm : Form
{
    private const int W = 168, H = 142, Radius = 14;
    private static readonly string[] Labels = { "显示窗口", "检查更新", "退出" };
    private static readonly int[] ItemTop = { 8, 42, 88 };
    private const int ItemH = 34;
    private readonly Action[] _actions;
    private readonly System.Windows.Forms.Timer _fade;
    private readonly long _openedAt = Environment.TickCount64;
    private LowLevelMouseProc? _hookProc;
    private IntPtr _hook;
    private int _hover = -1;

    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct HookPoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public HookPoint pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hHook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hHook, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    public TrayMenuForm(Action onShow, Action onUpdate, Action onExit)
    {
        _actions = new[] { onShow, onUpdate, onExit };
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        // 置顶弹出，确保程序在后台时也能显示在其它窗口与任务栏之上
        TopMost = true;
        BackColor = Color.FromArgb(11, 16, 32);
        ClientSize = new Size(W, H);
        DoubleBuffered = true;
        // 用 Region 裁圆角，避免透明背景在部分 WinForms 环境下抛异常
        Region = new Region(RoundedRect(0, 0, W, H, Radius));

        _fade = new System.Windows.Forms.Timer { Interval = 12 };
        _fade.Tick += (_, _) =>
        {
            Opacity = Math.Min(1.0, Opacity + 0.18);
            if (Opacity >= 1.0) _fade.Stop();
        };
        MouseMove += (_, e) =>
        {
            int idx = HitTest(e.Location);
            if (idx != _hover) { _hover = idx; Invalidate(); }
        };
        MouseLeave += (_, _) => { _hover = -1; Invalidate(); };
        MouseClick += (_, e) =>
        {
            int idx = HitTest(e.Location);
            Close();
            if (idx >= 0 && idx < _actions.Length) _actions[idx]();
        };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }

    public void ShowFade()
    {
        Opacity = 0.15;
        Show();
        _fade.Start();
        // 安装低级鼠标钩子：只在真正按下菜单外的鼠标时收起，不依赖焦点或按键轮询
        _hookProc = OnGlobalMouseDown;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _hookProc, GetModuleHandle(null), 0);
    }

    protected override bool ShowWithoutActivation => true;

    private IntPtr OnGlobalMouseDown(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero &&
            (wParam == (IntPtr)WM_LBUTTONDOWN || wParam == (IntPtr)WM_RBUTTONDOWN))
        {
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (Environment.TickCount64 - _openedAt > 200 && !IsDisposed && Visible)
            {
                var p = new Point(data.pt.X, data.pt.Y);
                if (!Bounds.Contains(p))
                {
                    try { BeginInvoke(new Action(Close)); } catch { }
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _fade.Stop();
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        _hookProc = null;
        base.OnFormClosed(e);
    }

    private static int HitTest(Point p)
    {
        if (p.X < 0 || p.X > W) return -1;
        for (int i = 0; i < ItemTop.Length; i++)
            if (p.Y >= ItemTop[i] && p.Y < ItemTop[i] + ItemH) return i;
        return -1;
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        path.AddArc(x, y, r * 2, r * 2, 180, 90);
        path.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        path.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        // 卡片渐变底（呼应程序 --bg1 / --bg2）
        using (var bg = new LinearGradientBrush(new Point(0, 0), new Point(W, H),
                   Color.FromArgb(255, 17, 26, 53), Color.FromArgb(255, 11, 16, 32)))
            g.FillRectangle(bg, 0, 0, W, H);
        using (var border = new Pen(Color.FromArgb(62, 140, 175, 255), 1f))
            g.DrawPath(border, RoundedRect(0.5f, 0.5f, W - 1, H - 1, Radius - 0.5f));

        // 顶部柔光
        using (var glow = new LinearGradientBrush(new Point(0, 0), new Point(0, 40),
                   Color.FromArgb(28, 91, 108, 255), Color.FromArgb(0, 91, 108, 255)))
            g.FillRectangle(glow, 0, 0, W, 40);

        using var font = new Font("Microsoft YaHei UI", 10.5f);
        for (int i = 0; i < Labels.Length; i++)
        {
            int top = ItemTop[i];
            if (i == _hover)
            {
                using var hp = RoundedRect(6, top, W - 12, ItemH, 10);
                using var hg = new LinearGradientBrush(new Point(6, top), new Point(W - 6, top + ItemH),
                    i == 2 ? Color.FromArgb(70, 255, 110, 130) : Color.FromArgb(85, 91, 108, 255),
                    i == 2 ? Color.FromArgb(45, 220, 70, 100) : Color.FromArgb(55, 34, 211, 238));
                g.FillPath(hg, hp);
            }
            DrawItemIcon(g, i, 20, top + ItemH / 2f,
                i == 2 ? Color.FromArgb(255, 255, 165, 178) : Color.FromArgb(235, 232, 240, 255));
            using var brush = new SolidBrush(i == 2 ? Color.FromArgb(255, 255, 170, 182) : Color.FromArgb(255, 242, 245, 255));
            g.DrawString(Labels[i], font, brush, 38, top + (ItemH - 18) / 2f);
        }

        using (var sep = new Pen(Color.FromArgb(42, 255, 255, 255), 1f))
            g.DrawLine(sep, 12, 81, W - 12, 81);
    }

    private static void DrawItemIcon(Graphics g, int index, float cx, float cy, Color color)
    {
        using var pen = new Pen(color, 1.5f);
        using var brush = new SolidBrush(color);
        switch (index)
        {
            case 0: // 显示窗口：圆角方框 + 右下小点
                using (var p = RoundedRect(cx - 6, cy - 6, 12, 12, 2.5f)) g.DrawPath(pen, p);
                g.FillEllipse(brush, cx + 3, cy + 3, 2.5f, 2.5f);
                break;
            case 1: // 检查更新：圆弧 + 箭头
                g.DrawArc(pen, cx - 6, cy - 6, 12, 12, 35, 285);
                g.FillPolygon(brush, new[] {
                    new PointF(cx + 5, cy - 6), new PointF(cx + 8, cy - 2), new PointF(cx + 2, cy - 2) });
                break;
            case 2: // 退出：电源符号
                g.DrawArc(pen, cx - 5.5f, cy - 5.5f, 11, 11, 135, 270);
                g.DrawLine(pen, cx, cy - 7f, cx, cy - 1f);
                break;
        }
    }
}

// 点击菜单外部时自动收起
internal sealed class OutsideClickFilter : IMessageFilter
{
    private readonly Form _menu;
    private readonly long _openedAt = Environment.TickCount64;
    public OutsideClickFilter(Form menu) => _menu = menu;

    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg is 0x0201 or 0x0204 or 0x00A1) // WM_LBUTTONDOWN / WM_RBUTTONDOWN / WM_NCLBUTTONDOWN
        {
            if (Environment.TickCount64 - _openedAt < 220) return false;
            if (!_menu.IsDisposed && _menu.Visible && !_menu.Bounds.Contains(Cursor.Position))
                _menu.Close();
        }
        return false;
    }
}
