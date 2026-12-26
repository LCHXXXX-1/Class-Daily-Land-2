using ClassDailyLand2.App.Integrations.Audio;
using ClassDailyLand2.App.Integrations.Disaster;
using ClassDailyLand2.App.Theme;
using ClassDailyLand2.App.Win32;
using ClassDailyLand2.Core.Models;
using ClassDailyLand2.Plugin;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ClassDailyLand2.App.Windows;

public enum IslandState { Hidden, Mini, Compact, Countdown, Alert }

/// <summary>主岛需要的外部输入（每个 tick 由 AppController 组装后推入）。</summary>
public sealed record IslandInput(
    ScheduleStatus Status,
    string IslandText,
    int ExtraWidth,
    int CountdownSec,
    bool HideOnFullscreen,
    bool IsFullscreen,
    bool IsOfficeForeground,
    bool Visible,
    IslandBadge? Badge = null,
    MediaDisplay? Media = null,
    IslandEmergency? Emergency = null,
    IReadOnlyList<IslandWidgetRender>? Widgets = null,
    int WidgetFontSize = 0,
    int CoreFontSize = 0);

/// <summary>
/// 岛小部件区的一格（v4）。<paramref name="Key"/> 用于变更检测（内容没变不重建视觉树）；
/// 天气格带 <paramref name="Weather"/> 快照，画动画图标 + 温度。
/// </summary>
public sealed record IslandWidgetRender(
    string Key,
    string Text,
    bool IsWeather = false,
    Integrations.Weather.WeatherSnapshot? Weather = null,
    double FixedWidth = 0);

/// <summary>
/// 灵动岛：置顶、无边框、不抢焦点。
/// 版式严格对齐原版 PySide6 dynamic_island.py：
///   胶囊底色不透明 #1c1c1e；左侧 28px 见方圆环（灰轨道 #3a3a3c + 彩色进度弧）；
///   文字白色粗体 14px，起点 = 6 + 28 + 8；倒计时时蓝条铺满整个胶囊高度。
///
/// **原生化**：视觉树在 DynamicIslandWindow.xaml，全部是原生元素
/// （Border 胶囊 / Ellipse 圆环与圆点 / Path 进度弧 / TextBlock 文案 /
///  Rectangle 蓝条与流光）。本文件只保留状态机与动画编排：
///   · 窗口几何 → DoubleAnimation（EaseOutCubic，时长随设置）
///   · 跑马灯 / 流光 → DoubleAnimationUsingKeyFrames + RepeatBehavior.Forever
///   · 文案切换 → 旧文案上移淡出 + 新文案下方推入（双 TextBlock）
///   · 倒计时填充 → 层宽动画 + 前缘光晕
/// 原来的 33ms OnRender 帧循环整个去掉了。
/// </summary>
public sealed partial class DynamicIslandWindow : Window
{
    // ————————————————————— 几何常量（对齐原版） —————————————————————
    const double CapsuleH = 40;
    const double MiniW = 48;
    /// <summary>最大化缩回态的宽度下限：文字放得下时保持改造前那一眼的样子。</summary>
    const double CompactBaseW = 240;
    const double CountdownW = 600;
    const double HiddenYOffset = -64;
    const int StepGapMs = 60;

    const double RingSize = 28;          // 圆环占位（含左右留白）
    const double RingVisual = 20;        // 实际圆的直径
    const double RingX = 6;              // 圆环左边界
    const double RingStroke = 2;
    const double TextGapAfterRing = 8;
    const double RightPadding = 10;

    /// <summary>
    /// 左侧课程文案字号（DIP）。**独立于**右侧小部件字号 —— 用户可能只要课程名大、
    /// 或者只要小部件大。默认 14 正好等于旧版"小部件 11 + 3"，老用户观感不变。
    /// </summary>
    const double CoreFontSize = 14;
    double _coreFontDip = CoreFontSize;

    /// <summary>正文（课程文案 / 倒计时 / 预警）字号，夹在 10–28。</summary>
    double TextSize => Math.Clamp(_coreFontDip, 10, 28);

    const double MarqueeSpeed = 32;    // px/s
    const double MarqueeGap = 40;      // 首尾间隔
    const double MarqueeWrapSec = 0.0005; // 回绕那一帧的零长度占位（不是停顿）
    const double SheenCycleMs = 1400;
    const double BarInset = 1;
    /// <summary>文案切换时长：倒计时每秒变一次，太快（140ms）看着就是"硬跳"，
    /// 放慢到 300ms 并配合先快后慢的缓动，才像数字在往上滚。</summary>
    const double TextSwitchMs = 300;
    const double CountdownFillMs = 180;
    const double BadgeGap = 10;        // 徽标与文案之间的最小间距
    const double BadgeFontSize = 11;
    const double MediaGap = 8;         // 媒体片段与文案之间的间距
    const double WidgetGap = 6;        // 小部件之间的间距
    const double WidgetFontSize = 11;
    const double WidgetWeatherArt = 18;   // 天气小部件里动画图标的边长
    double _widgetFontDip = WidgetFontSize;   // 用户可调：岛上小部件文字大小（DIP）

    /// <summary>天气图标随文字大小一起缩放（默认 11px 时正好 18）。</summary>
    double WeatherArtDip => Math.Round(_widgetFontDip * (WidgetWeatherArt / WidgetFontSize));

    /// <summary>
    /// 天气图开动画的最小边长（DIP）。低于这个尺寸，云的漂移/阳光的转动根本分辨不出来，
    /// 而每条动画都是一次无效化 —— 在分层窗口上就是一次整窗软件重绘。
    /// </summary>
    const double WeatherArtAnimateMinDip = 26;
    const double MinCompactW = 200;      // 长条岛的自然宽度下限（再短就不像岛了）
    const double MaxCoreTextW = 360;     // 课程文案超过它就开跑马灯，不再加长岛

    static readonly Brush CapsuleFill = Frozen(0x1c, 0x1c, 0x1e);
    static readonly Brush RingTrackBrush = Frozen(0x3a, 0x3a, 0x3c);
    static readonly Brush RingOngoing = Frozen(0x30, 0xd1, 0x58);
    static readonly Brush RingUpcoming = Frozen(0x4d, 0xa3, 0xff);
    static readonly Brush RingIdle = Frozen(0x8a, 0x8a, 0x8e);
    static readonly Brush TextFill = Frozen(0xff, 0xff, 0xff);
    static readonly Brush DarkTextFill = Frozen(0x1b, 0x1b, 0x1b);
    static readonly Brush AlertStartFill = Frozen(0x30, 0xd1, 0x58);
    static readonly Brush AlertEndFill = Frozen(0xff, 0xff, 0xff);
    static readonly Brush ProgressFill = Frozen(0x0a, 0x84, 0xff);
    static readonly Brush SheenFill = Frozen(0xff, 0xff, 0xff, 0x46);
    static readonly Brush HeadFill = Frozen(0xf5, 0xf5, 0xff, 0xe6);
    static readonly Brush HeadGlowBrush = MakeGlow();
    static readonly Brush MiniOngoing = Frozen(0x30, 0xd1, 0x58);
    static readonly Brush MiniUpcoming = Frozen(0x4d, 0xa3, 0xff);
    static readonly Brush MiniIdle = Frozen(0x8a, 0x8a, 0x8e);
    static readonly Typeface Ui = new("Microsoft YaHei UI, Segoe UI");
    static readonly FontFamily UiFont = new("Microsoft YaHei UI, Segoe UI");

    /// <summary>文案切换的缓动样条（冻结后可跨动画实例共享，省掉每秒两次构造）。</summary>
    static readonly KeySpline SlideOutKs = FrozenSpline(0.16, 0.84, 0.28, 1);
    static readonly KeySpline SlideInKs = FrozenSpline(0.12, 0.82, 0.24, 1);

    static KeySpline FrozenSpline(double x1, double y1, double x2, double y2)
    {
        var ks = new KeySpline(x1, y1, x2, y2);
        ks.Freeze();
        return ks;
    }

    static Brush MakeGlow()
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(0x00, 0x96, 0xc8, 0xff),
            Color.FromArgb(0x96, 0xc8, 0xc8, 0xff),
            new Point(0, 0.5), new Point(1, 0.5));
        brush.Freeze();
        return brush;
    }

    static Brush Frozen(byte r, byte g, byte b, byte a = 0xff)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    // ————————————————————— 状态 —————————————————————
    IslandState _state = IslandState.Hidden;
    IslandInput? _input;
    string _text = "";
    string _prevText = "";
    DateTime _textSwitchAt = DateTime.MinValue;
    DateTime _alertUntil = DateTime.MinValue;
    DateTime _alertClock = DateTime.MinValue;
    bool _alertIsStart;
    string _alertText = "";
    bool _wakeupPending;
    DispatcherTimer? _wakeTimer;
    double _topMargin = 6;
    double _alertWidth = 300;
    int _alertHoldMs = 600;
    double _animDurationMs = 220;
    bool _fadeAnimation = true;
    int _countdownSec = 60;
    private double _panelWidth = 0;

    // 目标几何（当前值由 WPF 动画托管，这里只记目标）
    double _tgtW = MiniW, _tgtH = CapsuleH, _tgtX, _tgtY;
    double _lastRatio = -1;          // 圆环进度，变了才重算弧
    bool _marqueeOn;
    double _marqueeSpan;             // 当前这一轮的位移量（文字宽 + 间隔），用来续相位
    bool _fillPending;               // 刚进倒计时：蓝条要做一次长出动画

    // —— 小部件区（v4）——
    IReadOnlyList<IslandWidgetRender> _widgets = Array.Empty<IslandWidgetRender>();
    string _widgetSig = "";
    double _widgetZoneWidth;
    readonly List<TextBlock> _widgetText = new();   // 与 _widgets 一一对应：只换字，不重建
    bool _weatherAnimated = true;

    // —— 防挡（v4，由 IslandGuard 驱动）——
    bool _legacyCompact;             // 前台窗口最大化：缩回旧版固定宽紧凑形态，藏起小部件
    bool _sunk;                      // 标题栏重叠：暂时沉到窗口底层，不再抢置顶
    IntPtr _sunkBelow;               // 压在岛上面的那个前台窗口句柄

    // —— 渐隐（单击 3 秒 / 拖动避让）——
    bool _ghostClick, _ghostGuard, _ghostApplied;
    DateTime _ghostClickUntil = DateTime.MinValue;
    DispatcherTimer? _ghostTimer;

    // —— 长按下拉手势 ——
    bool _pressing, _armed, _pullFired;
    Point _pressPos;
    DispatcherTimer? _holdTimer;
    const double HoldMs = 350;       // 按住超过它才算"长按"
    const double PullDownDip = 18;   // 长按后向下拖过它才出面板

    public event Action? Clicked;

    /// <summary>长按灵动岛后向下拖动手势成立 = 请求展开/收起下拉面板（v4 起取代单击开面板）。</summary>
    public event Action? PullDownRequested;

    /// <summary>点了媒体片段（正文）= 展开媒体卡。</summary>
    public event Action? MediaExpandRequested;

    /// <summary>点了媒体片段上的播放/暂停按钮。</summary>
    public event Action? MediaPlayPauseRequested;

    /// <summary>点了媒体片段上的上一首 / 下一首。</summary>
    public event Action? MediaPreviousRequested;
    public event Action? MediaNextRequested;

    public event Action<IslandState>? IslandStateChanged;

    public IslandState State => _state;

    /// <summary>
    /// 岛自己的手势正在进行（或刚结束的一小段时间内）。
    /// 防挡守卫靠它避开冲突：从岛上按下再往下滑是"开面板"，不能被当成"拖着窗口靠近"而渐隐。
    /// 下拉已触发但鼠标还没松开时也算手势中 —— 否则松手前光标一直停在感应带里，岛会先淡没。
    /// </summary>
    public bool IsGestureActive
    {
        get
        {
            if (_pressing) return true;
            if (_gestureHold)
            {
                if (Interop.IsLeftButtonDown()) return true;
                _gestureHold = false;
            }
            return DateTime.Now < _gestureUntil;
        }
    }

    DateTime _gestureUntil = DateTime.MinValue;
    bool _gestureHold;

    /// <summary>当前课程/预警文案（设置页岛预览用）。</summary>
    public string CurrentText => _text;
    public double RightEdgeDip => _tgtX + _tgtW;
    public double TopDip => _tgtY;
    public double HeightDip => _tgtH;

    /// <summary>下拉面板展开时，让主岛宽度与面板总宽保持一致；传 0 恢复原宽。</summary>
    public void SetPanelWidth(double width)
    {
        _panelWidth = width;
        if (_state == IslandState.Compact || _state == IslandState.Countdown)
        {
            // 触发宽度动画重新计算
            AnimateTo(GeometryFor(_state));
        }
    }

    public DynamicIslandWindow()
    {
        InitializeComponent();

        Capsule.Background = CapsuleFill;
        RingTrack.Stroke = RingTrackBrush;
        RingArc.Stroke = RingUpcoming;
        // ArcSegment 从 3 点方向起笔，原版是从 12 点开始 —— 整体转 -90°
        RingArc.RenderTransform = new RotateTransform(-90, RingVisual / 2, RingVisual / 2);
        TextCur.Foreground = TextFill;
        TextPrev.Foreground = TextFill;
        TextCur.FontFamily = UiFont;
        TextCur2.FontFamily = UiFont;
        TextPrev.FontFamily = UiFont;
        TextCur2.Foreground = TextFill;
        CountdownLayer.Background = ProgressFill;
        // 蓝条里的流光/前缘都是矩形元素，必须按圆角裁掉，否则会扫出蓝色区域外
        CountdownLayer.SizeChanged += (_, _) => UpdateBarClip();
        Sheen.Fill = SheenFill;
        HeadGlow.Fill = HeadGlowBrush;
        HeadDot.Fill = HeadFill;

        Left = 0; Top = HiddenYOffset; Width = MiniW; Height = CapsuleH;

        // 媒体片段上的热区：正文→展开卡，三颗按钮→上一首 / 播放暂停 / 下一首
        MediaHost.MouseLeftButtonUp += (_, e) =>
        {
            MediaExpandRequested?.Invoke();
            e.Handled = true;
        };
        MediaButton.MouseLeftButtonUp += (_, e) =>
        {
            MediaPlayPauseRequested?.Invoke();
            e.Handled = true;
        };
        MediaPrev.MouseLeftButtonUp += (_, e) =>
        {
            MediaPreviousRequested?.Invoke();
            e.Handled = true;
        };
        MediaNext.MouseLeftButtonUp += (_, e) =>
        {
            MediaNextRequested?.Invoke();
            e.Handled = true;
        };

        SourceInitialized += (_, _) =>
        {
            Interop.MakeToolWindowNoActivate(this);
            ApplyChrome();
        };
        // SizeChanged 在"窗口几何动画"期间每帧都发：
        //   · ApplyChrome 只是几个属性赋值（圆角/边距/裁切区），便宜，必须每帧跟；
        //   · RefreshMarquee 要重新 MeasureText + 重建一遍关键帧动画 —— 每帧做纯属浪费，
        //     中途重启还会让跑马灯"抖一下"。改成 80ms 防抖，几何落定后再排一次。
        SizeChanged += (_, _) => { ApplyChrome(); ScheduleMarqueeRefresh(); };
        Palette.Changed += OnPaletteChanged;
        // 静态事件会一直抓住这个窗口（连同整棵视觉树）：窗口一旦重建就是硬泄漏
        Closed += (_, _) => Palette.Changed -= OnPaletteChanged;
    }

    /// <summary>调色板变化（具名方法：静态事件必须能退订，lambda 退不掉）。</summary>
    void OnPaletteChanged(object? sender, EventArgs e) => ApplyPalette();


    void ApplyPalette()
    {
        // 岛与面板是固定深色（原版如此），主题切换只刷新文字色
        TextCur.Foreground = TextFill;
        TextPrev.Foreground = TextFill;
        AlertText.Foreground = _alertIsStart ? AlertStartFill : AlertEndFill;
    }

    // ————————————————————— 设置下发 —————————————————————
    public void ApplySettings(Core.Managers.SettingsManager s)
    {
        _topMargin = Math.Clamp(s.Int("island_top_margin"), 0, 200);
        _alertWidth = Math.Clamp(s.Int("island_alert_width"), 160, 900);
        _alertHoldMs = Math.Clamp(s.Int("island_alert_hold_ms"), 200, 10000);
        _animDurationMs = s.Bool("fade_animation") ? Math.Clamp(s.Int("animation_duration_ms"), 0, 2000) : 0;
        _fadeAnimation = s.Bool("fade_animation");
        _countdownSec = Math.Max(5, s.Int("island_countdown_sec"));
        _weatherAnimated = s.Bool("weather_animations");

        // 两个字号各自独立，这里先从设置读一遍；改完把 _input 一起对齐，
        // 否则下面 Update(_input) 会拿输入里的旧字号把它又改回去。
        var widgetFont = Math.Clamp(s.Int("island_widget_font"), 9, 20);
        if (Math.Abs(widgetFont - _widgetFontDip) > 0.01)
        {
            _widgetFontDip = widgetFont;
            _widgetSig = "";        // 小部件按新字号重建（宽度要重新量）
        }
        var coreFont = Math.Clamp(s.Int("island_core_font"), 10, 28);
        if (Math.Abs(coreFont - _coreFontDip) > 0.01)
        {
            _coreFontDip = coreFont;
            ApplyCoreFont();
        }

        if (_input is not null)
            Update(_input with { WidgetFontSize = (int)_widgetFontDip, CoreFontSize = (int)_coreFontDip });
    }

    /// <summary>把左侧文案字号刷到三个 TextBlock 上（量宽走 <see cref="TextSize"/>，几何下一帧自动跟上）。</summary>
    void ApplyCoreFont()
    {
        var ts = TextSize;
        TextCur.FontSize = ts;
        TextPrev.FontSize = ts;
        TextCur2.FontSize = ts;
    }

    // ————————————————————— 主循环入口 —————————————————————
    public void Update(IslandInput input)
    {
        _input = input;
        // 置顶强刷避开几何动画：动画每帧本来就在 SetWindowPos，每秒再插一刀 TOPMOST
        // 会打断合成节奏；落定后下一秒补上即可。
        if (!_sunk && DateTime.UtcNow >= _geomAnimUntilUtc) Interop.KeepTopmost(this);

        // 右侧小部件字号：变了就整块重建（每格宽度要重新量）
        var widgetFont = input.WidgetFontSize > 0 ? Math.Clamp(input.WidgetFontSize, 9, 20) : WidgetFontSize;
        if (Math.Abs(widgetFont - _widgetFontDip) > 0.01)
        {
            _widgetFontDip = widgetFont;
            _widgetSig = "";
        }

        // 左侧课程文案字号：独立一项，只改文字，不动小部件
        var coreFont = input.CoreFontSize > 0 ? Math.Clamp(input.CoreFontSize, 10, 28) : CoreFontSize;
        if (Math.Abs(coreFont - _coreFontDip) > 0.01)
        {
            _coreFontDip = coreFont;
            ApplyCoreFont();
        }

        // 隐藏：只在"刚要隐藏"这一拍做一次收尾（把右侧片段收起来 + 落 Hidden），
        // 之后每秒的 tick 直接返回 —— 隐藏态没人看这些宽度，不必每秒重测一遍布局。
        // 放在最前面还有一个副作用：唤醒动画期间（_wakeupPending）要隐藏也能立刻生效，
        // 不用等那 260ms 的过场跑完。
        if (!input.Visible)
        {
            if (_state != IslandState.Hidden)
            {
                ApplyBadge();
                ApplyMedia();
                ApplyWidgets();
                ApplyChrome();
                SetState(IslandState.Hidden);
            }
            return;
        }

        // 徽标/媒体/小部件的宽度都要在算窗口几何之前定下来，否则这一帧胶囊还是旧宽度
        ApplyBadge();
        ApplyMedia();
        ApplyWidgets();
        ApplyChrome();

        // 灾害预警优先：红色倒计时条直接接管胶囊（比课程倒计时更要紧）
        if (input.Emergency is not null)
        {
            if (_state != IslandState.Countdown) EnterCountdown();
            SetState(IslandState.Countdown);
            RefreshLive();
            return;
        }

        if (_alertUntil > DateTime.Now)
        {
            SetState(IslandState.Alert);
            return;
        }

        if (input.HideOnFullscreen && input.IsFullscreen)
        {
            SetState(IslandState.Hidden);
            return;
        }

        if (_wakeupPending) return;

        var countdown = input.Status.IsUpcoming
            && input.Status.UntilSec <= input.CountdownSec
            && !input.IsOfficeForeground;
        var next = countdown ? IslandState.Countdown : IslandState.Compact;
        if (next == IslandState.Countdown && _state != IslandState.Countdown)
            EnterCountdown();
        SetState(next);
        // 状态没变时也要刷新：圆环进度和倒计时条是每秒都在变的
        RefreshLive();
    }

    /// <summary>每个 tick 都要跟的那部分：进度弧 + 倒计时蓝条宽度。</summary>
    void RefreshLive()
    {
        if (_state is IslandState.Hidden or IslandState.Mini or IslandState.Alert) return;
        UpdateRing(_input?.Status ?? ScheduleStatus.Empty);
        if (_state == IslandState.Countdown) UpdateCountdown();
    }

    public void ShowAlert(string text, bool isStart)
    {
        _alertText = text;
        _alertIsStart = isStart;
        _alertClock = DateTime.Now;
        _alertUntil = DateTime.Now.AddMilliseconds(_alertHoldMs);
        SetState(IslandState.Alert);
    }

    public void ClearAlert()
    {
        _alertUntil = DateTime.MinValue;
        if (_input is not null) Update(_input);
    }

    /// <summary>唤醒动画：Hidden →(200ms)→ Mini →(60ms)→ Compact。</summary>
    public void StartWakeup(bool animate)
    {
        // ★ t1（200ms 起步）和 t2（逐格）都必须挂在同一个字段上：
        //   原来只有 t2 记进 _wakeStep，t1 是局部变量 —— 唤醒进行中再调一次本方法，
        //   停不掉旧 t1，两只 t1 各自孵出一只 t2，第二只把 _wakeStep 覆盖掉后
        //   第一只就成了没人管的定时器，动画状态机直接错乱。
        _wakeTimer?.Stop();
        _wakeTimer = null;

        if (!animate) { _wakeupPending = false; SetState(IslandState.Compact); return; }
        _wakeupPending = true;
        SetState(IslandState.Mini);
        var t1 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _wakeTimer = t1;
        t1.Tick += (_, _) =>
        {
            t1.Stop();
            if (!ReferenceEquals(_wakeTimer, t1)) return;   // 已被更新的一次唤醒作废
            if (!_wakeupPending) return;
            var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(StepGapMs) };
            _wakeTimer = t2;
            t2.Tick += (_, _) =>
            {
                t2.Stop();
                if (!ReferenceEquals(_wakeTimer, t2)) return;
                _wakeTimer = null;
                _wakeupPending = false;
                SetState(IslandState.Compact);
            };
            t2.Start();
        };
        t1.Start();
    }

    // ————————————————————— 状态机 —————————————————————
    void SetState(IslandState next)
    {
        if (next == _state)
        {
            AnimateTo(GeometryFor(_state));
            // 状态没变，但圆环对应的时段可能换了（这一节刚下课、下一节更短）：判据要重算
            SyncFrameHook();
            return;
        }
        _state = next;
        // 状态换了以后媒体片段是否还该显示也随之改变（例如倒计时结束回到紧凑态）：
        // 在这里补算一次，宽度和几何都在下面这一帧就对齐，不用等下一秒 tick。
        ApplyMedia();
        ApplyBadge();                 // 状态变了徽标可见性也变，宽度必须在算几何之前定
        ApplyWidgets();
        AnimateTo(GeometryFor(next));
        IslandStateChanged?.Invoke(next);
        ApplyStateVisuals();
        // 逐帧回调只在这个状态真的需要时才挂（见 NeedsSmoothFrames）：
        // 分层窗口的每一帧都是整窗软件重绘，不该让它常驻。
        SyncFrameHook();
    }

    (double w, double h, double x, double y) GeometryFor(IslandState st)
    {
        var input = _input;
        var work = WindowUtil.WorkAreaDip(this);
        // 居中基准 = 工作区中心（原来用全屏宽的一半，任务栏在左/右时会和按工作区
        // 定位的下拉面板错开半个任务栏宽，面板还可能压到任务栏底下）
        var center = work.Left + work.Width / 2;
        double w = st switch
        {
            IslandState.Mini or IslandState.Hidden => MiniW,
            // 展开面板时岛只「长不缩」：面板比岛长就跟着延长铺满，面板比岛短就保持原长度、
            // 让卡片自己弹出来 —— 强行压到面板宽会把一长串小部件挤成一团。
            // 最大化（缩回紧凑形态）时不跟随面板加长，保持"收起来"的样子。
            IslandState.Compact => _legacyCompact
                ? CompactNaturalW + ExtraTotal
                : Math.Max(_panelWidth, CompactNaturalW + ExtraTotal),
            IslandState.Countdown => Math.Max(_panelWidth,
                _input?.Emergency is not null ? CountdownW
                : Math.Max(CountdownW, CompactNaturalW + ExtraTotal)),
            IslandState.Alert => _alertWidth,
            _ => MiniW,
        };
        double h = CapsuleH;
        // 再长也不能顶出屏幕：超出的部分会被胶囊裁掉，设置页那边另有"小部件太多"的提示
        if (st is not IslandState.Hidden)
            w = Math.Min(w, Math.Max(MinCompactW, work.Width - 24));
        double x = Math.Round(center - w / 2);
        double y = st == IslandState.Hidden
            ? HiddenYOffset
            : Math.Round(work.Top + _topMargin - (h - CapsuleH) / 2);
        return (w, h, x, y);
    }

    void AnimateTo((double w, double h, double x, double y) target)
    {
        var changed = Math.Abs(target.w - _tgtW) > 0.5 || Math.Abs(target.x - _tgtX) > 0.5 ||
                      Math.Abs(target.y - _tgtY) > 0.5 || Math.Abs(target.h - _tgtH) > 0.5;
        if (!changed) return;

        // 跨度越大，动画略长一点：小幅挪动干脆利落，一次伸缩两三百像素才舒展得开。
        // 起点取实际宽度（可能还在上一段动画中途），估出来的跨度更贴近肉眼看到的位移。
        var curW = double.IsNaN(ActualWidth) || ActualWidth <= 0 ? _tgtW : ActualWidth;
        var span = Math.Max(Math.Abs(target.w - curW), Math.Abs(target.w - _tgtW));
        span = Math.Max(span, Math.Abs(target.x - _tgtX));

        _tgtW = target.w; _tgtH = target.h; _tgtX = target.x; _tgtY = target.y;

        if (!_fadeAnimation || _animDurationMs <= 1)
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            BeginAnimation(TopProperty, null);
            Width = target.w; Height = target.h; Left = target.x; Top = target.y;
            _geomAnimUntilUtc = DateTime.MinValue;
            ApplyChrome();
            return;
        }

        // 基准时长来自设置 animation_duration_ms（默认 220ms）；跨度系数 0.85~1.6 倍。
        // 用缓起缓停的 StretchEase（原来 EaseOutCubic 起手就是最大速度，宽跨两百多像素像被"弹出去"）。
        var factor = Math.Clamp(0.85 + span / 520, 0.85, 1.6);
        var ms = (int)Math.Round(_animDurationMs * factor);
        this.SlideTo(WidthProperty, target.w, ms, StretchEase);
        this.SlideTo(HeightProperty, target.h, ms, StretchEase);
        this.SlideTo(LeftProperty, target.x, ms, StretchEase);
        this.SlideTo(TopProperty, target.y, ms, StretchEase);
        // 动画进行中（含一点余量）：Update 不再往里挤 KeepTopmost 的 SetWindowPos
        _geomAnimUntilUtc = DateTime.UtcNow.AddMilliseconds(ms + 80);
    }

    /// <summary>
    /// 岛伸缩用的缓动：缓起、缓停（smoothstep，t²(3−2t)）。
    /// 两头都收一点力，胶囊加长/缩短时像被缓缓拉开再稳稳停住，不会猛地窜出去。
    /// </summary>
    sealed class IslandStretchEase : EasingFunctionBase
    {
        protected override double EaseInCore(double normalizedTime)
        {
            // 基类在 EasingMode=EaseOut 时算 1 − EaseInCore(1−t)；取这个形状结果正好是 t²(3−2t)
            var u = 1 - normalizedTime;
            return 1 - u * u * (1 + 2 * normalizedTime);
        }

        protected override Freezable CreateInstanceCore() => new IslandStretchEase();
    }

    static IEasingFunction MakeStretchEase()
    {
        var ease = new IslandStretchEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    static readonly IEasingFunction StretchEase = MakeStretchEase();

    DateTime _geomAnimUntilUtc = DateTime.MinValue;

    /// <summary>尺寸/位置变化后同步：胶囊圆角、文字裁切区、圆环与圆点位置。</summary>
    void ApplyChrome()
    {
        var h = ActualHeight;
        if (h <= 0.5) return;
        Capsule.CornerRadius = new CornerRadius(h / 2);
        CountdownLayer.Height = Math.Max(2, h - BarInset * 2);
        CountdownLayer.CornerRadius = new CornerRadius(CountdownLayer.Height / 2);
        Sheen.Height = CountdownLayer.Height;
        HeadGlow.Height = CountdownLayer.Height;
        UpdateBarClip();

        // 文字区：左起 42，右侧让出 10（加长片段另算）
        var left = _state is IslandState.Mini or IslandState.Hidden ? 12 : TextLeft();
        var right = RightPadding + ExtraTotal;
        TextClip.Margin = new Thickness(left, 0, Math.Max(0, right), 0);
        TextClip.Height = h;

        PluginBadgeHost.Margin = new Thickness(0, 0, RightPadding, 0);
        MediaHost.Margin = new Thickness(0, 0, RightPadding, 0);
        // 小部件区贴在媒体/徽标左侧（两者互斥，但都按实际宽度让位）
        WidgetHost.Margin = new Thickness(0, 0,
            RightPadding + (_mediaWidth > 0 ? _mediaWidth + MediaGap : 0)
                         + (_badgeWidth > 0 ? _badgeWidth + BadgeGap : 0), 0);
    }

    /// <summary>
    /// 胶囊要额外让出的宽度：插件声明 + 徽标 + 媒体片段 + 小部件区。
    /// **灾害预警接管时一律为 0** —— 那时红条要独占整条胶囊，
    /// 再叠加插件的加长段会出现"红条只铺到一半、右边还挂着插件徽标"的错位。
    /// 最大化缩回紧凑形态（<see cref="_legacyCompact"/>）时小部件也让位。
    /// </summary>
    double ExtraTotal => _input?.Emergency is not null
        ? 0
        : (_input?.ExtraWidth ?? 0)
          + (_mediaWidth > 0 ? _mediaWidth + MediaGap : 0)
          + (_badgeWidth > 0 ? _badgeWidth + BadgeGap : 0)
          + (_widgetZoneWidth > 0 ? _widgetZoneWidth + WidgetGap : 0);

    /// <summary>
    /// 长条岛的自然宽度（不含右侧片段）：圆环 + 课程文案 + 右留白。
    /// 普通态超 360px 开跑马灯、不再拉长岛；**最大化缩回态不设这个上限** ——
    /// 那一档只显示课程信息，宽度必须跟着文字走（下限仍是 240），
    /// 否则字号一调大就只剩来回滚。最终仍受 GeometryFor 里「工作区宽 - 24」兜底。
    /// </summary>
    double CompactNaturalW
    {
        get
        {
            var textW = MeasureText(_text);
            var floor = _legacyCompact ? CompactBaseW : MinCompactW;
            return Math.Max(floor,
                TextLeft() + (_legacyCompact ? textW : Math.Min(textW, MaxCoreTextW)) + RightPadding);
        }
    }

    double _badgeWidth;
    double _mediaWidth;

    /// <summary>
    /// 画插件徽标。宽度用 FormattedText 量（不依赖布局，同一帧就能算出胶囊宽度），
    /// Border 自己按同样的内边距排版，两边不会差出来。
    /// </summary>
    void ApplyBadge()
    {
        var badge = _input?.Badge;
        // 媒体片段占了右端、或灾害预警接管胶囊时，徽标一律让位；
        // 上课倒计时（蓝条填满整条岛）时也一样：只留左边的课程文案，右边全部挤掉
        if (badge is null || _input?.Media is not null || _input?.Emergency is not null ||
            _state is IslandState.Mini or IslandState.Hidden or IslandState.Alert or IslandState.Countdown)
        {
            if (PluginBadgeHost.Visibility != Visibility.Collapsed)
            {
                PluginBadgeHost.Visibility = Visibility.Collapsed;
                PluginBadgeText.Text = "";
            }
            _badgeWidth = 0;
            return;
        }

        if (!string.Equals(PluginBadgeText.Text, badge.Text, StringComparison.Ordinal))
            PluginBadgeText.Text = badge.Text;

        var (fg, bg) = BadgeColors(badge.Tone);
        PluginBadgeText.Foreground = fg;
        PluginBadgeHost.Background = bg;
        PluginBadgeHost.Visibility = Visibility.Visible;

        _badgeWidth = MeasureBadge(badge.Text);
    }

    // —— 媒体片段的过渡状态 ——
    // 上一次真正画到界面上的内容：只有变了才播「切歌」过渡，普通每秒 tick 不动它。
    bool _mediaShown;
    int _mediaAnimGen;               // 淡入/淡出代次：过期的 Completed 回调据此作废
    string _mediaTitleDrawn = "";
    string _mediaArtistDrawn = "";
    ImageSource? _mediaArtDrawn;

    /// <summary>媒体片段的最小可用宽度：封面 + 三颗按钮占掉一截后，至少还要露出几个字。</summary>
    const double MediaMinWidth = 172;

    /// <summary>
    /// 画媒体片段。宽度取设置里的 audio_max_width（胶囊会跟着加长），
    /// 封面没有时只显示文字，文字太长由 TextTrimming 省略。
    /// 片段出现/消失/切歌都带过渡：出入场淡入淡出 + 右缘滑入，换歌时文字上推淡入、封面轻弹淡入。
    /// </summary>
    void ApplyMedia()
    {
        var media = _input?.Media;
        var stateAllows = _state is not (IslandState.Mini or IslandState.Hidden
            or IslandState.Alert or IslandState.Countdown);

        if (!stateAllows)
        {
            // 迷你/隐藏/提醒/倒计时这些状态下媒体片段本来就该让位：直接收起，不做淡出
            HideMedia(immediate: true);
            _mediaWidth = 0;
            return;
        }

        if (media is null)
        {
            // 正常紧凑态下媒体消失（暂停超时/关播放器）：淡出 + 右移一点，跟胶囊缩短同拍
            HideMedia(immediate: false);
            _mediaWidth = 0;
            return;
        }

        var title = media.Title ?? "";
        var artist = media.Artist ?? "";

        MediaTitle.Text = title;
        MediaArtist.Text = artist;
        MediaArtist.Visibility = artist.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        MediaTitle.Foreground = Palette.IslandText;
        MediaArtist.Foreground = Palette.IslandText;
        MediaGlyph.Foreground = Palette.IslandText;
        MediaPrevGlyph.Foreground = Palette.IslandText;
        MediaNextGlyph.Foreground = Palette.IslandText;

        // E768 = ▶ / E769 = ⏸；状态翻转时给图标一点回弹，点下去有"手感"
        var glyph = media.Playing ? "\uE769" : "\uE768";
        if (MediaGlyph.Text != glyph)
        {
            MediaGlyph.Text = glyph;
            PopMediaGlyph();
        }

        var artwork = media.Artwork;
        var artChanged = !ReferenceEquals(artwork, _mediaArtDrawn);
        var textChanged = title != _mediaTitleDrawn || artist != _mediaArtistDrawn;

        MediaArt.Source = artwork;
        MediaArtFrame.Visibility = artwork is null ? Visibility.Collapsed : Visibility.Visible;

        // 比原来多两颗按钮，宽度太窄会把歌名挤没：兜一个可用下限
        _mediaWidth = Math.Clamp(Math.Max(media.Width, MediaMinWidth), 120, 400);
        MediaHost.Width = _mediaWidth;

        if (!_mediaShown)
        {
            // 入场：先把新内容放好，再从右缘滑入 + 淡入（和胶囊变长同拍）
            _mediaTitleDrawn = title;
            _mediaArtistDrawn = artist;
            _mediaArtDrawn = artwork;
            ShowMedia();
            return;
        }

        // 已经显示着：换歌（文字 / 封面变了）才做过渡；仅播放状态翻转只动图标
        if (textChanged) TransitionMediaText();
        if (artChanged && artwork is not null) TransitionMediaArt();

        _mediaTitleDrawn = title;
        _mediaArtistDrawn = artist;
        _mediaArtDrawn = artwork;
    }

    /// <summary>媒体片段入场：从右侧滑进一点并淡入。</summary>
    void ShowMedia()
    {
        _mediaShown = true;
        _mediaAnimGen++;                 // 还在跑的淡出收尾醒来会发现 _mediaShown=true，自行作废
        MediaHost.Visibility = Visibility.Visible;

        if (!_fadeAnimation || _animDurationMs <= 1)
        {
            StopMediaAnimations();
            return;
        }

        var ms = (int)Math.Clamp(_animDurationMs + 40, 180, 320);
        var dur = Anim.Span(ms);
        MediaHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur)
        {
            EasingFunction = Anim.Ease("EaseOutCubic"),
        });
        MediaHostShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(14, 0, dur)
        {
            EasingFunction = StretchEase,
        });
    }

    /// <summary>媒体片段退场：淡出并轻微右移；淡完再真正收起来（期间又显示则作废）。</summary>
    void HideMedia(bool immediate)
    {
        var wasShown = _mediaShown || MediaHost.Visibility == Visibility.Visible;
        if (!wasShown)
        {
            _mediaShown = false;
            return;
        }

        if (immediate || !_fadeAnimation || _animDurationMs <= 1)
        {
            CollapseMediaNow();
            return;
        }

        _mediaShown = false;
        var gen = ++_mediaAnimGen;
        var fromOpacity = MediaHost.Opacity;
        var fromX = MediaHostShift.X;
        var dur = Anim.Span(150);

        var fade = new DoubleAnimation(fromOpacity, 0, dur) { EasingFunction = Anim.Ease("EaseOutCubic") };
        fade.Completed += (_, _) =>
        {
            if (gen != _mediaAnimGen || _mediaShown) return;   // 期间又切回显示了：这次淡出作废
            CollapseMediaNow();
        };
        MediaHost.BeginAnimation(OpacityProperty, fade);
        MediaHostShift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(fromX, 10, dur) { EasingFunction = Anim.Ease("EaseOutCubic") });
    }

    /// <summary>立刻把媒体片段收起来并清掉所有过渡动画（重进倒计时 / 重播入场前复位）。</summary>
    void CollapseMediaNow()
    {
        _mediaShown = false;
        _mediaAnimGen++;
        StopMediaAnimations();
        MediaHost.Visibility = Visibility.Collapsed;
        MediaArt.Source = null;
        _mediaTitleDrawn = "";
        _mediaArtistDrawn = "";
        _mediaArtDrawn = null;
    }

    /// <summary>清掉媒体片段相关的所有动画并回到基准值（Opacity=1、位移=0）。</summary>
    void StopMediaAnimations()
    {
        MediaHost.BeginAnimation(OpacityProperty, null);
        MediaHostShift.BeginAnimation(TranslateTransform.XProperty, null);
        MediaHostShift.X = 0;
        MediaText.BeginAnimation(OpacityProperty, null);
        MediaTextShift.BeginAnimation(TranslateTransform.YProperty, null);
        MediaTextShift.Y = 0;
        MediaArtFrame.BeginAnimation(OpacityProperty, null);
        MediaArtScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MediaArtScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        MediaArtScale.ScaleX = MediaArtScale.ScaleY = 1;
        MediaGlyphScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MediaGlyphScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        MediaGlyphScale.ScaleX = MediaGlyphScale.ScaleY = 1;
    }

    /// <summary>切歌时的文字过渡：新歌名从下方轻轻推上来并淡入。</summary>
    void TransitionMediaText()
    {
        if (!_fadeAnimation || _animDurationMs <= 1) return;
        var ms = 220;
        var dur = Anim.Span(ms);

        var fade = new DoubleAnimationUsingKeyFrames { Duration = dur };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new SplineDoubleKeyFrame(1,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms * 0.35)), SlideInKs));
        fade.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromTimeSpan(dur.TimeSpan), SlideInKs));
        MediaText.BeginAnimation(OpacityProperty, fade);

        MediaTextShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(7, 0, dur) { EasingFunction = Anim.Ease("EaseOutCubic") });
    }

    /// <summary>换封面时的过渡：新封面淡入并从略小弹回原尺寸。</summary>
    void TransitionMediaArt()
    {
        if (!_fadeAnimation || _animDurationMs <= 1) return;
        var dur = Anim.Span(240);
        var ease = Anim.Ease("EaseOutCubic");
        MediaArtFrame.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        MediaArtScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.82, 1, dur) { EasingFunction = ease });
        MediaArtScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.82, 1, dur) { EasingFunction = ease });
    }

    /// <summary>播放/暂停图标切换时的小回弹。</summary>
    void PopMediaGlyph()
    {
        if (!_fadeAnimation || _animDurationMs <= 1) return;
        var dur = Anim.Span(190);
        var pop = new DoubleAnimationUsingKeyFrames { Duration = dur };
        pop.KeyFrames.Add(new LinearDoubleKeyFrame(0.72, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55))));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(dur.TimeSpan))
        {
            EasingFunction = Anim.Ease("EaseOutCubic"),
        });
        MediaGlyphScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        MediaGlyphScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            (DoubleAnimationUsingKeyFrames)pop.Clone());
    }

    double MeasureBadge(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return Math.Ceiling(CachedWidth(text, BadgeFontSize)) + 14;   // Padding 7+7
    }

    // ————————————————————— 小部件区（v4） —————————————————————

    /// <summary>
    /// 小部件区这一秒该不该显示：只在紧凑态，且没有被预警接管、没有缩回紧凑形态。
    /// 倒计时态不显示（红条/蓝条要独占整条胶囊，见 <see cref="EnterCountdown"/>）。
    /// </summary>
    bool WidgetsVisible =>
        _widgets.Count > 0 && !_legacyCompact && _input?.Emergency is null &&
        _state == IslandState.Compact;

    /// <summary>
    /// 画小部件区。内容签名没变就不重建视觉树（每秒 tick 都进来，重建 = 天气动画每秒重启）。
    /// 宽度用 FormattedText 量，与胶囊几何同一帧算出，岛随加随长。
    /// </summary>
    void ApplyWidgets()
    {
        _widgets = _input?.Widgets ?? Array.Empty<IslandWidgetRender>();
        var show = WidgetsVisible;
        if (!show)
        {
            if (WidgetHost.Visibility != Visibility.Collapsed)
            {
                WidgetHost.Visibility = Visibility.Collapsed;
                WidgetHost.Children.Clear();
                _widgetText.Clear();
                _widgetSig = "";
            }
            _widgetZoneWidth = 0;
            return;
        }

        var sig = string.Join("|", _widgets.Select(w => w.Key)) + "|a=" + _weatherAnimated + "|f=" + _widgetFontDip;
        if (sig != _widgetSig)
        {
            _widgetSig = sig;
            WidgetHost.Children.Clear();
            _widgetText.Clear();
            double total = 0;
            foreach (var w in _widgets)
            {
                // 手绘稿口径：每个分段前一条虚线分隔（第一条把课程文案和小部件区分开）
                WidgetHost.Children.Add(BuildDivider());
                var chip = BuildWidgetChip(w, out var tb);
                WidgetHost.Children.Add(chip);
                _widgetText.Add(tb);
                total += 1 + WidgetGap + WidgetChipWidth(w) + WidgetGap;
            }
            _widgetZoneWidth = total > 0 ? total - WidgetGap : 0;   // 末尾不留间距
        }
        else
        {
            // 同一批小部件：只换文字（时钟每秒在变），不重建视觉树 —— 天气动画不能被打断。
            // 文字宽度可能变，量一遍小部件区宽度，几何会在本帧 SetState 里重算。
            var changed = false;
            for (var i = 0; i < _widgets.Count && i < _widgetText.Count; i++)
            {
                if (_widgetText[i].Text == _widgets[i].Text) continue;
                _widgetText[i].Text = _widgets[i].Text;
                changed = true;
            }
            if (changed)
            {
                double total = 0;
                foreach (var w in _widgets) total += 1 + WidgetGap + WidgetChipWidth(w) + WidgetGap;
                _widgetZoneWidth = total > 0 ? total - WidgetGap : 0;
            }
        }
        WidgetHost.Visibility = Visibility.Visible;
    }

    static readonly Brush DividerFill = Frozen(0xff, 0xff, 0xff, 0x59);

    /// <summary>分段之间的竖虚线（对齐用户手绘示意图里的 dashed 分隔）。</summary>
    static UIElement BuildDivider() => new System.Windows.Shapes.Rectangle
    {
        Width = 1,
        Height = 16,
        Stroke = DividerFill,
        StrokeDashArray = new DoubleCollection { 2, 2 },
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>一个小部件分段的宽度（与 BuildWidgetChip 的内边距严格一致）。</summary>
    double WidgetChipWidth(IslandWidgetRender w)
    {
        if (w.FixedWidth > 0) return Math.Clamp(w.FixedWidth, 40, 400);
        var textW = MeasureWidgetText(w.Text);
        var artW = w.IsWeather ? WeatherArtDip + 5 : 0;
        return Math.Ceiling(textW + artW) + 6;   // Padding 3+3
    }

    double MeasureWidgetText(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return CachedWidth(text, _widgetFontDip);
    }

    UIElement BuildWidgetChip(IslandWidgetRender w, out TextBlock textOut)
    {
        var text = new TextBlock
        {
            Text = w.Text,
            FontSize = _widgetFontDip,
            FontFamily = UiFont,
            Foreground = TextFill,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        // 秒针每秒换数字：等宽数字 + Display 度量，宽度不抖，岛也就不会每秒抽一下
        System.Windows.Documents.Typography.SetNumeralAlignment(
            text, System.Windows.FontNumeralAlignment.Tabular);
        TextOptions.SetTextFormattingMode(text, TextFormattingMode.Display);

        UIElement content;
        if (w.IsWeather && w.Weather is { } snap)
        {
            var art = new Integrations.Weather.WeatherArt
            {
                Width = WeatherArtDip,
                Height = WeatherArtDip,
                Kind = Integrations.Weather.WeatherArt.Normalize(snap.Art),
                IsDay = snap.IsDay,
                // ★ 只有天气图真的画得够大时才开动画。小部件里默认只有 18px，
                //   13 条 RepeatBehavior.Forever 动画在这个尺寸上根本看不出来，
                //   却会把岛这个分层窗口钉在 60fps 软件重绘上（实测 3% → 15% 单核）。
                //   主窗 / 设置页预览里的天气图比这个大，动画照旧。
                Animated = _weatherAnimated && WeatherArtDip >= WeatherArtAnimateMinDip,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(art);
            text.Margin = new Thickness(5, 0, 0, 0);
            row.Children.Add(text);
            content = row;
        }
        else
        {
            content = text;
        }

        var chip = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3, 1, 3, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = content,
        };
        if (w.FixedWidth > 0) chip.Width = Math.Clamp(w.FixedWidth, 40, 400);
        textOut = text;
        return chip;
    }

    // ————————————————————— 防挡 / 渐隐（v4） —————————————————————

    /// <summary>前台窗口最大化时缩回旧版紧凑形态（固定 240px、无小部件）；恢复后长条回来。</summary>
    public void SetLegacyCompact(bool on)
    {
        if (on == _legacyCompact) return;
        _legacyCompact = on;
        ApplyWidgets();
        ApplyChrome();
        if (_state is IslandState.Compact or IslandState.Countdown)
            AnimateTo(GeometryFor(_state));
    }

    /// <summary>
    /// 标题栏压到岛时，把岛排到<b>那个窗口</b>的下一层（不是沉到整个桌面底部）；
    /// 窗口移开或变成最大化时恢复置顶。沉底期间 Update 不再抢 TOPMOST。
    /// </summary>
    public void SetSunk(bool on, IntPtr below = default)
    {
        if (on && _sunk && below == _sunkBelow) return;
        if (!on && !_sunk) return;

        _sunk = on;
        _sunkBelow = on ? below : IntPtr.Zero;

        if (on)
        {
            Interop.SetTopmost(this, false);
            if (below != IntPtr.Zero) Interop.PlaceBelow(this, below);
            else Interop.SendToBottom(this);
        }
        else
        {
            Interop.KeepTopmost(this);
        }
    }

    /// <summary>
    /// 沉底期间每隔一小会儿重新排一次 z 序：别的路径（点穿渐隐恢复、面板开关）可能顺手把岛抬回置顶，
    /// 用户要求"沉底就一直沉在底下"，所以这里定期把它按回目标窗口下方。
    /// ★ 节流到 ~600ms 一次：守卫是 120ms 一轮，每轮都 SetWindowPos 会把动画期间
    ///   的合成节奏切碎（肉眼就是"沉底时岛一顿一顿的"），半秒兜一次已经够稳。
    /// </summary>
    DateTime _lastReassertUtc = DateTime.MinValue;

    public void ReassertSunken()
    {
        if (!_sunk) return;
        var now = DateTime.UtcNow;
        if ((now - _lastReassertUtc).TotalMilliseconds < 600) return;
        _lastReassertUtc = now;
        if (_sunkBelow != IntPtr.Zero) Interop.PlaceBelow(this, _sunkBelow);
        else Interop.SendToBottom(this);
    }

    /// <summary>单击防误触：渐隐 + 点击穿透 3 秒，让岛挡住的地方能被点到，到点自动恢复。</summary>
    public void FadeForClick()
    {
        _ghostClick = true;
        _ghostClickUntil = DateTime.Now.AddSeconds(3);
        EnsureGhostTimer();
        RefreshGhost();
    }

    /// <summary>拖动避让：拖着窗口/文件靠近岛时渐隐，拖完恢复（由 IslandGuard 驱动）。</summary>
    public void SetGuardGhost(bool on)
    {
        if (on == _ghostGuard) return;
        _ghostGuard = on;
        RefreshGhost();
    }

    void EnsureGhostTimer()
    {
        if (_ghostTimer is not null) { _ghostTimer.Start(); return; }
        _ghostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _ghostTimer.Tick += (_, _) =>
        {
            if (_ghostClick && DateTime.Now >= _ghostClickUntil)
            {
                _ghostClick = false;
                RefreshGhost();
            }
            if (!_ghostClick) _ghostTimer!.Stop();
        };
        _ghostTimer.Start();
    }

    void RefreshGhost()
    {
        var on = _ghostClick || _ghostGuard;
        if (on == _ghostApplied) return;
        _ghostApplied = on;
        Interop.SetClickThrough(this, on);
        // 渐隐渐显（260ms）；关掉动画的设置下直接落位
        var ms = _fadeAnimation ? 260 : 0;
        this.SlideTo(OpacityProperty, on ? 0.0 : 1.0, ms);
    }

    /// <summary>
    /// 徽标配色（深色胶囊上固定用亮色文字 + 半透明底）。
    /// 每秒 tick 都要上色，画刷按 tone 缓存 —— 原来每秒新建两支 frozen 画刷，白扔。
    /// </summary>
    static readonly (Brush fg, Brush bg)?[] BadgeBrushCache = new (Brush fg, Brush bg)?[16];

    static (Brush Foreground, Brush Background) BadgeColors(BadgeTone tone)
    {
        var slot = (int)tone;
        if (slot >= 0 && slot < BadgeBrushCache.Length && BadgeBrushCache[slot] is { } cached)
            return cached;

        (Color fg, Color bg) = tone switch
        {
            BadgeTone.Accent => (Color.FromRgb(0xA9, 0xD1, 0xFF), Color.FromArgb(0x3A, 0x0A, 0x84, 0xFF)),
            BadgeTone.Success => (Color.FromRgb(0x8B, 0xEA, 0xA8), Color.FromArgb(0x3A, 0x30, 0xD1, 0x58)),
            BadgeTone.Warning => (Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromArgb(0x3A, 0xFF, 0xB9, 0x00)),
            BadgeTone.Danger => (Color.FromRgb(0xFF, 0x9A, 0x92), Color.FromArgb(0x3A, 0xFF, 0x45, 0x3A)),
            _ => (Color.FromRgb(0xE6, 0xE6, 0xE6), Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
        };
        var pair = (Frozen(fg), Frozen(bg));
        if (slot >= 0 && slot < BadgeBrushCache.Length) BadgeBrushCache[slot] = pair;
        return pair;
    }

    static Brush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }

    double TextLeft() => RingX + RingSize + TextGapAfterRing;

    double AvailableTextWidth()
    {
        var left = _state is IslandState.Mini or IslandState.Hidden ? 12 : TextLeft();
        var right = RightPadding + ExtraTotal;
        // 取「实际宽」与「目标宽」里较大的那个：改字号后岛正在做加宽动画，
        // 只看 ActualWidth 会在中途误判"放不下"而闪一下跑马灯，落定后又弹回最左边。
        return Math.Max(0, Math.Max(ActualWidth, _tgtW) - left - right);
    }

    // ————————————————————— 文案 —————————————————————
    public void SetText(string text) => SetText(text, animate: true);

    /// <summary>
    /// 设置文案。<paramref name="animate"/>=false 用于每秒都在变的灾害倒计时文案 ——
    /// 那种场景每帧做一次"上移淡出"会很闹，红条收缩本身已经是动效了。
    /// </summary>
    public void SetText(string text, bool animate)
    {
        if (string.Equals(text, _text, StringComparison.Ordinal)) return;
        _prevText = _text;
        _text = text;
        _textSwitchAt = DateTime.Now;
        TextPrev.Text = _prevText;
        TextCur.Text = _text;
        TextCur2.Text = _text;

        if (animate)
        {
            PlayTextSwitch();
        }
        else
        {
            // 直接落位：旧文案藏起来，新文案立即可见
            TextPrev.BeginAnimation(OpacityProperty, null);
            TextPrev.Opacity = 0;
            TextCur.BeginAnimation(OpacityProperty, null);
            TextCur.Opacity = 1;
            MarqueeShift.BeginAnimation(TranslateTransform.YProperty, null);
            MarqueeShift.Y = 0;
        }
        RefreshMarquee();
    }

    /// <summary>旧文案上移淡出、新文案从下方推入（对齐原版 DrawText 的两段式）。</summary>
    void PlayTextSwitch()
    {
        var h = ActualHeight;
        var dur = Anim.Span((int)TextSwitchMs);

        // 位移与淡出都用「先快后慢」（EaseOut）的样条：起手迅速离位、末尾缓缓归位，
        // 比线性顺滑得多 —— 倒计时每秒触发一次，曲线不对就会显得一跳一跳。
        var slideOut = SlideOutKs;
        var slideIn = SlideInKs;

        // 旧文案对齐到跑马灯当前的位置再上移淡出，否则它会在最左边跟新文案错开一截
        TextPrevShift.X = _marqueeOn ? MarqueeShift.X : 0;
        TextPrevShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, -h, dur) { EasingFunction = Anim.Ease() });

        var prevFade = new DoubleAnimationUsingKeyFrames();
        prevFade.KeyFrames.Add(new SplineDoubleKeyFrame(1,
            KeyTime.FromTimeSpan(TimeSpan.Zero), slideOut));
        prevFade.KeyFrames.Add(new SplineDoubleKeyFrame(0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(TextSwitchMs * 0.75)), slideOut));
        prevFade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(dur.TimeSpan)));
        TextPrev.BeginAnimation(OpacityProperty, prevFade);

        MarqueeShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(h, 0, dur) { EasingFunction = Anim.Ease() });
        // 这里原来会顺手把 X 上的跑马灯动画清掉（= 字幕瞬间弹回最左边）。
        // 竖向推入和横向滚动是两个属性，互不干扰，X 交给 RefreshMarquee 管。

        var curFade = new DoubleAnimationUsingKeyFrames();
        curFade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        curFade.KeyFrames.Add(new SplineDoubleKeyFrame(0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(TextSwitchMs * 0.28)), slideIn));
        curFade.KeyFrames.Add(new SplineDoubleKeyFrame(1,
            KeyTime.FromTimeSpan(dur.TimeSpan), slideIn));
        TextCur.BeginAnimation(OpacityProperty, curFade);
    }

    /// <summary>文字比可视区宽时开跑马灯：首尾两份衔接、匀速无限滚。</summary>
    /// <summary>跑马灯重排的防抖（窗口几何动画期间 SizeChanged 每帧都来）。</summary>
    DispatcherTimer? _marqueeDebounce;

    void ScheduleMarqueeRefresh()
    {
        if (_marqueeDebounce is null)
        {
            _marqueeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _marqueeDebounce.Tick += (_, _) =>
            {
                _marqueeDebounce!.Stop();
                RefreshMarquee();
            };
        }
        _marqueeDebounce.Stop();
        _marqueeDebounce.Start();
    }

    void RefreshMarquee()
    {
        if (_state != IslandState.Compact || TextCur.Text.Length == 0)
        {
            StopMarquee();
            return;
        }
        var w = MeasureText(TextCur.Text);
        var avail = AvailableTextWidth();
        if (w <= avail + 0.5)
        {
            StopMarquee();
            return;
        }

        var span = w + MarqueeGap;
        // 宽度没变就别重排：SetText / SizeChanged / 状态刷新都会走到这里，
        // 每来一次就重建动画 = 每秒把字幕拽回最左边一次（就是"不连贯"的来源）。
        if (_marqueeOn && Math.Abs(span - _marqueeSpan) < 0.5) return;

        // 宽度变了（字数/数字位数变化）：从当前这个横向位置接着滚，别从 0 重滚
        StartMarquee(span, _marqueeOn ? MarqueeShift.X : 0);
    }

    /// <summary>
    /// 起一轮横向滚动：匀速滚一整段后瞬间回绕（在 -span 处看到的正是第二份的开头，
    /// 和 0 处完全重合，所以回绕本身看不见），中间不停顿。
    /// <paramref name="fromX"/> = 这次接上时的横向位移（接着上一次的位置滚）。
    /// </summary>
    void StartMarquee(double span, double fromX)
    {
        var runSec = span / MarqueeSpeed;
        // 相位按「离终点还有多远」折算：起点 -span*p、回绕时刻 (1-p)*runSec，
        // 两段的斜率都正好是 MarqueeSpeed（否则每轮接缝处会"顿"一下）。
        var p = Math.Clamp(-fromX / span, 0, 0.999);
        var startX = -span * p;
        var wrapAt = (1 - p) * runSec;

        var anim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(startX, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(-span,
            KeyTime.FromTimeSpan(TimeSpan.FromSeconds(wrapAt))));
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0,
            KeyTime.FromTimeSpan(TimeSpan.FromSeconds(wrapAt + MarqueeWrapSec))));
        // 回绕后从 0 滚回 startX，凑满一轮：下一轮又从 startX 起，首尾数值相同。
        // ★ 这一段的终点必须是 runSec + MarqueeWrapSec，不能是 runSec：那段要走的距离是
        //   |startX| = span·p，而按 runSec 收尾时可用时间被回绕占位吃掉了 MarqueeWrapSec，
        //   斜率就变成 span·p / (p·runSec − wrap) —— 比 MarqueeSpeed 快，p 越小偏差越大。
        //   表现是：岛上文案宽度一变（换课、数字位数变了）触发续相位之后，每轮回绕处
        //   都会明显"窜"一下，正好违背这段注释想要的"接缝处不顿"。
        if (p > 0)
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(startX,
                KeyTime.FromTimeSpan(TimeSpan.FromSeconds(runSec + MarqueeWrapSec))));

        MarqueeShift.BeginAnimation(TranslateTransform.XProperty, anim);
        _marqueeOn = true;
        _marqueeSpan = span;
        // 只有跑马灯真的在滚时才显示第二份；否则它会以 +40px 的间距露出头来
        TextCur2.Visibility = Visibility.Visible;
    }

    void StopMarquee()
    {
        // 藏第二份不依赖"跑马灯曾经开过"：新建的窗口里 _marqueeOn 一直是 false，
        // 原来提前返回会把第二份永远留在胶囊上 —— 紧凑态被裁切挡住看不出来，
        // 倒计时态岛一宽，右边就多出一行重复文案。
        if (TextCur2.Visibility != Visibility.Collapsed) TextCur2.Visibility = Visibility.Collapsed;
        if (!_marqueeOn) return;
        MarqueeShift.BeginAnimation(TranslateTransform.XProperty, null);
        MarqueeShift.X = 0;
        _marqueeOn = false;
        _marqueeSpan = 0;
    }

    double MeasureText(string text)
    {
        if (text.Length == 0) return 0;
        return CachedWidth(text, TextSize);
    }

    // ———— 量宽缓存 ————
    // 每秒 tick 都要量课程文案 / 徽标 / 小部件：一次 tick 里 GeometryFor、RefreshMarquee
    // 会把同一串字重测好几遍，而 FormattedText 每次构造都要走一遍字体解析。
    // 时钟格每秒都在换新字符串，但数字组合就那么几百种，命中率很高；带上字号与 DPI
    // 做键（换显示器 / 调字号自动失效），封顶 512 条防涨。
    readonly Dictionary<(string, double, double), double> _measureCache = new();

    double CachedWidth(string text, double size)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0) dpi = 1;
        var key = (text, size, dpi);
        if (_measureCache.TryGetValue(key, out var hit)) return hit;

        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            Ui, size, Brushes.White, dpi);
        var w = ft.WidthIncludingTrailingWhitespace;
        // 满了只清一半：整表清空会让紧随其后的几帧全部重测（表现为"每隔一阵卡一下"）。
        // 这一层只是省字体解析，不值得为它引入链表，按枚举顺序近似淘汰就够。
        if (_measureCache.Count >= 512)
        {
            foreach (var stale in _measureCache.Keys.Take(_measureCache.Count / 2).ToList())
                _measureCache.Remove(stale);
        }
        _measureCache[key] = w;
        return w;
    }

    // ————————————————————— 圆环 —————————————————————
    /// <summary>进度弧：12 点方向顺时针，比例 0~1。用 Path + ArcSegment（原生元素）。</summary>
    void UpdateRing(ScheduleStatus status)
    {
        var (brush, ratio, total) = RingSpec(status);
        RingArc.Stroke = brush;

        // 秒级 tick 只更新「基准快照」，真正的推进交给 SmoothTick 逐帧插值，
        // 否则圆环每秒跳一格，看起来就是一卡一卡的。
        _ringStampUtc = DateTime.UtcNow;
        _ringBaseRatio = Math.Clamp(ratio, 0, 1);
        _ringTotalSec = Math.Max(1, total);

        // ★ 有逐帧回调时绝不直接 Render：数据是整秒取整的，硬设就等于每秒把弧"拽"一下。
        //   没有逐帧回调时（长课时 / 圆环不可见）反过来 —— 这一秒必须自己落位一次，
        //   否则弧会一直停在上一秒的位置（没人推进它）。
        if (NeedsSmoothFrames)
        {
            if (_ringShown < 0) { _ringShown = _ringBaseRatio; RenderRing(_ringShown); }
        }
        else
        {
            _ringShown = _ringBaseRatio;
            RenderRing(_ringBaseRatio);
        }
        SyncFrameHook();
    }

    /// <summary>把圆环画到指定比例（平滑定时器每帧调用）。</summary>
    void RenderRing(double ratio)
    {
        // 这些状态下圆环本来就让位（ApplyStateVisuals 已隐藏），别再抢回可见
        if (_state is IslandState.Hidden or IslandState.Mini or IslandState.Alert) return;
        if (_input?.Emergency is not null) return;

        ratio = Math.Clamp(ratio, 0, 1);
        if (Math.Abs(ratio - _lastRatio) < 0.0015) return;
        _lastRatio = ratio;
        RingArc.Visibility = ratio <= 0.001 ? Visibility.Collapsed : Visibility.Visible;
        RingArc.Data = ArcGeometry(ratio);
    }

    /// <summary>把倒计时蓝条画到指定比例（平滑定时器每帧调用）。</summary>
    void RenderBar(double ratio)
    {
        var layerW = Math.Max(0, Math.Max(0, ActualWidth * Math.Clamp(ratio, 0, 1)) - BarInset);
        if (Math.Abs(layerW - _barLastW) < 0.4) return;   // 亚像素抖动直接跳过
        _barLastW = layerW;
        CountdownLayer.BeginAnimation(WidthProperty, null);
        CountdownLayer.Width = layerW;
        Sheen.Width = Math.Max(40, layerW * 0.5);
        UpdateBarClip();
        UpdateBarHead(layerW);
    }

    /// <summary>
    /// 给蓝条套一个**圆角**裁剪：它内部的流光(Sheen)和光晕(HeadGlow)都是矩形，
    /// 不裁的话会在蓝条两端露出直角/扫到条外（就是用户看到的"浅白色方块扫过来"）。
    /// 窗口尺寸动画期间这里每帧都会被调 —— Clip 是引用比较，照旧赋值=每帧白白重画
    /// 整个胶囊；尺寸没变就直接返回。
    /// </summary>
    double _clipW = -1, _clipH = -1;

    void UpdateBarClip()
    {
        var w = CountdownLayer.ActualWidth;
        var h = CountdownLayer.ActualHeight;
        if (w <= 0.5 || h <= 0.5)
        {
            if (_clipW > 0 || CountdownLayer.Clip is not null)
            {
                CountdownLayer.Clip = null;
                _clipW = _clipH = -1;
            }
            return;
        }
        if (Math.Abs(w - _clipW) < 0.25 && Math.Abs(h - _clipH) < 0.25) return;
        _clipW = w; _clipH = h;

        var r = Math.Min(h / 2, Math.Min(w / 2, h / 2));
        var geo = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        geo.Freeze();   // 冻结的几何体没有变更通知开销，可以放心每帧换着贴
        CountdownLayer.Clip = geo;
    }

    /// <summary>彗星前缘（白点 + 光晕）要占约 30px；蓝条比它还窄时藏起来，不然会凸出条外。</summary>
    void UpdateBarHead(double layerW)
    {
        var show = layerW >= 34;
        var v = show ? Visibility.Visible : Visibility.Collapsed;
        if (HeadDot.Visibility != v) HeadDot.Visibility = v;
        if (HeadGlow.Visibility != v) HeadGlow.Visibility = v;
    }

    Geometry ArcGeometry(double ratio)
    {
        var r = RingVisual / 2;
        var center = new Point(r, r);
        var sweep = Math.Min(359.999, 360 * ratio);
        var start = new Point(center.X + r, center.Y);
        var end = new Point(
            center.X + r * Math.Cos(sweep * Math.PI / 180),
            center.Y + r * Math.Sin(sweep * Math.PI / 180));
        var fig = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, sweep > 180,
            SweepDirection.Clockwise, true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    /// <summary>环颜色与比例：即将上课=蓝（剩余/窗口），上课中=绿（剩余/时长），其余=灰。</summary>
    (Brush brush, double ratio, double totalSec) RingSpec(ScheduleStatus status)
    {
        if (_state == IslandState.Countdown)
        {
            var input = _input;
            if (input is null) return (RingUpcoming, 0, 1);
            var window = Math.Max(1, input.CountdownSec);
            return (RingUpcoming, Math.Clamp((double)input.Status.UntilSec / window, 0, 1), window);
        }
        if (status.IsUpcoming)
        {
            var total = Math.Max(1, Math.Max(status.AdvanceSec, _countdownSec));
            return (RingUpcoming, Math.Clamp((double)status.UntilSec / total, 0, 1), total);
        }
        if (status.IsOngoing)
        {
            var total = Math.Max(1, status.DurationSec);
            return (RingOngoing, Math.Clamp((double)status.RemainSec / total, 0, 1), total);
        }
        return (RingIdle, 0, 1);
    }

    // ————————————————————— 倒计时 —————————————————————
    void EnterCountdown()
    {
        // 蓝条填满整条岛的这一刻，右边（小部件/天气/媒体/徽标）要立刻让位：
        // 只留左边的课程文案。这里在 SetState 算几何之前把宽度清零，
        // 否则会先按旧宽度画一帧，下一拍才缩回去（用户看到的就是"内容还压在蓝条上"）。
        WidgetHost.Visibility = Visibility.Collapsed;
        WidgetHost.Children.Clear();
        _widgetText.Clear();
        _widgetSig = "";
        _widgetZoneWidth = 0;

        // 媒体片段让位：连同过渡动画/记录一起清掉，等回到紧凑态再重新淡入
        CollapseMediaNow();
        _mediaWidth = 0;

        PluginBadgeHost.Visibility = Visibility.Collapsed;
        PluginBadgeText.Text = "";
        _badgeWidth = 0;

        _lastRatio = -1;
        _fillPending = true;      // 对齐原版 _fillStarted：180ms 内长出
        _sheenOn = false;
        ApplyStateVisuals();
    }

    /// <summary>蓝条宽度跟随剩余比例；进入时有一次 180ms 的长出动画。</summary>
    void UpdateCountdown()
    {
        var input = _input;
        if (input is null || input.CountdownSec <= 0) return;

        // 灾害预警：比例直接由服务算好（剩余/总倒计时），颜色固定红
        var emergency = input.Emergency;
        var ratio = emergency is not null
            ? Math.Clamp(emergency.Ratio, 0, 1)
            : Math.Clamp((double)input.Status.UntilSec / Math.Max(1, input.CountdownSec), 0, 1);
        // 倒计时条底色跟着预估烈度走（蓝/黄/橙/红）；黄底上白字看不清，换深色文字
        if (emergency is not null)
        {
            // 颜色一秒一个样：同色直接复用上一支画刷，别每秒新建再丢弃
            if (_barColorBrush is null || _barColor != emergency.BarColor)
                _barColorBrush = Frozen(_barColor = emergency.BarColor);
            CountdownLayer.Background = _barColorBrush;
            var fg = emergency.Level == "yellow" ? DarkTextFill : TextFill;
            TextCur.Foreground = fg;
            TextPrev.Foreground = fg;
            TextCur2.Foreground = fg;
        }
        else
        {
            CountdownLayer.Background = ProgressFill;
            TextCur.Foreground = TextFill;
            TextPrev.Foreground = TextFill;
            TextCur2.Foreground = TextFill;
        }
        // 同样只记「基准」：蓝条每秒跳一格会像卡住，逐帧推进交给 SmoothTick
        _barStampUtc = DateTime.UtcNow;
        _barBaseRatio = Math.Clamp(ratio, 0, 1);
        // ★ 分母必须是"这条进度条自己的总时长"：
        //   灾害预警用服务给的总倒计时（TotalSec），上课倒计时才用用户设置的 island_countdown_sec。
        //   两者混用会让逐帧外推的斜率与真实比例不一致 —— 条子每两拍之间走快、下一拍被拉回。
        _barTotalSec = emergency is not null && emergency.TotalSec > 0
            ? Math.Max(1, emergency.TotalSec)
            : Math.Max(1, input.CountdownSec);
        var targetW = Math.Max(0, Math.Max(0, ActualWidth * _barBaseRatio) - BarInset);

        if (_fillPending)
        {
            // 第一次：从 0 长出到目标（OutCubic 180ms），流光等长完再扫
            _fillPending = false;
            CountdownLayer.BeginAnimation(WidthProperty,
                Anim.Slide(targetW, (int)CountdownFillMs));
            _barFillDoneUtc = DateTime.UtcNow.AddMilliseconds(CountdownFillMs + 60);
            _barShown = -1;          // 长完之后重新起算，交给逐帧平滑
        }
        else if (_barShown < 0)
        {
            _barShown = _barBaseRatio;
            RenderBar(_barShown);
        }
        Sheen.Width = Math.Max(40, targetW * 0.5);
        // 光晕是个竖直矩形：宽度压到 ≤ 圆角半径，右端会被蓝条的圆角裁成弧形，
        // 否则它那条笔直的竖边就从白球后面露出来（用户看到的那根"竖杠"）。
        HeadGlow.Width = Math.Min(12.0, Math.Max(6.0, CountdownLayer.Height * 0.33));
        // 右留 14px：球(23px)主体落在圆角内，只让边缘的弧自然过渡，不会被切出直角缺口
        HeadDot.Margin = new Thickness(0, 0, 14, 0);
        UpdateBarHead(targetW);
        UpdateBarClip();

        // 流光：从左外侧扫到右外侧，循环
        if (!_sheenOn)
        {
            var anim = new DoubleAnimation(-Sheen.Width, targetW,
                new Duration(TimeSpan.FromMilliseconds(SheenCycleMs)))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            SheenShift.BeginAnimation(TranslateTransform.XProperty, anim);
            _sheenOn = true;
        }
    }

    bool _sheenOn;

    // 灾害倒计时的烈度色画刷缓存（UpdateCountdown 每秒都要上色）
    Color _barColor;
    Brush? _barColorBrush;

    // ————————————————————— 平滑进度（约 30fps） —————————————————————
    // 数据每秒才来一次；圆环和蓝条若只在 tick 时改值，就是每秒跳一格。
    // 这里保留「快照 + 时刻」，由定时器按流逝时间插值，视觉上连续。
    bool _frameHooked;
    double _ringShown = -1;          // 当前"画出来"的比例（逐帧逼近目标）
    double _barShown = -1;
    DateTime _lastFrameUtc = DateTime.UtcNow;
    DateTime _ringStampUtc = DateTime.UtcNow;
    double _ringBaseRatio;
    double _ringTotalSec = 60;
    DateTime _barStampUtc = DateTime.UtcNow;
    double _barBaseRatio;
    double _barTotalSec = 60;
    DateTime _barFillDoneUtc;
    double _barLastW = -1;

    /// <summary>
    /// 挂上逐帧回调（幂等）。
    ///
    /// <para>原来这里是"只要岛显示就一直挂着"，理由是"回调很便宜"。实测不成立：
    /// 本窗口是 <c>AllowsTransparency=True</c> 的分层窗口，WPF 对它走**软件渲染**，
    /// 每次无效化都要在 UI 线程重画整窗再 <c>UpdateLayeredWindow</c>；
    /// 逐帧回调一旦把弧/条推动起来，就等于把软件渲染钉在 60fps 上（实测空闲 15% 单核）。
    /// 现在的口径是：<b>只有真正需要亚秒级平滑时才挂</b>（见 <see cref="NeedsSmoothFrames"/>），
    /// 其余时间由 1Hz 的 tick 直接落位 —— 一节课 40 分钟的圆环每秒只走 0.6°，本来就看不出来。</para>
    /// </summary>
    void EnsureSmoothTimer()
    {
        if (_frameHooked) return;
        _frameHooked = true;
        CompositionTarget.Rendering += OnRenderingFrame;
    }

    /// <summary>不再需要逐帧时退订：分层窗口每省一帧就是省一次整窗软件重绘。</summary>
    void ReleaseSmoothTimer()
    {
        if (!_frameHooked) return;
        CompositionTarget.Rendering -= OnRenderingFrame;
        _frameHooked = false;
    }

    /// <summary>是否真的需要逐帧推进。</summary>
    /// <remarks>
    /// 判据只有两条：
    /// <list type="number">
    ///   <item>倒计时态 —— 蓝条是连续运动的，60fps 才不抖；</item>
    ///   <item>圆环对应的时段足够短（≤ <see cref="RingSmoothMaxSec"/>）—— 一秒走的角度已经能看出来，
    ///         这时 1Hz 会明显"一格一格"。长课时的圆环交给 1Hz，视觉上等价。</item>
    /// </list>
    /// 隐藏 / 迷你 / 提醒态一律不挂：那些状态下圆环和蓝条本来就不可见。
    /// </remarks>
    bool NeedsSmoothFrames => _state switch
    {
        IslandState.Hidden or IslandState.Mini or IslandState.Alert => false,
        IslandState.Countdown => true,
        _ => _ringBaseRatio > 0.0005 && _ringTotalSec <= RingSmoothMaxSec,
    };

    /// <summary>圆环短于这个时长（秒）才认为需要逐帧；40 分钟的课一秒只走 0.6°，1Hz 足够。</summary>
    const double RingSmoothMaxSec = 300;

    /// <summary>按当前状态决定挂不挂逐帧回调。状态/圆环一变就调一次。</summary>
    void SyncFrameHook()
    {
        if (NeedsSmoothFrames) EnsureSmoothTimer();
        else ReleaseSmoothTimer();
    }

    /// <summary>
    /// 逐帧回调必须用**具名方法**订阅：lambda 无法退订，而 CompositionTarget.Rendering
    /// 是静态事件，不退订会一直持有本窗口（连同整棵可视树），窗口关不掉。
    /// </summary>
    void OnRenderingFrame(object? sender, EventArgs e) => SmoothTick();

    /// <summary>关窗时退订逐帧回调，别让静态事件把窗口钉住。</summary>
    protected override void OnClosed(EventArgs e)
    {
        if (_frameHooked)
        {
            CompositionTarget.Rendering -= OnRenderingFrame;
            _frameHooked = false;
        }
        base.OnClosed(e);
    }
    void SmoothTick()
    {
        if (_state is IslandState.Hidden or IslandState.Mini or IslandState.Alert) return;

        var now = DateTime.UtcNow;

        // 帧间隔 → 一阶低通系数（时间常数 ≈90ms）。
        // 为什么不直接等于目标：数据每秒才来一次，而且 UntilSec 是整秒取整的，
        // 目标值本身就是"台阶"。直接赋值 = 每秒把条硬拽一下（就是"闪一下、跳一下"）；
        // 用指数逼近，台阶会被抹成一段连续的滑动。
        var dt = Math.Clamp((now - _lastFrameUtc).TotalSeconds, 0.001, 0.1);
        _lastFrameUtc = now;
        var alpha = 1 - Math.Exp(-dt / 0.09);

        var ringTarget = _ringBaseRatio - (now - _ringStampUtc).TotalSeconds / _ringTotalSec;

        if (_state == IslandState.Countdown)
        {
            // 蓝条：等"长出"动画结束后再接管，否则会把动画顶掉
            if (now >= _barFillDoneUtc)
            {
                var barTarget = _barBaseRatio - (now - _barStampUtc).TotalSeconds / _barTotalSec;
                _barShown = _barShown < 0 ? barTarget : _barShown + (barTarget - _barShown) * alpha;
                RenderBar(_barShown);
            }

            if (_input?.Emergency is null)
            {
                _ringShown = _ringShown < 0 ? ringTarget : _ringShown + (ringTarget - _ringShown) * alpha;
                RenderRing(_ringShown);
            }
            return;
        }

        _ringShown = _ringShown < 0 ? ringTarget : _ringShown + (ringTarget - _ringShown) * alpha;
        RenderRing(_ringShown);
    }

    // ————————————————————— 各状态可见性 —————————————————————
    void ApplyStateVisuals()
    {
        var mini = _state is IslandState.Mini or IslandState.Hidden;
        var alert = _state == IslandState.Alert;
        var countdown = _state == IslandState.Countdown;

        var emergency = _input?.Emergency is not null;
        MiniDot.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        // 灾害预警时圆环让位：红色倒计时条要独占整条胶囊
        RingTrack.Visibility = mini || alert || emergency ? Visibility.Collapsed : Visibility.Visible;
        RingArc.Visibility = mini || alert || emergency ? Visibility.Collapsed : Visibility.Visible;
        TextClip.Visibility = mini || alert ? Visibility.Collapsed : Visibility.Visible;
        AlertText.Visibility = alert ? Visibility.Visible : Visibility.Collapsed;
        CountdownLayer.Visibility = countdown ? Visibility.Visible : Visibility.Collapsed;

        if (mini)
        {
            var status = _input?.Status ?? ScheduleStatus.Empty;
            MiniDot.Fill = status.IsOngoing ? MiniOngoing : status.IsUpcoming ? MiniUpcoming : MiniIdle;
        }

        if (alert)
        {
            AlertText.Text = _alertText;
            AlertText.Foreground = _alertIsStart ? AlertStartFill : AlertEndFill;
            AlertText.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(120))));
        }
        else
        {
            AlertText.BeginAnimation(OpacityProperty, null);
            AlertText.Opacity = 0;
        }

        if (countdown) UpdateCountdown();
        else
        {
            _fillPending = false;
            _sheenOn = false;
            SheenShift.BeginAnimation(TranslateTransform.XProperty, null);
        }

        ApplyChrome();
        RefreshMarquee();
        // 圆环进度放最后：RefreshLive 对 mini/alert 会早退，
        // 否则 UpdateRing 会把刚 Collapse 掉的 RingArc 又点亮（提醒态左侧会漏一截蓝弧）
        RefreshLive();
    }

    // ————————————————————— 交互（v4：单击渐隐 / 下拉面板） —————————————————————
    //
    // 手势状态机：
    //   短按（<350ms、几乎没移动、松手时才触发） → Clicked（宿主做"渐隐 3 秒防误触"）
    //   任何时长下往下一划 ≥18px              → PullDownRequested（开/收面板）
    //                                            ↳ 快按快滑也算，不能因为没到 350ms 就退化成"单击"
    //   长按 ≥350ms 但没拖                     → 什么都不发生（防误触）
    // 不捕获鼠标：媒体片段上的两个热区还要正常收 MouseUp；拖出岛外由 MouseLeave 兜底取消。

    /// <summary>点按允许的抖动（DIP）：超过就算"拖动"，不再算单击。</summary>
    const double TapSlopPx = 8;

    bool _moved;
    bool _pressOnMedia;   // 这次按下起手在媒体热区上：只当按钮点，不当下拉

    // 用 Preview 阶段记录手势：媒体片段的两个热区会把 MouseUp 标成 Handled，
    // 用普通冒泡事件会漏掉"松手"，导致按下状态一直不复位（防挡避让会永久失效）。
    // 触摸由 WPF 自动提升为鼠标事件，这里不必再单独写一套 Touch 处理。

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (_state is not (IslandState.Compact or IslandState.Countdown)) return;
        BeginPress(e.GetPosition(this));
    }

    void BeginPress(Point pos)
    {
        _pressing = true;
        _armed = false;
        _pullFired = false;
        _moved = false;
        _pressOnMedia = MediaHost.IsMouseOver || MediaButton.IsMouseOver;   // 媒体热区按下不参与下拉
        _pressPos = pos;
        _gestureUntil = DateTime.Now.AddMilliseconds(700);
        _holdTimer ??= CreateHoldTimer();
        _holdTimer.Stop();
        _holdTimer.Start();
    }

    DispatcherTimer CreateHoldTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoldMs) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_pressing) _armed = true;
        };
        return t;
    }

    /// <summary>
    /// 按下后移动：只处理"向下划"。划够距离立刻算下拉（不要求先按满 350ms），
    /// 其余方向的移动记成"已移动"，松手时不再算单击。
    /// </summary>
    void TrackPress(Point pos)
    {
        if (!_pressing || _pullFired) return;
        if (_pressOnMedia) { _moved = true; return; }

        var dy = pos.Y - _pressPos.Y;
        var dx = Math.Abs(pos.X - _pressPos.X);

        if (dy >= PullDownDip && dy >= dx * 0.75)
        {
            _pullFired = true;
            EndPress();
            _gestureHold = true;   // 手还按着：光标停在感应带里不算"拖窗口靠近"
            PullDownRequested?.Invoke();
            return;
        }

        if (dx > TapSlopPx || Math.Abs(dy) > TapSlopPx) _moved = true;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (!_pressing) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndPress(); return; }
        TrackPress(e.GetPosition(this));
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (!_pressing) return;
        var armed = _armed;
        var fired = _pullFired;
        var moved = _moved;
        EndPress();
        // 媒体暂停/展开两个热区点下去有自己的行为，不参与"单击渐隐"
        if (MediaHost.IsMouseOver || MediaButton.IsMouseOver) return;
        // 只有"短按 + 没拖 + 没触发下拉"才算单击：渐隐从松手这一下才开始
        if (!armed && !fired && !moved && _state is IslandState.Compact or IslandState.Countdown)
            Clicked?.Invoke();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_pressing) return;
        // 按住往下一划，可能在划够 18px 之前就先出了胶囊：这里补一次判定，
        // 否则从胶囊下沿起手的快速下滑会既不开面板也不算单击（什么都不发生）。
        var pos = e.GetPosition(this);
        var dy = pos.Y - _pressPos.Y;
        var dx = Math.Abs(pos.X - _pressPos.X);
        var downward = !_pressOnMedia && dy >= PullDownDip && dy >= dx * 0.75;
        EndPress();
        if (downward)
        {
            _gestureHold = true;
            PullDownRequested?.Invoke();
        }
    }

    void EndPress()
    {
        _pressing = false;
        _armed = false;
        _moved = false;
        _gestureUntil = DateTime.Now.AddMilliseconds(350);   // 松手瞬间光标还在带内，别立刻判成"拖窗口避让"
        _holdTimer?.Stop();
    }
}
