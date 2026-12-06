using ClassDailyLand2.Core.Models;
using ClassDailyLand2.Core.Storage;

namespace ClassDailyLand2.Core.Managers;

/// <summary>设置项变更事件参数：给出被改动的键，便于 UI 精确响应。</summary>
public sealed class SettingsChangedEventArgs : EventArgs
{
    public IReadOnlyList<string> Keys { get; }
    public SettingsChangedEventArgs(IReadOnlyList<string> keys) => Keys = keys;
}

/// <summary>
/// settings.json 的读写 + 广播。所有修改即时落盘（原子写），改完发 SettingsChanged。
/// </summary>
public sealed class SettingsManager
{
    readonly DataPaths _paths;
    public AppSettings Current { get; private set; } = new();

    /// <summary>某键被读取/写回时做过类型修正（回退默认值）。</summary>
    public IReadOnlyList<string> RepairedKeys { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// settings.json 本次"读不动"（≠没有设置）：内存里是默认值，任何直接写盘都会覆盖用户完好配置。
    /// 置位后 SaveCore 会先尝试重读磁盘恢复，恢复前拒绝写出；恢复成功时以磁盘为准、
    /// 只重新套上本次会话真正改过的键（_dirtyKeys）。
    /// </summary>
    bool _degraded;

    /// <summary>降级期间被 Set/SetMany 改过的键（值取内存），恢复时重放到磁盘数据之上。</summary>
    readonly Dictionary<string, object?> _dirtyKeys = new(StringComparer.Ordinal);

    public event EventHandler<SettingsChangedEventArgs>? SettingsChanged;

    public SettingsManager(DataPaths paths) => _paths = paths;

    public void Load()
    {
        Logger.Current?.Trace("[设置] 开始加载 settings.json");
        var raw = AtomicJson.ReadFlat(_paths.Settings, out var readFailed);
        _degraded = readFailed;
        _dirtyKeys.Clear();

        // 一次性迁移：更新源默认是 gitee，插件源默认也已改回 gitee。
        // 老用户 settings.json 里存的还是历史默认值（update_source: auto / github，
        // market_source: auto），不迁移的话改默认值对存量用户就是空操作。
        // 插件源只迁 "auto"（历史默认）：存量 "github" 可能是 1.3.3 里用户明确选的，
        // 与当时写盘下发的默认值无法区分，不动它。
        var migratedSource = false;
        foreach (var key in new[] { "update_source", "market_source" })
        {
            if (!raw.TryGetValue(key, out var value)) continue;
            var current = (value as string)?.Trim().ToLowerInvariant();

            var shouldMigrate = key == "update_source"
                ? current is "auto" or "github"      // 更新源 → gitee
                : current == "auto";                 // 插件源：只迁历史默认 auto → gitee
            if (!shouldMigrate) continue;

            raw[key] = "gitee";
            migratedSource = true;
            Logger.Current?.Info($"[设置] 迁移：{key} 由 {current} 改为 {raw[key]}（默认源切换）");
        }

        Current = AppSettings.FromRaw(raw, out var repaired);
        RepairedKeys = repaired;
        Logger.Current?.Trace($"[设置] 加载完成：文件 {raw.Count} 键，模型 {AppSettings.All.Count()} 项，类型修正 {repaired.Count} 项" +
                              (readFailed ? "，文件暂时读不动（降级）" : ""));
        if (readFailed)
        {
            // ★ 关键护栏："读不动"绝不能当成"首次运行"立刻写默认值，
            //   否则杀软/同步盘一次瞬时占用就静默清空用户全部配置。
            Logger.Current?.Warn("[设置] settings.json 暂时读不出，内存暂用默认值；磁盘恢复可读前不会回写");
            return;
        }
        if (raw.Count == 0)
            Logger.Current?.Trace("[设置] 首次运行：写出完整默认配置");
        else if (repaired.Count > 0)
            Logger.Current?.Trace($"[设置] 有 {repaired.Count} 项被修正，回写配置文件");
        else if (migratedSource)
            Logger.Current?.Info("[设置] 默认源迁移完成，回写配置文件");

        // 首次运行 / 类型修正 / 源迁移，任意一条成立就回写一次（合并为单次写盘）
        if (raw.Count == 0 || repaired.Count > 0 || migratedSource)
            SaveCore();
    }

    /// <summary>
    /// 从磁盘重新加载，并广播全部键。
    /// 测试按钮恢复 settings.json 备份时用：只写文件不重载的话，内存里还是测试期间的值。
    /// </summary>
    public void Reload()
    {
        Load();
        SettingsChanged?.Invoke(this, new SettingsChangedEventArgs(AppSettings.All.Select(m => m.Key).ToList()));
    }

    Dictionary<string, object?>? _lastSavedSnapshot;

    /// <summary>
    /// 保存并把"改了哪些键、旧值→新值"写进日志（排障时最想知道的一类信息）。
    /// 落盘结果记在 <see cref="LastSavePersisted"/>：降级态重读失败时会跳过写盘并置 false。
    /// </summary>
    void SaveCore()
    {
        if (_degraded && !TryRecoverFromDisk())
        {
            Logger.Current?.Warn("[设置] 本次保存被跳过：settings.json 仍读不出（见上一条错误）");
            LastSavePersisted = false;   // 磁盘还没恢复可读：宁可不存，不可覆盖
            return;
        }

        var next = Current.ToDictionary();

        if (_lastSavedSnapshot is not null)
        {
            var changed = 0;
            foreach (var (key, value) in next)
            {
                var before = _lastSavedSnapshot.TryGetValue(key, out var old) ? old : null;
                if (Equals(before, value)) continue;

                changed++;
                // 跳过过长的值（比如整段 JSON），只留摘要
                var beforeText = before?.ToString() ?? "(未设置)";
                var afterText = value?.ToString() ?? "(null)";
                if (beforeText.Length > 120) beforeText = beforeText[..120] + "…";
                if (afterText.Length > 120) afterText = afterText[..120] + "…";
                Logger.Current?.Flow("设置", $"{key}：{beforeText} → {afterText}");
            }
            if (changed == 0) Logger.Current?.Trace("[设置] 本次保存没有值变化");
        }

        AtomicJson.Write(_paths.Settings, next);
        _lastSavedSnapshot = next;
        LastSavePersisted = true;
    }

    /// <summary>
    /// 降级态尝试恢复：重读 settings.json。可读且有内容 → 以磁盘为准重建 Current，
    /// 再把本次会话改过的键重新套上（内存默认值绝不允许原样覆盖回去）；
    /// 确认缺失（真空集）→ 默认值即正确。返回 false = 仍读不动，调用方应放弃本次写盘。
    /// </summary>
    bool TryRecoverFromDisk()
    {
        var fresh = AtomicJson.ReadFlat(_paths.Settings, out var stillFailed);
        if (stillFailed)
        {
            Logger.Current?.Error("[设置] settings.json 仍读不出，放弃本次保存（防止默认值覆盖已有配置）");
            return false;
        }
        _degraded = false;
        if (fresh.Count > 0)
        {
            Logger.Current?.Warn($"[设置] settings.json 恢复可读：以磁盘 {fresh.Count} 键为准，重放本次改动的 {_dirtyKeys.Count} 键");
            Current = AppSettings.FromRaw(fresh, out _);
            foreach (var (key, value) in _dirtyKeys)
                Current.Set(key, value);
            // 其余键的值可能已从"内存默认值"纠正回"磁盘值"，全量广播让 UI 对齐
            SettingsChanged?.Invoke(this, new SettingsChangedEventArgs(AppSettings.All.Select(m => m.Key).ToList()));
        }
        _dirtyKeys.Clear();
        return true;
    }

    public void Save()
    {
        Logger.Current?.Trace("[设置] 手动保存（退出前）");
        SaveCore();
    }

    // ——— 类型化读取 ———
    public int Int(string key) => Current.GetInt(key);
    public bool Bool(string key) => Current.GetBool(key);
    public string Str(string key) => Current.GetString(key);

    /// <summary>
    /// 写入并（有变化时）立即保存 + 广播。
    /// <para>★ 返回值只表示"内存里的值变了"，**不等于已经落盘**：settings.json 暂时读不出时
    /// 这次写盘会被跳过（值记在 <see cref="_dirtyKeys"/> 里，恢复可读后重放）。调用方不要把
    /// true 当成"存好了"去做不可逆的后续动作；真要在意落盘，读 <see cref="LastSavePersisted"/>。</para>
    /// </summary>
    public bool Set(string key, object? value, bool broadcast = true)
    {
        var before = Current.Get(key);
        if (!Current.Set(key, value))
        {
            Logger.Current?.Trace($"[设置] 写入 {key} 被模型拒绝（未知键或类型不符），输入值：{value ?? "null"}");
            return false;
        }
        var after = Current.Get(key);
        if (Equals(before, after))
        {
            Logger.Current?.Trace($"[设置] {key} 值未变（{before ?? "null"}），跳过落盘");
            return false;
        }

        Logger.Current?.Trace($"[设置] 变更 {key}：{before ?? "null"} → {after ?? "null"}（广播：{broadcast}）");
        if (_degraded) _dirtyKeys[key] = after;   // 恢复时要把这个改动重放到磁盘数据上
        SaveCore();
        if (broadcast) SettingsChanged?.Invoke(this, new SettingsChangedEventArgs(new[] { key }));
        return true;
    }

    /// <summary>
    /// 最近一次写盘是否真的落了磁盘。false = 降级态跳过，改动只在内存里
    /// （settings.json 恢复可读时由 <c>_dirtyKeys</c> 重放，不会永久丢）。
    /// </summary>
    public bool LastSavePersisted { get; private set; } = true;

    /// <summary>批量写入（只广播一次）。</summary>
    public void SetMany(IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        var changed = new List<string>();
        foreach (var kv in pairs)
        {
            var before = Current.Get(kv.Key);
            if (!Current.Set(kv.Key, kv.Value)) continue;
            if (Equals(before, Current.Get(kv.Key))) continue;
            changed.Add(kv.Key);
            if (_degraded) _dirtyKeys[kv.Key] = Current.Get(kv.Key);
            Logger.Current?.Trace($"[设置] 批量变更 {kv.Key}：{before ?? "null"} → {Current.Get(kv.Key) ?? "null"}");
        }
        if (changed.Count == 0) return;
        Logger.Current?.Trace($"[设置] 批量落盘，共 {changed.Count} 键：{string.Join(", ", changed)}");
        SaveCore();
        SettingsChanged?.Invoke(this, new SettingsChangedEventArgs(changed));
    }

    public void ResetPage(string page)
    {
        if (!AppSettings.PageKeys.TryGetValue(page, out var keys)) return;
        Logger.Current?.Trace($"[设置] 恢复本页默认：{page}（{keys.Count()} 键）");
        Current.ResetPage(page);
        SaveCore();
        SettingsChanged?.Invoke(this, new SettingsChangedEventArgs(keys));
    }

    /// <summary>恢复全部默认（只广播一次）。</summary>
    public void ResetAll()
    {
        Logger.Current?.Warn($"[设置] 恢复全部默认（{AppSettings.All.Count()} 项）");
        foreach (var meta in AppSettings.All) Current.ResetToDefault(meta.Key);
        SaveCore();
        SettingsChanged?.Invoke(this, new SettingsChangedEventArgs(AppSettings.All.Select(m => m.Key).ToList()));
    }
}
