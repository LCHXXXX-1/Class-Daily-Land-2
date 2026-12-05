using ClassDailyLand2.Core;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WinForms = System.Windows.Forms;

namespace ClassDailyLand2.App.Tray;

/// <summary>
/// 托盘：左键开设置，右键弹出 WPF 原生菜单（Win11 样式）。
/// WPF 没有原生托盘，用框架自带的 WinForms NotifyIcon（不引第三方库）。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    readonly WinForms.NotifyIcon _notify;
    readonly Logger? _log;

    bool _mainChecked;
    bool _islandChecked;
    bool _subChecked;

    public event Action<bool>? MainToggled;
    public event Action<bool>? IslandToggled;
    public event Action<bool>? SubToggled;
    public event Action? SettingsRequested;

    /// <summary>托盘「检查更新」。</summary>
    public event Action? CheckUpdateRequested;
    public event Action? ExitRequested;

    /// <summary>插件注册的托盘菜单项（排在「设置」与「退出」之间）。每次弹菜单时现取。</summary>
    public Func<IReadOnlyList<ClassDailyLand2.Plugin.TrayActionSpec>>? PluginActions { get; set; }

    public TrayIcon(Logger? log = null)
    {
        _log = log;
        // 自己 new 的 Icon 句柄：NotifyIcon 不负责释放它，Dispose 里要自己收（否则每次运行漏一个 GDI 句柄）
        _trayIcon = LoadIcon(out var iconNote);
        log?.Info($"[托盘] 图标：{iconNote}");

        _notify = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "班级日常 ClassDailyLand2",
            Visible = true,
        };

        _notify.MouseUp += OnMouseUp;
    }

    void OnMouseUp(object? sender, WinForms.MouseEventArgs e)
    {
        if (e.Button == WinForms.MouseButtons.Left)
        {
            SettingsRequested?.Invoke();
            return;
        }

        if (e.Button == WinForms.MouseButtons.Right)
            ShowMenu();
    }

    void ShowMenu()
    {
        var app = Application.Current;
        if (app is null) return;

        app.Dispatcher.Invoke(() =>
        {
            var menu = BuildMenu();
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        });
    }

    ContextMenu BuildMenu()
    {
        var miMain = new MenuItem
        {
            Header = "显示主窗口",
            IsCheckable = true,
            IsChecked = _mainChecked,
        };
        miMain.Checked += (_, _) =>
        {
            _mainChecked = true;
            MainToggled?.Invoke(true);
        };
        miMain.Unchecked += (_, _) =>
        {
            _mainChecked = false;
            MainToggled?.Invoke(false);
        };

        var miIsland = new MenuItem
        {
            Header = "显示灵动岛",
            IsCheckable = true,
            IsChecked = _islandChecked,
        };
        miIsland.Checked += (_, _) =>
        {
            _islandChecked = true;
            IslandToggled?.Invoke(true);
        };
        miIsland.Unchecked += (_, _) =>
        {
            _islandChecked = false;
            IslandToggled?.Invoke(false);
        };

        var miSub = new MenuItem
        {
            Header = "显示副岛",
            IsCheckable = true,
            IsChecked = _subChecked,
        };
        miSub.Checked += (_, _) =>
        {
            _subChecked = true;
            SubToggled?.Invoke(true);
        };
        miSub.Unchecked += (_, _) =>
        {
            _subChecked = false;
            SubToggled?.Invoke(false);
        };

        // 检查更新：有新版本时把版本号写进文案，用户不点也知道
        var updateLabel = "检查更新";
        try
        {
            var pending = PendingUpdateVersion;
            if (!string.IsNullOrEmpty(pending)) updateLabel = $"检查更新（{pending} 可用）";
        }
        catch { /* 取不到就用默认文案 */ }

        var miUpdate = new MenuItem { Header = updateLabel };
        miUpdate.Click += (_, _) => CheckUpdateRequested?.Invoke();

        var miSettings = new MenuItem { Header = "设置…" };
        miSettings.Click += (_, _) =>
        {
            Logger.Current?.Action("托盘", "菜单：设置");
            SettingsRequested?.Invoke();
        };

        var miExit = new MenuItem { Header = "退出" };
        miExit.Click += (_, _) =>
        {
            Logger.Current?.Action("托盘", "菜单：退出");
            ExitRequested?.Invoke();
        };

        // 插件菜单项：拿不到（或没插件）就什么都不加，菜单保持原样
        var pluginItems = new List<MenuItem>();
        try
        {
            foreach (var spec in PluginActions?.Invoke() ?? Array.Empty<ClassDailyLand2.Plugin.TrayActionSpec>())
            {
                var mi = new MenuItem { Header = spec.Text };
                var action = spec.Invoke;
                mi.Click += (_, _) =>
                {
                    try { action(); }
                    catch (Exception ex) { _log?.Warn($"插件托盘菜单「{spec.Text}」抛异常: {ex.Message}"); }
                };
                pluginItems.Add(mi);
            }
        }
        catch (Exception ex)
        {
            _log?.Warn("取插件托盘菜单失败: " + ex.Message);
        }

        var menu = new ContextMenu();
        menu.Items.Add(miMain);
        menu.Items.Add(miIsland);
        menu.Items.Add(miSub);
        if (pluginItems.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var mi in pluginItems) menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(miUpdate);
        menu.Items.Add(miSettings);
        menu.Items.Add(miExit);
        return menu;
    }

    /// <summary>托盘图标（自己创建的才需要释放；SystemIcons.Application 是共享实例，不能 Dispose）。</summary>
    Icon? _trayIcon;

    /// <summary>
    /// 托盘图标：**直接用手里的 icon.ico 原样**（连它的白色卡片底一起用），
    /// 只固定取 32px 帧 —— 不带尺寸时 GDI+ 会挑中 256 的 PNG 帧，托盘会画成空白。
    /// </summary>
    static Icon LoadIcon(out string note)
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "icon.ico");
            if (System.IO.File.Exists(path))
            {
                note = "icon.ico 32px（原样）";
                try { return new Icon(path, 32, 32); }
                catch { note = "icon.ico（原样，未指定尺寸）"; return new Icon(path); }
            }
            note = "系统默认图标（找不到 icon.ico）";
        }
        catch (Exception ex)
        {
            note = "系统默认图标（" + ex.GetType().Name + "）";
        }
        return System.Drawing.SystemIcons.Application;
    }

    public void SetChecks(bool main, bool island, bool sub)
    {
        _mainChecked = main;
        _islandChecked = island;
        _subChecked = sub;
    }

    /// <summary>
    /// 弹一条通知。默认走**系统 Toast**（进通知中心、带应用名）；
    /// 只有灾害类才把 <paramref name="urgent"/> 传 true 标成重要。环境不支持时退回托盘气泡。
    /// </summary>
    public void Balloon(string title, string text, int seconds = 3, bool urgent = false)
    {
        // 先走系统通知（进通知中心；urgent 标成重要，免打扰也拦不住）；
        // 环境不支持（没注册上 AUMID / 策略禁掉）再回退到老的托盘气泡
        if (ToastService.Show(title, text, urgent)) return;

        try
        {
            _notify.ShowBalloonTip(seconds * 1000, title, text, WinForms.ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _log?.Warn("托盘气泡失败: " + ex.Message);
        }
    }

    /// <summary>外部注入：有新版本时的版本号（菜单文案用）；null 表示没有待更新。</summary>
    public string? PendingUpdateVersion { get; set; }

    public void Dispose()
    {
        try
        {
            _notify.Visible = false;
            // 先摘掉图标引用再释放句柄：顺序反了 NotifyIcon 内部还会去碰已释放的 HICON
            _notify.Icon = null;

            if (_trayIcon is not null && !ReferenceEquals(_trayIcon, System.Drawing.SystemIcons.Application))
                _trayIcon.Dispose();
            _trayIcon = null;

            _notify.Dispose();
        }
        catch { }
    }
}
