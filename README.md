# 桌面倒计时（Desktop Countdown）

一个贴在桌面右下角的倒计时小工具，采用 macOS 风格无边框窗口，可固定到 Windows 任务栏。

## 下载安装

到 [Releases 页面](https://github.com/Zorrocybertech/desktop-countdown/releases) 下载最新安装包，双击安装即可。安装包已内置 .NET 运行时，并在检测到缺少 WebView2 时自动安装；安装过程会创建桌面快捷方式（可选）和开始菜单项，可选择开机自启，可在设置中卸载。开机自启也可在程序的齿轮设置面板中随时开启/关闭。当前最新版本为 v1.3。

## 功能

- 倒计时到每天的下班时间（默认 17:40），首次启动可设置，之后自动按当天日期计算
- 顶栏齿轮可随时重新设置下班时间（仅时:分）
- macOS 风格彩色窗口按钮：黄色最小化、红色关闭；按住顶栏空白处可拖动窗口
- 主题圆点切换配色；点击目标时间可直接修改
- 进度条从 100% 递减到 0%，带 0/25/50/75/100% 刻度
- 到点后显示满屏礼花庆祝动画，可点击「继续倒计时」滚动到下一次
- 任务栏通知区常驻图标；点击关闭时可选择退出或隐藏到托盘，之后可从托盘恢复
- 开机自启：安装时可勾选，之后也可在齿轮设置面板中随时开启/关闭；最小化启动，可在任务管理器「启动应用」中关闭
- 设置面板（齿轮）显示当前版本号，支持手动检查更新；启动时自动检查 GitHub 新版本（每 24 小时最多一次），发现新版后弹出确认，确认即直接下载安装包，带可视化进度，下载完成后自动启动安装；离线时静默跳过

## 更新日志

### v1.3

**新增 / 优化**
- 关闭确认改为与程序同风格的居中弹窗（隐藏到托盘 / 退出程序 / 取消），取代系统 MessageBox
- 目标时间行改为蓝青渐变高亮胶囊条，更醒目
- 顶栏整体上移，卡片布局更紧凑
- 按钮点击、页面切换、主题切换加入平滑渐变过渡（主题色 0.4s 插值、面板淡入淡出与轻微缩放、按压反馈）
- 窗口拖动改为 Windows 原生标题栏拖动，跟手且无重绘抖动
- 删去到点庆祝层与关闭确认弹窗中多余的提示语

**修复**
- 修复 `file://` 下 `NavigationCompleted.IsSuccess` 为 false 导致页面就绪状态、版本号与开机自启状态未推送、关闭确认回退系统弹窗的问题（改由页面主动发送 `ready` 消息）
- 修复设置页时间输入框中时间文字因日历图标占位而偏左的问题，图标改为绝对定位使文字真正居中
- 修复拖动窗口慢于鼠标（`zoom:.82` 位移偏差 + 逐帧消息积压）以及拖动时阴影/画面抖动的问题

### v1.2

**新增 / 优化**
- 设置面板增加「检查更新」按钮与当前版本号显示
- 发现新版本后不再跳转 Release 页，改为应用内确认 → 直接下载安装包 → 可视化下载进度 → 完成后自动启动安装
- 到点礼花改为铺满整个窗口，粒子一开始就散布全屏
- 设置面板重构为独立完整页面，解决首页顶栏按钮浮在面板上方的问题

**修复**
- 修复礼花只出现在窗口左上角小区域的问题：canvas 未显式设置 `width/height:100%`，固有尺寸 300×150 与布局尺寸互相锁定
- 修复设置页内部按钮在纵向 flex 中被拉伸成竖条的问题

### v1.1

**新增 / 优化**
- 任务栏通知区常驻托盘图标，支持双击/右键恢复、检查更新与退出
- 点击关闭时可选择「退出程序」或「隐藏到托盘」，隐藏后程序继续运行
- 开机自启：安装时可勾选，设置面板内也可随时开关，共用同一个 HKCU Run 项；支持 `--minimized` 静默启动
- 自动检查 GitHub 新版本（每 24 小时最多一次），发现新版后提示并可打开 Release 页
- Inno Setup 安装程序：内置 .NET 运行时、按需引导安装 WebView2、桌面/开始菜单快捷方式与卸载

**修复**
- 修复无边框窗口圆角外露出直角背景的问题（通过 `GraphicsPath` + `Region` 裁圆角）
- 修复安装到 Program Files 后浏览器 profile 无写权限导致启动失败的问题：数据目录迁移至 `%LOCALAPPDATA%\DesktopCountdown\profile-countdown`，并自动迁移旧设置

### v1.0

- 首次发布：.NET 9 WinForms + WebView2 独立 exe，macOS 风格无边框圆角窗口，自动贴在桌面右下角（任务栏上方、屏幕右侧）
- 彩色最小化/关闭按钮（关闭在右）、顶栏拖动、主题切换、按住顶栏可拖动窗口
- 首次启动设置下班时间，之后不再弹出；齿轮可随时重设并支持取消；点击目标时间可临时改时间；默认 17:40
- 进度条从 100% 递减到 0%，带 0/25/50/75/100% 刻度；到点满屏礼花庆祝并可继续倒计时
- 用户设置保存在 `%LOCALAPPDATA%\DesktopCountdown\profile-countdown`

## 技术栈

- .NET 9 WinForms + WebView2（C# 宿主窗口）
- 单文件 HTML/CSS/JS 界面（`countdown.html`）
- 窗口圆角通过 `GraphicsPath` + `Region` 实现
- 托盘图标用 `NotifyIcon`；更新检查用 `HttpClient` 调 GitHub Releases API

## 目录结构

```
countdown-desktop/
├── countdown.html      # 界面（核心）
├── countdown.ico       # 图标
├── app/
│   ├── Program.cs      # WinForms 宿主：窗口/定位/圆角/与原生的通信
│   └── app.csproj      # .NET 项目配置
├── setup/
│   └── installer.iss   # Inno Setup 安装脚本（Release 安装包由此生成）
└── README.md
```

> 说明：仓库中 intentionally 不包含 `profile-countdown/`（浏览器 profile，含本机设置与缓存）、`dist/`、`out/`（编译产物）以及历史遗留的启动/打包脚本。这些是本地运行产物，不属于源码。

## 构建

需要 **.NET 9 SDK** 和 **WebView2 Runtime**（Windows 11 及较新 Windows 10 通常已内置）。

```bash
cd app
dotnet publish -c Release -o ../out
```

产物 `out/桌面倒计时.exe` 需要与 `countdown.html`、`countdown.ico` 放在同一目录才能运行。

生成免装 .NET 的单文件版本（用于安装包）：

```bash
cd app
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ../out-sc
```

用户数据（下班时间、主题）保存在 `%LOCALAPPDATA%\DesktopCountdown\profile-countdown`，安装到 Program Files 后也能正常写入。

## 运行环境

- Windows 10 / 11
- Microsoft Edge WebView2 Runtime（安装包会在缺少时引导安装）
- 从源码构建需要 .NET 9 SDK；使用 Release 安装包无需另外安装 .NET
