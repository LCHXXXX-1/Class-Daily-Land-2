namespace ClassDailyLand2.Core.Models;

/// <summary>
/// 课表状态计算结果。字段与 Python 版逐字一致（见需求文档第四节）。
/// </summary>
public sealed record ScheduleStatus(
    string Status,      // "upcoming" / "ongoing" / "holiday" / "none" / "done"
    string Course,
    string Period,
    string Start,
    string End,
    int UntilSec,
    int UntilMin,
    int AdvanceSec,
    int RemainSec,
    int RemainMin,
    int DurationSec,
    int Index,
    string? Name,
    // 跨午夜的上课中（昨天开课、今天才下课）为 true：
    // 此时 Index 是**昨天**课表里的节次下标，任何"拿它去比对今天课表"的地方都必须跳过，
    // 否则会把今天同下标的另一节课标成"当前正在上"。
    bool FromPreviousDay = false)
{
    public static ScheduleStatus Empty { get; } =
        new("none", "", "", "", "", 0, 0, 0, 0, 0, 0, -1, null);

    public bool IsUpcoming => Status == "upcoming";
    public bool IsOngoing => Status == "ongoing";
}
