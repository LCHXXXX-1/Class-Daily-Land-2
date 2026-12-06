using System.Windows;
using System.Windows.Media;

namespace ClassDailyLand2.App.Theme;

/// <summary>
/// 主题切换服务：换掉 App.Resources 里的 Tokens.Light/Dark 字典，
/// 所有 DynamicResource 立刻重解析（设置中心整窗换色，不重建可视树）。
/// 岛 / 主窗 / 面板是自绘的，走 <see cref="Palette"/>，这里同步调用它，保证两边颜色同源。
/// </summary>
public static class ThemeService
{
    // ★ 主题字典的 pack URI 必须带程序集名。
    //   `pack://application:,,,/Themes/x.xaml` 是相对**入口程序集**解析的，
    //   程序一旦被别的宿主加载（冒烟测试 / 内嵌宿主）就找不到资源，
    //   表现是启动到 ThemeService.Apply 就抛 IOException。
    static readonly string AsmPart =
        Uri.EscapeDataString(typeof(ThemeService).Assembly.GetName().Name ?? "");

    static readonly string LightSource = $"pack://application:,,,/{AsmPart};component/Themes/Tokens.Light.xaml";
    static readonly string DarkSource = $"pack://application:,,,/{AsmPart};component/Themes/Tokens.Dark.xaml";

    /// <summary>当前是否为深色（跟随系统时按系统实际值）。</summary>
    public static bool IsDark { get; private set; }

    /// <summary>主题字典已替换后触发（自绘窗口用它重画）。</summary>
    public static event Action? Changed;

    /// <summary>mode：system / light / dark。</summary>
    public static void Apply(string mode)
    {
        IsDark = mode switch
        {
            "light" => false,
            "dark" => true,
            _ => IsSystemDark(),
        };

        SwapThemeDictionary(IsDark);
        ApplyAccentCore();            // 深浅变了，强调色要重算（深色下种子要提亮）
        Palette.SetAccent(ColorThemes.ForBackground(ColorThemes.Get(_colorTheme), IsDark));
        Palette.Apply(mode);          // 岛 / 主窗 / 面板同步
        Changed?.Invoke();
    }

    // ————————————————————— 配色主题 —————————————————————

    static string _colorTheme = "blue";
    static ResourceDictionary? _accentDict;

    /// <summary>当前配色主题 key（blue / violet / teal / green / amber / rose / graphite）。</summary>
    public static string ColorThemeKey => _colorTheme;

    /// <summary>换配色主题：只替换强调色系，深浅色板不动。</summary>
    public static void ApplyColorTheme(string key)
    {
        _colorTheme = ColorThemes.Get(key).Key;
        ApplyAccentCore();
        Palette.SetAccent(ColorThemes.ForBackground(ColorThemes.Get(_colorTheme), IsDark));
        Palette.Refresh();            // 自绘窗口（岛/主窗/面板）跟着重画
        Changed?.Invoke();
    }

    /// <summary>
    /// 只记录配色 key，**不做任何刷新**。
    /// 供「深浅色 + 配色同时改」时合并成一次 <see cref="Apply"/> 用：
    /// Apply 内部会按 <c>_colorTheme</c> 重算强调色，所以先设它再 Apply 等价于两次调用，
    /// 但整窗口只重绘一遍。
    /// </summary>
    public static void SetColorThemeWithoutRefresh(string key) => _colorTheme = ColorThemes.Get(key).Key;

    /// <summary>
    /// 生成一份"强调色覆盖字典"并合并到 App 级资源**末尾**（后合并的优先）。
    /// 只覆盖与强调色相关的键，其他色板继续用 Tokens.Light/Dark —— 这样加主题色
    /// 不需要再复制两整套色板文件。
    /// </summary>
    static void ApplyAccentCore()
    {
        var app = Application.Current;
        if (app is null) return;

        var theme = ColorThemes.Get(_colorTheme);
        var bg = ColorThemes.ForBackground(theme, IsDark);
        var fg = ColorThemes.ForForeground(theme, IsDark);

        var dict = new ResourceDictionary
        {
            ["AccentFillColorDefaultBrush"] = Solid(bg),
            ["AccentFillColorSecondaryBrush"] = Solid(ColorThemes.WithAlpha(bg, 0xE6)),
            ["AccentFillColorTertiaryBrush"] = Solid(ColorThemes.WithAlpha(bg, 0xCC)),
            ["AccentTextFillColorPrimaryBrush"] = Solid(fg),
            ["AccentTextFillColorTertiaryBrush"] = Solid(ColorThemes.WithAlpha(fg, 0x80)),
            ["SystemFillColorAttentionBrush"] = Solid(bg),
            // 导航/列表选中底：玻璃上要薄一点，太浓会变成"一块色斑"
            ["NavSelectedBrush"] = Solid(ColorThemes.WithAlpha(bg, IsDark ? (byte)0x33 : (byte)0x1C)),
            ["NavSelectedHoverBrush"] = Solid(ColorThemes.WithAlpha(bg, IsDark ? (byte)0x47 : (byte)0x2A)),
            ["AccentGlowEffect"] = Glow(bg),
        };

        // 覆盖字典必须排在最后（MergedDictionaries 后加入的优先）
        var all = app.Resources.MergedDictionaries;
        if (_accentDict is not null)
        {
            var index = all.IndexOf(_accentDict);
            if (index >= 0)
            {
                all[index] = dict;
                _accentDict = dict;
                return;
            }
        }
        all.Add(dict);
        _accentDict = dict;
    }

    static SolidColorBrush Solid(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }

    static System.Windows.Media.Effects.DropShadowEffect Glow(Color c)
    {
        var effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = c,
            Opacity = 0.32,
            BlurRadius = 10,
            ShadowDepth = 2,
            Direction = 270,
        };
        effect.Freeze();
        return effect;
    }

    static void SwapThemeDictionary(bool dark)
    {
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var target = dark ? DarkSource : LightSource;
        var other = dark ? LightSource : DarkSource;

        // 已经是目标主题就别再动：重复 Add 会让字典里堆好几份色板，
        // 反复替换还会让整窗可视树重解析（值没变也当变化处理，是这类 bug 的根源）
        for (var i = 0; i < dictionaries.Count; i++)
        {
            var source = dictionaries[i].Source?.OriginalString;
            if (source is null) continue;
            if (SameUri(source, target)) return;
            if (!SameUri(source, other)) continue;

            dictionaries[i] = new ResourceDictionary { Source = new Uri(target, UriKind.Absolute) };
            return;
        }

        dictionaries.Add(new ResourceDictionary { Source = new Uri(target, UriKind.Absolute) });
    }

    static bool SameUri(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    static string Normalize(string uri)
    {
        var text = uri.Replace("pack://application:,,,/", "").TrimStart('/');
        // 去掉 "程序集名;component/" 前缀，比较时只看 "Themes/Tokens.X.xaml"
        var mark = text.IndexOf(";component/", StringComparison.OrdinalIgnoreCase);
        return mark >= 0 ? text[(mark + ";component/".Length)..] : text;
    }

    static bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int i) return i == 0;
        }
        catch { /* 读不到注册表就按浅色（与 tokens.css 默认 :root 一致） */ }
        return false;
    }

    /// <summary>取当前主题下的资源（画刷等），供代码里取色用。</summary>
    public static T? Find<T>(string key) where T : class =>
        Application.Current.TryFindResource(key) as T;

    public static Brush Text => Find<Brush>("TextFillColorPrimaryBrush") ?? Brushes.Black;
    public static Brush TextSecondary => Find<Brush>("TextFillColorSecondaryBrush") ?? Brushes.Gray;
    public static Brush Accent => Find<Brush>("AccentFillColorDefaultBrush") ?? Brushes.DodgerBlue;
}
