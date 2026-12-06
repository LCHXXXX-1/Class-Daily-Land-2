using System.Globalization;

namespace ClassDailyLand2.Core.Models;

/// <summary>
/// 通用倒计时（v4.1 起"高考 / 中考倒计时"合并成这一种）：工作机制是
/// 「类别 + 目标时刻 + 显示名」，高考/中考/期末考有默认日期，自定义类别完全由用户给。
/// <para>默认口径：高考 6/7、中考 6/15、期末考 1/10，时间都是当天 09:00 开考；界别只影响年份。</para>
/// <para>Ref 形如 <c>gaokao@2027-06-07T09:00</c>；旧数据 <c>gaokao:2027</c> 仍然认。</para>
/// </summary>
public static class Countdown
{
    public const string Gaokao = "gaokao";
    public const string Zhongkao = "zhongkao";
    public const string Final = "final";
    public const string Custom = "custom";

    public static readonly IReadOnlyList<string> Kinds = new[] { Gaokao, Zhongkao, Final, Custom };

    /// <summary>开考时间：上午 9:00。倒计时的"时分秒"就数到这一时刻。</summary>
    public static readonly TimeSpan StartTime = TimeSpan.FromHours(9);

    public static bool IsKnownKind(string? kind) => kind is Gaokao or Zhongkao or Final or Custom;

    /// <summary>类别默认显示名；自定义类别用用户填的字。</summary>
    public static string Label(string kind, string? customLabel) =>
        kind == Custom
            ? (string.IsNullOrWhiteSpace(customLabel) ? "倒计时" : customLabel.Trim())
            : kind switch { Zhongkao => "中考", Final => "期末考", _ => "高考" };

    public static (int Month, int Day) DateOf(string kind) => kind switch
    {
        Zhongkao => (6, 15),
        Final => (1, 10),
        _ => (6, 7),
    };

    /// <summary>默认目标：下一次该类考试当天的 9:00（今年的已过就排到明年）。</summary>
    public static DateTime DefaultTarget(string kind, DateTime now)
    {
        if (kind == Custom) return now.Date.AddDays(30) + StartTime;
        var (month, day) = DateOf(kind);
        var target = new DateTime(now.Year, month, day) + StartTime;
        return target > now ? target : new DateTime(now.Year + 1, month, day) + StartTime;
    }

    /// <summary>按届别取某年的考试时刻（默认 9:00）。</summary>
    public static DateTime TargetOfYear(string kind, int year)
    {
        var (month, day) = DateOf(kind);
        return new DateTime(Math.Clamp(year, 2000, 2100), month, day) + StartTime;
    }

    /// <summary>
    /// 设置页「届别」下拉的可选年份：以当前年份为基准，往前 1 年、往后 8 年。
    /// 往前留一年是为了刚考完还没删小部件的用户；往后 8 年足够覆盖整个中学阶段。
    /// </summary>
    public static IReadOnlyList<int> YearOptions(DateTime now, int before = 1, int after = 8)
    {
        var first = now.Year - Math.Max(0, before);
        var last = now.Year + Math.Max(0, after);
        var years = new List<int>(last - first + 1);
        for (var y = first; y <= last; y++) years.Add(y);
        return years;
    }

    public static string MakeRef(string kind, DateTime target) =>
        $"{kind}@{target:yyyy-MM-ddTHH:mm}";

    /// <summary>解析 Ref；认不出就返回 false（调用方按默认值兜底）。</summary>
    public static bool TryParseRef(string? refText, out string kind, out DateTime target)
    {
        kind = Gaokao;
        target = default;
        if (string.IsNullOrWhiteSpace(refText)) return false;
        var text = refText.Trim();

        var at = text.IndexOf('@');
        if (at > 0)
        {
            var k = text[..at].Trim().ToLowerInvariant();
            kind = IsKnownKind(k) ? k : Gaokao;
            var datePart = text[(at + 1)..].Trim();
            foreach (var fmt in new[] { "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss" })
            {
                if (DateTime.TryParseExact(datePart, fmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                {
                    target = dt;
                    return true;
                }
            }
            return false;
        }

        // 旧格式 gaokao:2027（v4 早期）
        var parts = text.Split(':', 2);
        var oldKind = parts[0].Trim().ToLowerInvariant();
        if (!IsKnownKind(oldKind)) oldKind = Gaokao;
        if (parts.Length == 2 && int.TryParse(parts[1].Trim(), out var y) && y is >= 2000 and <= 2100)
        {
            kind = oldKind;
            target = TargetOfYear(oldKind, y);
            return true;
        }
        return false;
    }

    /// <summary>容错解析：认不出就按"高考 + 下一场"兜底，不让一格脏数据把整个小部件弄没。</summary>
    public static (string Kind, DateTime Target) Parse(string? refText, DateTime now)
        => TryParseRef(refText, out var kind, out var target) ? (kind, target) : (Gaokao, DefaultTarget(Gaokao, now));

    /// <summary>
    /// 倒计时文案（带天/时/分/秒，每秒都在变）：
    /// <c>距离高考 115 天 09 时 00 分 00 秒</c> / <c>距离月考 30 分 00 秒</c> /
    /// <c>高考进行中</c> / <c>高考已结束</c>。
    /// </summary>
    public static string Text(string kind, string? customLabel, DateTime target, DateTime now)
    {
        var label = Label(kind, customLabel);
        var span = target - now;
        if (span > TimeSpan.Zero)
        {
            var parts = new List<string>(4);
            if (span.Days > 0) parts.Add($"{span.Days} 天");
            // 时分秒补零到两位：位数不变，岛宽度就不会每秒/每分抽动一下
            if (span.Days > 0 || span.Hours > 0) parts.Add($"{span.Hours:00} 时");
            if (span.Days > 0 || span.Hours > 0 || span.Minutes > 0) parts.Add($"{span.Minutes:00} 分");
            parts.Add($"{span.Seconds:00} 秒");
            return $"距离{label} " + string.Join(" ", parts);
        }

        return now.Date == target.Date ? $"{label}进行中" : $"{label}已结束";
    }

    /// <summary>完整文案（列表/候选卡/弹窗用）：文案 + 目标时刻。</summary>
    public static string LongText(string kind, string? customLabel, DateTime target, DateTime now) =>
        $"{Text(kind, customLabel, target, now)}（{target:yyyy-MM-dd HH:mm}）";
}
