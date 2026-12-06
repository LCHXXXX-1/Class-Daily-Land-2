using ClassDailyLand2.Core.Models;
using Xunit;

namespace ClassDailyLand2.Core.Tests;

/// <summary>
/// 通用倒计时小部件：类别默认日期、天/时/分/秒文案、Ref 编解码（含旧 exam 格式）。
/// </summary>
public sealed class CountdownTests
{
    [Fact]
    public void DefaultTarget_SkipsToNextYearAfterExamStart()
    {
        // 2026-11-28 → 下一场高考是 2027-06-07 09:00
        Assert.Equal(new DateTime(2027, 6, 7, 9, 0, 0), Countdown.DefaultTarget(Countdown.Gaokao, new DateTime(2026, 11, 28)));
        // 高考当天 10:00（已开考）→ 排到明年
        Assert.Equal(new DateTime(2028, 6, 7, 9, 0, 0), Countdown.DefaultTarget(Countdown.Gaokao, new DateTime(2027, 6, 7, 10, 0, 0)));
        // 中考 6/15、期末考 1/10
        Assert.Equal(new DateTime(2027, 6, 15, 9, 0, 0), Countdown.DefaultTarget(Countdown.Zhongkao, new DateTime(2026, 11, 28)));
        Assert.Equal(new DateTime(2027, 1, 10, 9, 0, 0), Countdown.DefaultTarget(Countdown.Final, new DateTime(2026, 11, 28)));
    }

    [Fact]
    public void Ref_RoundTrips_AndReadsLegacyFormat()
    {
        var r = Countdown.MakeRef(Countdown.Zhongkao, new DateTime(2028, 6, 15, 9, 0, 0));
        Assert.Equal("zhongkao@2028-06-15T09:00", r);
        Assert.True(Countdown.TryParseRef(r, out var kind, out var target));
        Assert.Equal(Countdown.Zhongkao, kind);
        Assert.Equal(new DateTime(2028, 6, 15, 9, 0, 0), target);

        // v4 早期格式 gaokao:2027
        Assert.True(Countdown.TryParseRef("gaokao:2027", out var k2, out var t2));
        Assert.Equal(Countdown.Gaokao, k2);
        Assert.Equal(new DateTime(2027, 6, 7, 9, 0, 0), t2);

        // 脏数据走 false，调用方兜底
        Assert.False(Countdown.TryParseRef("nope:1800", out _, out _));
        Assert.False(Countdown.TryParseRef("", out _, out _));
        Assert.Equal(Countdown.Gaokao, Countdown.Parse("", new DateTime(2026, 11, 28)).Kind);
    }

    [Fact]
    public void Text_BeforeExam_ShowsDaysHoursMinutesSeconds()
    {
        Assert.Equal("距离高考 115 天 09 时 00 分 00 秒",
            Countdown.Text(Countdown.Gaokao, null, new DateTime(2027, 6, 7, 9, 0, 0), new DateTime(2027, 2, 12)));
        Assert.Equal("距离高考 1 天 09 时 00 分 00 秒",
            Countdown.Text(Countdown.Gaokao, null, new DateTime(2027, 6, 7, 9, 0, 0), new DateTime(2027, 6, 6)));
    }

    [Fact]
    public void Text_OnExamDayMorning_CountsDownToNineOClock()
    {
        Assert.Equal("距离高考 30 分 00 秒",
            Countdown.Text(Countdown.Gaokao, null, new DateTime(2027, 6, 7, 9, 0, 0), new DateTime(2027, 6, 7, 8, 30, 0)));
        Assert.Equal("距离高考 01 时 00 分 00 秒",
            Countdown.Text(Countdown.Gaokao, null, new DateTime(2027, 6, 7, 9, 0, 0), new DateTime(2027, 6, 7, 8, 0, 0)));
    }

    [Fact]
    public void Text_AfterStart_SaysOngoingThenFinished()
    {
        Assert.Equal("高考进行中",
            Countdown.Text(Countdown.Gaokao, null, new DateTime(2027, 6, 7, 9, 0, 0), new DateTime(2027, 6, 7, 9, 0, 0)));
        Assert.Equal("中考进行中",
            Countdown.Text(Countdown.Zhongkao, null, new DateTime(2027, 6, 15, 9, 0, 0), new DateTime(2027, 6, 15, 17, 30, 0)));
        Assert.Equal("高考已结束",
            Countdown.Text(Countdown.Gaokao, null, new DateTime(2027, 6, 7, 9, 0, 0), new DateTime(2027, 6, 8)));
    }

    [Fact]
    public void Text_CustomKind_UsesUserLabel()
    {
        Assert.Equal("距离月考 3 天 02 时 00 分 00 秒",
            Countdown.Text(Countdown.Custom, "月考", new DateTime(2027, 3, 5, 9, 0, 0), new DateTime(2027, 3, 2, 7, 0, 0)));
        // 名称留空时兜底为「倒计时」
        Assert.Equal("倒计时已结束",
            Countdown.Text(Countdown.Custom, "", new DateTime(2027, 3, 5, 9, 0, 0), new DateTime(2027, 3, 6)));
    }

    [Fact]
    public void LongText_CarriesTargetMoment()
    {
        Assert.Equal("距离高考 20 天 09 时 00 分 00 秒（2027-06-07 09:00）",
            Countdown.LongText(Countdown.Gaokao, null, new DateTime(2027, 6, 7, 9, 0, 0), new DateTime(2027, 5, 18)));
    }

    [Fact]
    public void CustomDefaultTarget_IsThirtyDaysLater()
    {
        var now = new DateTime(2026, 11, 28, 14, 30, 0);
        var target = Countdown.DefaultTarget(Countdown.Custom, now);
        Assert.Equal(new DateTime(2026, 12, 28, 9, 0, 0), target);
    }
}
