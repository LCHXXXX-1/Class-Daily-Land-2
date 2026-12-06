using ClassDailyLand2.App.ViewModels;
using ClassDailyLand2.Core.Models;
using System.Windows;
using System.Windows.Controls;

namespace ClassDailyLand2.App.Views.Dialogs;

/// <summary>
/// 「日期时间」小部件的设置浮层：显示日期 / 时间 / 两者都要，时间精度为分或秒。
/// 和倒计时浮层一样是设置窗口内部的遮罩面板，不另开窗口。
/// </summary>
public sealed class DateTimeSettingsPanel : DialogPanel
{
    readonly ComboBox _mode;
    readonly ComboBox _precision;
    readonly TextBlock _preview;
    readonly IslandWidget _widget;
    readonly Action<IslandWidget> _onSave;

    bool _loading = true;

    public DateTimeSettingsPanel(SettingsViewModel vm, IslandWidget widget, Action<IslandWidget> onSave)
        : base(vm, "日期时间设置", "选显示内容和时间精度；保存后岛上的那一段立刻换样", 460)
    {
        _widget = widget;
        _onSave = onSave;

        var (mode, precision) = DateTimeWidget.ParseRef(widget.Ref);

        _mode = Select(new[] { "日期 + 时间", "仅日期", "仅时间" }, Math.Max(0, DateTimeWidget.Modes.ToList().IndexOf(mode)));
        _mode.Width = 160;
        Add(Row(Label("显示内容"), _mode));

        _precision = Select(new[] { "精确到分", "精确到秒" }, precision == DateTimeWidget.Sec ? 1 : 0);
        _precision.Width = 160;
        Add(Row(Label("时间精度"), _precision));

        _preview = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.65,
            Margin = new Thickness(0, 2, 0, 8),
        };
        Add(_preview);

        _mode.SelectionChanged += (_, _) => Sync();
        _precision.SelectionChanged += (_, _) => Sync();

        AddButton("取消", Close);
        AddButton("保存", Save, primary: true);

        _loading = false;
        Sync();
    }

    string CurrentMode => DateTimeWidget.Modes[Math.Clamp(_mode.SelectedIndex, 0, 2)];
    string CurrentPrecision => _precision.SelectedIndex == 1 ? DateTimeWidget.Sec : DateTimeWidget.Min;

    void Sync()
    {
        if (_loading) return;
        // 只显示日期时，精度没有意义
        _precision.IsEnabled = CurrentMode != DateTimeWidget.DateOnly;
        _preview.Text = "当前效果：" + DateTimeWidget.Text(CurrentMode, CurrentPrecision, DateTime.Now);
    }

    void Save()
    {
        _onSave(_widget with { Ref = DateTimeWidget.MakeRef(CurrentMode, CurrentPrecision) });
        Close();
    }
}
