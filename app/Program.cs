using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CountdownApp;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var startMinimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        Application.Run(new CountdownForm(startMinimized));
    }
}

internal sealed class CountdownForm : Form
{
    private const string AppVersion = "1.3";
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

    static CountdownForm()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("desktop-countdown/" + AppVersion);
        _downloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd("desktop-countdown/" + AppVersion);
    }

    private readonly WebView2 _webView;
    private readonly NotifyIcon _tray;
    private readonly bool _startMinimized;
    private bool _allowClose;
    private bool _webReady;

    // 窗口尺寸（与 HTML 卡片一致，无边框）
    private const int WinW = 364;
    private const int WinH = 271;

    // 原生标题栏拖动：让 Windows DWM 直接平移窗口，避免逐帧 postMessage 造成滞后与阴影抖动
    private const uint WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    public CountdownForm(bool startMinimized)
    {
        _startMinimized = startMinimized;

        Text = "倒计时";
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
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
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("显示窗口", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("检查更新", null, async (_, _) => await CheckForUpdateAsync(force: true));
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = trayMenu;

        if (_startMinimized) WindowState = FormWindowState.Minimized;

        Load += CountdownForm_Load;
        Shown += CountdownForm_Shown;
        FormClosing += CountdownForm_FormClosing;
        FormClosed += (_, _) => { _tray.Visible = false; _tray.Dispose(); };

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            DefaultBackgroundColor = Color.Transparent
        };
        Controls.Add(_webView);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        PlaceAtBottomRight();
        Activate();
    }

    private void ExitApp()
    {
        _allowClose = true;
        _tray.Visible = false;
        Close();
    }

    private void CountdownForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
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
    private void ApplyRoundedRegion()
    {
        int r = 18;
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
                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, lParam);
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

            if (type == "checkUpdate")
            {
                BeginInvoke(new Action(async () => { await CheckForUpdateAsync(force: true); }));
                return;
            }

            if (type == "downloadUpdate")
            {
                var url = root.GetProperty("url").GetString();
                if (!string.IsNullOrEmpty(url))
                    _ = Task.Run(() => DownloadUpdateAsync(url!));
                return;
            }

            BeginInvoke(new Action(() =>
            {
                switch (type)
                {
                    case "close": Close(); break; // FormClosing 里询问“退出/隐藏到托盘”
                    case "min": WindowState = FormWindowState.Minimized; break;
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

    private async Task DownloadUpdateAsync(string url)
    {
        try
        {
            var tag = string.IsNullOrEmpty(_pendingUpdateTag) ? "latest" : _pendingUpdateTag;
            var path = Path.Combine(Path.GetTempPath(), "desktop-countdown-setup-" + tag + ".exe");
            ReportDownloadProgress(0, "正在连接…");

            long readTotal = 0;
            using (var response = await _downloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? 0;
                await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                await using var stream = await response.Content.ReadAsStreamAsync();
                var buffer = new byte[81920];
                var lastPct = -1;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read == 0) break;
                    await fs.WriteAsync(buffer.AsMemory(0, read));
                    readTotal += read;
                    if (total > 0)
                    {
                        var pct = (int)Math.Min(100, readTotal * 100 / total);
                        if (pct != lastPct && (pct - lastPct >= 2 || pct == 100))
                        {
                            lastPct = pct;
                            ReportDownloadProgress(pct, "正在下载… " + pct + "%");
                        }
                    }
                }
                await fs.FlushAsync();
            }

            if (readTotal < 1024 * 1024) throw new Exception("下载文件过小，请重试");
            var sig = new byte[2];
            using (var check = File.OpenRead(path))
            {
                if (check.Read(sig, 0, 2) != 2) throw new Exception("下载文件不完整");
            }
            if (sig[0] != (byte)'M' || sig[1] != (byte)'Z') throw new Exception("下载文件不是有效的安装程序");

            ReportDownloadProgress(100, "下载完成，正在启动安装…");
            await Task.Delay(400);
            _allowClose = true;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            BeginInvoke(new Action(() => Close()));
        }
        catch (Exception ex)
        {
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

    private async void CountdownForm_Load(object? sender, EventArgs e)
    {
        try
        {
            // 句柄已创建，这里再设一次，避免 WinForms 在 Show 时把构造阶段的最小化状态还原
            if (_startMinimized) WindowState = FormWindowState.Minimized;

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

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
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
