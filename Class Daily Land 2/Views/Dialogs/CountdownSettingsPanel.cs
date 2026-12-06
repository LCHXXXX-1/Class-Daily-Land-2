using ClassDailyLand2.App.ViewModels;
using ClassDailyLand2.Core.Models;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace ClassDailyLand2.App.Views.Dialogs;

/// <summary>
/// 倒计时小部件的设置浮层（画在设置窗口里，不另开窗口）：
/// 类别（高考 / 中考 / 期末考 / 自定义）、显示名、目标日期与时间。
/// 高考默认锁在 6 月 7 日 09:00，只有按红色「自定义高考时间」才允许改。
/// </summary>
public sealed class CountdownSettingsPanel : DialogPanel
{
    readonly ComboBox _kind;
    readonly TextBox _name;
    readonly TextBox _date;
    readonly TextBox _time;
    readonly TextBlock _hint;
    readonly StackPanel _nameRow;
    readonly Button _customize;
    readonly IslandWidget _widget;
    readonly Action<IslandWidget> _onSave;

    bool _customGaokao;
    bool _loading = true;

    public CountdownSettingsPanel(SettingsViewModel vm, IslandWidget widget, Action<IslandWidget> onSave)
        : base(vm, "倒计时设置", "选类别和目标时刻；保存后岛上的倒计时立刻按新时间走", 480)
    {
        _widget = widget;
        _onSave = onSave;

        var (kind, target) = Countdown.Parse(widget.Ref, DateTime.Now);
        // 已经存成非默认的高考时间（当时按过红按钮）：重新打开时也要保持可编辑
        _customGaokao = kind == Countdown.Gaokao
                     && target != Countdown.TargetOfYear(Countdown.Gaokao, target.Year);

        _kind = Select(new[] { "高考", "中考", "期末考", "自定义" }, Countdown.Kinds.ToList().IndexOf(kind));
        _kind.Width = 160;
        Add(Row(Label("类别"), _kind));

        _name = Input(kind == Countdown.Custom ? widget.Text : "", 220);
        _nameRow = Row(Label("名称"), _name);
        _nameRow.Visibility = kind == Countdown.Custom ? Visibility.Visible : Visibility.Collapsed;
        Add(_nameRow);

        _date = Input(target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 140);
        _time = Input(target.ToString("HH:mm", CultureInfo.InvariantCulture), 76);
        Add(Row(Label("目标日期"), _date, Label("时间"), _time));

        _hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.65,
            Margin = new Thickness(0, 2, 0, 8),
        };
        Add(_hint);

        _customize = new Button
        {
            Content = "自定义高考时间",
            Style = S("EdDangerButton"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 4, 12, 5),
        };
        _customize.Click += (_, _) =>
        {
            _customGaokao = true;
            SyncEditors();
        };
        Add(_customize);

        _kind.SelectionChanged += (_, _) => OnKindChanged();
        _date.LostFocus += (_, _) => SyncHint();
        _time.LostFocus += (_, _) => SyncHint();

        AddButton("取消", Close);
        AddButton("保存", Save, primary: true);

        _loading = false;
        SyncEditors();
    }

    string CurrentKind => Countdown.Kinds[Math.Clamp(_kind.SelectedIndex, 0, Countdown.Kinds.Count - 1)];

    void OnKindChanged()
    {
        if (_loading) return;
        var kind = CurrentKind;
        _customGaokao = false;

        // 切类别时把日期换成该类别的默认日子（年份沿用当前选的年），自定义类别保留原时刻
        if (kind != Countdown.Custom)
        {
            var year = ParseDate()?.Year ?? DateTime.Now.Year;
            var target = Countdown.TargetOfYear(kind, year);
            _date.Text = target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _time.Text = target.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        SyncEditors();
    }

    void SyncEditors()
    {
        var kind = CurrentKind;
        // 高考默认锁死 6/7 9:00；按下红按钮才放开
        var locked = kind == Countdown.Gaokao && !_customGaokao;
        _date.IsEnabled = !locked;
        _time.IsEnabled = !locked;
        _nameRow.Visibility = kind == Countdown.Custom ? Visibility.Visible : Visibility.Collapsed;
        _customize.Visibility = kind == Countdown.Gaokao ? Visibility.Visible : Visibility.Collapsed;
        _customize.IsEnabled = !_customGaokao;
        _customize.Content = _customGaokao ? "已改为自定义高考时间" : "自定义高考时间";
        SyncHint();
    }

    void SyncHint()
    {
        var kind = CurrentKind;
        if (kind == Countdown.Gaokao && !_customGaokao)
            _hint.Text = "高考按 6 月 7 日 09:00 计算；要改成别的日子，点上面的红色按钮。";
        else if (kind == Countdown.Custom)
            _hint.Text = "自定义倒计时：名称随便写（如「月考」「体测」），日期时间自己定。";
        else
            _hint.Text = "日期时间可以自由修改，保存后按「天 / 时 / 分 / 秒」倒数。";
    }

    DateTime? ParseDate()
    {
        var text = (_date.Text ?? "").Trim();
        foreach (var fmt in new[] { "yyyy-MM-dd", "yyyy-M-d", "yyyy/M/d", "yyyy/M/d " })
        {
            if (DateTime.TryParseExact(text, fmt.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return d.Date;
        }
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var any) ? any.Date : null;
    }

    TimeSpan? ParseTime()
    {
        var text = (_time.Text ?? "").Trim();
        foreach (var fmt in new[] { "H:mm", "HH:mm", "H:m", "HH:m" })
        {
            if (DateTime.TryParseExact(text, fmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                return new TimeSpan(t.Hour, t.Minute, 0);
        }
        return null;
    }

    void Save()
    {
        var kind = CurrentKind;
        var date = ParseDate();
        var time = ParseTime();
        if (date is null || time is null)
        {
            Tell(this, "日期或时间格式不对，按 2027-06-07 与 09:00 这样填。");
            return;
        }

        var target = date.Value.Date + time.Value;
        if (kind == Countdown.Gaokao && !_customGaokao)
            target = Countdown.TargetOfYear(Countdown.Gaokao, date.Value.Year);

        var label = (_name.Text ?? "").Trim();
        if (kind == Countdown.Custom && label.Length == 0)
        {
            Tell(this, "自定义倒计时要填一个名称，例如「月考」。");
            _name.Focus();
            return;
        }

        _onSave(_widget with
        {
            Ref = Countdown.MakeRef(kind, target),
            Text = kind == Countdown.Custom ? label : "",
        });
        Close();
    }
}

/// <summary>自定义文本小部件的设置浮层：改一行字。</summary>
public sealed class TextWidgetSettingsPanel : DialogPanel
{
    readonly TextBox _text;
    readonly IslandWidget _widget;
    readonly Action<IslandWidget> _onSave;

    public TextWidgetSettingsPanel(SettingsViewModel vm, IslandWidget widget, Action<IslandWidget> onSave)
        : base(vm, "文本小部件", "改完保存，岛上那一段立刻换字", 440)
    {
        _widget = widget;
        _onSave = onSave;

        _text = Input(widget.Text, 360);
        _text.MaxLength = IslandWidgetStore.MaxTextLen;
        Add(Row(Label("文本"), _text));

        AddButton("取消", Close);
        AddButton("保存", Save, primary: true);
    }

    void Save()
    {
        var text = (_text.Text ?? "").Trim();
        if (text.Length == 0)
        {
            Tell(this, "文本不能为空。");
            return;
        }
        _onSave(_widget with { Text = text });
        Close();
    }
}
