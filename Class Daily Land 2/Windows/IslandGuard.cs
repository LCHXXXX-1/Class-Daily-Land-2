using ClassDailyLand2.App.Win32;
using ClassDailyLand2.Core;
using ClassDailyLand2.Core.Managers;
using System.Windows.Threading;

namespace ClassDailyLand2.App.Windows;

/// <summary>
/// 灵动岛防挡守卫（v4）：120ms 一轮，只做三件事 ——
/// <list type="number">
///   <item><b>拖动避让</b>：按住左键拖动时，光标或正在拖的窗口的标题栏进入屏幕顶部横带
///   （整屏宽、从屏顶到岛下方一点，即用户示意图的波浪线区域）→ 岛渐隐 + 点击穿透，
///   松手或离开立刻恢复。光标在岛身上时不触发，免得长按岛自己的手势被误判；</item>
///   <item><b>标题栏重叠沉底</b>：任何普通窗口（非最大化）的标题栏区域与岛相交 →
///   岛排到这个窗口的下一层（只让它压住岛，不沉到整个桌面底部），并且**一直沉着**，
///   与焦点在哪扇窗无关；窗口移开 → 恢复置顶。
///   <b>最大化窗口是唯一例外</b>：前台窗口最大化时，岛不沉底，直接保持置顶；</item>
///   <item><b>最大化缩回</b>：前台窗口最大化 → 岛保持置顶、只缩回旧版固定宽紧凑形态（藏起小部件），
///   还原 → 长条回来。全屏（PPT/游戏）仍走原有的整岛隐藏。</item>
/// </list>
/// 三个行为各有设置开关（island_guard_drag / overlap / maximize），关掉即恢复原状。
/// </summary>
internal sealed class IslandGuard : IDisposable
{
    /// <summary>标题栏高度估计（物理像素）：Win11 标准标题栏 32 DIP ≈ 48px @150%。</summary>
    const int TitleBarPx = 48;

    /// <summary>顶部感应带在岛底边之下再延伸这么多物理像素（对齐用户手绘的波浪线区域）。</summary>
    const int BandBelowIslandPx = 40;

    readonly DynamicIslandWindow _island;
    readonly SettingsManager _settings;
    readonly DispatcherTimer _timer;
    bool _drag, _overlap, _maximize;

    // 拖动判定：记住按下那一刻的光标位置，移动超过阈值才算"拖"，原地单击不算
    bool _wasDown;
    int _pressX, _pressY;

    public IslandGuard(DynamicIslandWindow island, SettingsManager settings)
    {
        _island = island;
        _settings = settings;
        ApplySettings();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += (_, _) => Evaluate();
        _timer.Start();
    }

    public void ApplySettings()
    {
        _drag = _settings.Bool("island_guard_drag");
        _overlap = _settings.Bool("island_guard_overlap");
        _maximize = _settings.Bool("island_guard_maximize");
        if (!_drag) _island.SetGuardGhost(false);
        if (!_overlap) _island.SetSunk(false);
        if (!_maximize) _island.SetLegacyCompact(false);
    }

    /// <summary>把三项让位行为全部复位（拿不到岛坐标、被关闭、被释放时都要走这里）。</summary>
    void Reset()
    {
        _island.SetGuardGhost(false);
        _island.SetSunk(false);
        _island.SetLegacyCompact(false);
    }

    void Evaluate()
    {
        // 岛没显示（被设置关掉 / 全屏隐藏）：全部复位，不做无谓判定
        if (!_island.IsVisible || _island.State is IslandState.Hidden or IslandState.Mini)
        {
            Reset();
            return;
        }
        // 拿不到岛的物理矩形（句柄未就绪、被别的进程挡住查询）时也必须复位再走：
        // 直接 return 会把上一拍的"沉底 + 点击穿透"原样冻在这里 —— 用户看到的就是
        // 岛淡没了、点不动、也不再置顶，而且再也等不到恢复那一拍。
        if (!Interop.TryGetWindowScreenRect(_island, out var island))
        {
            Reset();
            return;
        }

        // 1) 拖动避让：左键按住 + 光标确实在移动（真拖动，而不是原地单击）+ 满足任一：
        //    ① 光标进入顶部横带；② 被拖窗口的标题栏进入顶部横带。
        //    岛上自己的手势（按下/下滑开面板/刚松手）期间一律不避让 ——
        //    否则"从岛上下滑"会被误判成"拖着窗口靠近"，面板还没出来岛就先淡没了。
        var ghost = false;
        var down = Interop.IsLeftButtonDown();
        var dragging = false;
        if (down)
        {
            if (!_wasDown && Interop.TryGetCursorPos(out var px, out var py)) { _pressX = px; _pressY = py; }
            if (Interop.TryGetCursorPos(out var mx, out var my))
                dragging = Math.Abs(mx - _pressX) + Math.Abs(my - _pressY) > 8;
        }
        _wasDown = down;

        if (_drag && dragging && !_island.IsGestureActive)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(_island).Handle;
            if (Interop.TryGetWorkArea(hwnd, out var work, out _))
            {
                var zoneBottom = Math.Min(work.Bottom, island.Bottom + BandBelowIslandPx);

                if (Interop.TryGetCursorPos(out var cx, out var cy))
                {
                    var onIsland = cx >= island.Left && cx < island.Right
                                && cy >= island.Top && cy < island.Bottom;
                    ghost = cx >= work.Left && cx < work.Right
                         && cy >= work.Top && cy < zoneBottom && !onIsland;
                }

                // 拖窗口时光标一定在标题栏上，但文件拖拽等场景光标可能略偏 ——
                // 只要被拖窗口的标题栏带进了顶部横带，同样避让
                if (!ghost && Interop.TryGetForegroundNormalWindow(out var fgDrag, out var maxDrag, out _) && !maxDrag)
                {
                    var titleBottom = fgDrag.Top + TitleBarPx;
                    ghost = fgDrag.Left < work.Right && fgDrag.Right > work.Left
                         && fgDrag.Top < zoneBottom && titleBottom > work.Top;
                }
            }
        }
        _island.SetGuardGhost(ghost);

        // 2) / 3) 最大化缩回 + 沉底：
        //  ★ 沉底改成"窗口驱动"而不是"前台窗口驱动" —— 以前只要岛没被前台窗口压着就立刻恢复置顶，
        //    用户切一下焦点岛就弹回来了。现在扫描**所有**普通窗口，只要还有谁的非最大化窗口
        //    用标题栏压着岛，就一直沉在它下面，与焦点无关。
        //  ★ 唯一例外仍然是"前台窗口最大化"：那时窗口铺满整块屏幕，岛保持置顶并缩回紧凑形态。
        var hasForeground = Interop.TryGetForegroundNormalWindow(out _, out var maximized, out _);
        var compact = _maximize && hasForeground && maximized;
        _island.SetLegacyCompact(compact);

        var sink = false;
        var under = IntPtr.Zero;
        string why;
        if (compact)
            why = "前台窗口最大化 → 这一拍走「缩回紧凑」，按设计不沉底";
        else if (!_overlap)
            why = "「标题栏重叠时沉底」开关（island_guard_overlap）是关的";
        else if (!Interop.TryFindTitleBarOverlap(island, TitleBarPx, out var cover, out var findWhy))
            why = findWhy;
        else
        {
            sink = true;
            // ★ 锚点必须本身不是 TOPMOST 窗口。SetWindowPos 的 hWndInsertAfter 如果属于置顶带，
            //   系统会把目标窗口一并提升进置顶带 —— 于是"沉到那扇窗下面"实际变成了
            //   "岛又浮回所有普通窗口之上"，表现就是开关都开着、标题栏明明压着岛，岛就是不沉。
            //   遇到这种锚点直接退回沉到最底层（效果同样是不挡那扇窗的标题栏）。
            var anchorTopmost = Interop.IsTopmostWindow(cover);
            under = anchorTopmost ? IntPtr.Zero : cover;
            why = findWhy + (anchorTopmost ? " → 锚点是 TOPMOST 窗口，改沉到所有窗口最底" : "");
        }
        _island.SetSunk(sink, under);
        if (sink) _island.ReassertSunken();
        Why(sink, why);
    }

    // ————————————————————— 判定原因（只在结论变化时记一行）—————————————————————

    string _lastWhy = "";
    DateTime _lastWhyAt = DateTime.MinValue;

    /// <summary>
    /// 把"这一拍沉/为什么不沉"写进日志。判定要连过四五道闸（可见性、最大化缩回、开关、
    /// 标题栏带相交、IsZoomed/全屏/小窗过滤、锚点是否 TOPMOST），每一道被卡住的表现都一模一样：
    /// 标题栏压在岛上面、岛纹丝不动。所以这里在结论**改变**时记一条；同一结论持续期间
    /// 最多 3 秒补一条（拖动时岛的矩形一直在变，需要看到当时算出来的带在哪）。
    /// </summary>
    void Why(bool sunk, string why)
    {
        var prefix = sunk ? "沉底：" : "不沉：";
        var text = prefix + why;
        if (string.Equals(text, _lastWhy, StringComparison.Ordinal)) return;   // 结论一字不变，不刷屏

        var now = DateTime.Now;
        // 结论没翻面（还是沉 / 还是不沉）、只是细节变了（锚点句柄、岛的矩形）：3 秒补一条就够
        if (_lastWhy.Length > 0 && _lastWhy.StartsWith(prefix, StringComparison.Ordinal)
            && (now - _lastWhyAt).TotalSeconds < 3) return;

        _lastWhy = text;
        _lastWhyAt = now;
        Logger.Current?.Info("[防挡] " + text);
    }

    public void Dispose()
    {
        _timer.Stop();
        // 释放时必须复位：守卫被拆掉（退出 / 重建）时如果岛还处在沉底态，
        // 它就不会再有人把它抬回置顶 —— 表现是重启前岛一直被普通窗口压着。
        try { Reset(); } catch { /* 拆窗阶段拿不到句柄很正常 */ }
    }
}
