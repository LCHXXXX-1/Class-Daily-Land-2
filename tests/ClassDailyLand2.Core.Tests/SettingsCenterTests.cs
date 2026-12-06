using ClassDailyLand2.Core.Managers;
using ClassDailyLand2.Core.Models;
using ClassDailyLand2.Core.Storage;
using Xunit;

namespace ClassDailyLand2.Core.Tests;

/// <summary>
/// 设置中心（XAML 版）依赖的模型不变量：
/// 页面靠 PageKeys 做「本页恢复默认」，靠 AppSettings 的类型校验挡住坏值，
/// 这两条一旦破了，界面上就是「改了没生效」或「恢复默认漏项」。
/// </summary>
public class SettingsCenterTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "cdl-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsCenterTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void PageKeys_OnlyReferenceKnownKeys()
    {
        var known = AppSettings.All.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (page, keys) in AppSettings.PageKeys)
            foreach (var key in keys)
                Assert.True(known.Contains(key), $"{page} 页引用了不存在的设置键 {key}");
    }

    [Fact]
    public void AppearancePage_OwnsEveryAppearanceKey()
    {
        // 外观页漏掉任何一个键，「本页恢复默认」就不会把它复原
        var owned = AppSettings.PageKeys[AppSettings.PageAppearance].ToHashSet(StringComparer.Ordinal);
        Assert.Contains("theme", owned);
        Assert.Contains("fade_animation", owned);
        Assert.Contains("animation_duration_ms", owned);
        Assert.Contains("anim_fade_panel", owned);
        Assert.Contains("anim_fade_text", owned);
        Assert.Contains("settings_mica", owned);
    }

    [Fact]
    public void NewKeys_HaveUsableDefaultsAndRanges()
    {
        var meta = AppSettings.All.ToDictionary(m => m.Key, StringComparer.Ordinal);

        Assert.Equal(true, meta["anim_fade_panel"].Default);
        Assert.Equal(true, meta["anim_fade_text"].Default);
        // 云母/亚克力背板默认开启（Win11 走云母，Win10 1803+ 走亚克力，更老的会回退成不透明）
        Assert.Equal(true, meta["settings_mica"].Default);

        var settings = new AppSettings();
        Assert.True(settings.GetBool("settings_mica"));

        // 越界要夹住，不能把非法值写进 JSON
        settings.Set("animation_duration_ms", 99999);
        Assert.Equal(2000, settings.GetInt("animation_duration_ms"));
    }

    [Fact]
    public void SettingsManager_ResetAll_RestoresDefaultsAndBroadcastsOnce()
    {
        var paths = DataPaths.CreateAt(_dir);
        var manager = new SettingsManager(paths);
        manager.Load();

        manager.Set("show_island", false);
        manager.Set("theme", "dark");
        Assert.False(manager.Bool("show_island"));
        Assert.Equal("dark", manager.Str("theme"));

        var broadcasts = 0;
        List<string>? lastKeys = null;
        manager.SettingsChanged += (_, e) => { broadcasts++; lastKeys = e.Keys.ToList(); };

        manager.ResetAll();

        Assert.Equal(1, broadcasts);
        Assert.NotNull(lastKeys);
        Assert.Contains("show_island", lastKeys!);
        Assert.True(manager.Bool("show_island"));
        Assert.Equal("system", manager.Str("theme"));

        // 落盘内容与内存一致
        var reread = new SettingsManager(paths);
        reread.Load();
        Assert.Equal("system", reread.Str("theme"));
    }

    [Fact]
    public void SettingsManager_KeepsUnknownKeysSofterForwardCompat()
    {
        var paths = DataPaths.CreateAt(_dir);
        var manager = new SettingsManager(paths);
        manager.Load();
        manager.Set("some_future_key", 42);
        Assert.Equal(42, Convert.ToInt32(manager.Current.Extras["some_future_key"]));

        var reread = new SettingsManager(paths);
        reread.Load();
        Assert.True(reread.Current.Extras.ContainsKey("some_future_key"));
    }

    /// <summary>
    /// 岛上两处字号必须是**两项独立设置**：课程文案（左侧）与小部件（右侧）。
    /// 以前只有一项、课程文案靠「小部件 + 3」推导，用户没办法只调其中一个。
    /// 这里把三件事钉住：两个键都存在且都在「灵动岛」页（否则本页恢复默认漏项）、
    /// 默认值仍是旧观感（14 / 11）、夹取范围各自独立。
    /// </summary>
    [Fact]
    public void IslandFonts_AreTwoIndependentSettings()
    {
        var meta = AppSettings.All.ToDictionary(m => m.Key, StringComparer.Ordinal);
        Assert.True(meta.ContainsKey("island_core_font"), "缺少课程文案字号设置项");
        Assert.True(meta.ContainsKey("island_widget_font"), "缺少小部件字号设置项");

        // 旧观感：小部件 11，课程文案 14（= 11 + 3）
        Assert.Equal(14, Convert.ToInt32(meta["island_core_font"].Default));
        Assert.Equal(11, Convert.ToInt32(meta["island_widget_font"].Default));

        var islandPage = AppSettings.PageKeys[AppSettings.PageIsland].ToHashSet(StringComparer.Ordinal);
        Assert.Contains("island_core_font", islandPage);
        Assert.Contains("island_widget_font", islandPage);
    }

    [Fact]
    public void IslandFonts_ClampIndependently()
    {
        var settings = new AppSettings();

        // 各自越界都夹在自己的区间里：10–28 / 9–20
        settings.Set("island_core_font", 999);
        settings.Set("island_widget_font", 1);
        Assert.Equal(28, settings.GetInt("island_core_font"));
        Assert.Equal(9, settings.GetInt("island_widget_font"));

        // 改一项不会带动另一项（这正是旧实现做不到的）
        settings.Set("island_core_font", 20);
        Assert.Equal(20, settings.GetInt("island_core_font"));
        Assert.Equal(9, settings.GetInt("island_widget_font"));
    }
}
