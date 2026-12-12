using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ClassDailyLand2.App.Controls.Touch;

// ============================================================================
//  触摸大屏控件库（全新代码，不沿用旧 FluentControls）
//
//  设计目标：班级大屏 + 手指点按。
//    · 点击区大：行 ≥ 64、按钮 ≥ 52、开关 64×36；
//    · 反馈靠"按压/选中"，不依赖鼠标悬停（触摸屏没有 hover）；
//    · 字号大、留白松、圆角大；
//    · 玻璃渲染仍走 LiquidGlass，这里只负责版式控件。
//
//  这些控件供重写后的各界面使用；旧界面在切换前不受影响。
// ============================================================================

/// <summary>大开关（64×36 胶囊，圆钮 28，按压/选中态清晰）。绑定 IsChecked。</summary>
public class TouchToggle : CheckBox
{
    static TouchToggle()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchToggle),
            new FrameworkPropertyMetadata(typeof(TouchToggle)));
    }

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(TouchToggle), new PropertyMetadata(""));

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
}

/// <summary>大按钮（≥52 高）。Variant：Accent / Neutral / Ghost / Danger。</summary>
public class TouchButton : Button
{
    static TouchButton()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchButton),
            new FrameworkPropertyMetadata(typeof(TouchButton)));
    }

    public static readonly DependencyProperty VariantProperty = DependencyProperty.Register(
        nameof(Variant), typeof(TouchButtonVariant), typeof(TouchButton),
        new PropertyMetadata(TouchButtonVariant.Neutral));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(TouchButton), new PropertyMetadata(null));

    public TouchButtonVariant Variant { get => (TouchButtonVariant)GetValue(VariantProperty); set => SetValue(VariantProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
}

public enum TouchButtonVariant { Neutral, Accent, Ghost, Danger }

/// <summary>
/// 大磁贴（首页/导航用的方块入口）：图标章 + 标题 + 说明，整块可点。
/// Icon 传 Geometry，TileColor 传强调色，CommandParameter 传目标 id。
/// </summary>
public class TouchTile : Button
{
    static TouchTile()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchTile),
            new FrameworkPropertyMetadata(typeof(TouchTile)));
    }

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(TouchTile), new PropertyMetadata(""));

    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(TouchTile), new PropertyMetadata(""));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(TouchTile), new PropertyMetadata(null));

    public static readonly DependencyProperty TileColorProperty = DependencyProperty.Register(
        nameof(TileColor), typeof(Brush), typeof(TouchTile), new PropertyMetadata(null));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public Brush? TileColor { get => (Brush?)GetValue(TileColorProperty); set => SetValue(TileColorProperty, value); }
}

/// <summary>
/// 大设置行：左标题+说明，右控件区。MinHeight 64，整行可作为点击目标（IsClickable）。
/// 分隔线由模板按 AlternationIndex 画（首行不画）。
/// </summary>
public class TouchRow : ContentControl
{
    static TouchRow()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchRow),
            new FrameworkPropertyMetadata(typeof(TouchRow)));
    }

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(TouchRow), new PropertyMetadata(""));

    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(TouchRow), new PropertyMetadata(""));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(TouchRow), new PropertyMetadata(null));

    public static readonly DependencyProperty TileColorProperty = DependencyProperty.Register(
        nameof(TileColor), typeof(Brush), typeof(TouchRow), new PropertyMetadata(null));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public Brush? TileColor { get => (Brush?)GetValue(TileColorProperty); set => SetValue(TileColorProperty, value); }
}

/// <summary>大卡片容器（16 圆角、细边、顶边高光）。ItemsControl，子项多为 TouchRow。</summary>
public class TouchCard : ItemsControl
{
    static TouchCard()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchCard),
            new FrameworkPropertyMetadata(typeof(TouchCard)));
    }

    public static readonly DependencyProperty CardPaddingProperty = DependencyProperty.Register(
        nameof(CardPadding), typeof(Thickness), typeof(TouchCard), new PropertyMetadata(new Thickness(0)));

    public Thickness CardPadding { get => (Thickness)GetValue(CardPaddingProperty); set => SetValue(CardPaddingProperty, value); }
}

/// <summary>大分区：彩色图标章 + 标题 + 卡片 + 脚注。</summary>
public class TouchSection : ItemsControl
{
    static TouchSection()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchSection),
            new FrameworkPropertyMetadata(typeof(TouchSection)));
    }

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(TouchSection), new PropertyMetadata(""));

    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(
        nameof(Note), typeof(string), typeof(TouchSection), new PropertyMetadata(""));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(TouchSection), new PropertyMetadata(null));

    public static readonly DependencyProperty TileColorProperty = DependencyProperty.Register(
        nameof(TileColor), typeof(Brush), typeof(TouchSection), new PropertyMetadata(null));

    public static readonly DependencyProperty CardPaddingProperty = DependencyProperty.Register(
        nameof(CardPadding), typeof(Thickness), typeof(TouchSection), new PropertyMetadata(new Thickness(0)));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public Brush? TileColor { get => (Brush?)GetValue(TileColorProperty); set => SetValue(TileColorProperty, value); }
    public Thickness CardPadding { get => (Thickness)GetValue(CardPaddingProperty); set => SetValue(CardPaddingProperty, value); }
}

/// <summary>大页头：图标章 + 大标题（36）+ 导语。</summary>
public class TouchPageHeader : Control
{
    static TouchPageHeader()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchPageHeader),
            new FrameworkPropertyMetadata(typeof(TouchPageHeader)));
    }

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(TouchPageHeader), new PropertyMetadata(""));

    public static readonly DependencyProperty LeadProperty = DependencyProperty.Register(
        nameof(Lead), typeof(string), typeof(TouchPageHeader), new PropertyMetadata(""));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(TouchPageHeader), new PropertyMetadata(null));

    public static readonly DependencyProperty TileColorProperty = DependencyProperty.Register(
        nameof(TileColor), typeof(Brush), typeof(TouchPageHeader), new PropertyMetadata(null));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Lead { get => (string)GetValue(LeadProperty); set => SetValue(LeadProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public Brush? TileColor { get => (Brush?)GetValue(TileColorProperty); set => SetValue(TileColorProperty, value); }
}

/// <summary>大分段选择器（互斥选项，大点击区）。SelectedValue 双向绑定字符串。</summary>
public class TouchSelector : ItemsControl
{
    static TouchSelector()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchSelector),
            new FrameworkPropertyMetadata(typeof(TouchSelector)));
    }

    bool _syncing;

    public TouchSelector()
    {
        // 选项是 RadioButton：勾选某项 → 写回 SelectedValue
        AddHandler(RadioButton.CheckedEvent, new RoutedEventHandler(OnItemChecked));
        Loaded += (_, _) => SyncFromValue();
    }

    public static readonly DependencyProperty SelectedValueProperty = DependencyProperty.Register(
        nameof(SelectedValue), typeof(string), typeof(TouchSelector),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedValueChanged));

    public string SelectedValue { get => (string)GetValue(SelectedValueProperty); set => SetValue(SelectedValueProperty, value); }

    public event Action<string>? SelectedChanged;

    void OnItemChecked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        if (e.OriginalSource is TouchSelectorItem item)
            SelectedValue = item.Value;
    }

    static void OnSelectedValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TouchSelector s) return;
        s.SyncFromValue();
        s.SelectedChanged?.Invoke((string)e.NewValue);
    }

    void SyncFromValue()
    {
        _syncing = true;
        foreach (var item in Items.OfType<TouchSelectorItem>())
            item.IsChecked = string.Equals(item.Value, SelectedValue, StringComparison.Ordinal);
        _syncing = false;
    }
}

/// <summary>分段选项（Value + Label）。</summary>
public class TouchSelectorItem : RadioButton
{
    static TouchSelectorItem()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchSelectorItem),
            new FrameworkPropertyMetadata(typeof(TouchSelectorItem)));
    }

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(TouchSelectorItem), new PropertyMetadata(""));

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(TouchSelectorItem), new PropertyMetadata(""));

    public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
}

/// <summary>大数值步进器：− 数值 +，按钮 48px，长按连续增减。</summary>
public class TouchStepper : Control
{
    static TouchStepper() => DefaultStyleKeyProperty.OverrideMetadata(typeof(TouchStepper),
        new FrameworkPropertyMetadata(typeof(TouchStepper)));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(TouchStepper),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged));
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(TouchStepper), new PropertyMetadata(0.0));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(TouchStepper), new PropertyMetadata(100.0));
    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step), typeof(double), typeof(TouchStepper), new PropertyMetadata(1.0));
    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
        nameof(Suffix), typeof(string), typeof(TouchStepper), new PropertyMetadata(""));
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(TouchStepper), new PropertyMetadata("数值"));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Step { get => (double)GetValue(StepProperty); set => SetValue(StepProperty, value); }
    public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

    public string DisplayText => Value.ToString("0.##", CultureInfo.CurrentCulture) + Suffix;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Dec") is RepeatButton dec) { dec.Click -= OnDec; dec.Click += OnDec; }
        if (GetTemplateChild("PART_Inc") is RepeatButton inc) { inc.Click -= OnInc; inc.Click += OnInc; }
        Refresh();
    }

    private void OnDec(object s, RoutedEventArgs e) => Nudge(-Step);
    private void OnInc(object s, RoutedEventArgs e) => Nudge(Step);

    private void Nudge(double d)
    {
        double v = Math.Clamp(Math.Round(Value + d, 4), Minimum, Maximum);
        if (Math.Abs(v - Value) < 0.0001) return;
        SetCurrentValue(ValueProperty, v);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((TouchStepper)d).Refresh();

    private void Refresh()
    {
        if (GetTemplateChild("PART_Value") is TextBlock tb) tb.Text = DisplayText;
        if (GetTemplateChild("PART_Dec") is RepeatButton dec) dec.IsEnabled = Value > Minimum;
        if (GetTemplateChild("PART_Inc") is RepeatButton inc) inc.IsEnabled = Value < Maximum;
    }
}