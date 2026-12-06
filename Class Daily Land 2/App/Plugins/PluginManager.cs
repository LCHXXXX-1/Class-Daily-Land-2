using ClassDailyLand2.Core;
using ClassDailyLand2.Core.Plugins;
using ClassDailyLand2.Core.Storage;
using ClassDailyLand2.Plugin;
using ClassDailyLand2.UpdateContract;
using System.Reflection;
using System.Windows;

namespace ClassDailyLand2.App.Plugins;

/// <summary>设置中心「插件」页要显示的一行。</summary>
public sealed record PluginInfo(
    string Id,
    string Name,
    string Version,
    string Author,
    string Description,
    string Directory,
    bool Enabled,
    bool Loaded,
    string? Error,
    int ApiVersion,
    string? Homepage,
    int Registrations,
    bool HasSettings = false,
    string? SettingsTitle = null);

/// <summary>
/// 一个已加载插件的运行期状态：清单 + 上下文 + 实例 + 宿主门面。
/// 卸载时把这一整包丢掉，<see cref="AssemblyLoadContext"/> 才有机会真正被回收。
/// </summary>
internal sealed class PluginRuntime
{
    public PluginRuntime(PluginPackage package, PluginLoadContext context, IPlugin instance)
    {
        Package = package;
        Context = context;
        Instance = instance;
    }

    public PluginPackage Package { get; }
    public PluginLoadContext Context { get; }
    public IPlugin Instance { get; }
    public PluginHostContext? Host { get; set; }
    public string Id => Package.Id;
}

/// <summary>
/// 插件宿主的总入口：发现 → 加载 → 注册 → 求值 → 启停 / 重载 / 卸载。
///
/// <para>生命周期：<c>Startup</c> 里 <see cref="LoadAll"/>；运行期由
/// <see cref="RaiseTick"/> 每秒驱动插件回调；退出时 <see cref="ShutdownAll"/>。</para>
///
/// <para>所有对外暴露"当前状态"的东西（<see cref="Plugins"/>、<see cref="RecentLog"/>）
/// 都是快照，UI 线程随取随用。</para>
/// </summary>
public sealed class PluginManager
{
    /// <summary>本宿主实现的契约版本，与 <see cref="PluginManifest.HostApiVersion"/> 一致。</summary>
    public static readonly Version ApiVersion = new(4, 0);

    /// <summary>
    /// 插件接口库版本（Abstractions 工程 csproj 里的 &lt;Version&gt;）。
    /// 插件的 target_sdk_version 高于它就不加载。
    /// ★ 不能用 AssemblyVersion：为了已编译插件的绑定稳定，它被永久钉死为 1.0.0.0。
    /// </summary>
    public static string SdkVersion { get; } = ReadSdkVersion();

    const int LogCapacity = 400;

    readonly AppController _ctx;
    readonly DataPaths _paths;
    readonly Logger _log;
    readonly PluginState _state;
    readonly PluginRegistry _registry;

    readonly Dictionary<string, PluginRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    readonly List<PluginPackage> _packages = new();
    readonly LinkedList<string> _logLines = new();
    readonly object _logGate = new();
    readonly HashSet<string> _versionWarned = new(StringComparer.OrdinalIgnoreCase);

    public PluginManager(AppController ctx, DataPaths paths, Logger log)
    {
        _ctx = ctx;
        _paths = paths;
        _log = log;
        StatePath = Path.Combine(paths.Root, "plugins.json");
        _state = PluginState.Load(StatePath);
        _registry = new PluginRegistry(message => Append("registry", message));
    }

    public PluginRegistry Registry => _registry;
    public string PluginsRoot => _paths.PluginsRoot;
    public string StatePath { get; }

    /// <summary>插件门面通过它拿数据与窗口（同一个装配器，不额外造依赖）。</summary>
    internal AppController Owner => _ctx;

    /// <summary>插件列表 / 加载状态变化（UI 线程刷新用）。</summary>
    public event Action? Changed;

    /// <summary>装好一个插件（id, 名称, 版本）。托盘通知用，装完/卸载完各弹一条 Windows 通知。</summary>
    public event Action<string, string, string>? Installed;

    /// <summary>卸掉一个插件（id, 名称）。</summary>
    public event Action<string, string>? Uninstalled;

    /// <summary>有新日志（可能来自插件自己的线程，订阅方自行切回 UI 线程）。</summary>
    public event Action? LogAppended;

    // ————————————————————— 生命周期 —————————————————————

    public void LoadAll()
    {
        Logger.Current?.Step("插件", "开始加载插件");
        var loadWatch = System.Diagnostics.Stopwatch.StartNew();
        LoadAllCore();
        Logger.Current?.Step("插件", "插件加载流程结束", loadWatch.ElapsedMilliseconds);
    }

    void LoadAllCore()
    {
        Append("host", $"开始扫描插件目录：{PluginsRoot}");

        // 先清一遍上次的残留（覆盖安装的 <id>.bak-* / 卸载失败的 _trash-*）：
        // 这些目录不该出现在插件列表里，更不该让用户点了「卸载」还删不掉
        var swept = PluginInstaller.SweepLeftovers(PluginsRoot);
        if (swept > 0) Append("host", $"清理了 {swept} 个安装残留目录（覆盖安装的备份 / 卸载待删）");

        Refresh();
        var loaded = _runtimes.Count;
        var failed = _errors.Count;
        var disabled = _packages.Count(p => p.Ok && !_state.IsEnabled(p.Id));
        Append("host", $"扫描完成：{_packages.Count} 个目录，加载 {loaded} 个" +
                       (failed > 0 ? $"，失败 {failed} 个" : "") +
                       (disabled > 0 ? $"，已禁用 {disabled} 个" : ""));
    }

    /// <summary>
    /// 重新扫描目录并让运行状态与磁盘对齐：
    /// 消失的卸载、新增的加载、已在跑的不动（不会打断正在工作的插件）。
    /// </summary>
    public void Refresh()
    {
        List<PluginPackage> scanned;
        try
        {
            scanned = PluginCatalog.Scan(PluginsRoot).ToList();
        }
        catch (Exception ex)
        {
            Append("host", "扫描插件目录失败：" + ex.Message);
            return;
        }

        var present = scanned.Where(p => p.Ok).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _log.Trace($"[插件] 目录扫描：{scanned.Count} 个包（有效 {present.Count} 个），当前运行 {_runtimes.Count} 个");
        foreach (var id in _runtimes.Keys.ToList())
            if (!present.Contains(id)) Unload(id, "目录已不存在");

        _packages.Clear();
        _packages.AddRange(scanned);
        _errors.Clear();

        foreach (var pkg in scanned)
        {
            if (!pkg.Ok)
            {
                _errors[pkg.Id] = pkg.Error ?? "插件目录不合法。";
                Append("host", $"跳过 {pkg.Name}：{pkg.Error}");
                continue;
            }
            if (_runtimes.ContainsKey(pkg.Id)) continue;
            if (!_state.IsEnabled(pkg.Id))
            {
                Append("host", $"{pkg.Name} 已禁用，不加载");
                continue;
            }
            Load(pkg);
        }

        Changed?.Invoke();
    }

    void Load(PluginPackage pkg)
    {
        var manifest = pkg.Manifest!;

        // 清单声明的 SDK / 主程序版本高于当前环境：提示并跳过，绝不去碰它的 dll
        if (!MeetsVersionRequirements(manifest, out var requirement))
        {
            _errors[pkg.Id] = requirement!;
            Append(pkg.Id, "跳过加载：" + requirement);
            WarnSdkTooOld(pkg.Id);
            return;
        }

        var context = new PluginLoadContext(pkg.Directory);
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _log.Trace($"[插件] 开始加载 {pkg.Id}：入口 {manifest.EntryPath}，目标类型 {manifest.Type}，独立 ALC 已创建");
            var assembly = context.LoadEntry(manifest.EntryPath);
            var type = assembly.GetType(manifest.Type, throwOnError: false)
                       ?? assembly.GetTypes().FirstOrDefault(t =>
                           typeof(IPlugin).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false });

            if (type is null)
                throw new InvalidOperationException(
                    $"在 {manifest.Entry} 里找不到类型 {manifest.Type}，也没有任何实现 IPlugin 的公开类型。");

            if (!typeof(IPlugin).IsAssignableFrom(type))
                throw new InvalidOperationException($"{type.FullName} 没有实现 IPlugin。");

            if (Activator.CreateInstance(type) is not IPlugin instance)
                throw new InvalidOperationException($"{type.FullName} 无法实例化（需要无参构造函数）。");

            _log.Trace($"[插件] {pkg.Id} 程序集加载成功，解析到类型 {type.FullName}，开始 Initialize");
            var runtime = new PluginRuntime(pkg, context, instance);
            runtime.Host = new PluginHostContext(this, runtime);
            _runtimes[pkg.Id] = runtime;

            instance.Initialize(runtime.Host);

            var count = _registry.CountOf(pkg.Id);
            Append(pkg.Id, $"已加载 {manifest.Name} v{manifest.Version}，注册 {count} 个显示位（耗时 {sw.ElapsedMilliseconds}ms）");
        }
        catch (Exception ex)
        {
            // 半途失败要把已经注册的显示位一起撤掉，否则会留下指向"半死"插件的回调
            _registry.RemovePlugin(pkg.Id);
            _runtimes.Remove(pkg.Id);
            _errors[pkg.Id] = Describe(ex);
            Append(pkg.Id, $"加载失败：{Describe(ex)}");

            try { context.Unload(); } catch { /* 卸载失败也无所谓，反正是坏插件 */ }

            // ★ 和正常卸载一样催一次 GC：失败的插件 ALC 若不回收，dll 句柄还占着，
            //   用户紧接着"覆盖安装 / 重装"就会 Access denied（表现为重装失败）。
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    /// <summary>卸载一个插件：先保存状态、再 Shutdown、清注册、最后丢上下文。</summary>
    void Unload(string id, string reason)
    {
        if (!_runtimes.TryGetValue(id, out var runtime))
        {
            _registry.RemovePlugin(id);
            return;
        }
        _runtimes.Remove(id);

        try { runtime.Host?.FlushState(); } catch { /* 状态存不下也要继续卸 */ }

        try
        {
            runtime.Instance.Shutdown();
        }
        catch (Exception ex)
        {
            Append(id, "Shutdown 抛异常：" + Describe(ex));
        }

        var removed = _registry.RemovePlugin(id);
        try { runtime.Context.Unload(); } catch { /* 有残留引用时卸载会被推迟，属正常 */ }

        // ★ 可卸载 ALC 的回收是异步的：不催一次 GC，它持有的 dll 句柄会继续存在，
        //   紧接着的"删目录 / 覆盖安装"就会报 Access denied（用户看到的就是"删不掉"）。
        //   一次强制回收几十毫秒，换来卸载/升级当场就能落地。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Append(id, $"已卸载（{reason}，清掉 {removed} 个显示位）");
    }

    public void ShutdownAll()
    {
        foreach (var id in _runtimes.Keys.ToList()) Unload(id, "应用退出");
        _state.Save();
    }

    // ————————————————————— 用户操作 —————————————————————

    /// <summary>启用/禁用。禁用后会立刻从界面上消失（无需重启）。</summary>
    public bool SetEnabled(string id, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var pkg = _packages.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (pkg is null) return false;

        _state.SetEnabled(id, enabled);
        _state.Save();

        if (enabled)
        {
            if (!pkg.Ok)
            {
                Append(id, "无法启用：" + (pkg.Error ?? "插件目录不合法"));
                Changed?.Invoke();
                return false;
            }
            if (!_runtimes.ContainsKey(id)) Load(pkg);
            else Append(id, "已经在运行，无需重复加载");
        }
        else
        {
            Unload(id, "用户禁用");
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>重载一个插件（改完 dll 后不用重启应用）。</summary>
    public bool Reload(string id)
    {
        var pkg = _packages.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (pkg is null) return false;

        Unload(id, "重载");
        _errors.Remove(id);
        if (pkg.Ok && _state.IsEnabled(id)) Load(pkg);
        Changed?.Invoke();
        return true;
    }

    /// <summary>从 .cblplugin / .zip / 文件夹安装；成功后立刻加载（除非用户之前禁用了它）。</summary>
    public InstallOutcome Install(string sourcePath, bool overwrite)
    {
        var outcome = PluginInstaller.Install(sourcePath, PluginsRoot, overwrite);
        if (!outcome.Ok)
        {
            Append("host", "安装失败：" + (outcome.Error ?? "未知原因"));
            return outcome;
        }

        Append("host", $"已安装 {outcome.PluginId} → {outcome.InstalledPath}");
        _state.SetEnabled(outcome.PluginId!, true);
        _state.Save();
        Refresh();

        // 装完还是没加载起来，把那次的错误原样抛回去，用户在装的时候就能看到
        if (_errors.TryGetValue(outcome.PluginId!, out var error))
            return new InstallOutcome(false, outcome.PluginId, "已复制到插件目录，但加载失败：" + error, outcome.InstalledPath);

        // 托盘通知：安装成功才弹（失败由调用方 toast + 日志，不再弹一条"装好了"）
        var info = Plugins.FirstOrDefault(p => string.Equals(p.Id, outcome.PluginId, StringComparison.OrdinalIgnoreCase));
        try { Installed?.Invoke(outcome.PluginId!, info?.Name ?? outcome.PluginId!, info?.Version ?? ""); }
        catch (Exception ex) { Append("host", "安装通知回调异常：" + ex.Message); }

        return outcome;
    }

    public InstallOutcome Uninstall(string id)
    {
        // 名字要在卸载前拿：卸完插件目录没了，Plugins 列表里也就查不到它了
        var displayName = Plugins.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))?.Name ?? id;

        Unload(id, "卸载");
        var outcome = PluginInstaller.Uninstall(id, PluginsRoot);
        if (outcome.Ok)
        {
            _state.Forget(id);
            _state.Save();
            _packages.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            _errors.Remove(id);
            Append("host", "已卸载 " + id);

            try { Uninstalled?.Invoke(id, displayName); }
            catch (Exception ex) { Append("host", "卸载通知回调异常：" + ex.Message); }
        }
        else
        {
            Append("host", "卸载失败：" + (outcome.Error ?? "未知原因"));
        }
        Changed?.Invoke();
        return outcome;
    }

    // ————————————————————— 插件自己的设置页 —————————————————————

    /// <summary>插件声明的设置页；没声明过返回 null（界面据此决定要不要亮「设置」按钮）。</summary>
    public SettingsPageSpec? SettingsPageOf(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : _registry.Settings(id);

    /// <summary>已安装列表里那行小字（插件自己算的，比如「2029 届 · 还有 218 天」）。</summary>
    public string? SettingsSummary(string id)
    {
        var page = SettingsPageOf(id);
        if (page?.Summary is null) return null;
        try
        {
            return page.Summary();
        }
        catch (Exception ex)
        {
            Append(id, "设置摘要回调异常：" + Describe(ex));
            return null;
        }
    }

    /// <summary>读一个设置项的当前值；没写过返回 null，界面用声明里的默认值。</summary>
    public string? ReadPluginSetting(string id, string key)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key)) return null;

        if (_runtimes.TryGetValue(id, out var runtime) && runtime.Host is { } host)
            return host.ReadState(key);

        // 插件被禁用（没有运行实例）时照样读得到：直接翻它的 data/state.json
        var path = Path.Combine(PluginsRoot, id, "data", "state.json");
        var state = AtomicJson.Read(path, () => new Dictionary<string, string?>(StringComparer.Ordinal));
        return state.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>
    /// 写一个设置项：先落内存与磁盘，再触发插件的 <c>SettingChanged</c>，
    /// 让插件立刻刷新自己的缓存，而不是等下一次 Tick。
    /// </summary>
    public bool WritePluginSetting(string id, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key)) return false;

        if (!_runtimes.TryGetValue(id, out var runtime) || runtime.Host is null)
        {
            Append(id, "插件未在运行，设置没有保存（先在插件页启用它）");
            return false;
        }

        runtime.Host.WriteState(key, value);
        runtime.Host.FlushState();
        runtime.Host.RaiseSettingChanged(key, value);

        Append(id, $"设置项 {key} = {(value is null ? "(清空)" : value)}");
        return true;
    }

    /// <summary>插件刚声明了设置页：让「已安装」列表刷新一次（亮出「设置」按钮）。</summary>
    internal void NotifySettingsRegistered(string id)
    {
        try { Changed?.Invoke(); } catch { /* UI 刷新失败不影响插件加载 */ }
    }

    // ————————————————————— 运行期驱动 —————————————————————

    public void RaiseTick(HostSnapshot snapshot)
    {
        // 这一轮跑在 UI 线程上（AppController.Tick）：插件里的任何阻塞都会直接变成掉帧，
        // 甚至把「点面板外面就关」用的低层鼠标钩子拖到系统超时。异常有 catch，耗时没有 ——
        // 所以这里给每个插件计时，超过阈值就留一条痕迹，让"谁的 tick 慢"有据可查。
        foreach (var runtime in _runtimes.Values.ToList())
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { runtime.Host?.RaiseTick(new HostTickEventArgs(snapshot)); }
            catch (Exception ex) { Append(runtime.Id, "Tick 事件抛异常：" + Describe(ex)); }
            finally { NoteSlowTick(runtime.Id, started); }
        }
    }

    /// <summary>慢 tick 的记账：每个插件 30 秒最多记一条，避免慢插件把日志刷爆。</summary>
    readonly Dictionary<string, DateTime> _slowTickLoggedAt = new(StringComparer.OrdinalIgnoreCase);

    void NoteSlowTick(string id, long startedTimestamp)
    {
        var elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp;
        var ms = elapsed * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (ms < 50) return;

        var now = DateTime.UtcNow;
        if (_slowTickLoggedAt.TryGetValue(id, out var last) && (now - last).TotalSeconds < 30) return;
        _slowTickLoggedAt[id] = now;
        Append(id, $"Tick 回调耗时 {ms:0}ms（>50ms 会让灵动岛掉帧、并可能拖慢全局鼠标钩子）");
    }

    public void RaiseSettingsChanged(IReadOnlyList<string> keys)
    {
        foreach (var runtime in _runtimes.Values.ToList())
        {
            try { runtime.Host?.RaiseSettingsChanged(new HostSettingsEventArgs(keys)); }
            catch (Exception ex) { Append(runtime.Id, "SettingsChanged 抛异常：" + Describe(ex)); }
        }
    }

    public void RaiseIslandClicked()
    {
        foreach (var runtime in _runtimes.Values.ToList())
        {
            try { runtime.Host?.RaiseIslandClicked(); }
            catch (Exception ex) { Append(runtime.Id, "IslandClicked 抛异常：" + Describe(ex)); }
        }
    }

    /// <summary>宿主里的空实现占位（插件主动 Invalidate 时用）。</summary>
    internal void RequestRefresh() => _ctx.RequestPluginRefresh();

    // ————————————————————— 快照与日志 —————————————————————

    public IReadOnlyList<PluginInfo> Plugins
    {
        get
        {
            var list = new List<PluginInfo>();
            foreach (var pkg in _packages)
            {
                var runtime = _runtimes.GetValueOrDefault(pkg.Id);
                _errors.TryGetValue(pkg.Id, out var error);
                list.Add(new PluginInfo(
                    Id: pkg.Id,
                    Name: pkg.Name,
                    Version: pkg.Version,
                    Author: pkg.Manifest?.Author ?? "",
                    Description: pkg.Manifest?.Description ?? "",
                    Directory: pkg.Directory,
                    Enabled: _state.IsEnabled(pkg.Id),
                    Loaded: runtime is not null,
                    Error: error ?? pkg.Error,
                    ApiVersion: pkg.Manifest?.ApiVersion ?? PluginManifest.HostApiVersion,
                    Homepage: pkg.Manifest?.Homepage,
                    Registrations: _registry.CountOf(pkg.Id),
                    HasSettings: _registry.Settings(pkg.Id) is not null,
                    SettingsTitle: _registry.Settings(pkg.Id)?.Title));
            }
            return list;
        }
    }

    public int LoadedCount => _runtimes.Count;

    public IReadOnlyList<string> RecentLog
    {
        get { lock (_logGate) return _logLines.ToArray(); }
    }

    public void ClearLog()
    {
        lock (_logGate) _logLines.Clear();
        LogAppended?.Invoke();
    }

    internal void Append(string source, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {source,-16}  {message}";
        lock (_logGate)
        {
            _logLines.AddLast(line);
            while (_logLines.Count > LogCapacity) _logLines.RemoveFirst();
        }
        // 插件日志同时进 app.log，出问题时不必让用户截图设置页
        try { _log.Info($"[plugin:{source}] {message}"); } catch { /* 日志失败不影响插件 */ }
        LogAppended?.Invoke();
    }

    /// <summary>接口库的 InformationalVersion 才是 csproj 里的 &lt;Version&gt;（1.1.0）；AssemblyVersion 恒为 1.0.0.0。</summary>
    static string ReadSdkVersion()
    {
        var assembly = typeof(IPlugin).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var text = info!.Split('+')[0].Trim();
            if (text.Length > 0) return text;
        }

        var version = assembly.GetName().Version;
        return version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    /// <summary>插件声明的 SDK / 主程序版本门槛都满足才算通过；没写或写错的字段不拦。</summary>
    static bool MeetsVersionRequirements(PluginManifest manifest, out string? error)
    {
        error = null;

        if (RequiresNewer(manifest.TargetSdkVersion, SdkVersion, out var sdkNeed))
        {
            error = $"需要 SDK v{sdkNeed}，当前为 v{SdkVersion}。";
            return false;
        }

        if (RequiresNewer(manifest.MinAppVersion, AppController.Version, out var appNeed))
        {
            error = $"需要主程序 v{appNeed}，当前为 v{AppController.Version}。";
            return false;
        }

        return true;
    }

    static bool RequiresNewer(string? required, string current, out string needText)
    {
        needText = required?.Trim() ?? "";
        if (needText.Length == 0) return false;
        if (!SemVer.TryParse(needText, out var need)) return false;
        if (!SemVer.TryParse(current, out var have)) return false;
        return need > have;
    }

    /// <summary>同一个插件本次运行只提示一次，避免刷新 / 重载时反复弹窗。</summary>
    void WarnSdkTooOld(string id)
    {
        if (!_versionWarned.Add(id)) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        try
        {
            dispatcher.Invoke(() => MessageBox.Show(
                "当前插件依赖更新版本的SDK，请升级程序",
                "插件已跳过",
                MessageBoxButton.OK,
                MessageBoxImage.Warning));
        }
        catch
        {
            // 关机途中 Dispatcher 已停：弹不出来就算了，加载流程不受影响
        }
    }

    static string Describe(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null) inner = inner.InnerException;
        return ReferenceEquals(inner, ex)
            ? $"{ex.GetType().Name}: {ex.Message}"
            : $"{ex.GetType().Name}: {ex.Message} → {inner.GetType().Name}: {inner.Message}";
    }
}
