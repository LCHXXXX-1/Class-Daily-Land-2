namespace ClassDailyLand2.Core.Models;

/// <summary>
/// 日期 / 时钟合并后的「日期时间」小部件口径（v4.2）：
/// <list type="bullet">
///   <item><c>both</c>：日期 + 时间，如「11月28日 周六 22:03」；</item>
///   <item><c>date</c>：只显示日期「11月28日 周六」；</item>
///   <item><c>time</c>：只显示时间「22:03」/「22:03:50」。</item>
/// </list>
/// <para>时间精度只有两档：<c>min</c>（到分）/ <c>sec</c>（到秒）。Ref 形如 <c>both:min</c>。</para>
/// </summary>
public static class DateTimeWidget
{
    public const string Both = "both";
    public const string DateOnly = "date";
    public const string TimeOnly = "time";

    public const string Min = "min";
    public const string Sec = "sec";

    public static readonly IReadOnlyList<string> Modes = new[] { Both, DateOnly, TimeOnly };
    public static readonly IReadOnlyList<string> Precisions = new[] { Min, Sec };

    public static string MakeRef(string mode, string precision) =>
        $"{(IsMode(mode) ? mode : Both)}:{(IsPrecision(precision) ? precision : Min)}";

    public static bool IsMode(string? mode) => mode is Both or DateOnly or TimeOnly;
    public static bool IsPrecision(string? precision) => precision is Min or Sec;

    /// <summary>解析 Ref；认不出时按「日期+时间、到分」兜底。</summary>
    public static (string Mode, string Precision) ParseRef(string? refText)
    {
        var text = (refText ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return (Both, Min);

        var parts = text.Split(':', 2);
        var mode = IsMode(parts[0]) ? parts[0] : Both;
        var precision = parts.Length > 1 && IsPrecision(parts[1]) ? parts[1] : Min;
        return (mode, precision);
    }

    /// <summary>当前时刻的显示文案（秒级精度时每秒变化，其余每分钟变化）。</summary>
    public static string Text(string mode, string precision, DateTime now)
    {
        var date = $"{now.Month}月{now.Day}日 周{"日一二三四五六"[(int)now.DayOfWeek]}";
        var time = now.ToString(precision == Sec ? "HH:mm:ss" : "HH:mm");
        return mode switch
        {
            DateOnly => date,
            TimeOnly => time,
            _ => date + " " + time,
        };
    }

    /// <summary>设置列表里那一行的名字。</summary>
    public static string DisplayName(string mode, string precision) => mode switch
    {
        DateOnly => "日期（月日 周X）",
        TimeOnly => precision == Sec ? "时间（时:分:秒）" : "时间（时:分）",
        _ => precision == Sec ? "日期时间（时:分:秒）" : "日期时间（时:分）",
    };
}
