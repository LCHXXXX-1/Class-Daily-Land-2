using System.Text.Json;

namespace ClassDailyLand2.Core.Models;

/// <summary>
/// 用户添加到灵动岛上的一个小部件。
/// <list type="bullet">
///   <item><c>datetime</c>：日期 / 时间合并后的「日期时间」；<see cref="Ref"/> = <c>both:min</c> /
///         <c>date:min</c> / <c>time:sec</c>（显示内容 + 精度，见 <see cref="DateTimeWidget"/>)</item>
///   <item><c>countdown</c>：倒计时；<see cref="Ref"/> = <c>gaokao@2027-06-07T09:00</c>（类别 + 目标时刻），
///         自定义类别的显示名放在 <see cref="Text"/></item>
///   <item><c>text</c>：用户自定义文本（<see cref="Text"/>）</item>
///   <item><c>plugin</c>：插件注册的小部件（<see cref="Ref"/> = 注册 id）</item>
/// </list>
/// <para>旧数据里的 <c>clock</c>（时:分 / 含秒）与 <c>date</c> 会在解析时迁移到 <c>datetime</c>；
/// 如果同时存在一个日期和一个时钟，会自动并成一条「日期+时间」，保留时钟原来的精度。</para>
/// 天气小部件不在这个列表里 —— 它由独立开关 <c>island_show_weather</c> 控制，恒排在小部件区最前。
/// </summary>
public sealed record IslandWidget(string Id, string Type, string Ref = "", string Text = "")
{
    public const string DateTimeKind = "datetime";
    public const string Countdown = "countdown";
    public const string TextKind = "text";
    public const string Plugin = "plugin";

    /// <summary>旧类型名（时钟 / 日期两个独立小部件），只在解析旧数据时认。</summary>
    public const string Clock = "clock";
    public const string Date = "date";

    /// <summary>旧类型名（高考/中考两个独立小部件时代），只在解析旧数据时认。</summary>
    public const string LegacyExam = "exam";

    /// <summary>旧时钟的 Ref：带秒。</summary>
    public const string ClockSecondsRef = "s";

    /// <summary>列表里允许的类型（解析时据此过滤脏数据）。</summary>
    public static bool IsKnownType(string? type) =>
        type is DateTimeKind or Countdown or TextKind or Plugin;
}

/// <summary>
/// 岛小部件列表的解析 / 序列化（settings.json 的 <c>island_widgets</c> 键，JSON 数组字符串）。
/// 纯逻辑、无 UI、无 IO —— 与 <see cref="ClassDailyLand2.Core.Storage.AtomicJson"/> 的容错口径一致：
/// 坏数据不抛异常，能救多少救多少。
/// </summary>
public static class IslandWidgetStore
{
    /// <summary>小部件数量上限：再多岛就放不下，也没意义。</summary>
    public const int MaxCount = 24;

    /// <summary>自定义文本长度上限（字符）。</summary>
    public const int MaxTextLen = 60;

    static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
        // 序列化写的是 PascalCase（Id/Type），但手改 settings.json 的人大概率写 camelCase —— 两种都认
        PropertyNameCaseInsensitive = true,
    };

    sealed class Dto
    {
        public string? Id { get; set; }
        public string? Type { get; set; }
        public string? Ref { get; set; }
        public string? Text { get; set; }
    }

    /// <summary>解析；空 / 坏 JSON 返回空列表。去重 id、过滤未知类型、截断到上限。</summary>
    public static List<IslandWidget> Parse(string? json)
    {
        var result = new List<IslandWidget>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            var dtos = JsonSerializer.Deserialize<List<Dto>>(json, Options);
            if (dtos is null) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in dtos)
            {
                if (d is null || d.Type is null) continue;
                // v4 早期的 exam 类型（高考/中考两个独立小部件）迁移到统一倒计时；
                // clock / date 迁移到合并后的 datetime。
                var sourceType = d.Type == IslandWidget.LegacyExam ? IslandWidget.Countdown : d.Type;
                var type = sourceType is IslandWidget.Clock or IslandWidget.Date
                    ? IslandWidget.DateTimeKind
                    : sourceType;
                if (!IslandWidget.IsKnownType(type)) continue;
                var refId = (d.Ref ?? "").Trim();
                var text = (d.Text ?? "").Trim();
                if (type == IslandWidget.Plugin && refId.Length == 0) continue;
                if (type == IslandWidget.TextKind && text.Length == 0) continue;
                if (type == IslandWidget.DateTimeKind)
                {
                    refId = sourceType switch
                    {
                        IslandWidget.Clock => DateTimeWidget.MakeRef(
                            DateTimeWidget.TimeOnly,
                            string.Equals(refId, IslandWidget.ClockSecondsRef, StringComparison.OrdinalIgnoreCase)
                                ? DateTimeWidget.Sec : DateTimeWidget.Min),
                        IslandWidget.Date => DateTimeWidget.MakeRef(DateTimeWidget.DateOnly, DateTimeWidget.Min),
                        _ => DateTimeWidget.MakeRef(
                            DateTimeWidget.ParseRef(refId).Mode, DateTimeWidget.ParseRef(refId).Precision),
                    };
                }
                if (type == IslandWidget.Countdown)
                {
                    // 认不出目标时刻的倒计时直接丢：宁可少一格，也不画一个永远"已结束"的怪东西
                    if (!Countdown.TryParseRef(refId, out var ck, out var ct)) continue;
                    refId = Countdown.MakeRef(ck, ct);
                }
                var id = (d.Id ?? "").Trim();
                if (id.Length == 0 || !seen.Add(id)) id = NewId();
                if (type == IslandWidget.TextKind && text.Length > MaxTextLen) text = text[..MaxTextLen];
                result.Add(new IslandWidget(id, type, refId, text));
                if (result.Count >= MaxCount) break;
            }

            MergeDateAndTime(result);
        }
        catch (JsonException) { /* 坏 JSON：按空列表处理 */ }
        return result;
    }

    /// <summary>
    /// 旧数据里「日期」和「时钟」是两条，合并后变成一条「日期+时间」：
    /// 取较早那条的位置与 id，精度沿用时钟（带秒就继续带秒）。
    /// </summary>
    static void MergeDateAndTime(List<IslandWidget> list)
    {
        var dateIndex = -1;
        var timeIndex = -1;
        for (var i = 0; i < list.Count; i++)
        {
            var w = list[i];
            if (w.Type != IslandWidget.DateTimeKind) continue;
            var (mode, _) = DateTimeWidget.ParseRef(w.Ref);
            // 已经是合并态的这一格本身不参与配对，但**不能就此中止扫描**：
            // 旧数据里完全可能是 [日期, 日期时间, 时钟] 这种顺序，直接 return 会让排在
            // 后面的"日期 + 时钟"永远配不上对，岛上一直挂着两格重复的时钟/日期。
            if (mode == DateTimeWidget.Both) continue;
            if (mode == DateTimeWidget.DateOnly && dateIndex < 0) dateIndex = i;
            else if (mode == DateTimeWidget.TimeOnly && timeIndex < 0) timeIndex = i;
        }
        if (dateIndex < 0 || timeIndex < 0) return;

        var keep = Math.Min(dateIndex, timeIndex);
        var drop = Math.Max(dateIndex, timeIndex);
        var precision = DateTimeWidget.ParseRef(list[timeIndex].Ref).Precision;
        list[keep] = new IslandWidget(list[keep].Id, IslandWidget.DateTimeKind,
            DateTimeWidget.MakeRef(DateTimeWidget.Both, precision));
        list.RemoveAt(drop);
    }

    public static string Serialize(IReadOnlyList<IslandWidget> widgets) =>
        JsonSerializer.Serialize(widgets.Select(w => new Dto
        {
            Id = w.Id,
            Type = w.Type,
            Ref = w.Ref,
            Text = w.Text,
        }), Options);

    public static string NewId() => "w-" + Guid.NewGuid().ToString("N")[..8];
}
