using ClassDailyLand2.App.Views.Dialogs;
using ClassDailyLand2.Core;
using ClassDailyLand2.Core.Managers;
using ClassDailyLand2.Core.Models;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ClassDailyLand2.App.Views;

/// <summary>
/// 列表里的一行。<see cref="Index"/> 只是渲染时的序号，**定位一律用 <see cref="Item"/>**：
/// 下标在另一个编辑器插删过之后会过期，按下标删/改会落到别人的数据上。
/// </summary>
public sealed class HomeworkRowView
{
    public HomeworkRowView(int number, int index, string text, string hint, HomeworkItem item)
    {
        NumberText = $"{number}.";
        Index = index;
        Text = text;
        Hint = hint;
        Item = item;
    }

    public string NumberText { get; }
    public int Index { get; }
    public string Text { get; }

    /// <summary>这条行对应的数据对象（与其它编辑器手里的是同一个实例）。</summary>
    public HomeworkItem Item { get; }

    /// <summary>提交时间/排位的那行小字（"10:40 截止" / "补交 · 排最后" / 空）。</summary>
    public string Hint { get; }
}

/// <summary>一组「科目 (日期)」标题 + 组内条目（按原文件顺序切段，不重排）。</summary>
public sealed class HomeworkGroupView
{
    public HomeworkGroupView(string title) => Title = title;

    public string Title { get; }
    public List<HomeworkRowView> Rows { get; } = new();
}

/// <summary>
/// 独立的「编辑作业」窗口（对位截图）：顶部录入、中间按「科目+日期」分组、底部取消/确认。
///
/// ★ 操作是**即时生效**的（Add/Update/RemoveAt 会立刻落盘，主窗与托盘提示同步刷新）。
///   「取消」撤销的是**本窗口做过**的那些改动（见 <see cref="_undo"/>）——
///   以前是拿打开时的快照整表回滚，会把设置中心作业页这期间改的东西一起冲掉。
///
/// ★ 本窗口与设置中心的作业页可能同时开着：数据被别处改动时立刻重画列表
///   （<see cref="OnHomeworkChanged"/>），所有定位都按对象引用走，下标只用于显示。
///
/// ★ 提交时间（1.7.30）：下拉框直接列今天有课的节次，以**那节课的下课**为提交时间；
///   重名的课（下午三节都是数学）用「时间 + 名字」区分，不会选串。
///   另外有「自定义时间」「补交」「不交」三个选项，前两个会先弹一次后果警告。
/// </summary>
public partial class HomeworkEditorWindow : Window
{
    readonly HomeworkManager _hw;
    readonly HomeworkHistoryManager? _history;
    readonly ScheduleManager? _schedule;

    /// <summary>
    /// 本窗口做过的逆操作（栈：最近的在最前），点「取消 / 直接关窗」时正序执行一遍。
    /// 里面每个动作都先 <c>IndexOf(引用)</c> 再动手：找不到就跳过，
    /// 这样数据被别处改过之后也不会误伤。
    /// </summary>
    readonly List<Action> _undo = new();

    /// <summary>正在「修改」的那条。**按对象引用跟踪**：下标会被别处的插删弄乱。</summary>
    HomeworkItem? _editingItem;

    bool _committed;

    /// <summary>关窗收尾（撤销本窗口改动）进行中：这时候的 Changed 不用再刷 UI。</summary>
    bool _closing;

    // 当前下拉框选中的提交时间状态
    string _dueKind = HomeworkDueKinds.None;
    DateTime? _due;
    DateTime? _dueEnd;       // 提交时段结束 = 下一节上课；自定义文本没有
    string _dueName = "";    // 这节课的展示名（自习(1)）
    int _duePeriod = -1;     // 选的是第几节（0 起）；-1 = 自定义/补交/不交
    string _dueLabel = "";

    bool _suppressDueEvent;

    public HomeworkEditorWindow(HomeworkManager homework, HomeworkHistoryManager? history = null,
        ScheduleManager? schedule = null)
    {
        InitializeComponent();

        _hw = homework ?? throw new ArgumentNullException(nameof(homework));
        _history = history;
        _schedule = schedule;

        HistoryButton.IsEnabled = _history is not null;

        ContentInput.TextChanged += (_, _) => UpdateAddButtonState();
        UpdateAddButtonState();

        _courseSignature = CourseSignature();
        BuildDueOptions();
        Reload();

        Loaded += (_, _) =>
        {
            SubjectInput.Focus();
            HookSchedule();
            HookHomework();
        };
        Closed += (_, _) =>
        {
            UnhookSchedule();
            UnhookHomework();
        };

        // 窗口开着的时候可能去改了课表/跨了天：回来时把课程列表重新对一遍（选中项按状态恢复，不会跳）
        Activated += (_, _) =>
        {
            var signature = CourseSignature();
            if (string.Equals(signature, _courseSignature, StringComparison.Ordinal)) return;
            _courseSignature = signature;
            BuildDueOptions();
        };
    }

    string _courseSignature = "";

    // ————————————————————— 课表变化时刷新提交时间 —————————————————————

    bool _scheduleHooked;

    void HookSchedule()
    {
        if (_schedule is null || _scheduleHooked) return;
        _scheduleHooked = true;
        _schedule.Changed += OnScheduleChanged;
    }

    void UnhookSchedule()
    {
        if (_schedule is null || !_scheduleHooked) return;
        _scheduleHooked = false;
        _schedule.Changed -= OnScheduleChanged;
    }

    void OnScheduleChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshDueFromSchedule);
            return;
        }
        RefreshDueFromSchedule();
    }

    /// <summary>当前正在选的那节课如果时间变了，输入框里的时间也跟着变。</summary>
    void RefreshDueFromSchedule()
    {
        if (_schedule is not null && _dueKind == HomeworkDueKinds.Period && _duePeriod >= 0)
        {
            var date = _due?.Date ?? DateTime.Today;
            var match = HomeworkDue.PeriodOptions(_schedule.Engine.DaySlots(date), date)
                .FirstOrDefault(o => o.Index == _duePeriod);
            if (match.Text is not null)
            {
                _due = match.Due;
                _dueEnd = match.End;
                _dueName = match.Name;
                _dueLabel = match.Text;
            }
        }

        BuildDueOptions();
        Reload();
    }

    string CourseSignature()
    {
        var now = DateTime.Now;
        var slots = _schedule?.Engine?.DaySlots(now);
        if (slots is null) return now.ToString("yyyy-MM-dd");
        return now.ToString("yyyy-MM-dd") + "|" +
               string.Join(";", slots.Select(s => $"{s.Period.Name}@{s.Period.End}={s.Course}"));
    }

    // ————————————————————— 数据被别处改动时刷新 —————————————————————

    bool _homeworkHooked;

    void HookHomework()
    {
        if (_homeworkHooked) return;
        _homeworkHooked = true;
        _hw.Changed += OnHomeworkChanged;
    }

    void UnhookHomework()
    {
        if (!_homeworkHooked) return;
        _homeworkHooked = false;
        _hw.Changed -= OnHomeworkChanged;
    }

    void OnHomeworkChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(SyncAfterExternalChange);
            return;
        }
        SyncAfterExternalChange();
    }

    /// <summary>
    /// 作业数据变了（自己改的、设置中心作业页改的、历史恢复都走这里）：
    /// 按对象引用重新对一遍编辑行，然后整表重画。
    /// </summary>
    void SyncAfterExternalChange()
    {
        if (_closing) return;

        // 正在改的那条要是被别处删了/换掉了，退出编辑，别把内容写到别人身上
        if (_editingItem is not null && _hw.Items.IndexOf(_editingItem) < 0)
            CancelEdit(clearInputs: true);

        Reload();
    }

    // ————————————————————— 渲染 —————————————————————

    void Reload()
    {
        var groups = new List<HomeworkGroupView>();
        var now = DateTime.Now;

        for (var i = 0; i < _hw.Items.Count; i++)
        {
            var item = _hw.Items[i];
            var title = GroupTitle(item);

            // 连续同名的合成一组（截图里就是这种切段效果），跨组的同名不合并
            if (groups.Count == 0 || !string.Equals(groups[^1].Title, title, StringComparison.Ordinal))
                groups.Add(new HomeworkGroupView(title));

            var content = string.IsNullOrWhiteSpace(item.Content) ? "（空）" : item.Content.Trim();
            groups[^1].Rows.Add(new HomeworkRowView(i + 1, i, content, HomeworkDue.Hint(item, now), item));
        }

        GroupsHost.ItemsSource = groups;
        EmptyHint.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static string GroupTitle(HomeworkItem item)
    {
        var subject = string.IsNullOrWhiteSpace(item.Subject) ? "未分类" : item.Subject.Trim();
        var date = (item.Date ?? "").Trim();
        return date.Length == 0 ? subject : $"{subject} ({date})";
    }

    static HomeworkItem Clone(HomeworkItem item) => new()
    {
        Subject = item.Subject,
        Date = item.Date,
        Content = item.Content,
        Due = item.Due,
        DueEnd = item.DueEnd,
        DueName = item.DueName,
        DuePeriod = item.DuePeriod,
        DueKind = item.DueKind,
        DueLabel = item.DueLabel,
        DueFired = item.DueFired,
    };

    /// <summary>
    /// 把 <paramref name="from"/> 的内容盖到 <paramref name="to"/> 上，**引用不动**。
    /// 修改走这条路而不是换新对象：另一个编辑器手里还是同一个实例，不会被这次写回顶掉。
    /// </summary>
    static void CopyInto(HomeworkItem to, HomeworkItem from)
    {
        to.Subject = from.Subject;
        to.Date = from.Date;
        to.Content = from.Content;
        to.Due = from.Due;
        to.DueEnd = from.DueEnd;
        to.DueName = from.DueName;
        to.DuePeriod = from.DuePeriod;
        to.DueKind = from.DueKind;
        to.DueLabel = from.DueLabel;
        to.DueFired = from.DueFired;
    }

    /// <summary>记一条逆操作：最新的排最前，取消时从头走一遍就是倒着撤销。</summary>
    void PushUndo(Action undo) => _undo.Insert(0, undo);

    // ————————————————————— 提交时间下拉框 —————————————————————

    /// <summary>重建下拉框：今天各节课 + 自定义 / 补交 / 不交，然后按当前状态回选。</summary>
    void BuildDueOptions()
    {
        _suppressDueEvent = true;
        try
        {
            DueBox.Items.Clear();
            foreach (var option in HomeworkDueOptions.Build(_schedule?.Engine, DateTime.Now, _dueKind, _due, _dueEnd, _dueLabel))
                DueBox.Items.Add(option);

            DueBox.SelectedItem = HomeworkDueOptions.Find(DueBox.Items.OfType<HomeworkDueOption>(), _dueKind, _due);
        }
        finally
        {
            _suppressDueEvent = false;
        }

        UpdateDueHint();
    }

    /// <summary>下拉框旁边那句"这条作业会排在哪"。</summary>
    void UpdateDueHint()
    {
        if (DueHint is not null) DueHint.Text = HomeworkDueOptions.HintFor(_dueKind, _due, _dueEnd, DateTime.Now);
    }

    void Due_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDueEvent || DueBox.SelectedItem is not HomeworkDueOption option) return;

        // 「自定义时间…」：先警告后果，再让用户填时间；取消就退回原来的选择
        if (option.IsPicker)
        {
            if (!WarnCustomTime()) { BuildDueOptions(); return; }

            if (!HomeworkDueDialogs.TryPickTime(this, _due, out var picked))
            {
                BuildDueOptions();
                return;
            }

            _dueKind = HomeworkDueKinds.Custom;
            _due = picked;
            _dueEnd = null;   // 自定义文本没有"下一节上课"，不构成提交时段
            _dueName = "";
            _duePeriod = -1;
            _dueLabel = $"自定义文本 · {HomeworkDue.Describe(picked, DateTime.Now)}";
            BuildDueOptions();
            return;
        }

        if (option.Kind == HomeworkDueKinds.Late && !WarnLate())
        {
            BuildDueOptions();
            return;
        }

        _dueKind = option.Kind;
        _due = option.Due;
        _dueEnd = option.WindowEnd;
        _dueName = option.CourseName;
        _duePeriod = option.PeriodIndex;
        _dueLabel = option.Text;
        UpdateDueHint();
    }

    bool WarnCustomTime() => HomeworkDueOptions.WarnCustomTime(this);

    bool WarnLate() => HomeworkDueOptions.WarnLate(this);

    void ResetDue()
    {
        _dueKind = HomeworkDueKinds.None;
        _due = null;
        _dueEnd = null;
        _dueName = "";
        _duePeriod = -1;
        _dueLabel = "";
        BuildDueOptions();
    }

    void LoadDue(HomeworkItem item)
    {
        _dueKind = (item.DueKind ?? "").Trim();
        _due = item.DueTime;
        _dueEnd = item.DueEndTime;
        _dueName = item.DueName ?? "";
        _duePeriod = item.DuePeriod;
        _dueLabel = item.DueLabel ?? "";
        if (_dueKind.Length == 0) _dueKind = _due is null ? HomeworkDueKinds.None : HomeworkDueKinds.Custom;
        BuildDueOptions();
    }

    // ————————————————————— 添加 / 修改 —————————————————————

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var subject = SubjectInput.Text.Trim();
        var content = ContentInput.Text.TrimEnd();

        if (string.IsNullOrWhiteSpace(content)) return;

        // 「修改」的目标按**对象引用**找（下标会被别处的插删弄乱）；找不到就当新增
        var editing = _editingItem is not null && _hw.Items.IndexOf(_editingItem) >= 0 ? _editingItem : null;

        var previousDate = editing?.Date ?? "";
        var previousFired = editing?.DueFired ?? "";
        var previousDue = editing?.Due ?? "";

        var item = BuildItem(subject, content, previousDate, previousDue, previousFired);

        if (editing is not null)
        {
            // 就地改字段、不换引用 —— 另一个编辑器手里还是同一个对象，不会被这次写回顶掉
            var before = Clone(editing);
            PushUndo(() =>
            {
                if (_hw.Items.IndexOf(editing) < 0) return;
                CopyInto(editing, before);
                _hw.Save();
            });

            CopyInto(editing, item);
            _hw.Save();
            CancelEdit(clearInputs: true);
        }
        else
        {
            _hw.Add(item);
            PushUndo(() =>
            {
                var at = _hw.Items.IndexOf(item);
                if (at >= 0) _hw.RemoveAt(at);
            });

            ContentInput.Text = "";
            ContentInput.Focus();
        }
    }

    /// <summary>把当前输入拼成一条作业；提交时间变了就把「已触发」标记清掉。</summary>
    HomeworkItem BuildItem(string subject, string content, string previousDate, string previousDue, string previousFired)
    {
        var dueText = _due is null ? "" : HomeworkDue.ToTextPrecise(_due.Value);
        var endText = _dueEnd is null ? "" : HomeworkDue.ToTextPrecise(_dueEnd.Value);
        var fired = string.Equals(dueText, previousDue ?? "", StringComparison.Ordinal)
            ? (previousFired ?? "")
            : "";

        // 补交：没有具体提交时间，只标记"排最后"
        if (_dueKind == HomeworkDueKinds.Late)
        {
            dueText = "";
            endText = "";
            _dueName = "";
            _duePeriod = -1;
            fired = "";
        }

        return new HomeworkItem
        {
            Subject = subject,
            Content = content,
            // 日期备注：有提交时间就跟着走，没有就保留原来手填的
            Date = _due is null ? (previousDate ?? "").Trim() : _due.Value.ToString("yyyy-MM-dd"),
            Due = dueText,
            DueEnd = endText,
            DueName = _dueName,
            DuePeriod = _duePeriod,
            DueKind = _dueKind,
            DueLabel = _dueLabel,
            DueFired = fired,
        };
    }

    void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (TagOf<HomeworkRowView>(sender) is not { } row) return;

        // 按对象引用定位；别处已经把它删了就只重画，不进编辑态
        var item = row.Item;
        if (_hw.Items.IndexOf(item) < 0) { Reload(); return; }

        _editingItem = item;
        SubjectInput.Text = item.Subject;
        ContentInput.Text = item.Content;
        LoadDue(item);

        AddButton.Content = "保存修改";
        CancelEditButton.Visibility = Visibility.Visible;
        UpdateAddButtonState();

        ContentInput.Focus();
        ContentInput.CaretIndex = ContentInput.Text.Length;
    }

    void CancelEdit_Click(object sender, RoutedEventArgs e) => CancelEdit(clearInputs: true);

    void CancelEdit(bool clearInputs)
    {
        _editingItem = null;
        AddButton.Content = "添加作业";
        CancelEditButton.Visibility = Visibility.Collapsed;

        if (clearInputs) ContentInput.Text = "";

        ResetDue();
        UpdateAddButtonState();
    }

    // ————————————————————— 删除 / 整组清除 —————————————————————

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (TagOf<HomeworkRowView>(sender) is not { } row) return;

        var item = row.Item;
        var index = _hw.Items.IndexOf(item);

        // 别处已经删掉了：没有东西可删，也不用记账，重画一遍就好
        if (index < 0) { Reload(); return; }

        PushUndo(() =>
        {
            if (_hw.Items.IndexOf(item) >= 0) return;
            _hw.Insert(index, item);
        });
        _hw.RemoveAt(index);

        // 正在改的就是这条 → Changed 里已经 CancelEdit 过了，这里不用再管
    }

    void ClearGroup_Click(object sender, RoutedEventArgs e)
    {
        if (TagOf<HomeworkGroupView>(sender) is not { } group) return;

        // 按**对象引用**收集，不按下标：另一个编辑器插删过之后下标已经不准了
        var doomed = group.Rows.Select(r => r.Item).ToList();
        if (doomed.Count == 0) return;

        // 整组删除走批量：中间不写盘不广播，收尾只写一次、只刷一次 UI
        _hw.RunBatch(() =>
        {
            foreach (var item in doomed)
            {
                var index = _hw.Items.IndexOf(item);
                if (index < 0) continue;   // 别处已经删了

                PushUndo(() =>
                {
                    if (_hw.Items.IndexOf(item) >= 0) return;
                    _hw.Insert(index, item);
                });
                _hw.RemoveAt(index);
            }
        });

        CancelEdit(clearInputs: true);
    }

    // ————————————————————— 历史记录 —————————————————————

    void History_Click(object sender, RoutedEventArgs e)
    {
        if (_history is null) return;

        var window = new HomeworkHistoryWindow(_history, _hw, OnHistoryRestored) { Owner = this };
        window.ShowDialog();
    }

    /// <summary>
    /// 从历史恢复后：把「取消」的账清掉。
    /// 恢复是整表替换，本窗口之前的改动早就不在数据里了；留着这些逆操作
    /// 只会在关窗时往恢复结果上乱插旧条目。
    /// </summary>
    void OnHistoryRestored()
    {
        _undo.Clear();
        CancelEdit(clearInputs: true);
        Reload();
    }

    // ————————————————————— 确认 / 取消 —————————————————————

    void Confirm_Click(object sender, RoutedEventArgs e)
    {
        _committed = true;
        Close();
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        // 没点「确认」（点取消、按 X、Alt+F4 都算）：只撤销**本窗口做过**的那些改动。
        // 以前是拿打开时的快照整表回滚，会把设置中心作业页这期间改的东西一起冲掉。
        if (!_committed && _undo.Count > 0)
        {
            _closing = true;
            try
            {
                // 逐条撤销包在一次批量里：只写一次盘、只广播一次 Changed
                _hw.RunBatch(() =>
                {
                    foreach (var undo in _undo) undo();
                    _undo.Clear();
                });
            }
            finally
            {
                _closing = false;
            }
        }

        base.OnClosing(e);
    }

    // ————————————————————— 小工具 —————————————————————

    static T? TagOf<T>(object sender) where T : class =>
        (sender as FrameworkElement)?.Tag as T;

    void UpdateAddButtonState() =>
        AddButton.IsEnabled = !string.IsNullOrWhiteSpace(ContentInput.Text);
}
