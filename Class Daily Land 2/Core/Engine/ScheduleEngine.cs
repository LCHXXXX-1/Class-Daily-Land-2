using ClassDailyLand2.Core.Models;

namespace ClassDailyLand2.Core.Engine;

/// <summary>一节课在某天的展示条目（供主窗 / 下拉面板 / 导表使用）。</summary>
public sealed record DayEntry(
    int Index, string Period, string Course, string Start, string End,
    string State);   // State: "past" / "now" / "future" / "empty"

/// <summary>
/// 课表状态计算，纯逻辑、无 UI 依赖（需求文档第四节）。
/// weekday 约定与 Python date.weekday() 相同：周一=0 … 周日=6。
/// </summary>
public sealed class ScheduleEngine
{
    public const string StatusUpcoming = "upcoming";
    public const string StatusOngoing = "ongoing";
    public const string StatusHoliday = "holiday";
    public const string StatusNone = "none";
    public const string StatusDone = "done";

    readonly ScheduleFile _file;

    public ScheduleEngine(ScheduleFile file) => _file = file.Normalize();

    public ScheduleFile File => _file;

    // ————————————————————— 日期查询 —————————————————————

    public static bool TryParseDate(string? text, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return TempAdjust.TryParseDate(text, out date);
    }

    /// <summary>今天落在哪个假期里（含首尾日）；不在任何假期返回 null。</summary>
    public Holiday? HolidayFor(DateTime date)
    {
        foreach (var h in _file.Holidays)
        {
            if (!TryParseDate(h.Start, out var s)) continue;
            if (!TryParseDate(h.End, out var e)) e = s;
            if (e < s) (s, e) = (e, s);
            if (date.Date >= s.Date && date.Date <= e.Date) return h;
        }
        return null;
    }

    /// <summary>是否是调休上班日。</summary>
    public MakeupDay? MakeupFor(DateTime date) =>
        _file.MakeupDays.FirstOrDefault(m => TryParseDate(m.Date, out var d) && d.Date == date.Date);

    public static bool IsWeekend(DateTime date) => date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    // ————————————————————— periods_for / courses_for —————————————————————

    /// <summary>某天要上的节次（时间）列表。</summary>
    public List<Period> PeriodsFor(DateTime date)
    {
        var main = _file.ActiveTimetable;

        // 1) 调休日：用主课表全部节次（不受周末配置影响）
        if (MakeupFor(date) is not null)
            return main.Periods.Where(p => p.IsValid).ToList();

        // 2) 假期：无课
        if (HolidayFor(date) is not null) return new List<Period>();

        // 3) 周末：上午沿用工作日（按 morning_split 切分），下午用自定义节次
        if (IsWeekend(date))
        {
            var split = _file.Weekend.MorningSplitMinutes;
            var list = main.Periods.Where(p => p.IsValid && StartSec(p) < split * 60).ToList();
            list.AddRange(_file.Weekend.AfternoonPeriods.Where(p => p.IsValid));
            return list;
        }

        // 4) 普通工作日
        return main.Periods.Where(p => p.IsValid).ToList();
    }

    /// <summary>某天每节次的课程名，长度与 <see cref="PeriodsFor"/> 对齐，空串表示本节无课。</summary>
    public List<string> CoursesFor(DateTime date)
    {
        var main = _file.ActiveTimetable;
        var periods = PeriodsFor(date);
        var result = new List<string>(periods.Count);
        if (periods.Count == 0) return result;

        var makeup = MakeupFor(date);
        if (makeup is not null)
        {
            for (var i = 0; i < periods.Count; i++)
                result.Add(main.CourseAt(IndexOfMain(main, periods[i]), ClampWeekday(makeup.AsWeekday)));
            return Pad(result, periods.Count);
        }

        if (IsWeekend(date))
        {
            var split = _file.Weekend.MorningSplitMinutes;
            var wd = Weekday(date);
            var afternoonCount = _file.Weekend.AfternoonPeriods.Count(p => p.IsValid);
            var morningCount = periods.Count - afternoonCount;
            for (var i = 0; i < periods.Count; i++)
            {
                if (i < morningCount)
                {
                    // 上午同工作日：优先当天列，空则回落周一列
                    var idx = IndexOfMain(main, periods[i]);
                    var course = main.CourseAt(idx, wd);
                    if (string.IsNullOrWhiteSpace(course)) course = main.CourseAt(idx, 0);
                    result.Add(course);
                }
                else
                {
                    var k = i - morningCount;
                    result.Add(k < _file.Weekend.Courses.Count ? _file.Weekend.Courses[k] ?? "" : "");
                }
            }
            return Pad(result, periods.Count);
        }

        var weekday = Weekday(date);
        for (var i = 0; i < periods.Count; i++)
            result.Add(main.CourseAt(IndexOfMain(main, periods[i]), weekday));
        return Pad(result, periods.Count);
    }

    /// <summary>某天完整的 (节次, 课程) 列表，已剔除空课。</summary>
    public List<(int Index, Period Period, string Course)> CoursesOfDay(DateTime date)
    {
        var periods = PeriodsFor(date);
        var courses = CleanNames(CoursesFor(date));
        var list = new List<(int, Period, string)>();
        for (var i = 0; i < periods.Count; i++)
        {
            var course = i < courses.Count ? courses[i] : "";
            if (string.IsNullOrWhiteSpace(course)) continue;
            list.Add((i, periods[i], course.Trim()));
        }
        return list;
    }

    /// <summary>
    /// 某天**全部**节次（含没排课的那些，课程名为空串），临时调课同样生效。
    ///
    /// 作业的「提交时间」用它而不是 <see cref="CoursesOfDay"/>：
    /// 晚自习这类节次通常不排课程名，但「晚自习结束交」是很常见的截止点，
    /// 过滤掉空课就等于把它们从下拉框里删掉了。
    /// </summary>
    public List<(int Index, Period Period, string Course)> DaySlots(DateTime date)
    {
        var periods = PeriodsFor(date);
        var courses = _file.TempAdjust.Matches(date.Date)
            ? CleanNames(Pad(_file.TempAdjust.Courses ?? new List<string>(), periods.Count))
            : CleanNames(CoursesFor(date));

        var list = new List<(int, Period, string)>(periods.Count);
        for (var i = 0; i < periods.Count; i++)
        {
            var course = i < courses.Count ? (courses[i] ?? "").Trim() : "";
            list.Add((i, periods[i], course));
        }
        return list;
    }

    // ————————————————————— 状态计算 —————————————————————

    /// <summary>
    /// 计算当前课表状态。
    /// </summary>
    /// <param name="now">现在时间</param>
    /// <param name="advanceMinutes">提前提醒分钟（默认 2）</param>
    /// <param name="offsetSeconds">整体时间偏移秒（默认 0）</param>
    public ScheduleStatus Compute(DateTime now, int advanceMinutes = 2, int offsetSeconds = 0)
    {
        var today = now.Date;
        Logger.Current?.Trace($"[课表计算] 输入 now={now:yyyy-MM-dd HH:mm:ss}（{now.DayOfWeek}），提前 {advanceMinutes} 分钟，偏移 {offsetSeconds} 秒");

        // 1) 临时调课优先（只替换课程，节次仍按当天规则取）
        List<(int Index, Period Period, string Course)> items;
        if (_file.TempAdjust.Matches(today))
        {
            Logger.Current?.Trace("[课表计算] 今天命中临时调课，逐节覆盖课程名");
            var periods = PeriodsFor(today);
            var temp = CleanNames(Pad(_file.TempAdjust.Courses ?? new List<string>(), periods.Count));
            items = new List<(int, Period, string)>();
            for (var i = 0; i < periods.Count; i++)
            {
                var course = i < temp.Count ? (temp[i] ?? "").Trim() : "";
                if (string.IsNullOrEmpty(course)) continue;
                items.Add((i, periods[i], course));
            }
        }
        else
        {
            var holiday = HolidayFor(today);
            // 2) 假期（调休日已在 PeriodsFor 中优先，此处 holiday 只含真假期）
            if (holiday is not null && MakeupFor(today) is null)
            {
                var name = string.IsNullOrWhiteSpace(holiday.Name) ? "假期" : holiday.Name.Trim();
                Logger.Current?.Trace($"[课表计算] 今天处于假期「{name}」（{holiday.Start} ~ {holiday.End}），状态 = holiday");
                return ScheduleStatus.Empty with
                {
                    Status = StatusHoliday,
                    Name = name,
                };
            }
            items = CoursesOfDay(today);
            var makeup = MakeupFor(today);
            if (makeup is not null)
                Logger.Current?.Trace($"[课表计算] 今天是调休补课日，按周{makeup.AsWeekday + 1} 课表取课");
        }

        var advanceSec = Math.Max(0, advanceMinutes) * 60;

        // ★ 3) 跨午夜的课："昨天开课、今天才下课"的实例必须在今天的一切比对**之前**判定。
        //   旧实现把这段写在主循环内部（遍历今天的节次时顺手查昨天实例）：凌晨任何一节
        //   "待上课"都会先命中 now < effStart 提前返回 upcoming，该分支永远走不到；
        //   今天整天空课时又会被下面的 items.Count == 0 早退拦掉（周五晚自习拖到周六正是这种）。
        //   因此改为用**昨天**的课表单独扫一遍跨午夜条目。
        {
            var yBase = today.AddDays(-1);
            foreach (var (yIndex, yPeriod, yCourse) in CoursesOfDay(yBase))
            {
                var yStartSec = StartSec(yPeriod);
                var yEndSec = EndSec(yPeriod);
                if (yEndSec >= yStartSec) continue;   // 不跨午夜的昨天课不可能延续到现在
                yEndSec += 86400;
                var yStart = yBase.AddSeconds(yStartSec).AddSeconds(offsetSeconds).AddSeconds(-advanceSec);
                var yEnd = yBase.AddSeconds(yEndSec).AddSeconds(offsetSeconds);
                if (now >= yStart && now <= yEnd)
                {
                    Logger.Current?.Trace("[课表计算] 命中跨午夜课：昨天开课、现在仍在上课窗内");
                    return Ongoing(yIndex, yPeriod, yCourse, yStart, yEnd,
                                   TimeUtil.FormatSeconds(yStartSec), TimeUtil.FormatSeconds(yEndSec),
                                   fromPreviousDay: true);
                }
            }
        }

        // 4) 今天没有任何课
        if (items.Count == 0)
        {
            Logger.Current?.Trace("[课表计算] 今天没有任何课程条目，状态 = none");
            return ScheduleStatus.Empty with { Status = StatusNone, Name = null };
        }
        Logger.Current?.Trace($"[课表计算] 今天共 {items.Count} 节有课，逐节比对时间窗");

        // 上课中状态的构造（今天开课的节次、以及昨天开课今天才下课的节次共用）
        ScheduleStatus Ongoing(int idx, Period p, string c, DateTime winStart, DateTime winEnd,
                               string sStr, string eStr, bool fromPreviousDay = false)
        {
            var remain = ClampSec((int)(winEnd - now).TotalSeconds);
            var duration = ClampSec((int)(winEnd - winStart).TotalSeconds);
            Logger.Current?.Trace(
                $"[课表计算] 命中上课中：第 {idx + 1} 节「{c}」（{sStr}~{eStr}），" +
                $"有效窗 {winStart:HH:mm:ss}~{winEnd:HH:mm:ss}，剩余 {remain}s（{CeilMin(remain)} 分钟），时长 {duration}s");
            return new ScheduleStatus(
                StatusOngoing, c, p.Name, sStr, eStr,
                UntilSec: 0, UntilMin: 0, AdvanceSec: advanceSec,
                RemainSec: remain, RemainMin: CeilMin(remain),
                DurationSec: duration, Index: idx, Name: null, FromPreviousDay: fromPreviousDay);
        }

        foreach (var (index, period, course) in items)
        {
            var startSec = StartSec(period);
            var endSec = EndSec(period);
            var crossesMidnight = endSec < startSec;
            if (crossesMidnight) endSec += 86400;   // 跨午夜（22:00~00:30 → endSec 挪到次日）

            var startStr = TimeUtil.FormatSeconds(startSec);
            var endStr = TimeUtil.FormatSeconds(endSec);

            // 跨午夜的"昨天开课"实例已在主循环之前用昨天的课表判定过，这里只比对今天的实例。

            var effStart = today.AddSeconds(startSec).AddSeconds(offsetSeconds).AddSeconds(-advanceSec);
            var effEnd = today.AddSeconds(endSec).AddSeconds(offsetSeconds);

            if (now >= effStart && now <= effEnd)
                return Ongoing(index, period, course, effStart, effEnd, startStr, endStr);

            if (now < effStart)
            {
                var until = ClampSec((int)(effStart - now).TotalSeconds);
                var duration = ClampSec((int)(effEnd - effStart).TotalSeconds);
                Logger.Current?.Trace(
                    $"[课表计算] 命中待上课：第 {index + 1} 节「{course}」（{startStr}~{endStr}），" +
                    $"有效开始 {effStart:HH:mm:ss}，还有 {until}s（{CeilMin(until)} 分钟）");
                return new ScheduleStatus(
                    StatusUpcoming, course, period.Name, startStr, endStr,
                    UntilSec: until, UntilMin: CeilMin(until), AdvanceSec: advanceSec,
                    RemainSec: 0, RemainMin: 0, DurationSec: duration,
                    Index: index, Name: null);
            }
        }

        // 4) 全部过完
        var last = items[^1];
        Logger.Current?.Trace($"[课表计算] {items.Count} 节课全部结束，状态 = done（最后一节「{last.Course}」）");
        return new ScheduleStatus(
            StatusDone, last.Course, last.Period.Name,
            TimeUtil.FormatSeconds(StartSec(last.Period)), TimeUtil.FormatSeconds(EndSec(last.Period)),
            0, 0, advanceSec, 0, 0, 0, last.Index, null);
    }

    /// <summary>当天所有节次的展示条目（含空课占位），用于面板/导出。</summary>
    public List<DayEntry> DayTable(DateTime now, int advanceMinutes = 2, int offsetSeconds = 0)
    {
        var periods = PeriodsFor(now.Date);
        var courses = _file.TempAdjust.Matches(now.Date)
            ? CleanNames(Pad(_file.TempAdjust.Courses ?? new List<string>(), periods.Count))
            : CleanNames(CoursesFor(now.Date));

        var status = Compute(now, advanceMinutes, offsetSeconds);
        // 跨午夜的上课中：Index 属于**昨天**的课表，不能拿来标今天的行
        var currentIndex = status.IsOngoing && !status.FromPreviousDay ? status.Index : int.MinValue;
        var list = new List<DayEntry>(periods.Count);
        for (var i = 0; i < periods.Count; i++)
        {
            var course = i < courses.Count ? (courses[i] ?? "").Trim() : "";
            var endSec = EndSec(periods[i]);
            if (endSec < StartSec(periods[i])) endSec += 86400;
            var ended = now.Date.AddSeconds(endSec).AddSeconds(offsetSeconds) <= now;
            var state = string.IsNullOrEmpty(course) ? "empty"
                : i == currentIndex ? "now"
                : ended ? "past"
                : "future";
            list.Add(new DayEntry(i, periods[i].Name, course,
                TimeUtil.FormatSeconds(StartSec(periods[i])), TimeUtil.FormatSeconds(endSec), state));
        }
        return list;
    }

    // ————————————————————— 小工具 —————————————————————

    static int Weekday(DateTime d) => (int)d.DayOfWeek switch
    {
        0 => 6,   // Sunday -> 6
        _ => (int)d.DayOfWeek - 1,
    };

    static int ClampWeekday(int wd) => wd is >= 0 and <= 6 ? wd : 0;

    static int StartSec(Period p) => TimeUtil.TryParseSeconds(p.Start, out var s) ? s : 0;
    static int EndSec(Period p) => TimeUtil.TryParseSeconds(p.End, out var s) ? s : 0;

    /// <summary>
    /// 只做去空格。**同一天重名的课不再加序号**：以前「自习、自习」会变成
    /// 「自习(1)、自习(2)」，科目后面那个括号（用户明确不要）就是它，
    /// 现在一律用原名；课表里存的本来就一直是原名。
    /// </summary>
    internal static List<string> CleanNames(IEnumerable<string> raw) =>
        raw.Select(c => (c ?? "").Trim()).ToList();

    /// <summary>该节次在主课表 periods 里的下标（周末下午的自定义节次返回 -1）。</summary>
    static int IndexOfMain(Timetable main, Period p)
    {
        var i = main.Periods.IndexOf(p);
        return i;
    }

    static int ClampSec(int v) => v < 0 ? 0 : v;
    static int CeilMin(int sec) => sec <= 0 ? 0 : (sec + 59) / 60;

    static List<string> Pad(List<string> list, int count)
    {
        // ★ 不得改入参：调用方会把 _file.TempAdjust.Courses（与持久化共享的模型实例）直接传进来，
        //   旧实现原地 Add/RemoveRange——临时调课课程数多于当天节次时，每秒一次的 Compute
        //   都会把共享模型截断，之后任何一次 Save 即造成用户调课数据永久丢失。这里改为纯函数。
        var result = new List<string>(list);
        while (result.Count < count) result.Add("");
        if (result.Count > count) result.RemoveRange(count, result.Count - count);
        return result;
    }
}
