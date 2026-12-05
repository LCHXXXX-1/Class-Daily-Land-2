# Class Daily Land 2（班级日常）

Windows 课堂信息常驻面板。托盘常驻，屏幕顶部一枚**灵动岛**播报课表状态；右侧贴一块
**班级日常**作业板；副岛承载天气 / 媒体 / 灾害预警；点开岛还有今日课程面板。

| | |
| --- | --- |
| 技术栈 | C# · .NET 10 · WPF（x64） |
| 目标框架 | `net10.0-windows10.0.19041.0`；Windows 10 / Windows 11（云母与原生圆角只在 Win11） |
| 当前版本 | **1.8.9**，唯一真源 `Class Daily Land 2/Updates/VersionInfo.cs` |
| 许可 | MIT（见 [LICENSE.md](LICENSE.md)） |
| 部署 | 托盘常驻 + 单实例；数据默认写在 exe 旁 `settings\` |

三条**内置集成**（天气、媒体、灾害预警，直接编进程序）和一套可卸载的**插件系统**
（含零服务器插件市场）。插件 IDE `DeveloperTool` 是独立产品：独立安装、独立更新、
独立卸载，主程序只负责“找到它 / 没找到就引导下载”。

---

## 目录

- [界面一览](#界面一览)
- [核心功能](#核心功能)
- [插件系统](#插件系统)
- [内置集成](#内置集成)
- [工程结构](#工程结构)
- [仓库范围](#仓库范围)
- [安装 · 更新 · 卸载](#安装--更新--卸载)
- [数据目录](#数据目录)
- [构建 · 测试 · 发布](#构建--测试--发布)
- [关键实现约束](#关键实现约束)
- [已知限制](#已知限制)
- [文档](#文档)

---

## 界面一览

| 界面 | 位置 | 职责 |
| --- | --- | --- |
| **灵动岛** | 主屏顶部居中，永远置顶 | 六态状态机（隐藏 / 迷你 / 紧凑 / 倒计时 / 提示 / Banner 预留），播报上下课；媒体片段与灾害红条也在这里 |
| **副岛** | 灵动岛右侧、与岛顶对齐 | 收起 40×40 圆、展开成长条；默认放实时天气，也被插件 / 气象预警占用 |
| **下拉面板** | 岛正下方 | 今日课程 + 插件面板并排，3 秒无操作自动收起 |
| **班级日常主窗** | 贴屏幕右缘、顶部对齐 | 作业列表（按学科分组）、值日生、应到 / 实到；自动滚动 + 右键 / 长按菜单 |
| **设置中心** | 独立窗口 1232×762 | 19 个导航项，264px 固定侧栏，页内搜索；二级页在窗口内推进，确认框也是窗口内浮层 |

常驻窗口都不进任务栏：主窗 `ShowInTaskbar=false`，岛 / 副岛 / 面板是 `WS_EX_TOOLWINDOW`，
入口只有托盘图标；设置中心与编辑窗打开时按普通窗口出现在任务栏。

---

## 核心功能

### 灵动岛

- 状态机每秒 tick 一次：`Hidden / Mini(48) / Compact(240) / Countdown(600) / Alert / Banner(预留)`。
- 距下节课 ≤ `island_countdown_sec`（默认 60s）进入倒计时态：宽度拉到 600，底部一条
  `#0A84FF` 进度条（流光 + 前缘彗星光晕）。
- 上课 / 下课瞬间由边沿检测触发提示态（绿字 / 白字），停留 `island_alert_hold_ms`。
- 全屏视频、PPT（含 WPS）前台时 1 秒内自动收起，退出全屏恢复；检测依据是 DWM 边框 +
  显示器矩形，不依赖进程名。
- 文案超宽走跑马灯（回起点前停顿、首尾留白），文案切换是 140ms 竖向滚动。

### 副岛与下拉面板

- 副岛收起态是 40×40 的圆，展开后显示标题 / 值 / 进度；内容一进来自动展开，
  普通内容按 `sub_island_auto_collapse_sec`（默认 8 秒）收起。
- 天气在副岛时另有一套规则：5 分钟无操作收成圆，只留天气动画（`weather_idle_collapse_sec`，0 = 不收）。
- 副岛优先级：**地震 > 气象预警 > 插件 > 媒体 > 实时天气 > 内置课程**。
- 点岛展开今日课程面板（每节带时间与「▸ 当前节」标记），插件面板可并排多个。

### 班级日常主窗

- 作业按学科分组编号，每行行尾有淡色提交状态标记（`10:40 自习(1)` / `已到点` / `补交` / `已过点`）。
- 自动滚动（间隔 / 步长 / 到底暂停都可调）；用户手动滚动后自动滚动让位 4 秒。
- 右键菜单：上一位 / 下一位值日生、出勤人数、编辑作业、课表管理、临时调课、
  假期与调休、周末作息、随机点名、设置。触屏长按改为贴左侧依次展开的侧边菜单。
- 背景可跟随主题、指定颜色或图片（`board_bg_mode`），深色底自动切浅色文字。

### 课表引擎

`Core/Engine/ScheduleEngine.cs` 是纯逻辑状态机，输入“当前时间 + 课表”，输出
`upcoming / ongoing / holiday / none / done`：

- 多套课表（新建 / 复制 / 重命名 / 启用 / 删除），节次时间表可增删改；
- 假期区间、调休补课日、周末作息（上午分界点 + 下午节次 / 课程）；
- 临时调课按日期逐节覆盖，预填原课表；
- 提前提醒（`schedule_advance_minutes`）、时间偏移（`schedule_time_offset_seconds`，
  状态测试用）、跨午夜课程；
- 状态测试浮层：按宿主引擎试算任意时间点的岛状态并预览胶囊。

### 作业与提交时段

每条作业可以挂一个**提交时间**。选今天某一节课，就以**那节课下课**为提交时间、
**下节课上课**为截止，这段时间是这条作业的**提交时段** `[下课, 下节课上课)`。

- 下拉框列今天**全部**节次（含没排课名的晚自习），重名时按“时间打头 / 课名打头”自动区分；
  另有三项：自定义文本、补交、不交。
- 排位规则（纯计算，不改 `homework.json` 顺序；单位是**整个科目板块**）：

  | 状态 | 位置 |
  | --- | --- |
  | 提交时段内 | 整个科目板块顶到作业区最前 |
  | 还没到 / 没设 | 按原顺序 |
  | 补交 | 正常作业之后、已过时段之前 |
  | 时段已过 | 沉到最底下 |

- 进入时段那一刻弹一条系统通知（`homework_notify_enabled` 可关）；程序不在场超过
  2 分钟宽容窗就不补弹。
- **历史快照**：每天一份 `homeworks/yyyy-MM-dd.json`，默认保留 7 天（`homework_history_days`），
  可浏览并恢复；导入导出支持 CSV（UTF-8 BOM）/ JSON。
- 编辑入口两个：设置 → 作业（卡片编辑器，一科一色、可拖动排序、改动即时保存）与
  主窗右键 → 编辑作业（独立窗口，带取消 / 保存）。

### 值日 · 出勤 · 点名

- 值日名单增删改序 + 应到 / 实到，按天轮换，顺延规则可测。
- 随机点名窗口：大字号 + 10 人冷却不重复，可选 JSON 名单文件。

### 系统通知

- 所有提醒走 Windows Toast：进通知中心、带应用名与图标（首次发送前在 HKCU 注册 AUMID，
  未打包桌面程序必须先注册，否则 `CreateToastNotifier` 直接抛异常）。
- 只有灾害类标 `urgent`（重要，可穿透专注助手 / 免打扰）；作业、更新等按普通通知发。
- 环境不支持时自动退回托盘气泡，不丢提醒。
- 插件也可弹应用内提示（`Notify`）：右下角滑入、相同内容合并计数，不依赖系统通知权限。

### 外观与渲染

- **7 套配色主题**：晴空蓝（默认）/ 星夜紫 / 碧海青 / 林野绿 / 落日橙 / 玫瑰粉 / 石墨灰；
  浅色 / 深色 / 跟随系统，强调色在深浅模式下自动提亮保证对比度。
- **设置中心背景四选一**：纯色 / 图片 / 云母（Win11 DWM）/ 亚克力（Win10 1803+ 与旧版 Win11 走 accent）；
  班级日常主窗另有独立背景设置。
- **液态玻璃**：`LiquidGlass` 子解决方案负责设置中心选中胶囊的折射玻璃（DX12 优先、
  DX11 兜底，GPU 计算着色器 + 回读）；关掉后完全退回普通半透明胶囊，不碰 GPU/DX12。
- 硬件渲染保障：进程级锁定 `RenderMode.Default`，滚动 / 位移动画期间挂 `BitmapCache`，
  停止 160ms 后撤销；慢帧探针仅在开发者模式或 `CDL_FRAME_PROBE=1` 时开启。
- 触屏分两件事：**上下滑动无条件开启**（所有滚动区 `PanningMode=VerticalOnly` + 惯性 0.001）；
  **点击目标放大**是开关（32→44 / 28→38 / 62→82），切换即时生效。

### 设置中心

19 个导航项：首页、通用、交互、个性化、灵动岛、媒体、天气、灾害预警、课表与提醒、
课表编辑、假期与调休、值日生名单、临时调课、状态测试、作业、插件、日志、高级、关于。

- 标题栏 48px 自绘；侧栏搜索过滤；页面淡入；滑块 200ms 防抖落盘。
- 所有提示条都在窗口内右下角滑入，相同内容合并计数，5 秒自动收起。
- 开「开发者选项」前二次确认；打开后才出现「测试报错」「错误码清单」等入口。

### 诊断与日志

- **日志**：`settings/app.log`（超过 512KB 截断到尾部 64KB）+ 内存环形缓冲（500~3000 行）。
  「日志」页实时订阅、按级别 / 关键字过滤，可调容量；插件日志以 `[plugin:<id>]` 前缀同流。
- **错误码**：42 个，格式 `E + 模块码(2) + 类型(1) + 序号(3)`，例如 `EPL2001`。
  模块：SY 系统 / UI 界面 / PL 插件 / MK 市场 / UP 更新 / DT 数据 / IF 外部依赖；
  类型：1 参数 / 2 业务规则 / 3 外部依赖或 IO / 4 未预期。
  码表集中在 `Core/Diagnostics/ErrorCode.cs`，业务代码只引用常量。
- **报错窗**：无边框卡片，最多同时一个；显示报错码、出错模块、「本次原因」，可展开完整堆栈、
  导出日志、重启软件、重新安装最新版。错误项同时进托盘通知。
- **看门狗**：主程序拉起一个 `--watchdog-worker` 子进程盯着；子进程被外部结束（任务管理器 /
  杀软）时按 `ESY4002 关键进程异常退出` 走完整上报链路。
- 启动早期崩溃（Logger 未就绪）写 `%LOCALAPPDATA%\ClassDailyLand2\startup-crash.log`。

---

## 插件系统

插件 =「一个程序集 + 一份 `plugin.json`」，装在 `plugins\<id>\` 下，宿主反射加载，
每个插件跑在**可卸载的 `AssemblyLoadContext`** 里 —— 禁用 / 重载不需要重启应用。
契约版本 **v3**（`HostApiVersion = 3`），`IPluginHost` 共 **51 个成员**。

九个注册点、五个显示区域：

| 区域 | 显示位 | 竞争方式 |
| --- | --- | --- |
| 灵动岛 | 文案补充、加长段、右侧徽标 | 单值（Priority 大者胜，平级先注册者胜） |
| 副岛 | 标题 / 值 / 进度 | 单值 |
| 下拉面板 | 与「今日课程」并排的面板 | 多值 |
| 班级日常主窗 | 区块、标题徽标、右键菜单项 | 区块 / 菜单多值，徽标单值 |
| 托盘 | 右键菜单项 | 多值 |

宿主能力分七组：元信息与日志、显示位注册、只读数据（课表 / 作业 / 值日 / 工作区 / DPI）、
插件私有存储（`state.json` + 任意 JSON）、宿主动作（Toast / Notify / 打开设置 / 显隐窗口）、
事件（每秒 `Tick` / 设置变化 / 岛点击）、插件自己的设置页。

- 回调一律在 **UI 线程**每秒调用一次，禁止 IO、网络、锁等待与大计算；异常被宿主接住并记账，
  该显示位这一秒按“没有内容”处理。
- 安装包 `.cblplugin` / `.zip` / 从文件夹安装；解压逐条校验落点（防 Zip Slip），
  限 2000 条目 / 64MB，覆盖安装先备份、失败可回滚。
- 卸载 / 升级时旧 dll 句柄可能未释放：先强制 GC，删除带退避重试，仍失败则改名
  `_trash-*` 交下次启动清理。

### 插件自己的设置页

插件在 `Initialize` 里用 `host.RegisterSettings(...)` **声明**一页设置
（文本 / 数字 / 开关 / 下拉），宿主按声明渲染成原生控件——插件不碰任何 WPF 类型：

```csharp
host.RegisterSettings(new SettingsPageSpec(
    Title: "高考倒计时",
    Fields: new[]
    {
        new SettingField("grade", "届别", SettingFieldKind.Choice, Options: grades),
        new SettingField("show_on_island", "也在主岛显示", SettingFieldKind.Toggle, DefaultValue: "false"),
    },
    Summary: () => $"{_grade} 届 · 还有 {_days} 天"));
```

值存在插件自己的 `data/state.json`，保存后触发 `SettingChanged`，插件立刻生效；
没声明就没有「设置」按钮。

### 插件 IDE（DeveloperTool）

- 独立桌面应用：新建 / 编译 / 测试 / 发布插件，浏览市场、上传自己的包；被授权的维护者
  还能用审核面板处理待审条目。
- 登录：Gitee / GitHub OAuth（授权码流程），JWT 用 DPAPI 加密存
  `%AppData%\ClassDailyLand2\ide_auth.json`；授权页**优先用系统浏览器**
  （本地回调 `127.0.0.1:18080`），提权或浏览器起不来时退回内嵌 WebView2。
- 更新：只认 `version.json` 的 `developer_tool` 节点，**绝不回退读 stable**
  （回退一次就会把主程序整包装成 IDE）。
- 与主程序分进程、分目录；插件产物最终部署进主程序的 `plugins\`。

### 插件市场

市场**不需要服务器**：索引与安装包都在仓库的 `plugins` 分支，客户端读 raw 地址。

- 三个角色：`entries/<id>.json`（作者维护，一插件一文件）、`index.json`（工具生成，禁止手改）、
  `packages/<id>/*.cblplugin`。
- 源：Gitee 主源 + GitHub 备源，包地址用相对路径拼，主备共用一条记录。
  设置 → 插件 → 更新源可选 `gitee`（默认）/ `github` / `auto`。
- 缓存 10 分钟；「立即同步」绕过缓存强制拉一次，成功 / 失败都给明确回音。
- 安装前三道校验：索引 sha256 / size → 包内 `plugin.json` 的 id+version 必须等于索引条目 →
  包内必须有 entry 指向的 dll 且不带契约程序集。
- 兼容性提前拦：`api_version` / `min_app_version` / `target_sdk_version` 不满足时灰显并说明原因；
  降级要二次确认。
- 断网显示上次缓存并标注时间；两个源都失败时列出**每个源各自的错因**。

详见 **[docs/market.md](docs/market.md)** 与 **[docs/plugins.md](docs/plugins.md)**。

---

## 内置集成

这三块不是插件，随程序一起编译，和课表引擎共用同一个 1s tick。

### 天气

- 副岛默认显示「24° 晴」+ 循环动画；11 种天气全覆盖（晴 / 多云 / 阴 / 雾 / 毛毛雨 / 雨 /
  阵雨 / 冻雨 / 雪 / 雷阵雨 / 冰雹），晴天分昼夜。
- 数据：Open-Meteo `current` 实况（免 key），默认 15 分钟刷新（`weather_refresh_sec`）；
  失败保留上次快照并标注多久没更新。
- 定位：`auto_locate` 开启时走 IP 三源（太平洋电脑网 → ip-api → ipapi.co，24 小时缓存）；
  三个源全挂退回手选省市区查内嵌城市表（31 省 / 366 市 / 2817 区县）。
  ★ IP 是市区级精度，状态卡片一直标出当前坐标来源，嫌偏可随时关掉自动定位。
- 显示位置 `weather_show_on`：`sub`（默认）/ `main` / `off`。选副岛但出现气象预警时，
  预警占副岛、天气自动挤到主窗，预警过去再回来。
- 主窗那一路走插件契约的 `BoardSection.Art`：插件只描述 `BoardArt(Kind, Code, Value, IsDay, Animated)`，
  宿主负责画（v3 纯新增，老插件二进制不受影响）。
- 设置 → 天气里有 11 种动画的预览网格，不用等真的下雨就能核对画得对不对。

### 媒体（Windows SMTC）

- 主岛右侧长出媒体片段：封面 + 歌名 / 歌手 + 播 / 停，点正文展开媒体卡（6 秒自动收）。
- 数据来自系统全局媒体会话（`GlobalSystemMediaTransportControlsSessionManager`），
  Spotify / 网易云 / 浏览器 / 系统播放器都能读，不需要逐个播放器适配。
- 接入方式是 PowerShell + WinRT（`SmtcBridge`），每 400ms 读一次 JSON 快照；
  换歌时封面先写 `.tmp` 再改名，避免读到半个文件。
- 暂停后保留 5 秒再收起（`audio_hide_after_sec`）；判定依据是“最后一次真正在播放的时刻”。
- 上课期间整块隐藏并停掉后台轮询。

### 灾害预警

- 地震走「红色倒计时接管主岛」，气象预警走副岛 / 下拉面板。
- 数据源：ICL 主源（列表 + 详情）+ Wolfx 四个备份源 + 中央气象台；10 秒超时、指数退避、
  并行获取、按 uid 合并去重；同一事件只提醒一次（等级升级再提醒）。
- 算法与 Python 版逐行对齐：Haversine 距离 → 按震源深度分档查表（0~2181 km，101 列）→
  超出表尾线性外推，得到横波到达倒计时；另有烈度估算与震级换算。
  查表与城市表由脚本从 Python 源码生成，不手抄。
- 主岛进入倒计时态：红条 `#FF453A` + 「灾害预警 · 震中 M6.4 · 横波还有 N 秒」，
  条宽 = 剩余 / 总倒计时；此时插件加长段、徽标、媒体一律让位，红条独占 600px。
- 红条占多久：横波未到 → 一直占着到抵达；红级 → 留到用户点确认；其余已到小震 →
  再留 `disaster_small_hold_sec`（默认 5 秒）后交还课程。
- 设置页有省市县三级联动（只选到省也会退到省会）与「模拟一次地震预警」。

---

## 工程结构

公开方案 `Class Daily Land 2.slnx`（含 LiquidGlass 子工程）；本机完整副本另用 `Local.slnx`（不入库）。**仓库内**：

| 路径 | 类型 | 说明 |
| --- | --- | --- |
| `Class Daily Land 2/` | WPF WinExe | 主程序：岛 / 副岛 / 面板 / 主窗 / 设置中心 / 集成 / 市场 |
| `ClassDailyLand2.Plugin.Abstractions/` | classlib | 插件契约：`IPlugin` / `IPluginHost` / 各显示位 Spec，无 WPF 依赖 |
| `LiquidGlass/` | 7 工程 | 液态玻璃：`Core`（参数 / 弹簧 / 几何）、`Rendering`、`Rendering.Wpf`（HLSL）、`Rendering.DirectX`（DX12/DX11）、`Controls`、`ShaderCompiler`、`Demo` |
| `Shared/` | 源码链接 | `UpdateContract`（job.json / version.json / SemVer / Zip Slip / Hashing）、市场 HTTP 客户端、`SingleInstanceLock`、`NativeProcess`、卸载契约 |
| `tests/ClassDailyLand2.Core.Tests/` | xUnit | 13 个文件、213 个用例，覆盖引擎 / 存储 / 插件 / 市场 / 天气 / 灾害 / 作业 / 更新契约 |
| `samples/HelloPlugin/` | 示例 | 可编译的入门插件 |
| `samples/GaokaoCountdown/` | 示例 | 下拉面板里的高考倒计时（市场首个条目） |
| `tools/` | Node（无依赖） | `pack-update.mjs`、`market.mjs`、`zip.mjs`、`serve.mjs`、`make-fake-update.mjs`、`rename-to-cdl2.ps1` |
| `docs/` | 文档 | 插件开发指南、市场说明、ROADMAP |
| `.github/workflows/market.yml` | CI | 插件市场上架流水线（见「已知限制」） |

主程序构建时会在**本机工程存在的前提下**自动：构建更新器并整目录拷进 `Update\`；把卸载器以**框架依赖单文件**
发布到输出根；把更新契约源码链接进本程序集（主程序与更新器靠 `job.json` 对话，不共享程序集）。

---

## 仓库范围

`.gitignore` 是**白名单模式**：只收主程序、契约、LiquidGlass、`Shared`、示例、测试、工具和文档。
以下工程 / 目录**不在本仓库**（`git ls-files` 查不到），只在完整开发副本里：

| 未入库 | 说明 |
| --- | --- |
| `ClassDailyLand2.Updater/` | 主程序更新器 → 输出 `Update\Updater.exe`（框架依赖 + 单文件夹） |
| `ClassDailyLand2.DeveloperTool.Updater/` | IDE 更新器 `IDEUpdater.exe`（与主更新器同构，差异集中在 `Program.cs`） |
| `DeveloperTool/` | 插件 IDE（独立 WinExe，独立版本号） |
| `ClassDailyLand2.Installer.Online/` | 主程序在线安装器（自包含单文件） |
| `DeveloperTool.Installer.Online/` | IDE 在线安装器（自包含单文件） |
| `ClassDailyLand2.Uninstaller/` | 主程序卸载器（框架依赖单文件，落安装根） |
| `DeveloperTool.Uninstaller/` | IDE 卸载器（同上） |
| `Web/` | 官网静态页（下载入口 + 产品介绍） |
| `notes/` | 各版本更新说明（发版时 `pack-update.mjs --notes` 读取） |

> 因此：**公开仓库克隆下来可以直接编译运行主程序**——`ProjectReference` 与 `CopyUpdater` /
> `PublishUninstaller` 都做了 `Exists()` 条件化，本机没有这些工程时自动跳过，不会报错。
> 代价是输出里没有 `Update\` 和卸载器 exe，也打不出安装包；出包、改更新器 / IDE 需要完整副本。

---

## 安装 · 更新 · 卸载

两个产品各一条完整链路，全部**不需要服务器**——包与 `version.json` 都在 Gitee（raw + release 资产）。

| 组件 | 产物 | 形态 |
| --- | --- | --- |
| 在线安装器 | `ClassDailyLand2_Setup_Online.exe` / `DeveloperTool_Setup_Online.exe` | 自包含单文件，目标机没装 .NET 也能装 |
| 更新器 | `Update\Updater.exe` / `Update\IDEUpdater.exe` | 框架依赖 + 单文件夹，随主程序构建 |
| 卸载器 | `ClassDailyLand2.Uninstaller.exe` / `DeveloperTool.Uninstaller.exe` | 框架依赖单文件，落在安装根 |

- **安装**：三路检查 .NET 10 桌面运行时（目录 / 注册表 / `dotnet --list-runtimes`，缺了先静默装）→
  拉 `version.json` → 下载整包（多地址回退、`.part` 落地）→ sha256 校验 → 解压
  （Zip Slip 双重校验；用户数据目录永不覆盖）→ 建快捷方式 + 写 `HKCU\...\Uninstall\<id>`
  （`DisplayName` / `Publisher` / `InstallLocation` / `UninstallString`）。
- **更新**：主程序写 `job.json` 拉起更新器；下载与校验在**主程序还活着**时完成，替换文件前才独占目录
  （主程序更新器直接 Kill，IDE 更新器只等最多 90 秒）。更新器先解压到临时目录并校验关键文件，
  再备份、替换，失败自动回滚，成功后写 `last-update.json`；缺 `Update\` 时会尝试从包内补回。
- **卸载**：确认 → 问要不要保留个人数据 → 卸载目标以注册表 `InstallLocation` 为准
  （存在、非盘根、非 `%Temp%` 三重护栏）→ 自迁移到 `%Temp%`（原地删目录会删死自己）→
  结束进程 / 删快捷方式 / 删注册表 / 删开机自启（仅主程序）/ 删安装目录 → 延迟清掉 Temp 副本。
- **主程序侧的 IDE 入口**：设置 → 开发者选项 → 「为 Class Daily Land 提供插件」→ 前往。
  依次查卸载注册表 `InstallLocation` → `%LocalAppData%\DeveloperTool` → 旧版随主程序部署目录；
  找到就直接启动，没找到就询问后下载在线安装器。

> 六个可执行入口（主程序、IDE、两个更新器、两个安装器）各持一把 `Local\` 命名 Mutex：
> 第二个实例唤醒已开窗口（恢复 + 前置）后静默退出，撞锁不弹框。主程序带 `--restart` 时
> 改为等旧实例释放锁（最多 10 秒）。

---

## 数据目录

运行时数据默认在 **exe 旁 `settings\`**（`plugins\` 与数据目录分离，始终在程序目录下）：

| 路径 | 内容 |
| --- | --- |
| `settings/settings.json` | 全部设置项；未知键原样保留，类型不符 / 越界回退默认值 |
| `settings/schedule.json` | 多课表、节次、假期、调休、周末作息、临时调课 |
| `settings/homework.json` | 作业条目（含 `due` / `due_end` / `due_kind` 等提交时段字段） |
| `settings/homeworks/yyyy-MM-dd.json` | 每日作业快照（默认保留 7 天） |
| `settings/name.json` / `config.json` | 值日名单 / 值日轮换与应到实到 |
| `settings/agreement.json` | 用户协议同意状态 |
| `settings/app.log` | 运行日志（超过 512KB 截断到尾部 64KB） |
| `settings/market-cache.json` | 市场索引缓存（10 分钟新鲜度） |
| `settings/weather-cache.json` / `weather-location.json` | 天气快照 / IP 定位缓存（24h） |
| `settings/integrations/audio/art.png` | 媒体封面 |
| `plugins/<id>/` | 插件本体 + `data/state.json` |

- 所有 JSON 走 `AtomicJson`（临时文件 + `File.Replace`），坏文件自动隔离为 `.bad`。
- 程序目录不可写（如装进 `Program Files`）时，数据回退到
  `%LOCALAPPDATA%\ClassDailyLand2\settings`，并在界面上给出提示。
- 首次运行由 `Core/Defaults.cs` 生成示例课表 / 作业 / 值日名单，不依赖随包配置文件。

---

## 构建 · 测试 · 发布

需要 .NET SDK 10（`net10.0-windows10.0.19041.0`，x64）。

```bash
# 构建方案内工程（本机有更新器 / 卸载器工程时，会由条件 ProjectReference 一并构建并搬运到输出）
dotnet build "Class Daily Land 2.slnx"

# 只构建主程序（Debug）
dotnet build "Class Daily Land 2/Class Daily Land 2.csproj"

# 主程序发布：框架依赖、单目录；Release 自动带 win-x64，RollForward=LatestMajor
dotnet publish "Class Daily Land 2" -c Release

# 更新器（仅完整开发副本；未入库工程不随公开克隆存在）
dotnet publish ClassDailyLand2.Updater -c Release

# 测试（213 个用例）
dotnet test tests/ClassDailyLand2.Core.Tests/ClassDailyLand2.Core.Tests.csproj

# 运行
dotnet run --project "Class Daily Land 2"
```

编译示例插件并试装：

```bash
dotnet build samples/HelloPlugin/HelloPlugin.csproj
# 设置 → 插件 → 从文件夹安装… → samples/HelloPlugin/bin/Debug/net10.0
```

> 更新器 / 卸载器是**框架依赖**（目标机装了产品就有运行时）；**在线安装器必须自包含**，
> 它要负责“本机没装 .NET”的情况，发布开关已写死在各自 csproj 里。

发版：

```bash
# 打更新包 + 算 SHA256 + 写 dist/version.json（通道：stable | beta | resources）
node tools/pack-update.mjs --channel stable --version 1.8.9 \
  --app <发布目录> --notes notes/1.8.9.md --out dist \
  --base-url https://gitee.com/lchxxxx/class-daily-land-2/raw/update \
  --base-url-fallback https://raw.githubusercontent.com/LCHXXXX-1/Class-Daily-Land-2/update

# 插件市场上架
node tools/market.mjs pack  <插件输出目录> [-o 包路径]
node tools/market.mjs add   <包> --id <id> [--name ..] [--summary ..]
node tools/market.mjs build            # 聚合 index.json
node tools/market.mjs verify           # 只校验不写文件
node tools/market.mjs list             # 打印当前市场内容
```

`version.json` 有 `stable` / `beta` / `resources` 三个通道，逐块容错：某一块版本号、
URL 或 sha256 不合法只标记该通道不可用，不影响其它通道。IDE 的包写进 `developer_tool`
节点——`pack-update.mjs` 不生成它，发 IDE 版时需手工维护，且 IDE 安装器 / 更新器**只认这个节点**。

---

## 关键实现约束

| 验收点 | 实现 |
| --- | --- |
| 双击运行 → 托盘 → 主窗贴右 + 岛顶部居中 | `Local\` 命名 Mutex 非阻塞探测；第二实例用命名事件唤醒旧实例后退出；岛每秒 `SetWindowPos` 保置顶 |
| 常驻界面不占任务栏 | 主窗 `ShowInTaskbar=false`；岛 / 副岛 / 面板是 tool window，入口走托盘（设置中心与编辑窗是普通窗口） |
| 托盘图标可见 | `icon.ico` 带 16/24/32/48 BMP + 256 PNG 帧；NotifyIcon 显式按 32px 取帧 |
| 全屏视频 / PPT → 岛 1s 内收起 | `Interop.IsForegroundFullscreen()`（DWM 边框 + 显示器矩形）每 tick 检测 |
| 圆角 | 只用 DWM 原生圆角（`DWMWA_WINDOW_CORNER_PREFERENCE=2`），不手绘；Win10 保持原生直角 |
| 云雾模糊 | Win11 用系统背板（云母 / 亚克力）；Win10 1803+ 用 `SetWindowCompositionAttribute` 亚克力；更老或关掉则纯色 |
| 手指上下滑动 | 所有滚动区 `PanningMode=VerticalOnly`（无条件），惯性 0.001 |
| 重启后数据原样恢复 | `AtomicJson` 原子写，坏文件隔离为 `.bad` |
| 日志不无限增长 | `app.log` 超 512KB 截断到尾部 64KB；内存环形缓冲 500~3000 行可调 |
| 控制面板能卸载 | `UninstallString` 指向安装根的单文件卸载器；卸载目标以注册表 `InstallLocation` 为准（存在、非盘根、非 `%Temp%` 三重护栏） |
| 安装器输入框可用 | 必须 `InvariantGlobalization=false`（WPF 按键盘 LANGID 构造 `CultureInfo`，invariant 模式点输入框直接闪退） |

---

## 已知限制

- **公开克隆缺发版件**：更新器 / 卸载器 / 安装器 / IDE 工程按白名单策略不入库。主程序可直接构建运行，
  但输出无 `Update\` 与卸载器 exe，出包需完整开发副本（用不入库的 `Local.slnx` 打开全部工程）。
  更新器缺失时「检查更新」会给出可读错误并跳过预复制，不会崩。
- **老用户要再跑一次安装器才有“卸载”**：`UninstallString` 只有在线安装器会写，更新器不补注册表。
- **更新器缺组件自愈**：更新包缺 `Update\Updater.exe` 时，更新器会尝试从包内补回；
  打包脚本也会拦下缺主程序 / 缺更新器的残包。1.8.3 曾因 publish 阶段漏搬 `Update\` 出过事故。
- **管理员运行下的登录降级链**：提权进程拉起浏览器可能“不报错但没窗口”，会借非提权
  `explorer.exe` 在用户会话打开默认浏览器；内嵌 WebView2 兜底时若撞 `RPC_E_DISCONNECTED`，
  自动做「隔离 UserDataFolder → `--no-sandbox`」两级重建。
- **`tests/ClassDailyLand.Core.Tests/` 是改名前的旧测试**（命名空间未跟随，不在 slnx 内），
  以 `ClassDailyLand2.Core.Tests` 为准。
- **市场 CI 工作流引用的 `tools/ci/publish.mjs` 不在仓库内**，自动上架目前仍以本地
  `tools/market.mjs` 为准。
- **Windows 没有“关不掉的通知”**：用户始终能在通知中心划掉或关掉权限；真正要命的警报
  走主岛置顶红条这条“跑不掉”的通道。

---

## 文档

| 文档 | 内容 |
| --- | --- |
| [docs/plugins.md](docs/plugins.md) | 插件开发指南：清单字段、9 个显示位、宿主 API、线程纪律、打包、排错表 |
| [docs/market.md](docs/market.md) | 插件市场：索引格式、客户端结构、三道校验、兼容性门槛 |
| [docs/ROADMAP.md](docs/ROADMAP.md) | 阶段划分与完成状态（1.x 的功能演进都在这里） |
| [samples/HelloPlugin](samples/HelloPlugin) | 可直接编译的最小插件 |

## 许可证

MIT License，全文见 **[LICENSE.md](LICENSE.md)**。

© 2026 ClassDailyLand2（班级日常）。自由使用、修改、分发与商用，保留版权声明与许可声明即可。