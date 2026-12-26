using ClassDailyLand2.App.Integrations.Audio;
using ClassDailyLand2.App.Integrations.Disaster;
using ClassDailyLand2.App.Integrations.Weather;
using ClassDailyLand2.App.DeveloperTool;
using ClassDailyLand2.App.Market;
using ClassDailyLand2.App.Plugins;
using ClassDailyLand2.App.Theme;
using ClassDailyLand2.App.Tray;
using ClassDailyLand2.App.Updates;
using ClassDailyLand2.App.Views.Dialogs;
using ClassDailyLand2.App.Win32;
using ClassDailyLand2.App.Windows;
using ClassDailyLand2.Core;
using ClassDailyLand2.Core.Diagnostics;
using ClassDailyLand2.Core.Engine;
using ClassDailyLand2.Core.Managers;
using ClassDailyLand2.Core.Models;
using ClassDailyLand2.Core.Plugins;
using ClassDailyLand2.Core.Storage;
using ClassDailyLand2.Plugin;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace ClassDailyLand2.App;

/// <summary>
/// 应用装配器：唯一同时持有 Manager 与窗口的地方。窗口只读数据、发请求，彼此不引用。
/// 1 秒 tick 驱动课表状态、主岛/副岛/主窗刷新与上课/下课边沿检测。
/// </summary>
public sealed class AppController
{
    /// <summary>
    /// 当前版本号（例如 <c>1.0.0</c> / <c>1.1.0-beta.1</c>）。
    ///
    /// ★ 唯一真源是 <c>Updates\VersionInfo.cs</c> 的常量；
    ///   这里只是把 <see cref="Updates.AppVersion"/> 暴露成静态属性，
    ///   关于页与插件宿主（<c>IPluginHost.HostVersion</c>）都从这里读。
    ///   之前这里写死 <c>"1.0.0-mvp"</c>，与程序集 <c>1.0.0.0</c> 对不上，
    ///   更新检查根本无从比较。
    /// </summary>
    public static string Version { get; } = ClassDailyLand2.App.Updates.AppVersion.Current;

    public App App { get; }
    public DataPaths Paths { get; private set; } = null!;
    public Logger Log { get; private set; } = null!;

    public SettingsManager Settings { get; private set; } = null!;
    public ScheduleManager Schedule { get; private set; } = null!;
    public HomeworkManager Homework { get; private set; } = null!;

    /// <summary>作业历史快照（settings\homeworks\yyyy-MM-dd.json）。</summary>
    public HomeworkHistoryManager HomeworkHistory { get; private set; } = null!;

    public StudentOnDuty Duty { get; private set; } = null!;
    public AgreementManager Agreement { get; private set; } = null!;

    public MainBoardWindow? Main { get; private set; }
    public DynamicIslandWindow? Island { get; private set; }
    public TrayIcon? Tray { get; private set; }

    /// <summary>防挡守卫（v4）：拖动避让 / 标题栏重叠沉底 / 最大化缩回紧凑。</summary>
    IslandGuard? _islandGuard;

    /// <summary>插件宿主。窗口只通过它的注册表取内容，不直接碰插件实例。</summary>
    public PluginManager Plugins { get; private set; } = null!;

    /// <summary>内置媒体集成（SMTC → 主岛媒体片段）。</summary>
    public AudioService Audio { get; private set; } = null!;

    /// <summary>内置灾害预警集成（地震倒计时 + 气象预警）。</summary>
    public DisasterService Disaster { get; private set; } = null!;

    /// <summary>
    /// 内置实时天气集成（IP 定位 + Open-Meteo + 天气动画）。
    /// 它的 <see cref="WeatherService.Location"/> 同时是灾害预警自动定位的坐标来源。
    /// </summary>
    public WeatherService Weather { get; private set; } = null!;

    MediaCardWindow? _mediaCard;

    /// <summary>检查更新编排（关于页与启动检查共用同一个实例）。</summary>
    public UpdateService Updates { get; private set; } = null!;

    /// <summary>插件市场（索引 / 下载校验 / 安装编排）。</summary>
    public MarketService Market { get; private set; } = null!;

    // 资源包热刷新的命名事件（更新器装完资源会 Set 一下）—— P4 接入
    // RegisteredWaitHandle? _resourcesRegistration;

    Views.SettingsWindow? _settingsWindow;

    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };

    // ————— 状态演示：在**真实灵动岛**上按倍速跑一遍 —————
    // 演示期间 Tick 的状态来源改成模拟时钟，其它（副岛、主窗、插件）照旧跟随，
    // 这样用户看到的就是岛上真实的表现，而不是对话框里另画的预览。
    DispatcherTimer? _demoTimer;
    Func<DateTime, ScheduleStatus>? _demoProvider;
    IslandInput? _demoInput;              // 最近一次真实 tick 的输入模板（演示帧复用）
    DateTime _demoStart;
    double _demoTotalSim;
    double _demoSpeed = 60;
    double _demoRealBase;                 // 暂停前累计的真实秒
    DateTime _demoResumeAt = DateTime.Now;

    /// <summary>是否正在演示。</summary>
    public bool DemoRunning => _demoProvider is not null;

    /// <summary>演示当前的模拟时刻（真实时间轴 + 倍速）。</summary>
    public DateTime DemoClock =>
        _demoStart.AddSeconds((_demoRealBase + (DateTime.Now - _demoResumeAt).TotalSeconds) * _demoSpeed);

    public double DemoTotalSim => _demoTotalSim;
    public double DemoSpeed
    {
        get => _demoSpeed;
        set
        {
            if (value <= 0 || Math.Abs(value - _demoSpeed) < 0.001) return;
            // 换速度以"当前进度"为新起点，避免时间轴跳一段
            _demoRealBase += (DateTime.Now - _demoResumeAt).TotalSeconds;
            _demoResumeAt = DateTime.Now;
            _demoSpeed = value;
        }
    }

    /// <summary>在真实灵动岛上开始演示。</summary>
    public void StartDemo(Func<DateTime, ScheduleStatus> provider, DateTime start, double totalSimSeconds, double speed)
    {
        StopDemo();
        _demoProvider = provider;
        _demoStart = start;
        _demoTotalSim = Math.Max(1, totalSimSeconds);
        _demoSpeed = speed <= 0 ? 60 : speed;
        _demoRealBase = 0;
        _demoResumeAt = DateTime.Now;

        if (_demoTimer is null)
        {
            _demoTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33),
            };
            _demoTimer.Tick += (_, _) => DemoTick();   // 只订阅一次
        }
        if (!_demoTimer.IsEnabled) _demoTimer.Start();

        Tick();          // 立刻推一帧，岛马上切到演示状态
        Log?.Info($"[演示] 开始：{start:HH:mm:ss} 起，共 {totalSimSeconds:0} 秒模拟时长，{_demoSpeed:0}×");
    }

    public void PauseDemo()
    {
        if (_demoProvider is null) return;
        _demoRealBase += (DateTime.Now - _demoResumeAt).TotalSeconds;
        _demoTimer?.Stop();
    }

    public void ResumeDemo()
    {
        if (_demoProvider is null) return;
        _demoResumeAt = DateTime.Now;
        _demoTimer?.Start();
    }

    public void StopDemo()
    {
        _demoTimer?.Stop();
        if (_demoProvider is null) return;
        _demoProvider = null;
        _demoRealBase = 0;
        Log?.Info("[演示] 结束，灵动岛恢复真实课表状态");
        Tick();          // 立刻回到真实状态
    }

    /// <summary>演示帧：只更新灵动岛（不动 Duty / 音频 / 插件，避免每 33ms 跑整套逻辑）。</summary>
    void DemoTick()
    {
        try
        {
            if (_demoProvider is null || Island is null) return;

            var clock = DemoClock;
            var status = _demoProvider(clock);
            var text = ScheduleText.WithPlugin(ScheduleText.Core(status), GetPluginIslandText());

            Island.SetText(text, animate: true);
            if (_demoInput is not null)
                // 演示期间强制可见：不因为"前台是全屏窗口"就被藏掉
                Island.Update(_demoInput with { Status = status, IslandText = text, Visible = true, HideOnFullscreen = false });
            else
                Tick();

            var played = (_demoRealBase + (DateTime.Now - _demoResumeAt).TotalSeconds) * _demoSpeed;
            if (played >= _demoTotalSim) StopDemo();
        }
        catch (Exception ex)
        {
            Log?.Warn("[演示] 帧处理失败：" + ex.Message);
            StopDemo();
        }
    }

    ScheduleStatus _last = ScheduleStatus.Empty;
    bool _firstTick = true;
    bool _alertInFlight;
    DispatcherTimer? _alertClear;

    public string DataRoot => Paths?.Root ?? "";
    public ScheduleStatus CurrentStatus { get; private set; } = ScheduleStatus.Empty;

    public AppController(App app) => App = app;

    // ————————————————————— 启动 —————————————————————

    DateTime _startedAt;

    public void Startup()
    {
        Paths = DataPaths.Create();
        Log = new Logger(Paths);
        Logger.Current = Log;   // Core 层（AtomicJson / ScheduleEngine / Managers）经它写详细日志
        Log.VersionOverride = VersionInfo.Version;
        ToastService.Init(Log);   // 启动即注册系统通知身份（HKCU，不需要管理员；每台机器各自建）
        _startedAt = DateTime.Now;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Log.Section("ClassDailyLand2 启动");
        Log.EnvironmentBanner();
        // 渲染层：锁死硬件加速路径并记一条日志（掉到软件渲染时能第一时间发现）
        Views.GpuAccel.WarmUp();
        Log.Trace($"[启动] 数据目录：{Paths.Root}（回退：{Paths.UsedFallback}）");
        if (Paths.UsedFallback) Log.Warn(Paths.FallbackNotice ?? "");

        // 上次「作业/课表/设置自检」如果没正常结束（程序被杀 / 异常退出），
        // 数据目录里会留下 *.test-backup.json —— 先恢复，再加载设置、作业与课表。
        RecoverTestBackups();

        Settings = new SettingsManager(Paths);
        Settings.Load();
        Log.Step("启动", $"设置加载完成（被修正 {Settings.RepairedKeys.Count} 项）", sw.ElapsedMilliseconds);

        // 开机自启以注册表为准：安装器按安装界面的「开机自动启动」勾选写了/删了 HKCU\...\Run，
        // 这里把设置项对齐成真实状态，设置页开关才不会和系统里的实际行为相反。
        // 不一致才写（写盘一次），一致时不碰 settings.json。
        var startupInRegistry = StartupManager.IsEnabled();
        if (Settings.Bool("start_with_windows") != startupInRegistry)
        {
            Settings.Set("start_with_windows", startupInRegistry, broadcast: false);
            Log.Step("启动", $"开机自启设置按注册表实际情况对齐为 {(startupInRegistry ? "开" : "关")}");
        }

        // 内存日志上限（500~3000）跟着设置走，用户在日志页改完立刻生效
        Log.Capacity = Settings.Int("log_max_lines");
        Log.Step("启动", $"日志上限 {Log.Capacity} 行");

        // 异常退出检测：正常关闭会删掉运行标记；标记还在 = 上一次没走正常流程就结束了
        CheckAbnormalExit();

        // 正常关机 / 重启 / 注销：系统会先发 WM_QUERYENDSESSION（WPF 转成 SessionEnding），
        // 趁这一刻停表收尾 + 清运行标记 —— 继续每秒跑 Tick（重画岛 / 插件 RaiseTick / Toast）
        // 会在窗口被拆的过程中抛异常，报错窗弹在关机界面上（用户看到的"关机会报错"）。
        if (Application.Current is { } app)
            app.SessionEnding += (_, _) => OnSessionEnding();
        sw.Restart();

        Schedule = new ScheduleManager(Paths);
        Schedule.Load();
        Log.Step("启动", "课表加载完成", sw.ElapsedMilliseconds);
        Homework = new HomeworkManager(Paths);
        // 每次作业落盘（Changed 在 Save 里触发）都写一份当日快照；保留天数从 settings.json 读。
        // 订阅放在 Load 之前：首次运行 homework.json 由 Load 里的 Save 生成时也能留下快照。
        HomeworkHistory = new HomeworkHistoryManager(Paths, () => Settings.Int("homework_history_days"));
        Homework.Changed += (_, _) => QueueHomeworkSnapshot();
        sw.Restart();
        Homework.Load();
        Log.Step("启动", $"作业加载完成（{Homework.Items.Count} 项）", sw.ElapsedMilliseconds);

        // 课表与作业都加载完：把"选了某一节课"的提交时间对齐到当前课表。
        // 覆盖两种情况：关闭期间课表被改过；上次测试课表/测试作业没走完恢复流程。
        SyncHomeworkDueToSchedule();
        HomeworkHistory.CleanOldSnapshots(Settings.Int("homework_history_days"));
        if (HomeworkHistory.LastError is { } historyError) Log.Warn(historyError);
        Duty = new StudentOnDuty(Paths);
        Duty.Load();
        Agreement = new AgreementManager(Paths);
        Agreement.Load();

        foreach (var key in Settings.RepairedKeys)
            Log.Warn($"设置项 {key} 类型不符，已回退默认值");

        // 提前提醒 / 时间偏移：settings.json 为准（设置中心改的是它），同步进 schedule.json
        SyncRemindersIntoSchedule();
        ThemeService.Apply(Settings.Str("theme"));
        ThemeService.ApplyColorTheme(Settings.Str("color_theme"));

        // 提示框入场动画的时长跟着设置走（关掉动画就直接落位）
        Views.UiMotion.DurationProvider = () =>
            Settings.Bool("fade_animation") ? Math.Clamp(Settings.Int("animation_duration_ms"), 0, 2000) : 0;

        // 插件宿主：先建出来（注册表要能被窗口取数），窗口与托盘都接好后再真正加载，
        // 这样插件的 Initialize 里调 ShowMainWindow / OpenSettings 时窗口已经存在。
        Plugins = new PluginManager(this, Paths, Log);
        Market = new MarketService(Plugins, Paths, Log, Settings);
        Updates = new UpdateService(Settings, Paths, msg => Log.Info(msg));
        Updates.StatusChanged += status =>
            App.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (Tray is not null) Tray.PendingUpdateVersion = status.App?.Version.ToString();
            }));

        // 内置集成：媒体（SMTC）与灾害预警。都只依赖 Paths/Settings/Dispatcher，
        // 所以放在窗口之前建好，窗口一出来就能拿到内容。
        Audio = new AudioService(Paths, Log);
        Audio.ApplySettings(Settings);

        // 实时天气：定位是异步的（IP 三个源 +缓存），所以灾害预警拿的是个**惰性 Func**，
        // 不受创建顺序影响；定位结果回来时由下面的事件驱动灾害重新取坐标。
        Weather = new WeatherService(App.Dispatcher, Settings, Log, Paths.Root);
        Weather.ApplySettings();
        Weather.LocationChanged += () =>
        {
            if (App.Dispatcher.CheckAccess()) Disaster?.ApplySettings();
            else App.Dispatcher.BeginInvoke(new Action(() => Disaster?.ApplySettings()));
        };

        Disaster = new DisasterService(
            App.Dispatcher, Settings, Log,
            Path.Combine(Paths.Root, "disaster-cache.json"),
            isInClass: () => CurrentStatus.IsOngoing,
            // 灾害类通知走 urgent：能穿透「专注助手 / 免打扰」
            notify: (title, message) => Tray?.Balloon(title, message, 6, urgent: true),
            autoLocation: () => Weather?.Location);
        Disaster.ApplySettings();

        Main = new MainBoardWindow();
        Island = new DynamicIslandWindow();
        Panels = new IslandPanelHost(this);

        Main.BindManagers(Homework, Duty);
        Main.ApplySettings(Settings);
        Island.ApplySettings(Settings);
        _islandGuard = new IslandGuard(Island, Settings);

        WireEvents();
        WireWindows();
        WirePlugins();

        if (Settings.Bool("show_island"))
        {
            Island.Show();
            Island.StartWakeup(Settings.Bool("island_wake_animation"));
        }
        Main.SetVisible(Settings.Bool("show_main_window"));

        Tray = new TrayIcon(Log);
        WireTray();
        SyncTrayChecks();

        // 数据文件点名：哪个文件在、哪个缺，一眼就能看到（排查"功能不对劲"从这里开始）
        LogDataFiles();

        // 托盘建好之后才加载插件：插件可能一上来就 Toast（需要托盘图标）
        Plugins.LoadAll();

        _tick.Tick += (_, _) => Tick();
        _tick.Start();

        // 上次更新的结果：有就弹一次气泡（consumed=true 后不再弹）
        var lastMessage = LastUpdate.Consume(out var lastResult);
        if (lastMessage is not null)
            Tray?.Balloon("班级日常", lastMessage, 4);
        Tick();       // 立刻刷一次，不等 1 秒

        // 启动提示：关掉窗口后程序还在跑，不说一句用户会以为已经退出了
        Tray?.Balloon("Class Daily Land 2", "已进入后台运行，可在托盘图标查看", 3);

        if (Paths.UsedFallback) Tray?.Balloon("数据目录已回退", Paths.FallbackNotice ?? "");

        // 启动自动检查更新：受「设置 → 通用 → 启动时检查更新」控制（该项默认开）。
        // 关掉时启动阶段完全不连网，也不弹窗；手动「检查更新」照常可用。
        if (Settings.Bool("check_update_on_startup")) StartAutoUpdateCheck();
    }

    void SyncRemindersIntoSchedule()
    {
        Schedule.SetAdvance(Settings.Int("schedule_advance_minutes"));
        Schedule.SetOffset(Settings.Int("schedule_time_offset_seconds"));
    }

    void WireEvents()
    {
        var dispatcher = App.Dispatcher;
        // 实时预览：滑块防抖后的改动必须马上落到窗口。已在 UI 线程就同步调用，
        // 否则用 Send 优先级派发，避免排在设置窗的布局/渲染之后（表现为「要等数据刷新才生效」）。
        Settings.SettingsChanged += (_, e) =>
        {
            if (dispatcher.CheckAccess()) OnSettingsChanged(e);
            else dispatcher.BeginInvoke(new Action(() => OnSettingsChanged(e)), DispatcherPriority.Send);
        };
        Schedule.Changed += (_, _) =>
        {
            // 课表时间改了：按节次设置的作业提交时间要跟着改。
            // 在 UI 线程时同步跑，保证后面的编辑器刷新下拉框时拿到的已经是新时间。
            void Apply()
            {
                SyncHomeworkDueToSchedule();
                Tick();
            }

            if (dispatcher.CheckAccess()) Apply();
            else dispatcher.BeginInvoke(new Action(Apply));
        };
        // 值日生的界面刷新由 MainBoardWindow.BindManagers 自己订阅（Duty.Changed → RefreshDuty）。
        // 这里原来还挂了一句 Main?.RefreshAll()，两边同时订阅 = 一次变更刷两遍。
    }

    // ————————————————————— 作业历史快照（后台写） —————————————————————

    readonly object _snapshotGate = new();
    List<HomeworkItem>? _snapshotPending;
    bool _snapshotRunning;

    /// <summary>
    /// 作业一变就排一次当日快照。
    ///
    /// <para>★ 拷贝必须在 UI 线程做（<c>Homework.Items</c> 会被后续编辑就地改，后台枚举会撞
    /// "集合已修改"），写盘则放到后台：这是每次增删改都会触发的 IO，数据目录在 OneDrive 上时
    /// 单次可达几十毫秒，留在 UI 线程就是明摆着的掉帧。</para>
    /// <para>同一时刻只跑一个搬运工：多次改动合并成"最后一份"，既保序又不会堆积任务。</para>
    /// </summary>
    void QueueHomeworkSnapshot()
    {
        lock (_snapshotGate)
        {
            _snapshotPending = Homework.Items.ToList();
            if (_snapshotRunning) return;      // 已有一轮在跑，它会顺手把这次也写掉
            _snapshotRunning = true;
        }
        _ = Task.Run(DrainHomeworkSnapshots);
    }

    void DrainHomeworkSnapshots()
    {
        while (true)
        {
            List<HomeworkItem>? batch;
            lock (_snapshotGate)
            {
                batch = _snapshotPending;
                _snapshotPending = null;
                if (batch is null)
                {
                    _snapshotRunning = false;
                    return;
                }
            }

            try
            {
                HomeworkHistory.SaveSnapshot(batch);
                if (HomeworkHistory.LastError is { } error) Log?.Warn(error);
            }
            catch (Exception ex)
            {
                // 历史归档是附属数据：失败只记日志，绝不影响作业本身
                Log?.Warn("作业历史快照失败：" + ex.Message);
            }
        }
    }

    /// <summary>
    /// 课表保存后，把「选了某一节课」的作业提交时间按当前课表重算一遍。
    /// 只动 due_kind=period 且记录了节次下标的条目；自定义 / 补交 / 不交不受影响。
    /// </summary>
    void SyncHomeworkDueToSchedule()
    {
        if (Homework is null) return;

        var now = DateTime.Now;
        var changed = false;
        foreach (var item in Homework.Items)
        {
            if (HomeworkDue.RefreshPeriodDue(item, Schedule.Engine, now))
                changed = true;
        }

        if (!changed) return;
        Log?.Info("[作业] 课表时间变了，已同步按节次设置的提交时间");
        Homework.Save();
    }

    void WireWindows()
    {
        if (Island is null || Main is null) return;

        Island.Clicked += OnIslandClicked;
        Island.PullDownRequested += OnIslandPullDown;
        Island.MediaPlayPauseRequested += () => Audio.TogglePlayPause();
        Island.MediaPreviousRequested += () => Audio.SkipPrevious();
        Island.MediaNextRequested += () => Audio.SkipNext();
        Island.MediaExpandRequested += ToggleMediaCard;

        // 媒体状态一变（暂停/切歌/封面晚到）立刻推一次界面，不必干等下一秒 tick
        Audio.Changed += OnAudioChanged;

        Main.PrevDutyRequested += () => { Duty.Prev(); Tick(); };
        Main.NextDutyRequested += () => { Duty.Next(); Tick(); };
        Main.AttendanceRequested += OpenAttendanceEditor;
        Main.EditHomeworkRequested += OpenHomeworkEditor;
        Main.TempAdjustRequested += OpenTempAdjust;
        Main.HolidayRequested += OpenHolidayEditor;
        Main.TimetableRequested += () => ShowSettings("timetable");
        Main.WeekendRequested += OpenWeekendEditor;
        Main.RollCallRequested += OpenRollCall;
        Main.SettingsRequested += ShowSettings;
        Main.ExitRequested += Exit;
    }

    /// <summary>运行标记：存在 = 本次运行还没正常结束。</summary>
    string RunningMarkerPath => Path.Combine(Paths.Root, ".running.json");

    /// <summary>
    /// 异常退出检测：正常关闭（<see cref="Shutdown"/>）会删掉标记；启动时标记还在，
    /// 说明上次是崩溃 / 断电 / 被强制结束 —— 按 <see cref="ErrorCodes.UnexpectedExit"/> 补报一次。
    /// </summary>
    void CheckAbnormalExit()
    {
        try
        {
            if (!File.Exists(RunningMarkerPath))
            {
                WriteRunningMarker();
                return;
            }

            var previous = File.ReadAllText(RunningMarkerPath);

            // 系统刚启动（5 分钟内）说明上次十有八九是正常关机 / 重启 / 断电：
            // 关机时进程是被系统直接结束的，走不到正常关闭那条路，标记自然会留下。
            // 这种场景不该打扰用户，只留一条日志。
            if (Environment.TickCount64 < 5 * 60 * 1000)
            {
                Log.Info("[异常退出] 开机不足 5 分钟，上次按正常关机处理，不上报");
                WriteRunningMarker();
                return;
            }

            // 被更新程序强杀属于"预期内"的结束：新更新器替换成功后会清标记，
            // 但旧版更新器不会（或清失败），这里再兜一层——若更新结果是成功、
            // 且完成时间不早于本次运行标记，就按正常结束处理，不弹异常退出上报。
            if (WasClosedByUpdater(previous))
            {
                Log.Info("[异常退出] 上次是被更新程序关闭的（更新已完成），按正常结束处理");
                WriteRunningMarker();
                return;
            }

            Log.Warn($"[异常退出] 上一次运行未正常结束：{previous}");

            // 写入新标记要先于上报：如果这次又崩，下次还能接着报
            WriteRunningMarker();

            // 不再弹「异常退出」报错窗（用户要求）：写日志 + 一条约 5 秒的系统通知即可。
            // 启动阶段托盘还没建好，所以直接走 ToastService（静态、随时可发）。
            NotifyQuietly("班级日常", "上次运行没有正常关闭（崩溃、断电或被强制结束），已记录日志。本次不影响使用。");
        }
        catch (Exception ex)
        {
            Log?.Warn("[异常退出] 检测失败：" + ex.Message);
            try { WriteRunningMarker(); } catch { }
        }
    }

    /// <summary>一条约 5 秒的 Windows 通知；托盘未就绪时直接走系统 Toast。绝不抛异常。</summary>
    void NotifyQuietly(string title, string text, int seconds = 5)
    {
        try
        {
            if (Tray is { } tray) tray.Balloon(title, text, seconds);
            else ClassDailyLand2.App.Tray.ToastService.Show(title, text);
        }
        catch { /* 通知发不出去不能影响主流程 */ }
    }

    /// <summary>
    /// 测试按钮会在数据目录留两份 <c>*.test-backup.json</c>；正常结束会删掉。
    /// 启动时如果还看到它们，说明上次测试没走完恢复流程 —— 先还原再加载。
    /// </summary>
    void RecoverTestBackups()
    {
        RestoreOne("settings.test-backup.json", Paths.Settings, "设置");
        RestoreOne("schedule.test-backup.json", Paths.Schedule, "课表");
        RestoreOne("schedule.timetable-backup.json", Paths.Schedule, "课表（测试）");
        RestoreOne("homework.test-backup.json", Paths.Homework, "作业");

        void RestoreOne(string name, string target, string label)
        {
            var backup = Path.Combine(Paths.Root, name);
            if (!File.Exists(backup)) return;

            try
            {
                File.Copy(backup, target, overwrite: true);
                Log.Warn($"[测试] 上次自检未正常结束，已用备份恢复{label}");
            }
            catch (Exception ex)
            {
                Log.Warn($"[测试] 恢复{label}备份失败：" + ex.Message);
                return;   // 失败就保留文件，下次再试
            }

            try { File.Delete(backup); } catch { }
        }
    }

    /// <summary>
    /// 上次结束是不是"更新程序干的"：更新结果成功，且完成时间不早于本次运行标记。
    /// 是的话不该按异常退出上报（否则每次更新完都白弹一次崩溃窗）。
    /// </summary>
    bool WasClosedByUpdater(string markerJson)
    {
        try
        {
            var result = LastUpdate.Read();
            if (result is null || !result.Ok) return false;

            DateTime started;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(markerJson);
                if (!doc.RootElement.TryGetProperty("started_at", out var startedElement)) return false;
                if (!DateTime.TryParse(startedElement.GetString(), out started)) return false;
            }
            catch
            {
                return false;
            }

            if (!DateTime.TryParse(result.FinishedAt, out var finished)) return false;

            // 允许 5 秒时钟误差
            return finished >= started.AddSeconds(-5);
        }
        catch
        {
            return false;
        }
    }

    void WriteRunningMarker()
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            started_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            version = Logger.AppVersion,
        });
        File.WriteAllText(RunningMarkerPath, payload);
        Log.Trace($"[异常退出] 已写入运行标记 {RunningMarkerPath}");
    }

    void ClearRunningMarker()
    {
        try
        {
            if (File.Exists(RunningMarkerPath)) File.Delete(RunningMarkerPath);
            Log.Trace("[异常退出] 运行标记已清除（本次正常关闭）");
        }
        catch (Exception ex)
        {
            Log?.Warn("[异常退出] 清除运行标记失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 开发者选项入口：**结束主窗口**。界面上、日志里都不出现"测试/模拟"字样 ——
    /// 这是一次真实的异常退出，验证的正是两层兜底：
    ///   1. 报信进程立即弹出「关键进程异常退出」（主窗口进程就是被结束的那个关键进程）；
    ///   2. 下次启动还会按 ESY4003「上次异常退出」补报一次。
    /// </summary>
    public void DevTestTerminateMain()
    {
        Log.Warn("[看门狗] 主窗口进程被强制结束：程序未走正常关闭流程，运行标记保留，下次启动会补报 ESY4003");

        // 先发一条 Windows 通知（约 5 秒），不再拉起报错窗进程；
        // 然后结束自己（Exit 不走 WPF 正常关闭 → 标记保留）
        NotifyQuietly("班级日常", "主窗口进程被强制结束，程序没有走正常关闭流程。", 5);
        Task.Delay(1500).ContinueWith(_ => Environment.Exit(1));
    }

    /// <summary>
    /// 把程序期望的数据文件逐个点名：存在就记路径、大小与最后修改时间，缺失就明说
    /// 「缺失 → 将使用默认值」。用户说"某个功能不对劲"时，看这几行就知道是不是文件没了。
    /// </summary>
    void LogDataFiles()
    {
        var items = new (string Name, string Path)[]
        {
            ("设置", Paths.Settings),
            ("课表", Paths.Schedule),
            ("作业", Paths.Homework),
            ("作业历史", Paths.HomeworkHistory),
            ("日志", Paths.Log),
            ("姓名", Paths.Name),
            ("配置", Paths.Config),
            ("协议同意", Paths.Agreement),
            ("插件目录", Paths.PluginsRoot),
        };

        Log.Info($"[数据文件] 根目录：{Paths.Root}");
        foreach (var (name, path) in items)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    var count = Directory.GetDirectories(path).Length;
                    Log.Info($"[数据文件] {name}：{path}（目录，{count} 个子目录）");
                }
                else if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    Log.Info($"[数据文件] {name}：{path}（{info.Length} 字节，最后修改 {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}）");
                }
                else
                {
                    Log.Info($"[数据文件] {name}：缺失 → {path}（将使用默认值）");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[数据文件] {name}：检查失败 → {path}（{ex.GetType().Name}: {ex.Message}）");
            }
        }
    }

    void WireTray()
    {
        if (Tray is null) return;
        Tray.MainToggled += on => Settings.Set("show_main_window", on);
        Tray.IslandToggled += on => Settings.Set("show_island", on);
        Tray.SettingsRequested += ShowSettings;
        Tray.CheckUpdateRequested += () =>
        {
            // 托盘点"检查更新"没有地方显示结果，所以直接把关于页打开，
            // 让状态条（已是最新 / 发现新版本 / 失败）落在用户看得见的地方。
            ShowSettings();
            _settingsWindow?.NavigateTo(AppSettings.PageAbout);
            CheckForUpdate();
        };
        Tray.ExitRequested += Exit;

        // 插件菜单项：每次都现取，插件禁用后菜单立刻少一项
        Tray.PluginActions = () => Plugins?.Registry.TrayActions() ?? Array.Empty<TrayActionSpec>();

        // 插件装好/卸掉各弹一条 Windows 通知 —— 市场页、拖包安装、文件夹安装、插件自更新都走同一个事件
        Plugins.Installed += (_, name, version) =>
            Tray?.Balloon("插件已安装", string.IsNullOrWhiteSpace(version) ? name : $"{name} {version}");
        Plugins.Uninstalled += (_, name) => Tray?.Balloon("插件已卸载", name);

        // 报错窗的恢复操作：主进程模式交给控制器（完整收尾）；报信进程模式自己干
        Views.Dialogs.ErrorReportWindow.RestartHook = () => { Restart(); return true; };
        Views.Dialogs.ErrorReportWindow.ReinstallHook = () => { Watch(ReinstallLatestAsync(), "重新安装"); return true; };

        // 出错时除了弹窗，也在右下角冒一条 Windows 通知：窗口可能被挡住或在别的虚拟桌面
        Views.Dialogs.ErrorReportWindow.Reported += (kind, module) =>
            Tray?.Balloon($"Class Daily Land 2 · {kind}", $"出错模块：{module}。最近 200 行日志已保存，可导出", 5);
    }

    /// <summary>
    /// 把插件注册表接到各个显示位。
    /// 窗口侧只拿到 <c>Func</c>，不引用 PluginManager ——
    /// 这样窗口在没有插件的情况下也能独立跑（冒烟测试直接 new 一个就行）。
    /// </summary>
    void WirePlugins()
    {
        PluginIslandTextProvider = () => Plugins.Registry.IslandText();
        PluginExtraWidthProvider = () => Plugins.Registry.IslandExtraWidth();

        Main!.BoardSectionsProvider = () => Plugins.Registry.BoardSections();
        // 天气放到**标题行**（「班级日常」后面，带天气动画），不再占作业区的区块
        Main.WeatherProvider = () =>
        {
            if (!WeatherOnBoard) return null;
            var w = Weather!;
            var s = w.Snapshot;
            var alert = Disaster?.WeatherWarningText;
            var alertLevel = Disaster?.WeatherWarningLevel;

            // 选了灵动岛、只因气象预警才出现在作业窗口：岛上天气还在原地显示，
            // 这里就别重复一遍温度了，只挂预警标签（地震红条接管时天气确实被挤走，照常显示温度）。
            // 没拿到天气实况但有预警时也只剩预警可显示。
            var alertOnly = s is null ||
                            (w.ShowOn == "island" && alert is not null && Disaster?.Emergency is null);
            if (alertOnly && alert is null) return null;
            if (!alertOnly && s is null) return null;

            return new WeatherChip(
                alertOnly ? "" : $"{s!.TempText} {s.Text}",
                s?.Code.ToString() ?? "3",
                s?.IsDay ?? true,
                w.Animations,
                s is null ? "" : string.Join("\n", s.Lines),
                alert, alertLevel, alertOnly);
        };
        // 徽标是单值位：只留给插件（天气已经有自己的胶囊了，再挂一个就重复）
        Main.BoardBadgeProvider = () => Plugins.Registry.BoardBadgeValue();
        Main.BoardActionsProvider = () => Plugins.Registry.BoardActions();

        Panels.PluginPanelsProvider = () =>
        {
            var list = Plugins.Registry.Panels().ToList();
            if (Disaster?.Panel is { } d)
                list.Add(new PanelRender(new PanelSpec(d.Title, 250, () => d.Lines), d.Lines));
            return list;
        };

        // 装/卸/启停插件后立刻把界面拉一遍，不用等下一秒 tick（也不用重启）
        Plugins.Changed += () =>
        {
            if (App.Dispatcher.CheckAccess()) RefreshPluginSurfaces();
            else App.Dispatcher.BeginInvoke(RefreshPluginSurfaces);
        };
    }

    void RefreshPluginSurfaces()
    {
        Main?.RefreshPluginContent();
        Tick();
    }

    void SyncTrayChecks() => Tray?.SetChecks(
        Settings.Bool("show_main_window"),
        Settings.Bool("show_island"));

    // ————————————————————— 每秒 tick —————————————————————

    void Tick()
    {
        if (Island is null || Main is null) return;

        // 分段计时（见 [tick] 慢帧日志）：灵动岛动画每秒都在合成，tick 里任何一段
        // 拖了几十毫秒就是一次可见掉帧 —— 光看 [帧] 记录定位不到是谁，这里拆开记。
        var swTick = System.Diagnostics.Stopwatch.StartNew();
        long tCompute = 0, tInteg = 0, tIsland = 0, tMain = 0, tPlugins = 0;

        var showIsland = Settings.Bool("show_island");
        if (showIsland && !Island.IsVisible) Island.Show();
        if (!showIsland) Island.Hide();

        Duty.RollOverIfNeeded(DateTime.Today);

        var now = DateTime.Now;
        // 演示期间状态来自模拟时钟；平时就是真实课表
        var status = _demoProvider is not null ? _demoProvider(DemoClock) : Schedule.Compute(now);
        CurrentStatus = status;
        tCompute = swTick.ElapsedMilliseconds;

        // 内置集成每秒跑一次：媒体决定片段，天气负责定位/实况，灾害预警决定是否红条接管
        Audio.Tick(status.IsOngoing);
        Weather?.Tick();     // 可能同步完成定位 → 立刻触发 LocationChanged → Disaster.ApplySettings
        Weather?.Flush();    // 定位/实况变了就落一次盘（没变是空操作）
        Disaster.Tick();
        tInteg = swTick.ElapsedMilliseconds;

        var emergency = Disaster.Emergency;
        var media = Audio.Display;

        // 灾害预警时文案由它接管，且不做逐字切换动画（每秒都在变）
        var text = emergency?.Text
                   ?? ScheduleText.WithPlugin(ScheduleText.Core(status), GetPluginIslandText());
        Island.SetText(text, animate: emergency is null);
        var islandInput = new IslandInput(
            status,
            text,
            ExtraWidth: GetPluginExtraWidth(),
            CountdownSec: Settings.Int("island_countdown_sec"),
            HideOnFullscreen: Settings.Bool("island_hide_on_fullscreen"),
            IsFullscreen: Interop.IsForegroundFullscreen(),
            IsOfficeForeground: Interop.IsOfficeForeground(),
            Visible: showIsland,
            Badge: GetPluginIslandBadge(),
            Media: media,
            Emergency: emergency,
            Widgets: BuildIslandWidgets(),
            WidgetFontSize: Settings.Int("island_widget_font"),
            CoreFontSize: Settings.Int("island_core_font"));

        _demoInput = islandInput;      // 演示帧复用这份模板，只换状态与文案
        Island.Update(islandInput);
        tIsland = swTick.ElapsedMilliseconds;

        // 主窗的插件区块/徽标可能是动态的（倒计时、天气…），每秒给一次机会；
        // RefreshPluginContent 内部比内容签名，没变就直接返回。
        Main.RefreshPluginContent();
        tMain = swTick.ElapsedMilliseconds;

        // 作业提交时间不再置顶/沉底，到点也不弹通知（手动输入框只做截止标注），看门狗已撤

        // 每秒把快照推给插件（插件在自己的回调里读，不再各自去摸 Manager）
        Plugins.RaiseTick(BuildSnapshot(status, text));
        tPlugins = swTick.ElapsedMilliseconds;

        DetectEdges(status);
        _last = status;
        _firstTick = false;

        // 阈值 40ms：60Hz 下一帧才 16.7ms，一次慢 tick 至少吃掉两帧，用户看得见
        if (swTick.ElapsedMilliseconds >= 40)
            // INFO 而非 WARN：WARN 会就地同步冲刷整个日志队列（数据目录在同步盘上时更慢），
            // 而这行是在卡顿刚发生的 UI 线程里打的 —— 诊断本身不该再补一刀。
            Log?.Info($"[tick] 慢帧 {swTick.ElapsedMilliseconds}ms：" +
                      $"课表 {tCompute}，集成 {tInteg - tCompute}，岛 {tIsland - tInteg}，" +
                      $"主窗 {tMain - tIsland}，插件 {tPlugins - tMain}（收尾 {swTick.ElapsedMilliseconds - tPlugins}）");
    }

    /// <summary>上课瞬间弹「上课了！」（绿字），下课瞬间弹「下课了！」（白字）。</summary>
    void DetectEdges(ScheduleStatus now)
    {
        if (_firstTick || _alertInFlight) return;
        var started = !_last.IsOngoing && now.IsOngoing;
        var ended = _last.IsOngoing && (!now.IsOngoing || now.Index != _last.Index);
        if (started) FireAlert(ScheduleText.AlertText(true), isStart: true);
        else if (ended) FireAlert(ScheduleText.AlertText(false), isStart: false);
    }

    void FireAlert(string text, bool isStart)
    {
        _alertInFlight = true;
        Log?.Info($"[课表边沿] {(isStart ? "上课" : "下课")}瞬间：{text}");
        Island?.ShowAlert(text, isStart);
        var hold = Math.Clamp(Settings.Int("island_alert_hold_ms"), 200, 10000);
        _alertClear?.Stop();
        _alertClear = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(hold + 80) };
        _alertClear.Tick += (_, _) =>
        {
            _alertClear!.Stop();
            _alertInFlight = false;
            Island?.ClearAlert();
        };
        _alertClear.Start();
    }

    void OnSettingsChanged(SettingsChangedEventArgs e)
    {
        Log?.Trace($"[设置分发] 生效键：{string.Join(", ", e.Keys)}");

        // 深浅色与配色主题经常一起变（恢复默认 / 切整套配色）：ThemeService.Apply 内部
        // 本来就会按当前配色重算强调色，所以先把配色"只记不算"，再让 Apply 一次算完 ——
        // 否则整窗口会先按旧配色刷一遍、再按新配色刷一遍。
        var themeChanged = e.Keys.Contains("theme");
        var colorChanged = e.Keys.Contains("color_theme");
        if (themeChanged && colorChanged)
        {
            ThemeService.SetColorThemeWithoutRefresh(Settings.Str("color_theme"));
            ThemeService.Apply(Settings.Str("theme"));
        }

        foreach (var key in e.Keys)
        {
            // 上面合并处理过了，别再来第二遍
            if (colorChanged && themeChanged && key is "theme" or "color_theme") continue;

            switch (key)
            {
                case "theme":
                    ThemeService.Apply(Settings.Str("theme"));
                    break;
                case "color_theme":
                    ThemeService.ApplyColorTheme(Settings.Str("color_theme"));
                    break;
                case "schedule_advance_minutes":
                case "schedule_time_offset_seconds":
                    SyncRemindersIntoSchedule();
                    break;
                case "start_with_windows":
                    // 设置一改就立刻落到注册表：用户不用重启程序，也不用再点一次"应用"
                    if (!StartupManager.SetStartup(Settings.Bool("start_with_windows")))
                        Log?.Warn("开机自启写入注册表失败（可能被组策略拦住）");
                    break;
                case "homework_history_days":
                    // 天数改小后立刻按新值清理，不用等到下一次保存
                    HomeworkHistory?.CleanOldSnapshots(Settings.Int("homework_history_days"));
                    break;
                case "log_max_lines":
                    // 调小时立刻裁掉多余的旧行，日志页马上就能看出变化
                    if (Log is not null) Log.Capacity = Settings.Int("log_max_lines");
                    break;
            }
        }

        Main?.ApplySettings(Settings);
        Island?.ApplySettings(Settings);
        _islandGuard?.ApplySettings();
        // 新设置中心的 VM 自己订阅了 SettingsChanged，外部改动按属性名精确回刷，这里不用再做整页重建
        SyncTrayChecks();

        // 插件也要知道设置变了（比如它跟着 theme 换配色）
        try { Plugins?.RaiseSettingsChanged(e.Keys); }
        catch (Exception ex) { Log?.Warn("通知插件设置变更失败: " + ex.Message); }

        if (e.Keys.Any(k => k.StartsWith("audio_", StringComparison.Ordinal)))
            Audio?.ApplySettings(Settings);
        if (e.Keys.Any(k => k.StartsWith("disaster_", StringComparison.Ordinal)))
            Disaster?.ApplySettings();
        // 天气与定位：weather_* 是自己的键；auto_locate 与手选省市是**回退位置的输入**，
        // 改了它们天气的回退坐标也得跟着重算（否则 IP 挂掉时会退回一个过期的省）
        if (e.Keys.Any(k => k.StartsWith("weather_", StringComparison.Ordinal) ||
                            k == "auto_locate" ||
                            k is "disaster_province" or "disaster_city" or "disaster_district"))
            Weather?.ApplySettings();
        // auto_locate / 省市区同时决定灾害预警用哪套坐标
        if (e.Keys.Any(k => k == "auto_locate" ||
                            k is "disaster_province" or "disaster_city" or "disaster_district"))
            Disaster?.ApplySettings();

        if (e.Keys.Contains("show_main_window"))
            Main?.SetVisible(Settings.Bool("show_main_window"));
        if (e.Keys.Contains("show_island"))
        {
            if (Settings.Bool("show_island")) { Island?.Show(); Island?.StartWakeup(false); }
            else Island?.Hide();
        }

        Tick();
    }

    // ————————————————————— 插件显示位（阶段 3 接 PluginManager） —————————————————————

    /// <summary>阶段 3 由 PluginManager 注入；宿主在 UI 线程调用，实现必须够快（禁 IO/网络/大计算）。</summary>
    public Func<string?>? PluginIslandTextProvider { get; set; }
    public Func<int>? PluginExtraWidthProvider { get; set; }

    string? GetPluginIslandText()
    {
        try { return PluginIslandTextProvider?.Invoke(); }
        catch (Exception ex) { Log?.Warn("插件 island_text 异常: " + ex.Message); return null; }
    }

    int GetPluginExtraWidth()
    {
        try { return Math.Max(0, PluginExtraWidthProvider?.Invoke() ?? 0); }
        catch (Exception ex) { Log?.Warn("插件 island_extra 异常: " + ex.Message); return 0; }
    }

    /// <summary>主岛右侧徽标（插件竞争位，没有插件时为空）。</summary>
    IslandBadge? GetPluginIslandBadge()
    {
        try { return Plugins?.Registry.IslandBadgeValue(); }
        catch (Exception ex) { Log?.Warn("插件 island_badge 异常: " + ex.Message); return null; }
    }

    /// <summary>每秒推给插件的只读快照。</summary>
    HostSnapshot BuildSnapshot(ScheduleStatus s, string text) => new(
        Status: s.Status,
        StatusText: text,
        Course: s.Course,
        Index: s.Index,
        Start: s.Start,
        End: s.End,
        RemainMinutes: s.RemainMin,
        UntilMinutes: s.UntilMin,
        HolidayName: s.Name,
        Now: DateTime.Now.AddSeconds(Schedule.OffsetSeconds));

    /// <summary>
    /// 天气该不该出现在**作业窗口**的标题行。
    /// 平时只有「显示位置 = 作业窗口」才出现；以下情况也会挤上来：
    /// ① 灾害接管灵动岛（地震红条）时天气小部件让位，天气挤到作业窗口；
    /// ② 有气象预警时（v4 取消副岛后预警没别处显示）把预警挂到作业窗口的天气胶囊旁；
    /// ③ 天气本身没开 / 没实况，但气象预警仍在 —— 预警总得有地方显示。
    /// 「显示位置 = 不显示」时尊重用户选择，不出现。
    /// </summary>
    bool WeatherOnBoard
    {
        get
        {
            if (Weather is not { } w || !w.Enabled) return false;
            if (w.ShowOn == "off") return false;
            if (w.Snapshot is not null && w.ShowOn == "main") return true;
            if (Disaster?.Emergency is not null) return true;
            return Disaster?.WeatherWarningText is not null;
        }
    }

    /// <summary>
    /// 组装岛小部件区（v4）：天气（独立开关，恒排最前）+ 用户添加的小部件
    /// （时钟 / 日期 / 自定义文本 / 插件注册的小部件）。每秒在 UI 线程调用，保持无 IO。
    /// Key 里带上内容签名：内容没变岛窗口就不重建视觉树（天气动画不会每秒重启）。
    /// </summary>
    IReadOnlyList<IslandWidgetRender> BuildIslandWidgets()
    {
        var list = new List<IslandWidgetRender>();

        if (Settings.Bool("island_show_weather") &&
            Weather is { Enabled: true, ShowOn: "island", Snapshot: { } snap })
        {
            var text = $"{snap.TempText} {snap.Text}";
            // Key 只带"会影响视觉树结构"的字段（图形种类/昼夜）；温度文字变了就地换字
            list.Add(new IslandWidgetRender($"weather:{snap.Art}:{(snap.IsDay ? "d" : "n")}", text, IsWeather: true, Weather: snap));
        }

        var now = DateTime.Now.AddSeconds(Schedule.OffsetSeconds);
        foreach (var w in IslandWidgetStore.Parse(Settings.Str("island_widgets")))
        {
            switch (w.Type)
            {
                case IslandWidget.DateTimeKind:
                    var (dtMode, dtPrecision) = DateTimeWidget.ParseRef(w.Ref);
                    // Key 带 Ref：改「显示内容 / 精度」会重建这一格；到分时每分钟、到秒时每秒只就地换字
                    list.Add(new IslandWidgetRender(w.Id + ":" + w.Ref,
                        DateTimeWidget.Text(dtMode, dtPrecision, now)));
                    break;
                case IslandWidget.Countdown:
                    var (cKind, cTarget) = Countdown.Parse(w.Ref, now);
                    var cLabel = Countdown.Label(cKind, w.Text);
                    // Key 带 Ref：改类别/改时间会重建这一格；每秒变化的只是文字，就地换
                    list.Add(new IslandWidgetRender(w.Id + ":" + w.Ref, Countdown.Text(cKind, cLabel, cTarget, now)));
                    break;
                case IslandWidget.TextKind:
                    list.Add(new IslandWidgetRender(w.Id, w.Text));
                    break;
                case IslandWidget.Plugin:
                    // 插件被卸载/禁用时求值为 null：这一秒跳过（配置保留，装回来自动恢复）
                    if (Plugins?.Registry.IslandWidgetValue(w.Ref) is { } val)
                        list.Add(new IslandWidgetRender(w.Id, val.Text));
                    break;
            }
        }
        return list;
    }

    // ————————————————————— 窗口与编辑器入口 —————————————————————

    /// <summary>打开（或激活）设置中心；二级浮层都开在它内部。</summary>
    public Views.SettingsWindow EnsureSettings()
    {
        // ★ 复用条件是「对象还在」，不是「当前可见」：
        //   HideForUpdater 只会 Hide() 不 Close()，按 IsVisible 判断就会走下面的 new，
        //   把旧窗口覆盖掉 —— 那个窗口还活着（持着 HWND 和 PreviewChanged 订阅），
        //   WPF 不会再回收它，于是每隐藏一次就漏一棵可视树，甚至两个设置窗并存。
        if (_settingsWindow is not null)
        {
            // 插件 / 程序内部主动要开设置页时，最小化的话先还原（右键「设置」走的是 ShowSettings，不会到这儿）
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            if (!_settingsWindow.IsVisible) _settingsWindow.Show();
            _settingsWindow.Activate();
            return _settingsWindow;
        }
        _settingsWindow = new Views.SettingsWindow(this);
        var window = _settingsWindow;
        // 实时预览：滑块防抖期间也要让主窗跟着动
        window.Vm.PreviewChanged += OnPreviewChanged;
        window.Closed += (_, _) =>
        {
            window.Vm.PreviewChanged -= OnPreviewChanged;
            if (ReferenceEquals(_settingsWindow, window)) _settingsWindow = null;
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
        return _settingsWindow;
    }

    /// <summary>预览只刷主窗（岛 / 副岛 / 托盘不需要逐帧跟手）。</summary>
    void OnPreviewChanged(string key)
    {
        switch (key)
        {
            case "main_font_size":
            case "main_width_ratio":
            case "main_opacity":
                Main?.ApplyPreview(Settings);
                break;
        }
    }

    public void ShowSettings()
    {
        // 设置窗已经开着但被最小化：不要从托盘/右键把它强行弹出来（很多人是故意收起来的），
        // 只发一条普通通知，告诉用户去任务栏打开。
        if (_settingsWindow is { IsVisible: true, WindowState: WindowState.Minimized })
        {
            Log?.Info("[设置] 已最小化到任务栏，右键「设置」只发提示，不还原窗口");
            Tray?.Balloon("设置已在任务栏最小化", "请在任务栏打开设置窗口。", 5);
            return;
        }

        EnsureSettings();
    }

    /// <summary>
    /// 应用内提示（窗口右下角）。设置中心开着就弹在里面；没开则退回托盘气泡 ——
    /// 一条"同步完成"不该把整个窗口从后台拉出来。
    /// 插件那边是 <see cref="ClassDailyLand2.Plugin.IPluginHost.Notify"/>。
    /// </summary>
    public void Notify(string title, string message, ClassDailyLand2.Plugin.NoticeLevel level
                       = ClassDailyLand2.Plugin.NoticeLevel.Info)
    {
        if (_settingsWindow is { IsVisible: true })
        {
            var severity = level switch
            {
                ClassDailyLand2.Plugin.NoticeLevel.Success => ClassDailyLand2.App.Controls.InfoBarSeverity.Success,
                ClassDailyLand2.Plugin.NoticeLevel.Warning => ClassDailyLand2.App.Controls.InfoBarSeverity.Warning,
                ClassDailyLand2.Plugin.NoticeLevel.Error => ClassDailyLand2.App.Controls.InfoBarSeverity.Error,
                _ => ClassDailyLand2.App.Controls.InfoBarSeverity.Information,
            };
            _settingsWindow.Toast(severity, title, message);
            return;
        }

        try { Tray?.Balloon(string.IsNullOrWhiteSpace(title) ? "班级日常" : title, message ?? ""); }
        catch (Exception ex) { Log.Warn("Notify 托盘回退失败：" + ex.Message); }
    }

    /// <summary>打开设置中心并跳到指定页（插件调 OpenSettings("plugins") 用）。</summary>
    public void ShowSettings(string? pageKey)
    {
        var window = EnsureSettings();
        if (string.Equals(pageKey, "timetable", StringComparison.OrdinalIgnoreCase))
        {
            window.OpenTimetableEditor();   // 课表编辑现在是「课表与提醒」里的二级页
            return;
        }
        if (!string.IsNullOrWhiteSpace(pageKey)) window.NavigateTo(pageKey!);
    }

    /// <summary>插件主动请求刷新的入口（IPluginHost.Invalidate）。</summary>
    public void RequestPluginRefresh()
    {
        if (App.Dispatcher.CheckAccess()) Tick();
        else App.Dispatcher.BeginInvoke(Tick);
    }

    /// <summary>点岛上媒体片段：展开/收起媒体卡（手机灵动岛那种展开）。</summary>
    void ToggleMediaCard()
    {
        var media = Audio?.Display;
        var island = Island;
        if (media is null || island is null) return;

        if (_mediaCard is { IsVisible: true })
        {
            _mediaCard?.Dismiss();
            return;
        }

        var card = _mediaCard;
        if (card is null)
        {
            var audio = Audio!;
            card = new MediaCardWindow();
            card.PlayPauseRequested += () => audio.TogglePlayPause();
            card.PreviousRequested += () => audio.SkipPrevious();
            card.NextRequested += () => audio.SkipNext();
            _mediaCard = card;
        }
        card.Present(media, island.RightEdgeDip, island.TopDip + island.HeightDip);
    }

    /// <summary>媒体服务回调（线程池线程）：切回 UI 线程刷新媒体片段。</summary>
    void OnAudioChanged()
    {
        if (App.Dispatcher.CheckAccess()) RefreshMediaNow();
        else App.Dispatcher.BeginInvoke(RefreshMediaNow);
    }

    /// <summary>
    /// 媒体有变化（播放/暂停、切歌、封面晚到）：拿上一次 tick 的输入模板只换 <c>Media</c> 推给岛，
    /// 展开卡也顺手更新。比等下一秒 tick 快得多，按钮点下去按钮图标/封面立刻就跟上。
    /// </summary>
    void RefreshMediaNow()
    {
        if (IsEnding || Island is null) return;
        var media = Audio?.Display;

        if (_demoInput is not null && Island.IsVisible)
        {
            _demoInput = _demoInput with { Media = media };
            Island.Update(_demoInput);
        }

        if (_mediaCard is { IsVisible: true })
        {
            if (media is null) _mediaCard.Dismiss();
            else _mediaCard.Update(media);
        }
    }

    /// <summary>宿主侧的"打开目录"（插件只能打开程序目录内部，校验在 PluginHostContext）。</summary>
    public void OpenDirectory(string path)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true,
        })?.Dispose();
    }

    /// <summary>
    /// 打开插件开发工具。DeveloperTool 已从主程序分离：不再内置，先查已安装的位置
    /// （注册表 InstallLocation → %LocalAppData%\DeveloperTool → 旧版随主程序部署的目录），
    /// 找到就启动；没找到返回 NotInstalled，由界面引导下载在线安装器。
    /// 开发工具始终与主程序分进程，避免 Roslyn / WebView2 等开发依赖增加常驻进程负担。
    /// </summary>
    public DeveloperToolOpenResult OpenPluginDeveloperTool(out string message)
    {
        var executable = DeveloperToolService.FindInstalledExe();
        if (executable is null)
        {
            message = "未检测到已安装的插件开发工具。";
            Log.Info("[插件开发工具] 未找到已安装的 DeveloperTool，转入下载引导");
            return DeveloperToolOpenResult.NotInstalled;
        }

        var toolDirectory = Path.GetDirectoryName(executable)!;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = toolDirectory,
                UseShellExecute = true,
            })?.Dispose();
            message = "你现在可以新建、编译并测试插件。";
            Log.Info("[插件开发工具] 已启动：" + executable);
            return DeveloperToolOpenResult.Launched;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            Log.Warn("[插件开发工具] 启动失败：" + ex.Message);
            return DeveloperToolOpenResult.Failed;
        }
    }

    /// <summary>在设置中心里打开一个二级浮层（菜单项与设置页共用这条路径）。</summary>
    void OpenDialog(Func<ViewModels.SettingsViewModel, FrameworkElement> create)
    {
        var window = EnsureSettings();
        window.ShowOverlay(create(window.Vm));
    }

    void OnIslandClicked()
    {
        // 灾害预警占着胶囊时，点一下 = 确认（收起红条，恢复上课显示）
        if (Disaster?.Emergency is not null)
        {
            Disaster.DismissEmergency();
            Tick();
            return;
        }

        // 面板已经展开时，点岛 = 收起面板（不能又渐隐 3 秒，否则"关面板"会把岛一起点没了）
        if (Panels.IsOpen)
        {
            Panels.Collapse();
            return;
        }

        try { Plugins?.RaiseIslandClicked(); }
        catch (Exception ex) { Log?.Warn("通知插件岛点击失败: " + ex.Message); }

        // v4 防误触：单击不再开面板，而是渐隐 + 点击穿透 3 秒，
        // 让岛挡住的地方能被点到，到点自动恢复。面板改由「按住下拉」唤出（快滑也算）。
        if (Settings.Bool("island_click_fade"))
            Island?.FadeForClick();
    }

    /// <summary>长按岛后向下拖：展开/收起下拉面板（v4 起面板的唯一入口）。</summary>
    void OnIslandPullDown()
    {
        // 下拉只是开合面板，不再顺带冒充"岛被点击"通知插件（旧版遗留，会让插件收到两次）
        Panels.Toggle();
    }

    public IslandPanelHost Panels { get; private set; } = null!;

    public void OpenAttendanceEditor() => NumberInput.Show(
        "出勤人数", "应到人数", Duty.Config.Should, "实到人数", Duty.Config.Actual,
        (should, actual) =>
        {
            Duty.SetAttendance(should, actual);
            Main?.RefreshAll();
        });

    public void OpenRollCall()
    {
        // 已经开着就只激活：连点会叠出两个点名窗，而且下面那句 Closed 回调
        // 原来不校验实例 —— 先关旧窗会把新窗的引用清空，之后隐藏/状态管理全部失联。
        if (_rollCall is { IsVisible: true })
        {
            _rollCall.Activate();
            return;
        }

        var win = new RollCallWindow(Duty.Names) { Owner = Main?.IsVisible == true ? Main : null };
        win.Closed += (_, _) => { if (ReferenceEquals(_rollCall, win)) _rollCall = null; };
        _rollCall = win;
        win.Show();
        win.Activate();
    }

    RollCallWindow? _rollCall;

    public void OpenTempAdjust() => OpenDialog(vm => new TempAdjustDialog(vm));

    /// <summary>
    /// 「编辑作业」：独立窗口（不再是设置中心的页内浮层）—— 作业多的时候 760px 的浮层太窄，
    /// 分组列表挤成一条。窗口是模态的，关掉就回主界面。
    /// </summary>
    public void OpenHomeworkEditor()
    {
        if (_homeworkEditor is not null)
        {
            _homeworkEditor.Activate();
            return;
        }

        // 提交时间已是手填输入框，不再需要课表；传 Settings 是为了挂和设置窗一致的玻璃背板
        var window = new Views.HomeworkEditorWindow(Homework, HomeworkHistory, Settings)
        {
            Owner = Main?.IsVisible == true ? Main : null,
        };

        _homeworkEditor = window;
        window.Closed += (_, _) => _homeworkEditor = null;

        window.ShowDialog();
    }

    Views.HomeworkEditorWindow? _homeworkEditor;

    public void OpenDutyEditor() => OpenDialog(vm => new DutyDialog(vm));
    public void OpenHolidayEditor() => OpenDialog(vm => new HolidaysDialog(vm));
    public void OpenWeekendEditor() => OpenDialog(vm => new WeekendDialog(vm));
    public void OpenStatusTest() => OpenDialog(vm => new StatusTestDialog(vm));
    /// <summary>
    /// 给 fire-and-forget 任务装上异常观察。
    ///
    /// 没人 await 的 Task 如果 fault，异常只会躺着变成"未观察任务异常"：
    /// 日志里查不到、界面上没提示，事后只能靠猜。这里统一落进日志。
    /// </summary>
    void Watch(Task? task, string what)
    {
        if (task is null) return;
        _ = task.ContinueWith(
            t => Log?.Error($"{what}失败：{t.Exception?.GetBaseException().Message}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// 关于页「检查更新」按钮。状态变化由 <see cref="UpdateService.StatusChanged"/> 播给 UI。
    /// 带 userInitiated：用户主动问就要如实回答，不受「稍后再说」的跳过记录影响。
    /// </summary>
    public void CheckForUpdate()
    {
        if (Updates is null) return;
        Watch(Updates.CheckAsync(silent: false, userInitiated: true), "检查更新");
    }

    /// <summary>更新器只允许拉起一次：连点两次会变成两个更新器抢着替换同一批文件。</summary>
    /// <summary>更新器是否在跑。UI 线程读写、后台线程复位 —— 必须是 volatile。</summary>
    volatile bool _updateLaunched;

    /// <summary>
    /// 用户在关于页点「立即更新」：只拉起更新器，**主程序继续留在后台运行**。
    ///
    /// 更新器在"检查更新"时就已经复制到 %Temp%，点下去只剩"启动它"——窗口秒开。
    /// 下载、校验、解压都在主程序活着的时候进行；只有真正覆盖程序目录前，
    /// 更新器才会强杀主程序并等文件释放。这里绝不能退出主程序。
    /// </summary>
    public async Task ApplyUpdateAsync(UpdateOffer offer)
    {
        if (Updates is null) return;
        if (_updateLaunched)
        {
            // 已有更新器在跑：明确提示而不是没反应（用户中断更新后常以为坏了）
            Log?.Warn("[更新] 已有更新任务在执行，忽略本次点击");
            Tray?.Balloon("正在更新", "已有一个更新任务在进行中，请等它完成", 5);
            return;
        }

        var result = await Updates.ApplyAsync(offer).ConfigureAwait(true);
        if (!result.Ok)
        {
            Log?.Warn("启动更新失败：" + result.Message);
            Tray?.Balloon("更新失败", result.Message, 5);
            return;
        }

        _updateLaunched = true;

        HideForUpdater();
        WatchUpdaterProcess(result.Pid);

        Log?.Info("更新器已启动，主程序已隐藏并保持后台运行（替换前由更新器关闭）");
        Tray?.Balloon("正在更新", "更新器正在下载，安装时会自动关闭程序", 5);
    }

    /// <summary>
    /// 更新器启动后的隐藏处理：只藏起可见窗口，不退出进程、不 Shutdown、不 Dispose 托盘。
    /// 更新器会在真正替换文件前强杀主程序；这里提前退出反而会让文件句柄/进程关系失控。
    /// </summary>
    /// <summary>HideForUpdater 藏起来的窗口（更新取消 / 更新器退出后要原样放回来）。</summary>
    readonly List<Window> _hiddenForUpdater = new();

    public void HideForUpdater()
    {
        _updateLaunched = true;
        _hiddenForUpdater.Clear();

        void HideTracked(Window? window)
        {
            if (window is null || !window.IsVisible) return;
            try
            {
                window.Hide();
                _hiddenForUpdater.Add(window);
            }
            catch { /* 单个窗口藏不起来不影响整体 */ }
        }

        try { Panels?.Collapse(); } catch (Exception ex) { Log?.Warn("隐藏下拉面板失败：" + ex.Message); }
        HideTracked(_settingsWindow);
        HideTracked(_homeworkEditor);
        HideTracked(_rollCall);
        HideTracked(_mediaCard);
        HideTracked(Island);
        HideTracked(Main);
    }

    /// <summary>
    /// 把 HideForUpdater 藏掉的窗口放回来。
    ///
    /// 原来只藏不放：更新器被取消 / 中途崩了，锁存是解了，但用户面前一片空白，
    /// 只能去托盘菜单一个个找回；作业编辑器还是 ShowDialog，藏起来后模态回环仍在跑，
    /// 再点「编辑作业」只会去 Activate 一个隐藏窗口 —— 表现为"按钮彻底没反应"。
    /// </summary>
    public void RestoreAfterUpdater()
    {
        if (_hiddenForUpdater.Count == 0) return;

        foreach (var window in _hiddenForUpdater.ToList())
        {
            try
            {
                if (!window.IsVisible) window.Show();
            }
            catch (Exception ex)
            {
                Log?.Warn("恢复窗口失败：" + ex.Message);
            }
        }

        _hiddenForUpdater.Clear();
        Log?.Info("[更新] 已恢复更新期间隐藏的窗口");
    }

    int _autoUpdateCheckStarted;

    /// <summary>启动自动检查更新：延迟 3 秒，强制把异常写进日志，避免任务被吞掉导致无提示。</summary>
    void StartAutoUpdateCheck()
    {
        if (Interlocked.Exchange(ref _autoUpdateCheckStarted, 1) == 1) return;

        Watch(Task.Delay(3000).ContinueWith(_ =>
        {
            try
            {
                App.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var updates = Updates;
                        if (updates is null)
                        {
                            Log?.Info("[自动更新] UpdateService 未初始化");
                            return;
                        }

                        var status = await updates.CheckAsync(silent: false).ConfigureAwait(true);

                        // 预复制更新器失败不应该让弹窗消失：再跑一次静默检查，只负责“有没有新版本”。
                        if (status.App is null && status.Stage == UpdateStage.Failed)
                        {
                            Log?.Info("[自动更新] 首次检查失败，改用静默检查再试一次...");
                            status = await updates.CheckAsync(silent: true).ConfigureAwait(true);
                        }

                        Log?.Info($"[自动更新] 检查完成，状态：{status.Stage}，是否有更新：{status.HasAnyUpdate}，App：{status.App?.Version.ToString() ?? "null"}");

                        if (status.Stage == UpdateStage.Failed)
                            Log?.Error("[自动更新] 检查失败：" + (status.Error ?? status.Message));

                        if (status.HasAnyUpdate && status.App != null)
                        {
                            Log?.Info($"[自动更新] 发现新版本 {status.App.Version}，准备弹窗...");
                            var prompt = new UpdatePromptWindow(updates, status.App, this);
                            prompt.ShowDialog();
                        }
                    }
                    catch (Exception ex)
                    {
                        Log?.Error("[自动更新] 检查或弹窗失败: " + ex.ToString());
                    }
                });
            }
            catch (Exception ex)
            {
                Log?.Error("[自动更新] 启动延迟检查调度失败: " + ex.ToString());
            }
        }), "启动自动检查更新");
    }

    void NotReady(string message)
    {
        Log?.Info(message);
        Tray?.Balloon("班级日常", message, 2);
    }

    public void ShowFromSecondInstance()
    {
        if (Main is null || Island is null) return;
        Settings.Set("show_main_window", true);
        Settings.Set("show_island", true);
        Main.SetVisible(true);
        Main.Activate();
        Island.Show();
        Island.StartWakeup(Settings.Bool("island_wake_animation"));
    }

    /// <summary>收尾进行中（关机 / 注销 / 退出）：这期间未处理的异常只留日志，不弹报错窗。</summary>
    public bool IsEnding { get; private set; }

    /// <summary>
    /// 系统关机 / 重启 / 注销的前置处理（SessionEnding，进程被杀之前唯一还能干净做事的时刻）：
    /// 停掉每秒 Tick 与动画计时器、落盘设置/课表、清运行标记。
    ///
    /// <para>★ 关机是**可以被别的程序否决**的，所以这里停掉的每一样，3 秒后的 revive 都必须
    /// 原样恢复 —— 上一版只恢复了 <c>_tick</c>，结果是"取消一次关机"之后：SMTC 桥永久停摆
    /// （媒体卡片再也不更新）、<c>_alertInFlight</c> 卡在 true（之后每次上课/下课横幅都不出）、
    /// 演示计时器不再跑、运行标记已删（这次真崩了也不会补报 ESY4003）。</para>
    /// </summary>
    void OnSessionEnding()
    {
        IsEnding = true;

        // 记住拆之前各自的状态，revive 时按原样装回去
        var demoWasRunning = _demoProvider is not null && _demoTimer?.IsEnabled == true;
        var alertWasInFlight = _alertInFlight;

        _tick.Stop();
        _alertClear?.Stop();
        try { _demoTimer?.Stop(); } catch { /* 收尾路径不抛 */ }

        try { Audio?.Shutdown(); } catch { }
        try { Weather?.Flush(); } catch { }
        try { Settings.Save(); Schedule.Save(); } catch (Exception ex) { Log?.Warn("[关机] 收尾保存失败：" + ex.Message); }

        ClearRunningMarker();
        Log?.Info("[关机] 会话结束预告：已停表落盘并清运行标记");
        try { Log?.FlushDisk(); } catch { }

        // 有些程序会否决这次关机：进程还活着才会走到这里 —— 恢复运行；
        // 真关机时进程已随会话结束，这个计时器根本没有下一拍。
        var revive = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        revive.Tick += (_, _) =>
        {
            revive.Stop();
            if (!IsEnding) return;
            IsEnding = false;
            Log?.Info("[关机] 会话未结束（关机被取消），恢复运行");

            // 标记重新写回：否则本次运行后续真崩了，下次启动不会报"上次异常退出"
            try { WriteRunningMarker(); } catch { }

            // 横幅：拆表时正挂着的 Alert 已经没人收了，就地复位，别让 DetectEdges 永久 early-return
            if (alertWasInFlight)
            {
                _alertInFlight = false;
                try { Island?.ClearAlert(); } catch { }
            }

            try { Audio?.ApplySettings(Settings); } catch (Exception ex) { Log?.Warn("[关机] 恢复媒体桥失败：" + ex.Message); }
            try { if (demoWasRunning) _demoTimer?.Start(); } catch { }

            _tick.Start();
            // 立刻补一拍：停表期间漏掉的状态变化（跨节课、换日、预警）当场追回来
            try { Tick(); } catch (Exception ex) { Log?.Warn("[关机] 恢复首拍异常：" + ex.Message); }
        };
        revive.Start();
    }

    public void Exit()
    {
        IsEnding = true;
        _tick.Stop();
        _alertClear?.Stop();
        try { Plugins?.ShutdownAll(); }
        catch (Exception ex) { Log?.Error("卸载插件失败: " + ex); }
        try { Audio?.Shutdown(); } catch { }
        try { Disaster?.Dispose(); } catch { }
        try { Weather?.Flush(); Weather?.Dispose(); } catch { }
        try { _mediaCard?.Close(); } catch { }
        try
        {
            Settings.Save();
            Schedule.Save();
        }
        catch (Exception ex) { Log?.Error("退出前保存失败: " + ex); }
        // 日志改成批量落盘后，退出前把队列里没写的尾巴冲掉，别丢最后几条
        try { Log?.FlushDisk(); } catch { }
        Tray?.Dispose();
        Tray = null;
        App.Shutdown();
    }

    /// <summary>重新安装最新版本：复用更新器，**不比较版本号**，直接重新下载并替换程序文件。</summary>
    public async Task ReinstallLatestAsync()
    {
        if (Updates is null) return;
        if (_updateLaunched)
        {
            // 已经有更新器在跑：再拉一个会互相抢文件，明确告诉用户而不是没反应
            Log?.Warn("[重装] 已有更新/重装任务在执行，忽略本次");
            Tray?.Balloon("重新安装", "已有一个更新任务在进行中，请等它完成", 5);
            return;
        }

        var result = await Updates.ReinstallLatestAsync().ConfigureAwait(true);
        if (!result.Ok)
        {
            Log?.Warn("重新安装失败：" + result.Message);
            Tray?.Balloon("重新安装失败", result.Message, 5);
            return;
        }

        _updateLaunched = true;
        HideForUpdater();
        WatchUpdaterProcess(result.Pid);

        Log?.Info("[重装] 更新器已启动，主程序隐藏并保持后台运行");
        Tray?.Balloon("正在重新安装", "更新器正在下载最新版，安装时会自动关闭程序", 5);
    }

    /// <summary>
    /// 盯着更新器进程：它一退出就解除"更新进行中"的锁存。
    ///
    /// 没有这一步的话，用户中途取消/关闭更新器后，主程序永远以为"更新还在跑"，
    /// 之后点「立即更新 / 重新安装」都会被静默忽略（用户实测踩过）。
    /// 更新器正常完成时会自己重启主程序，那时锁存状态随重启自然消失，不受影响。
    /// </summary>
    private void WatchUpdaterProcess(int pid)
    {
        if (pid <= 0)
        {
            // ★ 没拿到 PID 也要放开锁存：原来这里直接 return，_updateLaunched 就永远停在 true，
            //   本会话之后再点「立即更新 / 重新安装」全部被静默忽略（用户以为按钮坏了）。
            _updateLaunched = false;
            Log?.Warn("[更新] 没拿到更新器 PID，跳过进程监视，直接解除更新锁存");
            try
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                    new Action(RestoreAfterUpdater));
            }
            catch { /* 同上 */ }
            return;
        }

        Watch(Task.Run(async () =>
        {
            try
            {
                var proc = System.Diagnostics.Process.GetProcessById(pid);
                // 最多等 30 分钟：正常更新几分钟内必然结束
                for (var i = 0; i < 3600; i++)
                {
                    if (proc.HasExited) break;
                    await Task.Delay(500).ConfigureAwait(false);
                }
                proc.Dispose();
            }
            catch { /* 进程已经没了 = 已退出 */ }

            _updateLaunched = false;
            Log?.Info("[更新] 更新器进程已结束，解除更新锁存");

            // 后台线程不能直接动窗口：切回 UI 线程再把藏起来的窗口放出来
            try
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                    new Action(RestoreAfterUpdater));
            }
            catch { /* 退出过程中可能已经没有 Application 了 */ }
        }), "等待更新器进程结束");
    }

    /// <summary>
    /// 重启软件：先收尾（停定时器、卸插件、清运行标记），再启动新实例，最后关闭自己。
    /// 新实例带 <c>--restart</c> 参数：单实例锁没释放时会等旧实例退出，而不是被当成第二实例唤醒旧的。
    /// </summary>
    public void Restart()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            Log?.Warn("[重启] 找不到自身可执行文件，无法重启");
            return;
        }

        Log.Info("[重启] 用户请求重启软件");
        IsEnding = true;   // 本进程接下来的拆窗异常不再弹报信窗
        _tick.Stop();      // 拆窗期间还跑每秒 Tick 会踩到已销毁的窗口

        // 先把"正常关闭"该做的做了：运行标记必须清掉，否则新实例会误报"上次异常退出"
        try { Plugins?.ShutdownAll(); } catch (Exception ex) { Log?.Warn("[重启] 卸载插件失败：" + ex.Message); }
        ClearRunningMarker();

        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            info.ArgumentList.Add("--restart");
            System.Diagnostics.Process.Start(info);
        }
        catch (Exception ex)
        {
            Log?.Warn("[重启] 启动新实例失败：" + ex.Message);
            Tray?.Balloon("重启失败", ex.Message, 5);
            return;
        }

        Application.Current.Shutdown();
    }

    public void Shutdown()
    {
        IsEnding = true;   // App.OnExit 收尾：拆窗 / 释放托盘期间的异常只留日志
        Log?.Section("ClassDailyLand2 退出");
        if (_startedAt != default)
        {
            var uptime = DateTime.Now - _startedAt;
            Log?.Step("退出", $"本次运行时长 {uptime.Hours} 小时 {uptime.Minutes} 分 {uptime.Seconds} 秒");
        }
        Log?.Memory("退出前");
        Log?.Step("退出", "开始收尾：停止定时器 / 关闭插件 / 释放托盘");

        _tick.Stop();
        if (Audio is not null) Audio.Changed -= OnAudioChanged;
        // 演示计时器是 33ms 的：不停掉的话，退出期间它还在逐帧改岛和目标，拖住 GC 与插件卸载
        try { _demoTimer?.Stop(); }
        catch { /* 退出路径不抛 */ }
        try { _islandGuard?.Dispose(); }
        catch { /* 退出路径不抛 */ }
        try { Plugins?.ShutdownAll(); }
        catch { /* 退出路径不抛 */ }
        Tray?.Dispose();
        Tray = null;

        // 正常关闭：删掉运行标记，下次启动就不会报"上次异常退出"
        ClearRunningMarker();

        Log?.Step("退出", "收尾完成");
        Log?.Section("进程退出");

        // ★ 日志改批量落盘之后这一步是必需的：上面这些"退出 / 收尾完成 / 进程退出"是 INFO，
        //   只进内存队列等 800ms 的后台泵 —— 而进程马上就没了，泵不会再来一拍。
        //   表现就是 app.log 永远缺最后一段，恰好是判断"是不是干净退出"最该看的那几行。
        try { Log?.Shutdown(); } catch { /* 收尾路径不抛 */ }
    }
}
