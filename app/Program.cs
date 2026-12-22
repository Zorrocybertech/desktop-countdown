using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CountdownApp;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new CountdownForm());
    }
}

internal sealed class CountdownForm : Form
{
    private readonly WebView2 _webView;

    // 窗口外框尺寸（与旧版浏览器一致）
    private const int WinW = 364;
    private const int WinH = 271;

    public CountdownForm()
    {
        Text = "倒计时";
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = true;
        ClientSize = new Size(WinW, WinH);
        AutoScaleMode = AutoScaleMode.None;

        // 让窗体本身成为圆角，裁掉卡片圆角外露出的直角背景
        ApplyRoundedRegion();

        // 图标：与 exe 图标一致
        var icoPath = Path.Combine(AppContext.BaseDirectory, "countdown.ico");
        if (File.Exists(icoPath))
        {
            Icon = new Icon(icoPath);
        }

        Load += CountdownForm_Load;
        Shown += CountdownForm_Shown;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            DefaultBackgroundColor = Color.Transparent
        };
        Controls.Add(_webView);
    }

    // 把窗体本身裁成圆角，去掉卡片圆角外露出的直角背景。
    // 半径取 20px，与 HTML 卡片视觉圆角(border-radius:22px * zoom .82 ≈ 18px)接近。
    private void ApplyRoundedRegion()
    {
        int r = 18;
        var path = new GraphicsPath();
        path.AddArc(0, 0, r, r, 180, 90);                    // 左上
        path.AddArc(WinW - r, 0, r, r, 270, 90);             // 右上
        path.AddArc(WinW - r, WinH - r, r, r, 0, 90);        // 右下
        path.AddArc(0, WinH - r, r, r, 90, 90);              // 左下
        path.CloseFigure();
        Region = new Region(path);
    }

    // 用窗口真实外框尺寸贴到工作区右下角，避免标题栏/边框导致内容被裁
    private void PlaceAtBottomRight()
    {
        var primary = Screen.FromHandle(Handle);
        if (primary == null) return;
        var wa = primary.WorkingArea;
        // Width/Height 是含标题栏和边框的外框尺寸
        var x = wa.Right - Width;
        var y = wa.Bottom - Height;
        Location = new Point(Math.Max(wa.Left, x), Math.Max(wa.Top, y));
    }

    private void CountdownForm_Shown(object? sender, EventArgs e)
    {
        // 句柄与 DPI 已就绪时再定位一次，确保精确贴合
        PlaceAtBottomRight();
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

            if (type == "drag")
            {
                // 拖动：按当前 DPI 缩放把 CSS 像素换算成物理像素
                var dx = root.GetProperty("dx").GetDouble();
                var dy = root.GetProperty("dy").GetDouble();
                var g = CreateGraphics();
                float sx = g.DpiX / 96f, sy = g.DpiY / 96f;
                g.Dispose();
                BeginInvoke(new Action(() =>
                {
                    var p = Location;
                    Location = new Point(
                        p.X + (int)Math.Round(dx * sx),
                        p.Y + (int)Math.Round(dy * sy));
                }));
                return;
            }

            BeginInvoke(new Action(() =>
            {
                switch (type)
                {
                    case "close": Close(); break;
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
            var baseDir = AppContext.BaseDirectory;
            var htmlPath = Path.Combine(baseDir, "countdown.html");
            if (!File.Exists(htmlPath))
            {
                MessageBox.Show("未找到 countdown.html，请确认它与程序在同一目录。", "倒计时",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Close();
                return;
            }

            // 用户数据放 LocalAppData：安装到 Program Files 后普通用户仍有写权限。
            // 首次运行时若 exe 同目录存在旧 profile（旧版本地数据），整目录迁移过去，
            // 保留用户已设置的下班时间/主题。
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userData = Path.Combine(localAppData, "DesktopCountdown", "profile-countdown");
            if (!Directory.Exists(userData))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(userData)!);
                var oldProfile = Path.Combine(baseDir, "profile-countdown");
                if (Directory.Exists(oldProfile))
                {
                    CopyDirectory(oldProfile, userData);
                }
            }

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            await _webView.EnsureCoreWebView2Async(env);

            var settings = _webView.CoreWebView2.Settings;
            settings.IsStatusBarEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsZoomControlEnabled = false;

            _webView.CoreWebView2.WebMessageReceived += OnWebMessage;
            _webView.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
        }
        catch (Exception ex)
        {
            MessageBox.Show("启动失败：" + ex.Message, "倒计时",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
