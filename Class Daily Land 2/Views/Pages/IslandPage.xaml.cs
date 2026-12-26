using ClassDailyLand2.App.ViewModels;
using ClassDailyLand2.App.Win32;
using ClassDailyLand2.Core.Models;
using ClassDailyLand2.Core.Plugins;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace ClassDailyLand2.App.Views.Pages;

/// <summary>
/// 灵动岛页（v4）：主岛参数 + 岛预览 + 小部件管理 + 防挡开关。
/// <para>
/// 页面里以 <see cref="_widgets"/> 这份内存列表为准：增删排序都先改它、再落盘、再整页重建，
/// 不再"写完设置再从 JSON 读回来" —— 那条链路一旦写入被吞，界面就永远删不掉东西。
/// </para>
/// <para>
/// 添加有两条路：把下方卡片拖进预览岛（主路），或点卡片直接加（兜底）。
/// 移除除了列表里的按钮，还能把岛上那一段直接向下拖出岛外。
/// </para>
/// </summary>
public partial class IslandPage : UserControl
{
    /// <summary>候选卡片拖到岛上时使用的拖放数据格式。</summary>
    const string DragFormat = "CdlIslandWidget";

    /// <summary>把某个分段拖出岛外超过这么多 DIP 才算"要移除"（预览被 Viewbox 缩放，用胶囊本地坐标）。</summary>
    const double DragOutThreshold = 12;

    const string DefaultDragHint = "把下方卡片拖到岛上添加；把岛上的分段向下拖出岛外即可移除";

    /// <summary>拖起时小胶囊放大一点，像被拎起来的图标。</summary>
    const double DragLiftScale = 1.16;

    /// <summary>融入岛上时拖影收拢到的缩放（同时淡出到占位段里）。</summary>
    const double DragDockScale = 0.86;

    /// <summary>拖放悬停高亮边框（冻结画刷，跨线程/跨帧复用）。</summary>
    static readonly Brush DropHighlightBrush = Frozen(0x4d, 0xa3, 0xff);

    /// <summary>分段之间那条竖虚线的颜色（真岛上用的是同一支冻结画刷的口径）。</summary>
    static readonly SolidColorBrush SegmentDividerBrush = FrozenA(0x59, 0xff, 0xff, 0xff);

    static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    static SolidColorBrush FrozenA(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    SettingsViewModel? _vm;
    List<IslandWidget> _widgets = new();
    DispatcherTimer? _tick;
    bool _saving;
    string _previewSig = "";
    string _paletteSig = "";
    bool _previewDragging;   // 预览岛上的分段正在被拖动（此时暂停重建）

    // —————— 候选卡片拖拽（拎起卡片里的小胶囊，拖到岛上与岛"融合"） ——————
    bool _paletteDragging;   // 拖拽期间暂停候选区重建（否则源卡片被换掉，手势直接断）
    Window? _dragWindow;
    UIElement? _dragRoot;
    Border? _dragCard;
    string _dragPayload = "", _dragPreview = "";
    Point _dragStartPoint;   // 按下时的指针位置（窗口根坐标）
    Rect _dragCardRect;      // 卡片原位（取消时拖影飞回这里）
    bool _dragArmed;         // 已按下、还没超过拖拽阈值
    bool _dragging;          // 拖影已经拎起来了
    bool _dragOver;          // 指针正悬停在预览岛上
    bool _dragAccept;        // 悬停在岛上且可以放下
    bool _dragEventsHooked;

    Canvas? _ghostLayer;
    Border? _ghost;
    TranslateTransform? _ghostMove;
    ScaleTransform? _ghostScale;
    RotateTransform? _ghostRotate;
    double _ghostX, _ghostY, _ghostTargetX, _ghostTargetY;   // 拖影左上角（窗口根坐标）
    double _ghostW, _ghostH;
    double _ghostCurScale = 1, _ghostGoalScale = 1, _ghostCurAngle;
    double _ghostCurOpacity = 1, _ghostGoalOpacity = 1;
    DateTime _ghostFrameAt;

    /// <summary>悬停在岛上时临时插进预览串的"融合占位段"：让岛真的长出这一段，拖影淡入其中。</summary>
    Border? _mergeSegment;

    Canvas? GhostLayer => (Window.GetWindow(this) as SettingsWindow)?.DragGhostLayer;

    // 预览里会被"就地换字"的元素（结构不变时只改 Text，不重建 —— 否则天气动画每秒从头启动）
    TextBlock? _previewCoreText;
    TextBlock? _previewWeatherText;
    readonly List<(IslandWidget Widget, TextBlock Label)> _previewWidgetText = new();

    public IslandPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = DataContext as SettingsViewModel;
        if (_vm is null) return;

        _vm.PropertyChanged += OnVmChanged;
        _vm.Ctx.Plugins.Changed += OnPluginsChanged;

        _widgets = IslandWidgetStore.Parse(_vm.IslandWidgets);
        // 预览的每秒一拍要在**任何**出口之前起好：下面归一化那条分支会提前 return，
        // 放在它后面就等于"旧列表里有重复项的那一次进页面，预览时钟不走字"，
        // 而且归一化只会发生一次，下次再进又正常了 —— 极难复现。
        _tick ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick -= OnTick;
        _tick.Tick += OnTick;
        _tick.Start();

        // 旧数据里可能已经塞了十几个同类型小部件（当时还没做去重）：读进来先整理一遍，
        // 同类只留第一个，并立刻落盘，免得"删不干净"的手感又回来。
        if (NormalizeInPlace())
        {
            Save();
            return;
        }
        RebuildAll();
    }

    void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmChanged;
            _vm.Ctx.Plugins.Changed -= OnPluginsChanged;
        }
        _tick?.Stop();
        AbortDragSilently();
    }

    void OnTick(object? sender, EventArgs e)
    {
        RefreshPreview(false);   // 预览要跟着时钟/倒计时走：结构不变时就地换字，天气动画不会重启
        RefreshPalette(false);
        UpdateLengthWarning();
    }

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IslandWidgets))
        {
            if (_saving || _vm is null) return;      // 自己写的，不回头再解析一遍
            _widgets = IslandWidgetStore.Parse(_vm.IslandWidgets);
            if (NormalizeInPlace()) { Save(); return; }
            RebuildAll();
        }
        else if (e.PropertyName is nameof(SettingsViewModel.IslandShowWeather)
                 or nameof(SettingsViewModel.WeatherShowOn)
                 or nameof(SettingsViewModel.WeatherEnabled)
                 or nameof(SettingsViewModel.WeatherAnimations)
                 or nameof(SettingsViewModel.IslandWidgetFont)
                 or nameof(SettingsViewModel.IslandCoreFont))
        {
            RefreshPreview(true);
            RefreshPalette(true);
        }
    }

    void OnPluginsChanged() => Dispatcher.BeginInvoke(() =>
    {
        RefreshPalette(true);
        RefreshPreview(true);
    });

    // ————————————————————— 统一重建 —————————————————————

    void RebuildAll()
    {
        RebuildWidgetList();
        RefreshPalette(true);
        RefreshPreview(true);
    }

    // ————————————————————— 已添加列表 —————————————————————

    void RebuildWidgetList()
    {
        WidgetList.Children.Clear();
        WidgetEmptyHint.Visibility = _widgets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearAllButton.IsEnabled = _widgets.Count > 0;

        for (var i = 0; i < _widgets.Count; i++)
        {
            var w = _widgets[i];
            var index = i;

            var row = new Grid { Margin = new Thickness(6, 2, 6, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = WidgetDisplayName(w),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 13,
                Margin = new Thickness(0, 0, 6, 0),
            };
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(name);
            Grid.SetColumn(left, 0);
            row.Children.Add(left);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(MakeIconButton("\uE74A", "上移", index == 0, () => Move(index, -1)));
            buttons.Children.Add(MakeIconButton("\uE74B", "下移", index == _widgets.Count - 1, () => Move(index, 1)));
            // 有设置的组件（日期时间 / 倒计时 / 文本）在箭头旁边多一个齿轮
            if (w.Type is IslandWidget.DateTimeKind or IslandWidget.Countdown or IslandWidget.TextKind)
                buttons.Children.Add(MakeIconButton("\uE713", "设置", false, () => OpenWidgetSettings(w.Id)));
            buttons.Children.Add(MakeIconButton("\uE74D", "移除", false, () => RemoveAt(index)));
            Grid.SetColumn(buttons, 1);
            row.Children.Add(buttons);

            WidgetList.Children.Add(row);
        }
    }

    static Button MakeIconButton(string glyph, string tip, bool disabled, Action onClick)
    {
        var b = new Button
        {
            Content = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 12,
            },
            ToolTip = tip,
            IsEnabled = !disabled,
            Padding = new Thickness(7, 3, 7, 4),
            Margin = new Thickness(4, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("SubtleButton"),
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    string WidgetDisplayName(IslandWidget w) => w.Type switch
    {
        IslandWidget.DateTimeKind => DateTimeWidget.DisplayName(
            DateTimeWidget.ParseRef(w.Ref).Mode, DateTimeWidget.ParseRef(w.Ref).Precision),
        IslandWidget.Countdown => CountdownDisplayName(w),
        IslandWidget.TextKind => "文本：" + w.Text,
        IslandWidget.Plugin => PluginWidgetName(w.Ref),
        _ => w.Type,
    };

    string CountdownDisplayName(IslandWidget w)
    {
        var (kind, target) = Countdown.Parse(w.Ref, DateTime.Now);
        var label = Countdown.Label(kind, w.Text);
        return $"{label}倒计时 · {target:yyyy-MM-dd HH:mm}";
    }

    /// <summary>打开某个小部件的设置浮层（倒计时 / 文本）。</summary>
    void OpenWidgetSettings(string id)
    {
        if (_vm is null) return;
        var w = _widgets.FirstOrDefault(x => x.Id == id);
        if (w is null) return;

        switch (w.Type)
        {
            case IslandWidget.DateTimeKind:
                ClassDailyLand2.App.Views.DialogLauncher.Show(this,
                    new Views.Dialogs.DateTimeSettingsPanel(_vm, w, updated => ReplaceWidget(id, updated)));
                break;
            case IslandWidget.Countdown:
                ClassDailyLand2.App.Views.DialogLauncher.Show(this,
                    new Views.Dialogs.CountdownSettingsPanel(_vm, w, updated => ReplaceWidget(id, updated)));
                break;
            case IslandWidget.TextKind:
                ClassDailyLand2.App.Views.DialogLauncher.Show(this,
                    new Views.Dialogs.TextWidgetSettingsPanel(_vm, w, updated => ReplaceWidget(id, updated)));
                break;
        }
    }

    void ReplaceWidget(string id, IslandWidget updated)
    {
        var i = _widgets.FindIndex(x => x.Id == id);
        if (i < 0) return;
        _widgets[i] = updated;
        Save();
    }

    string PluginWidgetName(string registrationId)
    {
        var reg = FindPluginWidget(registrationId);
        return reg is null ? "插件小部件（插件未加载）" : $"插件：{reg.Name}";
    }

    PluginRegistry.IslandWidgetRegistration? FindPluginWidget(string registrationId) =>
        _vm?.Ctx.Plugins.Registry.IslandWidgetCatalog()
            .FirstOrDefault(r => r.RegistrationId == registrationId);

    void Move(int index, int delta)
    {
        var target = index + delta;
        if (target < 0 || target >= _widgets.Count) return;
        (_widgets[index], _widgets[target]) = (_widgets[target], _widgets[index]);
        Save();
    }

    void RemoveAt(int index)
    {
        if (index < 0 || index >= _widgets.Count) return;
        _widgets.RemoveAt(index);
        Save();
    }

    void RemoveById(string id)
    {
        if (_widgets.RemoveAll(w => w.Id == id) > 0) Save();
    }

    void OnClearAll(object sender, RoutedEventArgs e)
    {
        if (_widgets.Count == 0) return;
        _widgets.Clear();
        Save();
    }

    // ————————————————————— 落盘 —————————————————————

    void Save()
    {
        if (_vm is null) return;
        _saving = true;
        try { _vm.IslandWidgets = IslandWidgetStore.Serialize(_widgets); }
        finally { _saving = false; }
        RebuildAll();
    }

    // ————————————————————— 岛预览 —————————————————————

    /// <summary>预览里的小部件字号：跟设置里「小部件文字大小」一致（默认 11）。</summary>
    double WidgetPreviewFont
    {
        get
        {
            var size = _vm?.IslandWidgetFont ?? 11;
            return size is >= 9 and <= 20 ? size : 11;
        }
    }

    /// <summary>
    /// 预览里的课程文案字号：跟设置里「课程文案字号」一致（默认 14）。
    /// 与 <see cref="WidgetPreviewFont"/> 各自独立 —— 预览装在 Viewbox 里，
    /// 用户看到的正是"主文案与小部件"的相对比例，所以两边都必须按真实值取。
    /// </summary>
    double CorePreviewFont
    {
        get
        {
            var size = _vm?.IslandCoreFont ?? 14;
            return size is >= 10 and <= 28 ? size : 14;
        }
    }

    /// <summary>
    /// 预览里的天气图标边长：与真岛 <c>DynamicIslandWindow.WeatherArtDip</c> 同式
    /// （默认小部件字号 11 时正好 18px，随字号等比放大）。
    /// </summary>
    double PreviewWeatherArt => Math.Round(WidgetPreviewFont * (18.0 / 11.0));

    /// <summary>
    /// 预览里的天气：只有"天气开着 + 显示位置为灵动岛"时才出现，
    /// 与真岛上 <c>island_show_weather</c> 的口径一致。
    /// </summary>
    Integrations.Weather.WeatherSnapshot? PreviewWeather
    {
        get
        {
            if (_vm is not { IslandShowWeather: true }) return null;
            var w = _vm.Ctx.Weather;
            return w is { Enabled: true, ShowOn: "island", Snapshot: { } s } ? s : null;
        }
    }

    void RefreshPreview(bool force) => RebuildPreview(force);

    void RebuildPreview(bool force)
    {
        if (_vm is null) return;
        // 正在把某一段往下拖（准备移除）或拎着小胶囊拖向岛时不要重建，否则元素被换掉、手势直接断掉
        if (_previewDragging || _dragging) return;

        var core = _vm.Ctx.Island?.CurrentText;
        if (string.IsNullOrWhiteSpace(core)) core = "班级日常";
        var weather = PreviewWeather;
        var weatherText = weather is null ? "" : $"{weather.TempText} {weather.Text}";

        // 结构签名只放"会不会改变元素结构"的东西：小部件 id / 类型 / Ref / 自定义名、天气图形与昼夜、字号。
        // 时间、倒计时数字、温度这些每秒都在变的文字**不进签名**，下方只就地换字。
        var sig = core + "\u0001" +
                  (weather is null ? "-" : $"{weather.Art}/{weather.IsDay}") + "\u0001" +
                  WidgetPreviewFont + "\u0001" + CorePreviewFont + "\u0001" +
                  string.Join("\u0002", _widgets.Select(w => w.Id + w.Type + w.Ref + w.Text));
        if (!force && sig == _previewSig)
        {
            RefreshPreviewTexts(core, weatherText);
            return;
        }
        _previewSig = sig;

        PreviewStrip.Children.Clear();
        _mergeSegment = null;   // 预览整块重建，临时占位段随之作废
        _previewCoreText = new TextBlock
        {
            Text = core,
            Foreground = Brushes.White,
            // 课程文案字号**独立**于小部件（设置里两项各调各的）。
            // 必须与真岛 <c>DynamicIslandWindow.TextSize</c> 同源：预览整个装在 Viewbox 里、
            // 绝对字号会被缩放掉，用户看到的是"主文案与小部件"的相对比例，任一边取错都会让预览骗人。
            FontSize = CorePreviewFont,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
        };
        PreviewStrip.Children.Add(_previewCoreText);

        _previewWeatherText = null;
        _previewWidgetText.Clear();

        if (weather is not null)
        {
            var art = new Integrations.Weather.WeatherArt
            {
                // 天气图标在真岛上随字号等比缩放（round(f * 18/11)）：这里必须跟同样的式子。
                // 原来固定 16px —— 用户把「小部件文字大小」拉到 20，岛上的图标变成 33，
                // 预览里还是 16，看上去像"改了没生效"。
                Width = PreviewWeatherArt,
                Height = PreviewWeatherArt,
                Kind = Integrations.Weather.WeatherArt.Normalize(weather.Art),
                IsDay = weather.IsDay,
                Animated = _vm.WeatherAnimations,   // 预览里也真的动起来
                VerticalAlignment = VerticalAlignment.Center,
            };
            var label = new TextBlock
            {
                Text = weatherText,
                Foreground = Brushes.White,
                FontSize = WidgetPreviewFont,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(art);
            row.Children.Add(label);
            _previewWeatherText = label;
            PreviewStrip.Children.Add(MakeSegment(row, null));
        }

        foreach (var w in _widgets)
        {
            var id = w.Id;
            var segment = SegmentContent(PreviewWidgetText(w), WidgetPreviewFont);
            _previewWidgetText.Add((w, segment.Label));
            PreviewStrip.Children.Add(MakeSegment(segment.Element, () => RemoveById(id)));
        }
    }

    /// <summary>结构没变：把预览里的文字换掉（天气动画继续跑，不重启）。</summary>
    void RefreshPreviewTexts(string core, string weatherText)
    {
        if (_previewCoreText is not null && _previewCoreText.Text != core)
            _previewCoreText.Text = core;
        if (_previewWeatherText is not null && _previewWeatherText.Text != weatherText)
            _previewWeatherText.Text = weatherText;

        foreach (var (w, label) in _previewWidgetText)
        {
            var text = PreviewWidgetText(w);
            if (label.Text != text) label.Text = text;
        }
    }

    string PreviewWidgetText(IslandWidget w)
    {
        var now = DateTime.Now;
        switch (w.Type)
        {
            case IslandWidget.DateTimeKind:
                var (dtMode, dtPrecision) = DateTimeWidget.ParseRef(w.Ref);
                return DateTimeWidget.Text(dtMode, dtPrecision, now);
            case IslandWidget.Countdown:
                var (ck, ct) = Countdown.Parse(w.Ref, now);
                return Countdown.Text(ck, Countdown.Label(ck, w.Text), ct, now);
            case IslandWidget.TextKind: return w.Text;
            case IslandWidget.Plugin:
                return _vm?.Ctx.Plugins.Registry.IslandWidgetValue(w.Ref)?.Text ?? PluginWidgetName(w.Ref);
            default: return w.Type;
        }
    }

    /// <summary>
    /// 预览岛上的一个分段：虚线分隔 + 内容。
    /// onRemove 非空时可拖动 —— 向下拖出胶囊底部即移除（松手生效）。
    /// </summary>
    Border MakeSegment(UIElement content, Action? onRemove)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Width = 1,
            Height = 16,
            // 每次重建预览都 new 一支：这一页在每秒 tick、改设置、换主题时都会整块重建，
            // 画刷内容又完全一样 —— 换成冻结的静态画刷。
            Stroke = SegmentDividerBrush,
            StrokeDashArray = new DoubleCollection { 2, 2 },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 7, 0),
        });
        panel.Children.Add(content);

        var seg = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(9),
            Child = panel,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (onRemove is null)
        {
            seg.ToolTip = "天气小部件由上方「天气小部件」开关控制";
            return seg;
        }

        seg.Cursor = Cursors.Hand;
        seg.ToolTip = "向下拖出岛外即可移除";

        var pressed = false;
        var willRemove = false;
        seg.MouseLeftButtonDown += (_, e) =>
        {
            pressed = true;
            willRemove = false;
            _previewDragging = true;   // 拖动期间暂停每秒重建，别把这一段换掉
            seg.CaptureMouse();
            e.Handled = true;
        };
        seg.MouseMove += (_, e) =>
        {
            if (!pressed) return;
            // 胶囊本地坐标：Viewbox 缩放过也能正确判断"出界"
            var y = e.GetPosition(PreviewCapsule).Y;
            var outNow = y > PreviewCapsule.ActualHeight + DragOutThreshold;
            if (outNow == willRemove) return;
            willRemove = outNow;
            seg.Opacity = outNow ? 0.3 : 1.0;
        };
        seg.MouseLeftButtonUp += (_, e) =>
        {
            if (!pressed) return;
            pressed = false;
            _previewDragging = false;
            var remove = willRemove;
            willRemove = false;
            seg.Opacity = 1.0;
            seg.ReleaseMouseCapture();
            if (remove) onRemove();
            e.Handled = true;
        };
        seg.LostMouseCapture += (_, _) =>
        {
            pressed = false;
            _previewDragging = false;
            willRemove = false;
            seg.Opacity = 1.0;
        };
        return seg;
    }

    /// <summary>分段内容：一行文字（带回 TextBlock 引用，供结构不变时就地换字）。</summary>
    (UIElement Element, TextBlock Label) SegmentContent(string text, double fontSize)
    {
        var label = new TextBlock
        {
            Text = text,
            Foreground = Brushes.White,
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return (label, label);
    }

    // ————————————————————— 候选卡片 —————————————————————

    void RefreshPalette(bool force)
    {
        if (_vm is null) return;
        if (_paletteDragging) return;   // 正拎着卡片：别把源卡片重建掉（抓鼠标的控件一旦离开可视树，拖拽会直接断）

        var now = DateTime.Now;
        var defaultCountdown = Countdown.DefaultTarget(Countdown.Gaokao, now);

        var hasDateTime = HasKey(DedupKey(IslandWidget.DateTimeKind, "", "", ""));
        var entries = new List<(string Title, string Payload, string Preview, bool Available, string Note)>
        {
            ("日期时间", "datetime", DateTimeWidget.Text(DateTimeWidget.Both, DateTimeWidget.Min, now), !hasDateTime,
                hasDateTime ? "已在岛上" : "拖上去再选日期 / 时间 / 两者，精度可选分或秒"),
            ("倒计时", "countdown", Countdown.Text(Countdown.Gaokao, null, defaultCountdown, now), true,
                "拖上去再选高考 / 中考 / 期末考 / 自定义"),
        };

        var weather = PreviewWeather;
        entries.Add(("天气", "weather:",
            weather is null ? "未启用" : $"{weather.TempText} {weather.Text}",
            weather is not null,
            weather is null ? "在「天气」页开启" : ""));

        entries.Add(("自定义文本", "text", "自己写一行", true, ""));

        foreach (var reg in _vm.Ctx.Plugins.Registry.IslandWidgetCatalog())
        {
            var value = _vm.Ctx.Plugins.Registry.IslandWidgetValue(reg.RegistrationId)?.Text ?? reg.Name;
            entries.Add((reg.Name, "plugin:" + reg.RegistrationId, value, true,
                HasKey(DedupKey(IslandWidget.Plugin, reg.RegistrationId, "", "")) ? "已在岛上" : ""));
        }

        // 日期时间与倒计时的预览每秒都在变，不放进签名里：否则整块候选区每秒重建一次，
        // 拖拽途中源卡片被换掉，手感会"跳"。这两类卡片的缩略图停在重建那一刻即可。
        var sig = string.Join("\u0002", entries.Select(x =>
            $"{x.Title}|{(x.Payload is "datetime" or "countdown" ? "" : x.Preview)}|{x.Available}|{x.Note}"));
        if (!force && sig == _paletteSig) return;
        _paletteSig = sig;

        PalettePanel.Children.Clear();
        foreach (var c in entries) PalettePanel.Children.Add(MakePaletteCard(c.Title, c.Payload, c.Preview, c.Available, c.Note));
    }

    /// <summary>
    /// 小部件的"同款"判定键 —— 候选卡的「已在岛上」与 <see cref="NormalizeInPlace"/> 的
    /// 去重必须共用这一个口径。上一版是两份实现：<c>Has</c> 里倒计时只看 Ref，
    /// 归一化却按 Ref + Text，于是"同一个目标、两个显示名"的两条倒计时被归一化留下、
    /// 又被候选卡判成已添加，用户既删不干净也加不上第三格。
    /// <para>日期时间整类只留一个（日期/时间/两者靠设置切）；插件按注册 id；
    /// 自定义文本按 id（内容重复是允许的）；倒计时按"类别 + 目标时刻"，
    /// 只有自定义类别再带上显示名 —— 非自定义类别的 Text 根本不参与渲染，留着就是重复。</para>
    /// </summary>
    static string DedupKey(string type, string refId, string text, string id) => type switch
    {
        IslandWidget.Plugin => "plugin:" + refId,
        IslandWidget.Countdown => "countdown:" + refId
            + (refId.StartsWith(Countdown.Custom + "@", StringComparison.Ordinal) && text.Length > 0
                ? "|" + text : ""),
        IslandWidget.DateTimeKind => "datetime",
        IslandWidget.TextKind => "text:" + id,
        _ => type,
    };

    static string DedupKey(IslandWidget w) => DedupKey(w.Type, w.Ref, w.Text, w.Id);

    bool HasKey(string key)
    {
        foreach (var w in _widgets)
            if (DedupKey(w) == key) return true;
        return false;
    }

    /// <summary>
    /// 按 <see cref="DedupKey"/> 裁掉重复项，每类只留第一个。返回是否发生了改动。
    /// </summary>
    bool NormalizeInPlace()
    {
        if (_widgets.Count < 2) return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<IslandWidget>(_widgets.Count);
        var changed = false;

        foreach (var w in _widgets)
        {
            var key = DedupKey(w);
            if (!seen.Add(key)) { changed = true; continue; }
            kept.Add(w);
        }

        if (!changed) return false;
        _widgets = kept;
        return true;
    }

    /// <summary>
    /// 一张候选卡片：上半是它在岛上的样子（迷你胶囊 + 实时预览），下面是名字。
    /// 拖这张卡进预览岛 = 添加；点一下 = 也添加（触摸和键盘用户走这条）。
    /// </summary>
    Border MakePaletteCard(string title, string payload, string preview, bool available, string note)
    {
        var mini = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.FromRgb(0x1c, 0x1c, 0x1e)),
            Padding = new Thickness(10, 0, 10, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var label = new TextBlock
        {
            Text = preview,
            Foreground = Brushes.White,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 130,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        mini.Child = label;

        var stack = new StackPanel();
        stack.Children.Add(mini);
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 136,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (note.Length > 0)
            stack.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = 10,
                Opacity = 0.55,
                HorizontalAlignment = HorizontalAlignment.Center,
            });

        var card = new Border
        {
            Background = (Brush)Application.Current.FindResource("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = (Brush)Application.Current.FindResource("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 8, 8),
            Child = stack,
        };
        card.ToolTip = available
            ? (note.Length > 0 ? $"{title}：{note}" : $"把「{title}」拖到上方岛上，或点击直接添加")
            : $"{title}：{note}";

        if (!available)
        {
            card.Opacity = 0.5;
            return card;
        }

        card.Cursor = Cursors.Hand;

        if (GhostLayer is null)
        {
            // 兜底（宿主窗口里没有拖影层时）：仍走系统拖放
            var start = new Point();
            var dragging = false;
            card.MouseLeftButtonDown += (_, e) =>
            {
                start = e.GetPosition(card);
                dragging = false;
            };
            card.MouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || dragging) return;
                var p = e.GetPosition(card);
                if (Math.Abs(p.X - start.X) < 4 && Math.Abs(p.Y - start.Y) < 4) return;
                dragging = true;
                DragDrop.DoDragDrop(card, new DataObject(DragFormat, payload), DragDropEffects.Copy);
            };
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (dragging) return;
                PickCard(payload);
            };
            return card;
        }

        // 天气不是在列表里加一段，而是由开关控制：不参与拖拽，只保留点击
        if (payload.StartsWith("weather:", StringComparison.Ordinal))
        {
            card.MouseLeftButtonUp += (_, _) => PickCard(payload);
            return card;
        }

        card.MouseLeftButtonDown += (_, e) => OnCardMouseDown(card, payload, preview, e);
        card.MouseMove += (_, e) => OnCardMouseMove(card, e);
        card.MouseLeftButtonUp += (_, e) => OnCardMouseUp(card, e);
        card.LostMouseCapture += (_, _) => OnCardLostCapture(card);
        return card;
    }

    // ————————————————————— 卡片拖拽（跟手拖影） —————————————————————

    void OnCardMouseDown(Border card, string payload, string preview, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (_dragArmed || _dragging) return;
        if (Window.GetWindow(this) is not { } win || win.Content is not UIElement root) return;

        _dragWindow = win;
        _dragRoot = root;
        _dragCard = card;
        _dragPayload = payload;
        _dragPreview = preview;
        _dragArmed = true;
        _dragStartPoint = e.GetPosition(root);
        card.CaptureMouse();
    }

    void OnCardMouseMove(Border card, MouseEventArgs e)
    {
        if (_dragCard != card) return;

        if (_dragArmed)
        {
            if (e.LeftButton != MouseButtonState.Pressed) { ResetCardPress(); return; }
            if (_dragRoot is null) return;
            var p = e.GetPosition(_dragRoot);
            if (Math.Abs(p.X - _dragStartPoint.X) < 4 && Math.Abs(p.Y - _dragStartPoint.Y) < 4) return;
            BeginCardDrag(p);
        }
        if (_dragging && _dragRoot is not null)
            UpdateCardDrag(e.GetPosition(_dragRoot));
    }

    void OnCardMouseUp(Border card, MouseButtonEventArgs e)
    {
        if (_dragCard != card) return;

        if (_dragArmed)
        {
            // 没拖动 = 点击直接添加（触摸 / 键盘用户的兜底）
            var payload = _dragPayload;
            ResetCardPress();
            PickCard(payload);
            e.Handled = true;
        }
        else if (_dragging && _dragRoot is not null)
        {
            CompleteCardDrag(e.GetPosition(_dragRoot));
            e.Handled = true;
        }
    }

    void OnCardLostCapture(Border card)
    {
        if (_dragCard != card) return;
        if (_dragArmed) ResetCardPress();
        else if (_dragging) CancelCardDrag();   // 捕获被系统收走（窗口失活 / Alt+Tab 等）
    }

    /// <summary>按下但还没进入拖拽：放掉鼠标捕获，清掉状态。先把 _dragCard 置空再释放捕获，LostMouseCapture 就不会回头再触发。</summary>
    void ResetCardPress()
    {
        var card = _dragCard;
        _dragArmed = false;
        _dragCard = null;
        _dragPayload = "";
        if (card is not null && card.IsMouseCaptured) card.ReleaseMouseCapture();
    }

    /// <summary>超过拖拽阈值：把卡片中间那颗小胶囊"拎起来"，变成跟着指针走的拖影。</summary>
    void BeginCardDrag(Point p)
    {
        if (_dragCard is null || _dragRoot is null || _dragWindow is null) return;
        var layer = GhostLayer;
        if (layer is null) { ResetCardPress(); return; }

        _dragArmed = false;
        _dragging = true;
        _paletteDragging = true;
        _dragOver = false;
        _dragAccept = false;

        _dragCardRect = _dragCard.TransformToAncestor(_dragRoot)
            .TransformBounds(new Rect(0, 0, _dragCard.ActualWidth, _dragCard.ActualHeight));

        _ghost = MakeDragGhost(_dragPreview);
        _ghostLayer = layer;
        _ghost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _ghostW = _ghost.DesiredSize.Width;
        _ghostH = _ghost.DesiredSize.Height;

        // 从指针位置出现（小胶囊就在卡片上半部，拾起后直接跟手）
        _ghostX = _ghostTargetX = p.X - _ghostW / 2;
        _ghostY = _ghostTargetY = p.Y - _ghostH / 2;
        _ghostCurScale = 0.9;        // 出现时略小，随后"弹"到放大态
        _ghostGoalScale = DragLiftScale;
        _ghostCurAngle = 0;
        _ghostCurOpacity = 0.96;
        _ghostGoalOpacity = 0.98;
        _ghostMove!.X = _ghostX;
        _ghostMove.Y = _ghostY;
        _ghostScale!.ScaleX = _ghostScale.ScaleY = _ghostCurScale;
        _ghostRotate!.Angle = 0;
        _ghost.Opacity = _ghostCurOpacity;
        Canvas.SetLeft(_ghost, 0);
        Canvas.SetTop(_ghost, 0);
        layer.Children.Add(_ghost);

        _dragCard.Opacity = 0.35;   // 原位留个"坑"，看得出小胶囊是从哪儿拎起来的

        _ghostFrameAt = DateTime.UtcNow;
        CompositionTarget.Rendering += OnGhostRendering;
        _dragWindow.PreviewKeyDown += OnDragWindowKeyDown;
        _dragWindow.Deactivated += OnDragWindowDeactivated;
        _dragEventsHooked = true;
        Mouse.OverrideCursor = Cursors.SizeAll;
    }

    /// <summary>
    /// 拖影外观：就是卡片中间那颗渲染出来的小胶囊（#1C1C1E 圆角胶囊 + 预览文字），
    /// 拎起来后加一点阴影浮在指针上 —— 拖到岛上时直接和岛长得一样，能"融"进去。
    /// </summary>
    Border MakeDragGhost(string preview)
    {
        var ghost = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.FromRgb(0x1c, 0x1c, 0x1e)),
            Padding = new Thickness(10, 0, 10, 0),
            Child = new TextBlock
            {
                Text = preview,
                Foreground = Brushes.White,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 160,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
            RenderTransformOrigin = new Point(0.5, 0.5),
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.42,
                Color = Colors.Black,
            },
        };

        _ghostMove = new TranslateTransform();
        _ghostScale = new ScaleTransform(1, 1);
        _ghostRotate = new RotateTransform(0);
        var group = new TransformGroup();
        group.Children.Add(_ghostMove);
        group.Children.Add(_ghostScale);
        group.Children.Add(_ghostRotate);
        ghost.RenderTransform = group;
        return ghost;
    }

    /// <summary>
    /// 拖影每帧平滑追上指针（并随横向速度轻微倾斜）。
    /// 悬停在岛上时目标点改为"融合占位段"的中心：小胶囊飞进岛尾、缩小并淡出，占位段同时长出来。
    /// </summary>
    void OnGhostRendering(object? sender, EventArgs e)
    {
        if (!_dragging || _ghost is null || _ghostMove is null || _ghostScale is null || _ghostRotate is null) return;

        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _ghostFrameAt).TotalSeconds, 1 / 240.0, 0.05);
        _ghostFrameAt = now;

        if (_dragAccept && _dragRoot is not null)
        {
            var slot = MergeSlotPoint(_dragRoot);
            _ghostTargetX = slot.X - _ghostW / 2;
            _ghostTargetY = slot.Y - _ghostH / 2;
        }

        var k = 1 - Math.Exp(-dt * 26);
        var prevX = _ghostX;
        _ghostX += (_ghostTargetX - _ghostX) * k;
        _ghostY += (_ghostTargetY - _ghostY) * k;
        var vx = (_ghostX - prevX) / dt;   // DIP/s

        var ks = 1 - Math.Exp(-dt * 18);
        _ghostCurScale += (_ghostGoalScale - _ghostCurScale) * ks;
        var goalAngle = _dragAccept ? 0 : Math.Clamp(vx * 0.010, -5, 5);
        _ghostCurAngle += (goalAngle - _ghostCurAngle) * ks;
        _ghostCurOpacity += (_ghostGoalOpacity - _ghostCurOpacity) * (1 - Math.Exp(-dt * 22));

        _ghostMove.X = _ghostX;
        _ghostMove.Y = _ghostY;
        _ghostScale.ScaleX = _ghostScale.ScaleY = _ghostCurScale;
        _ghostRotate.Angle = _ghostCurAngle;
        _ghost.Opacity = _ghostCurOpacity;
    }

    /// <summary>拖影移动中：判断是否在岛上、能不能放；可放时让岛里直接长出占位段并高亮。</summary>
    void UpdateCardDrag(Point p)
    {
        if (!_dragging || _dragRoot is null) return;

        var over = CapsuleHitRect(_dragRoot).Contains(p);
        var accept = over && CanAccept(_dragPayload);

        if (over != _dragOver || accept != _dragAccept)
        {
            _dragOver = over;
            _dragAccept = accept;

            if (accept)
            {
                // 融合：占位段先长进岛里，小胶囊飞过去淡入其中
                PreviewCapsule.BorderBrush = DropHighlightBrush;
                DragHint.Text = "松开即融入灵动岛";
                PulseCapsule(1.045);
                SetMergePreview(true);
                _ghostGoalScale = DragDockScale;
                _ghostGoalOpacity = 0;
                Mouse.OverrideCursor = Cursors.Hand;
            }
            else
            {
                // 离开岛（或不能放）：撤掉占位段，小胶囊重新露出来跟手
                PreviewCapsule.BorderBrush = Brushes.Transparent;
                PulseCapsule(1.0);
                SetMergePreview(false);
                _ghostGoalScale = DragLiftScale;
                _ghostGoalOpacity = 0.98;
                if (over)
                {
                    DragHint.Text = _widgets.Count >= IslandWidgetStore.MaxCount
                        ? "小部件数量已达上限，无法再添加"
                        : "这个小部件已经在岛上了";
                    Mouse.OverrideCursor = Cursors.No;
                }
                else
                {
                    DragHint.Text = "拖到上方岛上松开即可添加";
                    Mouse.OverrideCursor = Cursors.SizeAll;
                }
            }
        }

        if (!accept)
        {
            // 跟手：小胶囊居中贴在指针上
            _ghostTargetX = p.X - _ghostW / 2;
            _ghostTargetY = p.Y - _ghostH / 2;
        }
        // accept 时目标点在 OnGhostRendering 里按占位段的实时位置算（布局一更新就能跟上）
    }

    /// <summary>松手：在岛上且可放 → 占位段就地变成真小部件；否则撤掉占位、小胶囊飞回原位。</summary>
    void CompleteCardDrag(Point p)
    {
        if (!_dragging) return;
        UpdateCardDrag(p);

        var accepted = _dragOver && _dragAccept;
        var payload = _dragPayload;
        var ghost = _ghost;
        var layer = _ghostLayer;
        var move = _ghostMove;
        var scale = _ghostScale;
        var rotate = _ghostRotate;
        var card = _dragCard;

        // 融合成功时保留占位段，等 PickCard 重建预览时原地换成真小部件（不闪）
        FinishDragState(card, keepMerge: accepted);

        if (accepted)
        {
            // 拖影此时已淡入占位段：直接摘掉即可，无需退场动画
            if (ghost is not null && layer is not null) layer.Children.Remove(ghost);
            PickCard(payload);
            // 「自定义文本」等不会立刻落盘的：收掉占位段并刷新预览
            if (_mergeSegment is not null)
            {
                SetMergePreview(false);
                RefreshPreview(true);
            }
            return;
        }

        if (ghost is not null && layer is not null && move is not null && scale is not null && rotate is not null)
        {
            // 取消：露回拖影并飞回原卡片的位置
            RestoreGhostForFlight(ghost);
            AnimateGhost(layer, ghost, move, scale, rotate,
                _dragCardRect.Left, _dragCardRect.Top, 1.0, 170, EasingMode.EaseOut,
                onDone: null);
        }
        RefreshPalette(true);
    }

    /// <summary>Esc / 窗口失活 / 鼠标捕获被系统收走：取消拖拽，撤占位、拖影飞回原位。</summary>
    void CancelCardDrag()
    {
        if (!_dragging)
        {
            if (_dragArmed) ResetCardPress();
            return;
        }

        var ghost = _ghost;
        var layer = _ghostLayer;
        var move = _ghostMove;
        var scale = _ghostScale;
        var rotate = _ghostRotate;
        var card = _dragCard;

        FinishDragState(card, keepMerge: false);

        if (ghost is not null && layer is not null && move is not null && scale is not null && rotate is not null)
        {
            RestoreGhostForFlight(ghost);
            AnimateGhost(layer, ghost, move, scale, rotate,
                _dragCardRect.Left, _dragCardRect.Top, 1.0, 150, EasingMode.EaseOut,
                onDone: null);
        }
        RefreshPalette(true);
    }

    /// <summary>取消时如果拖影已经淡进占位段，重新把它显出来再飞回去。</summary>
    static void RestoreGhostForFlight(Border ghost)
    {
        ghost.BeginAnimation(OpacityProperty, null);
        ghost.Opacity = 0.98;
    }

    /// <summary>清掉拖拽状态机与输入挂接（不动拖影的退场动画）。</summary>
    void FinishDragState(Border? card, bool keepMerge)
    {
        DetachDragInput();

        _dragging = false;
        _dragArmed = false;
        _dragOver = false;
        _dragAccept = false;
        _dragCard = null;
        _dragPayload = "";
        _paletteDragging = false;
        _ghost = null;
        _ghostMove = null;
        _ghostScale = null;
        _ghostRotate = null;

        Mouse.OverrideCursor = null;
        if (card is not null)
        {
            card.Opacity = 1;
            if (card.IsMouseCaptured) card.ReleaseMouseCapture();
        }
        if (!keepMerge) SetMergePreview(false);
        ResetDragVisuals();
    }

    void DetachDragInput()
    {
        CompositionTarget.Rendering -= OnGhostRendering;
        if (_dragEventsHooked && _dragWindow is not null)
        {
            _dragWindow.PreviewKeyDown -= OnDragWindowKeyDown;
            _dragWindow.Deactivated -= OnDragWindowDeactivated;
        }
        _dragEventsHooked = false;
    }

    void OnDragWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CancelCardDrag();
    }

    void OnDragWindowDeactivated(object? sender, EventArgs e) => CancelCardDrag();

    /// <summary>拖影退场动画：位置 → 缩放 → 淡出，结束后从拖影层摘掉并回调。</summary>
    void AnimateGhost(Canvas layer, Border ghost, TranslateTransform move, ScaleTransform scale, RotateTransform rotate,
                      double toX, double toY, double toScale, int ms, EasingMode ease, Action? onDone)
    {
        var dur = TimeSpan.FromMilliseconds(ms);
        var es = new CubicEase { EasingMode = ease };

        var fade = new DoubleAnimation(0, dur) { EasingFunction = es };
        fade.Completed += (_, _) =>
        {
            layer.Children.Remove(ghost);
            if (IsLoaded) onDone?.Invoke();
        };

        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(toX, dur) { EasingFunction = es });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(toY, dur) { EasingFunction = es });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(toScale, dur) { EasingFunction = es });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(toScale, dur) { EasingFunction = es });
        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, dur) { EasingFunction = es });
        ghost.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>预览胶囊的落点判定区（胶囊本身 + 一圈宽容边）。</summary>
    Rect CapsuleHitRect(UIElement root)
    {
        var r = PreviewCapsule.TransformToAncestor(root)
            .TransformBounds(new Rect(0, 0, PreviewCapsule.ActualWidth, PreviewCapsule.ActualHeight));
        r.Inflate(24, 26);
        return r;
    }

    /// <summary>新小部件的插入位：预览串尾部、胶囊右侧留白处（中心点，窗口根坐标）。</summary>
    Point InsertSlotPoint(UIElement root)
    {
        var local = new Point(
            Math.Max(14, PreviewCapsule.ActualWidth - 16 - 18),
            PreviewCapsule.ActualHeight / 2);
        return PreviewCapsule.TransformToAncestor(root).Transform(local);
    }

    /// <summary>融合落点：占位段已经在岛里时取它的中心，否则退回胶囊尾部的插入位。</summary>
    Point MergeSlotPoint(UIElement root)
    {
        if (_mergeSegment is not null && _mergeSegment.ActualWidth > 0)
            return _mergeSegment.TransformToAncestor(root)
                .Transform(new Point(_mergeSegment.ActualWidth / 2, _mergeSegment.ActualHeight / 2));
        return InsertSlotPoint(root);
    }

    /// <summary>
    /// 悬停可放时在岛预览尾部插入一个"融合占位段"：分隔虚线 + 小部件文案，
    /// 与真正添加后的样子一致 —— 岛随之变长，小胶囊淡入其中，看起来就是和岛融在一起。
    /// </summary>
    void SetMergePreview(bool on)
    {
        if (on)
        {
            if (_mergeSegment is not null) return;
            _mergeSegment = MakeMergeSegment(_dragPreview);
            PreviewStrip.Children.Add(_mergeSegment);

            var dur = TimeSpan.FromMilliseconds(160);
            var es = new CubicEase { EasingMode = EasingMode.EaseOut };
            _mergeSegment.BeginAnimation(OpacityProperty, new DoubleAnimation(1, dur) { EasingFunction = es });
            if (_mergeSegment.RenderTransform is ScaleTransform st)
            {
                st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, dur) { EasingFunction = es });
                st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, dur) { EasingFunction = es });
            }
        }
        else if (_mergeSegment is not null)
        {
            if (ReferenceEquals(_mergeSegment.Parent, PreviewStrip))
                PreviewStrip.Children.Remove(_mergeSegment);
            _mergeSegment = null;
        }
    }

    Border MakeMergeSegment(string text)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Width = 1,
            Height = 16,
            Stroke = SegmentDividerBrush,
            StrokeDashArray = new DoubleCollection { 2, 2 },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 7, 0),
        });
        panel.Children.Add(SegmentContent(text, WidgetPreviewFont).Element);

        return new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(9),
            Child = panel,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(0.72, 0.72),
        };
    }

    /// <summary>胶囊高亮时的轻微缩放脉冲（0.5 中心，避免布局跳动）。</summary>
    void PulseCapsule(double scale)
    {
        var dur = TimeSpan.FromMilliseconds(140);
        var es = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        PreviewCapsuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, dur) { EasingFunction = es });
        PreviewCapsuleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, dur) { EasingFunction = es });
    }

    /// <summary>页面卸载等场景：立刻撤掉拖影与输入挂接，不留残影。</summary>
    void AbortDragSilently()
    {
        DetachDragInput();

        if (_ghost is not null && _ghostLayer is not null)
            _ghostLayer.Children.Remove(_ghost);
        if (_mergeSegment is not null)
        {
            if (ReferenceEquals(_mergeSegment.Parent, PreviewStrip))
                PreviewStrip.Children.Remove(_mergeSegment);
            _mergeSegment = null;
        }

        var card = _dragCard;
        _dragging = false;
        _dragArmed = false;
        _dragOver = false;
        _dragAccept = false;
        _dragCard = null;
        _dragPayload = "";
        _paletteDragging = false;
        _ghost = null;
        _ghostLayer = null;
        _ghostMove = null;
        _ghostScale = null;
        _ghostRotate = null;
        Mouse.OverrideCursor = null;

        if (card is not null)
        {
            card.Opacity = 1;
            if (card.IsMouseCaptured) card.ReleaseMouseCapture();
        }
        if (PreviewCapsule is not null)
        {
            PreviewCapsule.BorderBrush = Brushes.Transparent;
            PreviewCapsuleScale.ScaleX = PreviewCapsuleScale.ScaleY = 1;
            DragHint.Text = DefaultDragHint;
        }
    }

    void PickCard(string payload)
    {
        if (payload.StartsWith("weather:", StringComparison.Ordinal))
        {
            // 天气不在用户列表里，它由开关控制：点一下直接开
            if (_vm is not null && !_vm.IslandShowWeather) _vm.IslandShowWeather = true;
            return;
        }
        if (payload == "text")
        {
            CustomTextPanel.Visibility = Visibility.Visible;
            CustomTextBox.Text = "";
            CustomTextBox.Focus();
            return;
        }
        if (TryCreate(payload) is { } w) Add(w);
    }

    // ————————————————————— 添加 —————————————————————

    /// <summary>同一个内置类型只允许一个：日期时间 / 每个插件小部件各一段，倒计时按类别+时刻，自定义文本不限。</summary>
    bool CanAdd(string type, string refId, string text = "")
    {
        if (_widgets.Count >= IslandWidgetStore.MaxCount) return false;
        return !HasKey(DedupKey(type, refId, text, ""));
    }

    IslandWidget? TryCreate(string payload)
    {
        if (payload == "datetime")
            return CanAdd(IslandWidget.DateTimeKind, "")
                ? new IslandWidget(IslandWidgetStore.NewId(), IslandWidget.DateTimeKind,
                    DateTimeWidget.MakeRef(DateTimeWidget.Both, DateTimeWidget.Min))
                : null;
        if (payload == "countdown")
        {
            var target = Countdown.DefaultTarget(Countdown.Gaokao, DateTime.Now);
            var refId = Countdown.MakeRef(Countdown.Gaokao, target);
            if (!CanAdd(IslandWidget.Countdown, refId)) return null;
            return new IslandWidget(IslandWidgetStore.NewId(), IslandWidget.Countdown, refId);
        }
        if (payload.StartsWith("plugin:", StringComparison.Ordinal))
        {
            var reg = payload["plugin:".Length..];
            return CanAdd(IslandWidget.Plugin, reg) ? new IslandWidget(IslandWidgetStore.NewId(), IslandWidget.Plugin, reg) : null;
        }
        return null;
    }

    void Add(IslandWidget w)
    {
        _widgets.Add(w);
        Save();
        // 有设置的组件：拖上去就把设置浮层弹出来（日期时间/倒计时先选想要的样式与时间）
        if (w.Type is IslandWidget.DateTimeKind or IslandWidget.Countdown) OpenWidgetSettings(w.Id);
    }

    void OnAddCustomText(object sender, RoutedEventArgs e)
    {
        var text = (CustomTextBox.Text ?? "").Trim();
        if (text.Length == 0) return;
        if (_widgets.Count >= IslandWidgetStore.MaxCount)
        {
            LengthWarning.Visibility = Visibility.Visible;
            return;
        }
        _widgets.Add(new IslandWidget(IslandWidgetStore.NewId(), IslandWidget.TextKind, Text: text));
        CustomTextPanel.Visibility = Visibility.Collapsed;
        Save();
    }

    void OnCancelCustomText(object sender, RoutedEventArgs e) =>
        CustomTextPanel.Visibility = Visibility.Collapsed;

    // ————————————————————— 拖放 —————————————————————

    void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DragFormat) && CanAccept(e.Data.GetData(DragFormat) as string))
        {
            e.Effects = DragDropEffects.Copy;
            // DragOver 在按住不放地移动鼠标时是**逐帧**回调的（一趟拖拽几百次）：
            // 原来每次 new 一支 SolidColorBrush 并赋给 BorderBrush，等于每次白扔一个
            // 依赖属性对象还连带触发一次重绘。换成冻结的静态画刷后重复赋值会被 WPF 自身短路。
            PreviewCapsule.BorderBrush = DropHighlightBrush;
            DragHint.Text = "松开即添加到灵动岛";
        }
        else e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>
    /// 拖放悬停时能不能放手：统一问 <see cref="TryCreate"/>，
    /// 免得两边各维护一套白名单（以前时钟("clock:s")与倒计时都被漏掉，拖上去显示禁止图标）。
    /// </summary>
    bool CanAccept(string? payload)
    {
        if (payload is null) return false;
        if (payload == "text" || payload.StartsWith("weather:", StringComparison.Ordinal))
            return _widgets.Count < IslandWidgetStore.MaxCount;
        return TryCreate(payload) is not null;
    }

    void OnPreviewDragLeave(object sender, DragEventArgs e) => ResetDragVisuals();

    void OnPreviewDrop(object sender, DragEventArgs e)
    {
        ResetDragVisuals();
        if (e.Data.GetData(DragFormat) is string payload) PickCard(payload);
        e.Handled = true;
    }

    void ResetDragVisuals()
    {
        PreviewCapsule.BorderBrush = Brushes.Transparent;
        DragHint.Text = DefaultDragHint;
        PulseCapsule(1.0);
    }

    // ————————————————————— 超长提醒 —————————————————————

    void UpdateLengthWarning()
    {
        var island = _vm?.Ctx.Island;
        if (island is null || !island.IsVisible ||
            island.State is not (Windows.IslandState.Compact or Windows.IslandState.Countdown))
        {
            LengthWarning.Visibility = Visibility.Collapsed;
            return;
        }
        var work = WindowUtil.WorkAreaDip(island);
        var ratio = work.Width > 0 ? island.Width / work.Width : 0;
        LengthWarning.Visibility = ratio > 0.6 ? Visibility.Visible : Visibility.Collapsed;
    }
}
