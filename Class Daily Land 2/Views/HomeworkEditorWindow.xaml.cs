using ClassDailyLand2.App.Theme;
using ClassDailyLand2.App.Views.Dialogs;
using ClassDailyLand2.App.Win32;
using ClassDailyLand2.Core;
using ClassDailyLand2.Core.Managers;
using ClassDailyLand2.Core.Models;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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

    /// <summary>提交时间的那行小字（"10:40 截止" / "已过提交时间" / 空；文字提交时间在分组标题里）。</summary>
    public string Hint { get; }
}

/// <summary>一组「科目 (日期 / 文字提交时间)」标题 + 组内条目（按原文件顺序切段，不重排）。</summary>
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
///   「确认」/ 标题栏 X / Alt+F4 都等于**保留改动关窗**；唯一会回滚的是「取消」按钮，
///   撤销的也只是**本窗口做过**的那些（见 <see cref="_undo"/>）——
///   以前是拿打开时的快照整表回滚，会把设置中心作业页这期间改的东西一起冲掉。
///
/// ★ 本窗口与设置中心的作业页可能同时开着：数据被别处改动时立刻重画列表
///   （<see cref="OnHomeworkChanged"/>），所有定位都按对象引用走，下标只用于显示。
///
/// ★ 提交时间（本版）：一个自由输入框 —— <c>10:40</c> = 今天、<c>2026-11-28 10:40</c> = 指定日子，
///   认不出时间的整句（"晚自习交"）按**文字**存进 due_label；留空 = 不设，一律不拦保存。
///   文字提交时间显示在分组标题的括号里（「历史（不交）」），不占行尾小字；
///   「添加作业」后科目与提交时间不清空，方便同科目连录多条。
///   节次下拉、补交、不交与「自定义时间」弹窗都已废弃；
///   作业区也不再按提交时段置顶 / 沉底（<see cref="HomeworkDue.Hint"/> 只剩截止标注）。
///
/// ★ 外观照搬设置窗：无边框 + WindowChrome + 云母/亚克力背板（跟随 settings_mica /
///   settings_acrylic 开关），列表是 NavGlass 玻璃卡。背板挂不上时自动退回不透明底色。
/// </summary>
public partial class HomeworkEditorWindow : Window
{
    readonly HomeworkManager _hw;
    readonly HomeworkHistoryManager? _history;
    readonly SettingsManager? _settings;

    /// <summary>
    /// 本窗口做过的逆操作（栈：最近的在最前），只有点「取消」才正序执行一遍；
    /// X / Alt+F4 / 「确认」关窗时全部作废（改动保留）。
    /// 里面每个动作都先 <c>IndexOf(引用)</c> 再动手：找不到就跳过，
    /// 这样数据被别处改过之后也不会误伤。
    /// </summary>
    readonly List<Action> _undo = new();

    /// <summary>正在「修改」的那条。**按对象引用跟踪**：下标会被别处的插删弄乱。</summary>
    HomeworkItem? _editingItem;

    /// <summary>点「取消」才置位：关窗时撤销本窗口改动。X / Alt+F4 / 「确认」都不置位 = 保留。</summary>
    bool _discardOnClose;

    /// <summary>关窗收尾（撤销本窗口改动）进行中：这时候的 Changed 不用再刷 UI。</summary>
    bool _closing;

    bool _chromeRendered;

    public HomeworkEditorWindow(HomeworkManager homework, HomeworkHistoryManager? history = null,
        SettingsManager? settings = null)
    {
        InitializeComponent();

        _hw = homework ?? throw new ArgumentNullException(nameof(homework));
        _history = history;
        _settings = settings;

        HistoryButton.IsEnabled = _history is not null;

        ContentInput.TextChanged += (_, _) => UpdateAddButtonState();
        UpdateAddButtonState();
        UpdateDueHint();
        Reload();

        Loaded += (_, _) =>
        {
            SubjectInput.Focus();
            HookHomework();
        };
        Closed += (_, _) =>
        {
            UnhookHomework();
            ThemeService.Changed -= OnThemeChanged;
        };

        // 液态玻璃背板（同设置窗）：SourceInitialized 挂一次；DWM 还没稳时首帧后补挂一次（幂等）
        SourceInitialized += (_, _) =>
        {
            ApplyWindowChrome();
            // 同设置窗：无边框窗口最大化只铺工作区，别把任务栏盖住
            Interop.ClampMaximizedToWorkArea(this);
        };
        ContentRendered += (_, _) =>
        {
            if (_chromeRendered) return;
            _chromeRendered = true;
            ApplyWindowChrome();
        };
        StateChanged += (_, _) =>
            MaxIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        ThemeService.Changed += OnThemeChanged;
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
        // 括号里优先放日期备注；没有日期就放手填的文字提交时间（和主窗作业区一个写法）
        var date = (item.Date ?? "").Trim();
        if (date.Length == 0) date = HomeworkDue.DueNote(item);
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

    // ————————————————————— 提交时间输入框 —————————————————————

    void Due_TextChanged(object sender, TextChangedEventArgs e) => UpdateDueHint();

    /// <summary>输入框旁的回显：认得出报「今天 10:40 提交」，认不出说明会按文字保存（都不拦保存）。</summary>
    void UpdateDueHint()
    {
        var text = DueInput.Text.Trim();
        if (text.Length == 0) { DueHint.Text = "留空 = 不设提交时间"; return; }
        if (HomeworkDue.TryParseForInput(text, DateTime.Now, out var due))
        {
            DueHint.Text = HomeworkDue.Describe(due, DateTime.Now) + " 提交";
            return;
        }
        DueHint.Text = "按文字提交时间保存（不解析成时刻、不提醒）";
    }

    /// <summary>编辑已有作业时把提交时间填回输入框（今天的只显示 HH:mm；纯文字回 due_label）。</summary>
    void LoadDue(HomeworkItem item)
    {
        var d = item.DueTime;
        if (d is not null)
        {
            DueInput.Text = d.Value.Date == DateTime.Today ? d.Value.ToString("HH:mm") : HomeworkDue.ToText(d.Value);
            return;
        }
        DueInput.Text = string.Equals((item.DueKind ?? "").Trim(), HomeworkDueKinds.Custom, StringComparison.OrdinalIgnoreCase)
            ? (item.DueLabel ?? "").Trim()
            : "";
    }

    // ————————————————————— 标题栏与液态玻璃背板 —————————————————————

    void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void MaxToggle_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>标题栏 X = 「确认」：保留改动直接关窗；回滚只认「取消」按钮。</summary>
    void TitleClose_Click(object sender, RoutedEventArgs e) => Close();

    void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(ApplyWindowChrome); return; }
        ApplyWindowChrome();
    }

    /// <summary>
    /// 挂背板（设置窗同一套判断）：亚克力开关优先，其次云母；都失败回不透明底色。
    /// 背板生效时窗口与标题栏透明，输入框换成同组半透明笔刷，玻璃卡靠 NavGlass 资源本身透光。
    /// </summary>
    void ApplyWindowChrome()
    {
        WindowBackdrop kind;
        if (_settings is not null && _settings.Bool("settings_acrylic"))
            kind = Interop.ApplyBlur(this, ThemeService.IsDark);
        else
            kind = Interop.ApplyBackdrop(this, _settings?.Bool("settings_mica") ?? true, ThemeService.IsDark);

        Background = kind == WindowBackdrop.None
            ? (Brush)FindResource("SolidBackgroundFillColorBaseBrush")
            : Brushes.Transparent;

        if (kind == WindowBackdrop.Mica)
            Resources["ControlFillColorDefaultBrush"] = FindResource("MicaControlFillBrush");
        else if (kind == WindowBackdrop.Acrylic)
            Resources["ControlFillColorDefaultBrush"] = FindResource("AcrylicControlFillBrush");
        else
            Resources.Remove("ControlFillColorDefaultBrush");
    }

    // ————————————————————— 添加 / 修改 —————————————————————

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var subject = SubjectInput.Text.Trim();
        var content = ContentInput.Text.TrimEnd();

        if (string.IsNullOrWhiteSpace(content)) return;

        // 「修改」的目标按**对象引用**找（下标会被别处的插删弄乱）；找不到就当新增
        var editing = _editingItem is not null && _hw.Items.IndexOf(_editingItem) >= 0 ? _editingItem : null;

        // 提交时间：认得出时刻就按时间存 due；认不出就整句按文字存 due_label；都放行
        // 只填时刻且已经过去（22:01 输入 22:00）时顺延到次日 —— 否则存下去就立刻"已过提交时间"
        var dueNote = DueInput.Text.Trim();
        DateTime? due = dueNote.Length > 0 && HomeworkDue.TryParseForInput(dueNote, DateTime.Now, out var parsed)
            ? parsed
            : null;

        // ★ 编辑已有作业时输入框回填的就是它原来的时刻：时刻相同说明用户没动时间，
        //   必须沿用原日期 —— 否则只改个内容，已经过期的作业会被悄悄顺延到明天。
        if (due is not null && editing?.DueTime is { } previousTime && previousTime.TimeOfDay == due.Value.TimeOfDay)
            due = previousTime;

        var previousDate = editing?.Date ?? "";
        var previousFired = editing?.DueFired ?? "";
        var previousDue = editing?.Due ?? "";

        var item = BuildItem(subject, content, due, dueNote, previousDate, previousDue, previousFired);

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

            // 只清内容：科目与提交时间原样留着 —— 同一科目连续录多条不用重复填
            ContentInput.Text = "";
            ContentInput.Focus();
        }
    }

    /// <summary>把当前输入拼成一条作业；提交时间变了就把「已触发」标记清掉。</summary>
    /// <param name="due">解析成功的提交时刻；null = 没解析出时间。</param>
    /// <param name="dueNote">输入框原文：解析失败时按文字存 due_label，成功时忽略。</param>
    static HomeworkItem BuildItem(string subject, string content, DateTime? due, string dueNote,
        string previousDate, string previousDue, string previousFired)
    {
        var raw = (dueNote ?? "").Trim();
        var dueText = due is null ? "" : HomeworkDue.ToTextPrecise(due.Value);
        var fired = string.Equals(dueText, previousDue ?? "", StringComparison.Ordinal)
            ? (previousFired ?? "")
            : "";

        // 纯文字提交时间（"晚自习交" 这类）：due 留空保持时间语义，原文放 due_label
        bool textOnly = due is null && raw.Length > 0;

        return new HomeworkItem
        {
            Subject = subject,
            Content = content,
            // 日期备注：解析出时间就跟着走，没有就保留原来手填的
            Date = due is null ? (previousDate ?? "").Trim() : due.Value.ToString("yyyy-MM-dd"),
            Due = dueText,
            // 手填时间不再构成"提交时段/节次联动"：这几项留空（补交、置顶排序已整体废弃）
            DueEnd = "",
            DueName = "",
            DuePeriod = -1,
            DueKind = due is null && raw.Length == 0 ? HomeworkDueKinds.None : HomeworkDueKinds.Custom,
            // 有具体时刻时写**绝对**日期：这里存的是会落盘的快照串，
            // 写「今天 22:00」第二天再打开就永远错一天了。
            DueLabel = due is not null ? $"手动 · {due.Value:yyyy-MM-dd HH:mm}"
                       : textOnly ? raw
                       : "",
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

        if (clearInputs)
        {
            ContentInput.Text = "";
            DueInput.Text = "";
        }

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

    void Confirm_Click(object sender, RoutedEventArgs e) => Close();

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _discardOnClose = true;   // 唯一会撤销改动的关闭入口
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 只有点「取消」才回滚本窗口的改动；标题栏 X、Alt+F4、「确认」都等于保存关窗。
        // 撤销也只撤销**本窗口做过**的那些（见 _undo），别处（设置中心作业页）的改动不受影响。
        if (_discardOnClose && _undo.Count > 0)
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
