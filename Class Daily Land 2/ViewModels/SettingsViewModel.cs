using ClassDailyLand2.App.Theme;
using ClassDailyLand2.Core.Managers;
using CommunityToolkit.Mvvm.ComponentModel;
using System.ComponentModel;
using System.Windows.Threading;

namespace ClassDailyLand2.App.ViewModels;

/// <summary>
/// 设置中心的视图模型：把 settings.json 的键暴露成强类型属性，页面只管绑定。
///
/// 键名沿用本项目既有的 snake_case（与 webview 版的差异集中在下面这张映射表里），
/// 单位差异（web 用 0..1 小数、我们用整数百分比）也在这里消化：
///
///   web 键 → 本项目键
///     main_auto_scroll            → homework_auto_scroll
///     main_scroll_interval        → homework_scroll_interval_ms
///     main_scroll_step            → homework_scroll_step
///     main_scroll_pause           → homework_scroll_pause_ms
///     theme_mode                  → theme
///     anim_fade_window            → fade_animation
///     anim_duration               → animation_duration_ms
///     island_show_wakeup_anim     → island_wake_animation
///     sub_island_collapsed        → sub_island_default_collapsed
///     check_update_on_start       → check_update_on_startup
///     settings_mica / anim_fade_panel / anim_fade_text → 同名新增
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    readonly AppController _ctx;
    readonly Dictionary<string, string> _keyToProperty = new(StringComparer.Ordinal);
    readonly Dictionary<string, object?> _pending = new(StringComparer.Ordinal);
    DispatcherTimer? _flushTimer;
    bool _writingFromUi;

    public SettingsViewModel(AppController ctx)
    {
        _ctx = ctx;
        ctx.Settings.SettingsChanged += OnSettingsChangedExternally;
    }

    public AppController Ctx => _ctx;
    public string Version => AppController.Version;

    // ————————————————————— 更新（关于页） —————————————————————

    /// <summary>更新通道：stable / beta。绑定到关于页的分段选择器。</summary>
    public string UpdateChannel
    {
        get
        {
            var value = S.Str("update_channel");
            return string.Equals(value, "beta", StringComparison.OrdinalIgnoreCase) ? "beta" : "stable";
        }
        set => Write("update_channel", string.Equals(value, "beta", StringComparison.OrdinalIgnoreCase) ? "beta" : "stable");
    }

    /// <summary>
    /// 更新源：auto（默认，GitHub 优先，失败自动换 Gitee）/ github / gitee。
    /// 绑定到关于页的分段选择器。
    /// </summary>
    public string UpdateSource
    {
        get
        {
            var value = (S.Str("update_source") ?? "").Trim().ToLowerInvariant();
            return value is "github" or "gitee" ? value : "auto";
        }
        set
        {
            var normalized = (value ?? "").Trim().ToLowerInvariant();
            if (normalized is not ("github" or "gitee")) normalized = "auto";
            Write("update_source", normalized);
        }
    }

    /// <summary>
    /// 插件市场的更新源：gitee（默认）/ github / auto（GitHub 优先，失败自动换 Gitee）。
    /// 与程序的更新源分开设置 —— 市场是插件包，程序是安装包，两边线路不一定一样。
    /// </summary>
    public string MarketSource
    {
        get
        {
            var value = (S.Str("market_source") ?? "").Trim().ToLowerInvariant();
            return value is "github" or "gitee" ? value : "auto";
        }
        set
        {
            var normalized = (value ?? "").Trim().ToLowerInvariant();
            if (normalized is not ("github" or "gitee")) normalized = "auto";
            Write("market_source", normalized);
        }
    }

    /// <summary>
    /// 开发者选项（关于页最底部）。打开后才出现「测试报错」这类调试入口；
    /// 关着的时候界面上一个字都不多。
    /// </summary>
    public bool DeveloperMode
    {
        get => S.Bool("developer_mode");
        set => Write("developer_mode", value);
    }

    /// <summary>上次检查更新的时间（空 = 还没检查过）。</summary>
    public string LastUpdateCheck => S.Str("last_update_check");

    /// <summary>已安装的资源包版本（空 = 只有内嵌资源）。</summary>
    public string ResourcesVersion => S.Str("resources_version");
    public string ConfigPath => _ctx.DataRoot;

    /// <summary>实时预览通道：滑块每次变化都发（不落盘、不广播），由宿主直接刷主窗。</summary>
    public event Action<string>? PreviewChanged;

    SettingsManager S => _ctx.Settings;

    // ————————————————————— 读写通道 —————————————————————

    /// <summary>立即写入（开关、下拉这类离散值）。</summary>
    void Write(string key, object? value, [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        _keyToProperty[key] = property;
        // ★ 必须 try/finally：落盘抛异常（磁盘满、文件被占）时标志会卡在 true，
        //   之后 OnSettingsChangedExternally 永远 early-return，外部改设置再也刷不到界面。
        _writingFromUi = true;
        try { S.Set(key, value); }
        finally { _writingFromUi = false; }
        OnPropertyChanged(property);
    }

    /// <summary>
    /// 防抖写入（滑块这类连续值）：UI 立刻回显，200ms 内合并成一次落盘，
    /// 避免一次拖动打出几十次原子写。
    /// </summary>
    void WriteDelayed(string key, object? value, [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        _keyToProperty[key] = property;
        _pending[key] = value;
        // 先让内存值跟上（不广播、不落盘），这样同一页其它控件读到的是新值；
        // 再发一次预览事件，让主窗在拖动过程中就跟着变，不必等 200ms 落盘。
        S.Current.Set(key, value);
        OnPropertyChanged(property);
        PreviewChanged?.Invoke(key);

        if (_flushTimer is null)
        {
            _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _flushTimer.Tick += (_, _) => Flush();
        }
        _flushTimer.Stop();
        _flushTimer.Start();
    }

    void Flush()
    {
        _flushTimer?.Stop();
        if (_pending.Count == 0) return;
        var batch = _pending.ToList();
        _pending.Clear();
        _writingFromUi = true;
        try
        {
            foreach (var (key, value) in batch) S.Set(key, value);
        }
        finally { _writingFromUi = false; }
    }

    /// <summary>窗口关闭前调用，确保防抖中的值都落盘。</summary>
    public void FlushPending() => Flush();

    /// <summary>窗口关闭时调用：断开与设置管理器的连接，避免反复开关窗口留下悬挂引用。</summary>
    public void Detach()
    {
        Flush();
        // 防抖表停掉并置空：停着的 DispatcherTimer 不被 Dispatcher root，但留着它等于
        // 给下一次误用（已 Detach 的 VM 再 WriteDelayed）埋了一个会改设置的活口。
        _flushTimer?.Stop();
        _flushTimer = null;
        PreviewChanged = null;
        _ctx.Settings.SettingsChanged -= OnSettingsChangedExternally;
    }

    void OnSettingsChangedExternally(object? sender, SettingsChangedEventArgs e)
    {
        if (_writingFromUi) return;          // 自己引起的改动不再回刷，避免打断拖动
        foreach (var key in e.Keys)
            if (_keyToProperty.TryGetValue(key, out var property))
                OnPropertyChanged(property);
    }

    // ————————————————————— 通用 —————————————————————

    public bool ShowMainWindow
    {
        get => S.Bool("show_main_window");
        set => Write("show_main_window", value);
    }

    /// <summary>主窗宽度占工作区百分比（web 版是小数比例，这里统一用整数百分比）。</summary>
    public int MainWidthPercent
    {
        get => S.Int("main_width_ratio");
        set => WriteDelayed("main_width_ratio", value);
    }

    public int MainOpacityPercent
    {
        get => S.Int("main_opacity");
        set => WriteDelayed("main_opacity", value);
    }

    public int MainFontSize
    {
        get => S.Int("main_font_size");
        set => WriteDelayed("main_font_size", value);
    }

    public bool HomeworkAutoScroll
    {
        get => S.Bool("homework_auto_scroll");
        set => Write("homework_auto_scroll", value);
    }

    public int HomeworkScrollIntervalMs
    {
        get => S.Int("homework_scroll_interval_ms");
        set => WriteDelayed("homework_scroll_interval_ms", value);
    }

    public int HomeworkScrollStep
    {
        get => S.Int("homework_scroll_step");
        set => WriteDelayed("homework_scroll_step", value);
    }

    public int HomeworkScrollPauseMs
    {
        get => S.Int("homework_scroll_pause_ms");
        set => WriteDelayed("homework_scroll_pause_ms", value);
    }

    public bool CheckUpdateOnStartup
    {
        get => S.Bool("check_update_on_startup");
        set => Write("check_update_on_startup", value);
    }

    /// <summary>开机自启。真正的注册表写入在 AppController.OnSettingsChanged 里做（此处只管存设置）。</summary>
    public bool StartWithWindows
    {
        get => S.Bool("start_with_windows");
        set => Write("start_with_windows", value);
    }

    // ————————————————————— 外观 —————————————————————

    /// <summary>system / light / dark。</summary>
    public string ThemeMode
    {
        get => S.Str("theme");
        set
        {
            Write("theme", value);
            ThemeService.Apply(value);
        }
    }

    /// <summary>配色主题：blue / violet / teal / green / amber / rose / graphite。</summary>
    public string ColorTheme
    {
        get => S.Str("color_theme");
        set
        {
            Write("color_theme", value);
            ThemeService.ApplyColorTheme(value);
        }
    }

    /// <summary>
    /// 设置窗背景板：solid（纯色）/ image（图片）/ mica（云母）/ acrylic（亚克力）。
    /// **只能选一个**。
    /// </summary>
    /// <remarks>
    /// 四选一是硬要求：云母和亚克力都是 DWM 背板，纯色/图片要先撤掉 DWM 背板，
    /// 同时开两个会互相覆盖（历史上就是"云母画在自己背景前面"那种错乱）。
    /// </remarks>
    public string SettingsBackground
    {
        get
        {
            var v = S.Str("settings_background");
            return v is "solid" or "image" or "acrylic" or "glass" ? v : "mica";
        }
        set
        {
            Write("settings_background", value);
            // 兼容两处老键：主窗「班级日常」也跟着云母/亚克力走
            var mica = value is "mica" or "glass";      // "glass" = 早先的液态玻璃背景板
            if (S.Bool("settings_mica") != mica)
                Write("settings_mica", mica, nameof(SettingsMica));
            var acrylic = value == "acrylic";
            if (S.Bool("settings_acrylic") != acrylic)
                Write("settings_acrylic", acrylic, nameof(SettingsAcrylic));
            OnPropertyChanged(nameof(MaterialNote));
        }
    }

    /// <summary>「班级日常」整窗背景：inherit（跟随主题）/ color / image。</summary>
    public string BoardBackground
    {
        get => S.Str("board_bg_mode");
        set => Write("board_bg_mode", value);
    }

    /// <summary>整窗纯色背景（#RRGGBB）。</summary>
    public string BoardBackgroundColor
    {
        get => S.Str("board_bg_color");
        set => Write("board_bg_color", value);
    }

    /// <summary>整窗背景图片（绝对路径）。</summary>
    public string BoardBackgroundImage
    {
        get => S.Str("board_bg_image");
        set => Write("board_bg_image", value);
    }

    /// <summary>纯色背景的颜色（#RRGGBB）。</summary>
    public string SettingsBackgroundColor
    {
        get => S.Str("settings_bg_color");
        set => Write("settings_bg_color", value);
    }

    /// <summary>自定义背景图片的绝对路径。</summary>
    public string SettingsBackgroundImage
    {
        get => S.Str("settings_bg_image");
        set => Write("settings_bg_image", value);
    }

    public bool FadeAnimation
    {
        get => S.Bool("fade_animation");
        set => Write("fade_animation", value);
    }

    public bool AnimFadePanel
    {
        get => S.Bool("anim_fade_panel");
        set => Write("anim_fade_panel", value);
    }

    public bool AnimFadeText
    {
        get => S.Bool("anim_fade_text");
        set => Write("anim_fade_text", value);
    }

    public int AnimationDurationMs
    {
        get => S.Int("animation_duration_ms");
        set => WriteDelayed("animation_duration_ms", value);
    }

    /// <summary>云母材质（四选一里的一个；开它就等于把背景板切成云母）。</summary>
    public bool SettingsMica
    {
        get => SettingsBackground == "mica";
        set { if (value) SettingsBackground = "mica"; else if (SettingsBackground == "mica") SettingsBackground = "solid"; }
    }

    /// <summary>亚克力材质（和云母互斥，同在四选一里）。</summary>
    public bool SettingsAcrylic
    {
        get => SettingsBackground == "acrylic";
        set { if (value) SettingsBackground = "acrylic"; else if (SettingsBackground == "acrylic") SettingsBackground = "solid"; }
    }

    /// <summary>纯色背景（四选一）。</summary>
    public bool SettingsSolid
    {
        get => SettingsBackground == "solid";
        set { if (value) SettingsBackground = "solid"; }
    }

    /// <summary>图片背景（四选一）。</summary>
    public bool SettingsImage
    {
        get => SettingsBackground == "image";
        set { if (value) SettingsBackground = "image"; }
    }

    /// <summary>
    /// 液态玻璃总开关（个性化页）。关掉后选中胶囊回到普通半透明样式，
    /// 并且完全不再创建 DirectX 设备（渲染层 Visibility 收起 → OnRender 不会触发）。
    /// </summary>
    public bool LiquidGlass
    {
        get => S.Bool("liquid_glass");
        set => Write("liquid_glass", value);
    }

    /// <summary>
    /// 渲染后端开关（关于页）：开 = 优先 DX12（失败自动退 DX11），关 = 直接走 DX11。
    /// </summary>
    public bool GpuDx12
    {
        get => S.Bool("gpu_dx12");
        set => Write("gpu_dx12", value);
    }

    /// <summary>Win11 才有云母 + 原生圆角。</summary>
    public bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Win10 1803+ 有亚克力模糊；更老的系统才真的没有背板。</summary>
    public bool SupportsBackdrop => Environment.OSVersion.Version.Build >= 17134;

    /// <summary>外观页那一行的标题：Win11 叫云母，Win10 叫亚克力。</summary>
    public string MaterialRowTitle => IsWindows11 ? "云母材质（Mica）" : "亚克力模糊（Acrylic）";

    /// <summary>外观页那一行的说明。</summary>
    public string MaterialRowHint => IsWindows11
        ? "Windows 11 的半透明云母背板，会跟着系统明暗变"
        : "Windows 10 的半透明模糊背板，会跟着系统明暗变";

    /// <summary>关于页 / 外观页脚注用的系统描述。</summary>
    public string SystemDescription =>
        IsWindows11 ? "Windows 11" : $"Windows {Environment.OSVersion.Version.Major}.{Environment.OSVersion.Version.Minor}";

    public string MaterialDescription => !SettingsMica
        ? "普通"
        : IsWindows11 ? "Windows 11 云母（Mica）" : "Windows 10 亚克力（Acrylic）";

    /// <summary>外观页「窗口材质」分区的脚注。<br/>
    /// 四选一：纯色 / 图片 / 云母 / 亚克力；开一个会自动关掉其它。</summary>
    public string MaterialNote =>
        "纯色 / 图片 / 云母 / 亚克力四选一，开一个会自动关掉其余。" +
        "亚克力需 Windows 10 1803 起且系统开着「透明效果」；云母需 Windows 11。" +
        "当前系统：" + SystemDescription;

    // ————————————————————— 触屏 —————————————————————

    // ————————————————————— 媒体（内置集成） —————————————————————

    public bool AudioEnabled
    {
        get => S.Bool("audio_enabled");
        set => Write("audio_enabled", value);
    }

    public string AudioShowOn
    {
        get => S.Str("audio_show_on");
        set => Write("audio_show_on", value);
    }

    public int AudioHideAfterSec
    {
        get => S.Int("audio_hide_after_sec");
        set => WriteDelayed("audio_hide_after_sec", Math.Clamp(value, 0, 120));
    }

    public int AudioMaxWidth
    {
        get => S.Int("audio_max_width");
        set => WriteDelayed("audio_max_width", Math.Clamp(value, 120, 400));
    }

    public bool AudioShowTitle
    {
        get => S.Bool("audio_show_title");
        set => Write("audio_show_title", value);
    }

    // ————————————————————— 灾害预警（内置集成） —————————————————————

    public bool DisasterEnabled
    {
        get => S.Bool("disaster_enabled");
        set => Write("disaster_enabled", value);
    }

    public bool DisasterQuakeEnabled
    {
        get => S.Bool("disaster_quake_enabled");
        set => Write("disaster_quake_enabled", value);
    }

    public bool DisasterWeatherEnabled
    {
        get => S.Bool("disaster_weather_enabled");
        set => Write("disaster_weather_enabled", value);
    }

    public bool DisasterNotifyEnabled
    {
        get => S.Bool("disaster_notify_enabled");
        set => Write("disaster_notify_enabled", value);
    }

    public bool DisasterBannerEnabled
    {
        get => S.Bool("disaster_banner_enabled");
        set => Write("disaster_banner_enabled", value);
    }

    public bool DisasterShowStatusCard
    {
        get => S.Bool("disaster_show_status_card");
        set => Write("disaster_show_status_card", value);
    }

    public int DisasterQuakeIntervalSec
    {
        get => S.Int("disaster_quake_interval_sec");
        set => WriteDelayed("disaster_quake_interval_sec", Math.Clamp(value, 3, 120));
    }

    public int DisasterWeatherIntervalSec
    {
        get => S.Int("disaster_weather_interval_sec");
        set => WriteDelayed("disaster_weather_interval_sec", Math.Clamp(value, 30, 3600));
    }

    public int DisasterSmallHoldSec
    {
        get => S.Int("disaster_small_hold_sec");
        set => WriteDelayed("disaster_small_hold_sec", Math.Clamp(value, 0, 120));
    }

    /// <summary>烈度阈值 ×10（20 = 2.0；UI 里是整数下拉）。</summary>
    public int DisasterThresholdX10
    {
        get => S.Int("disaster_threshold_x10");
        set => Write("disaster_threshold_x10", Math.Clamp(value, 0, 120));
    }

    public string DisasterProvince => S.Str("disaster_province");
    public string DisasterCity => S.Str("disaster_city");
    public string DisasterDistrict => S.Str("disaster_district");
    public string DisasterLat => S.Str("disaster_lat");
    public string DisasterLon => S.Str("disaster_lon");

    /// <summary>一次写入省市县三个键（只广播一次，避免连刷三遍界面）。</summary>
    public void SetDisasterLocation(string province, string city, string district)
    {
        S.SetMany(new[]
        {
            new KeyValuePair<string, object?>("disaster_province", province ?? ""),
            new KeyValuePair<string, object?>("disaster_city", city ?? ""),
            new KeyValuePair<string, object?>("disaster_district", district ?? ""),
        });
        OnPropertyChanged(nameof(DisasterProvince));
        OnPropertyChanged(nameof(DisasterCity));
        OnPropertyChanged(nameof(DisasterDistrict));
    }

    public void SetDisasterCoord(string lat, string lon)
    {
        S.SetMany(new[]
        {
            new KeyValuePair<string, object?>("disaster_lat", lat ?? ""),
            new KeyValuePair<string, object?>("disaster_lon", lon ?? ""),
        });
        OnPropertyChanged(nameof(DisasterLat));
        OnPropertyChanged(nameof(DisasterLon));
    }

    // ————————————————————— 天气（与灾害预警共用 auto_locate） —————————————————————

    /// <summary>
    /// IP 自动定位总开关：开 = IP 定位（失败退回手选省市区查表），关 = 手填经纬度 &gt; 省市区查表。
    /// 实时天气、气象预警过滤、地震倒计时**三者共用这一个开关**，
    /// 所以它同时出现在「天气」页与「灾害预警」页 —— 两处改的是同一个键。
    /// </summary>
    public bool AutoLocate
    {
        get => S.Bool("auto_locate");
        set => Write("auto_locate", value);
    }

    public bool WeatherEnabled
    {
        get => S.Bool("weather_enabled");
        set => Write("weather_enabled", value);
    }

    /// <summary>island / main / off（旧值 sub 按 island 显示）。</summary>
    public string WeatherShowOn
    {
        get
        {
            var v = S.Str("weather_show_on");
            return v is "main" or "off" ? v : "island";
        }
        set => Write("weather_show_on", value);
    }

    public int WeatherRefreshSec
    {
        get => S.Int("weather_refresh_sec");
        set => WriteDelayed("weather_refresh_sec", Math.Clamp(value, 300, 3600));
    }

    public int WeatherIdleCollapseSec
    {
        get => S.Int("weather_idle_collapse_sec");
        set => WriteDelayed("weather_idle_collapse_sec", Math.Clamp(value, 0, 3600));
    }

    public bool WeatherAnimations
    {
        get => S.Bool("weather_animations");
        set => Write("weather_animations", value);
    }

    // ————————————————————— 灵动岛 —————————————————————

    public bool ShowIsland
    {
        get => S.Bool("show_island");
        set => Write("show_island", value);
    }

    public int IslandTopMargin
    {
        get => S.Int("island_top_margin");
        set => WriteDelayed("island_top_margin", value);
    }

    public int IslandCountdownSec
    {
        get => S.Int("island_countdown_sec");
        set => WriteDelayed("island_countdown_sec", value);
    }

    public int IslandAlertWidth
    {
        get => S.Int("island_alert_width");
        set => WriteDelayed("island_alert_width", value);
    }

    public int IslandAlertHoldMs
    {
        get => S.Int("island_alert_hold_ms");
        set => WriteDelayed("island_alert_hold_ms", value);
    }

    public bool IslandHideOnFullscreen
    {
        get => S.Bool("island_hide_on_fullscreen");
        set => Write("island_hide_on_fullscreen", value);
    }

    public bool IslandWakeAnimation
    {
        get => S.Bool("island_wake_animation");
        set => Write("island_wake_animation", value);
    }

    /// <summary>天气小部件开关（v4：天气上主岛，恒排小部件区最前）。</summary>
    public bool IslandShowWeather
    {
        get => S.Bool("island_show_weather");
        set => Write("island_show_weather", value);
    }

    /// <summary>岛上小部件文字大小（DIP，9–20）。天气图标随字号等比缩放。</summary>
    public int IslandWidgetFont
    {
        get => S.Int("island_widget_font");
        set => Write("island_widget_font", Math.Clamp(value, 9, 20));
    }

    /// <summary>
    /// 左侧课程文案字号（DIP，10–28）。与小部件字号**各自独立**：
    /// 以前这里跟小部件共用（= 小部件 + 3），用户没法只要大课程名、或者只要大小部件。
    /// </summary>
    public int IslandCoreFont
    {
        get => S.Int("island_core_font");
        set => Write("island_core_font", Math.Clamp(value, 10, 28));
    }

    /// <summary>用户添加的岛小部件列表（JSON 数组字符串，见 IslandWidgetStore）。</summary>
    public string IslandWidgets
    {
        get => S.Str("island_widgets");
        set => Write("island_widgets", value);
    }

    /// <summary>拖动窗口/文件靠近岛时渐隐避让。</summary>
    public bool IslandGuardDrag
    {
        get => S.Bool("island_guard_drag");
        set => Write("island_guard_drag", value);
    }

    /// <summary>普通窗口标题栏与岛重叠时，岛沉到窗口底层。</summary>
    public bool IslandGuardOverlap
    {
        get => S.Bool("island_guard_overlap");
        set => Write("island_guard_overlap", value);
    }

    /// <summary>前台窗口最大化时，岛缩回紧凑形态。</summary>
    public bool IslandGuardMaximize
    {
        get => S.Bool("island_guard_maximize");
        set => Write("island_guard_maximize", value);
    }

    /// <summary>单击岛渐隐 3 秒（点击穿透），防误触。</summary>
    public bool IslandClickFade
    {
        get => S.Bool("island_click_fade");
        set => Write("island_click_fade", value);
    }

    // ————————————————————— 课表与提醒 —————————————————————

    public int ScheduleAdvanceMinutes
    {
        get => S.Int("schedule_advance_minutes");
        set => WriteDelayed("schedule_advance_minutes", value);
    }

    public int ScheduleTimeOffsetSeconds
    {
        get => S.Int("schedule_time_offset_seconds");
        set => WriteDelayed("schedule_time_offset_seconds", value);
    }

    // ————————————————————— 作业 —————————————————————

    public bool HomeworkShowDate
    {
        get => S.Bool("homework_show_date");
        set => Write("homework_show_date", value);
    }

    /// <summary>作业历史快照保留天数（3 / 7 / 14 / 30，默认 7）。</summary>
    public int HomeworkHistoryDays
    {
        get => S.Int("homework_history_days");
        set => Write("homework_history_days", Math.Clamp(value, 1, 3650));
    }

    /// <summary>
    /// 提交时间到点提醒。关掉只是**不弹通知**，作业区照样会在到点时把它顶到第一行 ——
    /// 两件事分开，用户可能只想要排序不想要打扰。
    /// </summary>
    public bool HomeworkNotifyEnabled
    {
        get => S.Bool("homework_notify_enabled");
        set => Write("homework_notify_enabled", value);
    }

    // ————————————————————— 维护 —————————————————————

    /// <summary>恢复某页默认值（对应 AppSettings.PageKeys）。</summary>
    public void ResetPage(string page)
    {
        S.ResetPage(page);
        OnPropertyChanged(AllProperties);      // 整页属性都重读一遍
    }

    /// <summary>property 名为 null 表示「全部属性都可能变了」。</summary>
    static readonly PropertyChangedEventArgs AllProperties = new(null);

    /// <summary>恢复全部默认（高级页的危险操作）。</summary>
    public void ResetAll()
    {
        S.ResetAll();
        OnPropertyChanged(AllProperties);
        ThemeService.Apply(S.Str("theme"));
        ThemeService.ApplyColorTheme(S.Str("color_theme"));
    }
}
