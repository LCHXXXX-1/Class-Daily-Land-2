using ClassDailyLand2.Core.Engine;
using ClassDailyLand2.Core.Models;
using Xunit;

namespace ClassDailyLand2.Core.Tests;

/// <summary>
/// 作业「提交时间」的解析与展示。
///
/// 规则（现行）：提交时间只做**截止标注**，不再参与排位、到点也不再弹通知
/// （排位 / 到点触发的测试随功能一起移除）。
/// </summary>
public class HomeworkDueTests
{
    static readonly DateTime Now = new(2026, 11, 7, 10, 41, 0);   // 本地时间：周六 10:41

    static HomeworkItem Item(string due, string kind = HomeworkDueKinds.Period, string fired = "", string dueEnd = "") =>
        new() { Subject = "数学", Content = "习题", Due = due, DueEnd = dueEnd, DueKind = kind, DueFired = fired };


    [Fact]
    public void Hint_CoversTheStates()
    {
        Assert.Equal("补交（仅作标记）", HomeworkDue.Hint(Item("", HomeworkDueKinds.Late), Now));
        Assert.Equal("11:30 截止", HomeworkDue.Hint(Item("2026-11-07 11:30"), Now));
        Assert.Equal("已过提交时间", HomeworkDue.Hint(Item("2026-11-07 10:00"), Now));
        Assert.Equal("已过提交时间",
            HomeworkDue.Hint(Item("2026-11-07 10:41", dueEnd: "2026-11-07 10:55"), Now));
    }

    // ——— 解析 ———

    [Theory]
    [InlineData("2026-11-07 15:30")]
    [InlineData("2026/11/7 15:30")]
    [InlineData("2026.11.7 15:30:00")]
    [InlineData("2026-11-07")]
    public void TryParse_AcceptsCommonFormats(string text)
    {
        Assert.True(HomeworkDue.TryParse(text, out _));
    }

    [Fact]
    public void TryParse_RejectsGarbage()
    {
        Assert.False(HomeworkDue.TryParse("明天下午", out _));
        Assert.False(HomeworkDue.TryParse("", out _));
    }

    // ——— 编辑器输入：只填时刻且已经过去的顺延到次日 ———

    [Fact]
    public void ParseForInput_RollsPastTimeOnlyToTomorrow()
    {
        var late = new DateTime(2026, 11, 7, 22, 30, 0);

        Assert.True(HomeworkDue.TryParseForInput("22:00", late, out var rolled));
        Assert.Equal(new DateTime(2026, 11, 8, 22, 0, 0), rolled);

        // 还没到的时刻不动
        Assert.True(HomeworkDue.TryParseForInput("23:00", late, out var same));
        Assert.Equal(new DateTime(2026, 11, 7, 23, 0, 0), same);
    }

    [Fact]
    public void ParseForInput_KeepsExplicitDate()
    {
        // 明确写了日期 = 用户的明确意图（补录昨天也合理），不顺延
        Assert.True(HomeworkDue.TryParseForInput("2026-11-06 10:00", Now, out var past));
        Assert.Equal(new DateTime(2026, 11, 6, 10, 0, 0), past);
    }

    /// <summary>老 homework.json 没有这几个键：读出来是空串，行为保持原样。</summary>
    [Fact]
    public void LegacyItem_WithoutNewFields_BehavesAsBefore()
    {
        var legacy = new HomeworkItem { Subject = "语文", Content = "抄写", Date = "" };
        Assert.Null(legacy.DueTime);
        Assert.Null(legacy.DueEndTime);
        Assert.False(legacy.IsLate);
        Assert.Equal("", HomeworkDue.Hint(legacy, Now));
    }

    /// <summary>下拉框的「时间 + 名字」去重规则用到的拼时刻工具。</summary>
    [Fact]
    public void TimeOnDate_UsesPeriodEnd()
    {
        Assert.Equal(new DateTime(2026, 11, 7, 10, 40, 0),
            HomeworkDue.TimeOnDate(Now, "10:40"));
        Assert.Equal(new DateTime(2026, 11, 7, 23, 59, 0),
            HomeworkDue.TimeOnDate(Now, "乱写"));
    }

    // ——— 下拉框文案：晚自习 / 重名 / 时段 ———

    static List<(int Index, Period Period, string Course)> Slots(params (string Name, string Start, string End, string Course)[] rows)
    {
        var list = new List<(int, Period, string)>();
        for (var i = 0; i < rows.Length; i++)
            list.Add((i, new Period(rows[i].Name, rows[i].Start, rows[i].End), rows[i].Course));
        return list;
    }

    [Fact]
    public void PeriodOptions_IncludesPeriodsWithoutCourse()
    {
        // 晚自习通常不排课程名，但它一定得出现在下拉框里，否则根本选不到"晚自习交"
        var options = HomeworkDue.PeriodOptions(Slots(
            ("第10节", "21:00", "21:40", ""),
            ("晚自习", "22:00", "22:40", "")), Now);

        Assert.Equal(2, options.Count);
        Assert.Equal("第10节 · 21:40 下课", options[0].Text);
        Assert.Equal("晚自习 · 22:40 下课", options[1].Text);
        Assert.Equal(new DateTime(2026, 11, 7, 22, 40, 0), options[1].Due);
    }

    [Fact]
    public void PeriodOptions_WindowRunsUntilNextPeriodStart()
    {
        var options = HomeworkDue.PeriodOptions(Slots(
            ("第3节", "10:00", "10:40", "数学"),
            ("第4节", "10:50", "11:30", "语文")), Now);

        Assert.Equal(new DateTime(2026, 11, 7, 10, 40, 0), options[0].Due);
        Assert.Equal(new DateTime(2026, 11, 7, 10, 50, 0), options[0].End);   // 下一节上课
        Assert.Equal(new DateTime(2026, 11, 7, 11, 30, 0), options[1].Due);
        Assert.Equal(new DateTime(2026, 11, 7, 23, 59, 0), options[1].End);   // 最后一节到当天结束
    }

    [Fact]
    public void PeriodOptions_DisambiguatesDuplicateCourseNames()
    {
        // 下午三节都是数学：时间打头，避免选串
        var options = HomeworkDue.PeriodOptions(Slots(
            ("第5节", "14:30", "15:10", "数学"),
            ("第6节", "15:20", "16:00", "数学"),
            ("第7节", "16:10", "16:50", "英语")), Now);

        Assert.Equal("15:10 数学 · 第5节 下课", options[0].Text);
        Assert.Equal("16:00 数学 · 第6节 下课", options[1].Text);
        Assert.Equal("第7节 英语 · 16:50 下课", options[2].Text);
    }

    [Fact]
    public void PeriodOptions_DisambiguatesDuplicatePeriodNames()
    {
        // 「晚自习」两节同名且都没排课：用时间 + 节次序号区分
        var options = HomeworkDue.PeriodOptions(Slots(
            ("晚自习", "19:00", "19:50", ""),
            ("晚自习", "20:00", "20:50", "")), Now);

        Assert.Equal("19:50 晚自习 · 第1节 下课", options[0].Text);
        Assert.Equal("20:50 晚自习 · 第2节 下课", options[1].Text);
        Assert.NotEqual(options[0].Due, options[1].Due);
    }

    [Fact]
    public void PeriodOptions_EmptyScheduleReturnsNothing()
    {
        Assert.Empty(HomeworkDue.PeriodOptions(new List<(int, Period, string)>(), Now));
    }

    [Fact]
    public void PeriodOptions_ReturnsPeriodIndexes()
    {
        var options = HomeworkDue.PeriodOptions(Slots(
            ("第1节", "10:00", "10:40", "数学"),
            ("第2节", "10:50", "11:30", "语文")), Now);

        Assert.Equal(0, options[0].Index);
        Assert.Equal(1, options[1].Index);
    }

    // ——— 课表改了，按节次选的提交时间要跟着走 ———

    static ScheduleEngine EngineWith(params (string Name, string Start, string End, string Course)[] rows)
    {
        var sf = new ScheduleFile { Active = "测试" };
        var t = new Timetable();
        for (var i = 0; i < rows.Length; i++)
        {
            t.Periods.Add(new Period(rows[i].Name, rows[i].Start, rows[i].End));
            t.SetRow(i, Enumerable.Repeat(rows[i].Course, 7).ToArray());
        }
        sf.Timetables["测试"] = t;
        sf.Normalize();
        return new ScheduleEngine(sf);
    }

    [Fact]
    public void RefreshPeriodDue_FollowsPeriodTimeChange()
    {
        var date = new DateTime(2026, 11, 9);   // 周一
        var item = new HomeworkItem
        {
            Subject = "数学",
            Content = "习题",
            DueKind = HomeworkDueKinds.Period,
            DuePeriod = 0,
            Due = "2026-11-09 10:40",
            DueEnd = "2026-11-09 10:50",
            DueName = "数学",
            DueLabel = "第1节 数学 · 10:40 下课",
        };

        var before = EngineWith(("第1节", "10:00", "10:40", "数学"),
                                ("第2节", "10:50", "11:30", "语文"));
        Assert.False(HomeworkDue.RefreshPeriodDue(item, before, date.AddHours(10)));

        // 第一节改成 10:05 ~ 10:45，第二节不变
        var after = EngineWith(("第1节", "10:05", "10:45", "数学"),
                               ("第2节", "10:50", "11:30", "语文"));
        Assert.True(HomeworkDue.RefreshPeriodDue(item, after, date.AddHours(10)));

        Assert.Equal("2026-11-09 10:45", item.Due);
        Assert.Equal("2026-11-09 10:50", item.DueEnd);
        Assert.Equal("数学", item.DueName);
    }

    [Fact]
    public void RefreshPeriodDue_IgnoresCustomAndOldItems()
    {
        var engine = EngineWith(("第1节", "10:00", "10:40", "数学"));
        var now = new DateTime(2026, 11, 9, 10, 0, 0);

        var custom = new HomeworkItem { DueKind = HomeworkDueKinds.Custom, Due = "2026-11-09 10:40" };
        Assert.False(HomeworkDue.RefreshPeriodDue(custom, engine, now));

        var legacy = new HomeworkItem { DueKind = HomeworkDueKinds.Period, DuePeriod = -1, Due = "2026-11-09 10:40" };
        Assert.False(HomeworkDue.RefreshPeriodDue(legacy, engine, now));
    }

    // ——— 作业区行尾小字 ———

    [Fact]
    public void BoardHint_ShowsOwnDueTime_SoSameSubjectIsTellable()
    {
        // 同一科目两条作业（晚自习交 / 第二节晚自习交）：行尾时间必须不一样
        var a = HomeworkDue.BoardHint(Item("2026-11-07 19:50"), Now);
        var b = HomeworkDue.BoardHint(Item("2026-11-07 20:50"), Now);

        Assert.Equal("（19:50 交）", a);
        Assert.Equal("（20:50 交）", b);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void BoardHint_MarksPastDueAsExpired()
    {
        Assert.Equal("（补交）", HomeworkDue.BoardHint(Item("", HomeworkDueKinds.Late), Now));
        Assert.Equal("（09:00 交 · 已过提交时间）", HomeworkDue.BoardHint(Item("2026-11-07 09:00"), Now));
        Assert.Equal("（11-06 交 · 已过提交时间）",
            HomeworkDue.BoardHint(Item("2026-11-06 09:00", fired: "2026-11-06 09:00"), Now));
        Assert.Equal("（10:41 交 · 已过提交时间）",
            HomeworkDue.BoardHint(Item("2026-11-07 10:41", dueEnd: "2026-11-07 10:55"), Now));
        Assert.Equal("", HomeworkDue.BoardHint(Item("", HomeworkDueKinds.None), Now));
    }

    [Fact]
    public void BoardHint_ShowsTimeAndCourseName()
    {
        var item = new HomeworkItem
        {
            Subject = "自习",
            Content = "自习(1)",
            Due = "2026-11-07 11:30",
            DueName = "自习(1)",
        };
        Assert.Equal("（11:30 自习(1)）", HomeworkDue.BoardHint(item, Now));

        item.Due = "2026-11-07 10:41";
        Assert.Equal("（10:41 自习(1) · 已过提交时间）", HomeworkDue.BoardHint(item, Now));
    }

    [Fact]
    public void BoardHint_FutureOtherDay_ShowsDate()
    {
        Assert.Equal("（11-09 交）", HomeworkDue.BoardHint(Item("2026-11-09 15:00"), Now));
    }
}
