using ClassDailyLand2.Core.Models;
using ClassDailyLand2.Core.Plugins;
using ClassDailyLand2.Plugin;
using Xunit;

namespace ClassDailyLand2.Core.Tests;

/// <summary>
/// 灵动岛小部件（契约 v4）：用户列表的解析/序列化容错，
/// 以及插件小部件显示位的注册竞争与取值兜底。
/// </summary>
public sealed class IslandWidgetTests
{
    // ————————————————————— IslandWidgetStore —————————————————————

    [Fact]
    public void Store_Parse_EmptyOrBroken_ReturnsEmpty()
    {
        Assert.Empty(IslandWidgetStore.Parse(null));
        Assert.Empty(IslandWidgetStore.Parse(""));
        Assert.Empty(IslandWidgetStore.Parse("   "));
        Assert.Empty(IslandWidgetStore.Parse("not json"));
        Assert.Empty(IslandWidgetStore.Parse("{\"a\":1}"));   // 不是数组
    }

    [Fact]
    public void Store_Parse_DropsInvalidEntries_AndClampsText()
    {
        var json = """
        [
          {"id":"a","type":"clock"},
          {"id":"","type":"date"},
          {"id":"b","type":"unknown"},
          {"id":"c","type":"plugin"},
          {"id":"d","type":"plugin","ref":"p::w"},
          {"id":"e","type":"text","text":"  你好  "},
          {"id":"f","type":"text","text":"   "}
        ]
        """;
        var list = IslandWidgetStore.Parse(json);
        // 时钟 + 日期迁移后并成一条「日期+时间」；未知类型 / 无 ref 的 plugin / 空文本被丢弃
        Assert.Equal(3, list.Count);
        Assert.Equal(IslandWidget.DateTimeKind, list[0].Type);
        Assert.Equal("both:min", list[0].Ref);
        Assert.Equal("p::w", list[1].Ref);
        Assert.Equal("你好", list[2].Text);
    }

    [Fact]
    public void Store_Parse_MigratesDateAndClock_MergesToDateTime_KeepingSeconds()
    {
        var json = """
        [
          {"id":"d","type":"date"},
          {"id":"c","type":"clock","ref":"s"}
        ]
        """;
        var list = IslandWidgetStore.Parse(json);
        var one = Assert.Single(list);
        Assert.Equal(IslandWidget.DateTimeKind, one.Type);
        Assert.Equal("d", one.Id);              // 保留较早那一条的位置与 id
        Assert.Equal("both:sec", one.Ref);      // 精度沿用时钟
    }

    [Fact]
    public void Store_Parse_SingleClock_KeepsSeconds()
    {
        var one = Assert.Single(IslandWidgetStore.Parse("""[{"id":"c","type":"clock","ref":"s"}]"""));
        Assert.Equal(IslandWidget.DateTimeKind, one.Type);
        Assert.Equal("time:sec", one.Ref);
    }

    [Fact]
    public void Store_Parse_DeduplicatesIds_AndCapsCount()
    {
        var items = Enumerable.Range(0, 40)
            .Select(i => new IslandWidget(i < 2 ? "same" : "id" + i, IslandWidget.DateTimeKind, "time:min"))
            .ToList();
        var list = IslandWidgetStore.Parse(IslandWidgetStore.Serialize(items));
        Assert.Equal(IslandWidgetStore.MaxCount, list.Count);
        Assert.Equal(list.Count, list.Select(w => w.Id).Distinct().Count());
    }

    [Fact]
    public void Store_RoundTrip_PreservesOrderAndFields()
    {
        var items = new List<IslandWidget>
        {
            new("1", IslandWidget.DateTimeKind, "both:min"),
            new("2", IslandWidget.Plugin, "demo::countdown"),
            new("3", IslandWidget.TextKind, Text: "晚自习 19:00"),
            new("4", IslandWidget.DateTimeKind, "time:sec"),
        };
        var back = IslandWidgetStore.Parse(IslandWidgetStore.Serialize(items));
        Assert.Equal(items, back);
    }

    [Fact]
    public void Store_TextLength_IsClamped()
    {
        var longText = new string('字', IslandWidgetStore.MaxTextLen + 50);
        var list = IslandWidgetStore.Parse(IslandWidgetStore.Serialize(
            new[] { new IslandWidget("x", IslandWidget.TextKind, Text: longText) }));
        Assert.Equal(IslandWidgetStore.MaxTextLen, list[0].Text.Length);
    }

    // ————————————————————— 日期时间口径 —————————————————————

    [Fact]
    public void DateTime_ParseRef_FallsBackToBothMinute()
    {
        Assert.Equal((DateTimeWidget.Both, DateTimeWidget.Min), DateTimeWidget.ParseRef(null));
        Assert.Equal((DateTimeWidget.Both, DateTimeWidget.Min), DateTimeWidget.ParseRef("乱写"));
        Assert.Equal((DateTimeWidget.TimeOnly, DateTimeWidget.Sec), DateTimeWidget.ParseRef("TIME:SEC"));
        Assert.Equal("date:min", DateTimeWidget.MakeRef("date", "???"));
    }

    [Fact]
    public void DateTime_Text_UsesSelectedModeAndPrecision()
    {
        var at = new DateTime(2026, 11, 28, 22, 3, 50);
        Assert.Equal("11月28日 周六 22:03:50", DateTimeWidget.Text(DateTimeWidget.Both, DateTimeWidget.Sec, at));
        Assert.Equal("11月28日 周六", DateTimeWidget.Text(DateTimeWidget.DateOnly, DateTimeWidget.Sec, at));
        Assert.Equal("22:03", DateTimeWidget.Text(DateTimeWidget.TimeOnly, DateTimeWidget.Min, at));
    }

    // ————————————————————— 插件小部件显示位 —————————————————————

    [Fact]
    public void Registry_IslandWidget_AllRegistrationsListed_InOrder()
    {
        var registry = new PluginRegistry();
        registry.AddIslandWidget("a", new IslandWidgetSpec("甲", () => new IslandWidgetValue("A")));
        var idB = registry.AddIslandWidget("b", new IslandWidgetSpec("乙", () => new IslandWidgetValue("B"), Width: 90));

        var catalog = registry.IslandWidgetCatalog();
        Assert.Equal(2, catalog.Count);
        Assert.Equal("乙", catalog[1].Name);
        Assert.Equal(90, catalog[1].Width);
        Assert.Equal("B", registry.IslandWidgetValue(idB)!.Text);
    }

    [Fact]
    public void Registry_IslandWidget_EmptyNameIgnored_WidthClamped()
    {
        var registry = new PluginRegistry();
        registry.AddIslandWidget("a", new IslandWidgetSpec("", () => new IslandWidgetValue("x")));
        Assert.Empty(registry.IslandWidgetCatalog());

        registry.AddIslandWidget("b", new IslandWidgetSpec("宽", () => null, Width: 9999));
        Assert.Equal(400, registry.IslandWidgetCatalog()[0].Width);
    }

    [Fact]
    public void Registry_IslandWidget_NullOrThrow_FallsBackToName()
    {
        var registry = new PluginRegistry();
        var idNull = registry.AddIslandWidget("p", new IslandWidgetSpec("空内容", () => null));
        var idThrow = registry.AddIslandWidget("p", new IslandWidgetSpec("会抛", () => throw new InvalidOperationException()));

        Assert.Equal("空内容", registry.IslandWidgetValue(idNull)!.Text);
        Assert.Equal("会抛", registry.IslandWidgetValue(idThrow)!.Text);
        Assert.Null(registry.IslandWidgetValue("missing"));
    }

    [Fact]
    public void Registry_IslandWidget_DisabledPluginRemovesItsWidgets()
    {
        var registry = new PluginRegistry();
        registry.AddIslandWidget("a", new IslandWidgetSpec("甲", () => new IslandWidgetValue("A")));
        registry.RemovePlugin("a");
        Assert.Empty(registry.IslandWidgetCatalog());
    }
}