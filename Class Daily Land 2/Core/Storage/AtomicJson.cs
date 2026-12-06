using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClassDailyLand2.Core.Storage;

/// <summary>
/// 原子 JSON 读写：写临时文件 → File.Replace（不存在则 File.Move overwrite）。
/// 绝不直接覆盖目标文件，进程崩溃 / 断电都不会留下半截 JSON。
/// </summary>
public static class AtomicJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>同一文件的写操作串行化（进程内），跨进程靠 File.Replace 的原子性。</summary>
    static SemaphoreSlim LockFor(string path) =>
        Locks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));

    /// <param name="durable">
    /// true（默认）= 写完强制刷盘（<c>FlushFileBuffers</c>），断电也不丢，用于设置 / 课表 / 作业
    /// 这类用户数据。
    ///
    /// false = 只落到系统缓存就返回，用于**可重建的缓存**（天气、灾害、行情）。
    /// 实测本机一次刷盘要 24–71ms（杀软实时扫描 + NTFS 日志），而缓存丢了只是重下一次；
    /// 让缓存写去承担这个代价，等于拿用户的流畅换一份随时可以重算的数据，不划算。
    /// 原子替换语义不变：仍然是"临时文件 → File.Replace"，断电最坏是回到上一份缓存。
    /// </param>
    public static void Write(string path, object value, bool durable = true)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        // ★ 临时名必须每次唯一：固定 ".tmp" 会被更新器 / 报错独立进程等共用，
        //   两边同时写同一目标时，可能对别人**写到一半**的 tmp 执行 File.Replace ——
        //   原子替换的"原子"只保证自己这次的句柄，不保证文件内容是谁写的。
        //   进程号 + 随机串：同进程多次写不撞，跨进程也不撞。
        var tmp = $"{full}.{Environment.ProcessId:x}-{Guid.NewGuid():N}.tmp";
        CleanupStaleTmp(full, dir, tmp);
        var json = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Logger.Current?.Trace($"[文件写] 开始 {full}（类型 {value.GetType().Name}，序列化 {json.Length} 字节）");

        var gate = LockFor(full);
        gate.Wait();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (attempt > 1)
                        Logger.Current?.Trace($"[文件写] 第 {attempt} 次重试 {full}（前次被占用，已退避 {40 * (attempt - 1)}ms）");
                    if (File.Exists(tmp)) TryDelete(tmp);
                    File.WriteAllBytes(tmp, json);
                    if (durable) FlushToDisk(tmp);

                    if (File.Exists(full))
                    {
                        // 目标存在：File.Replace 原子替换（保留备份参数为 null）
                        try
                        {
                            File.Replace(tmp, full, null);
                        }
                        catch (PlatformNotSupportedException)
                        {
                            File.Move(tmp, full, overwrite: true);
                        }
                    }
                    else
                    {
                        File.Move(tmp, full, overwrite: true);
                    }
                    Logger.Current?.Trace($"[文件写] 完成 {full}（{json.Length} 字节，{sw.ElapsedMilliseconds}ms，尝试 {attempt} 次）");
                    return;
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(40 * attempt);   // 偶发占用（杀软/索引）重试
                }
                catch (UnauthorizedAccessException) when (attempt < 5)
                {
                    Thread.Sleep(40 * attempt);
                }
            }
        }
        catch (Exception ex)
        {
            // 写盘彻底失败：一定要留一条 ERROR（调用方可能只是静默 catch 掉）
            Logger.Current?.Error($"[文件写] 失败 {full}（{ex.GetType().Name}: {ex.Message}，已重试 5 次）");
            throw;
        }
        finally
        {
            TryDelete(tmp);
            gate.Release();
        }
    }

    /// <summary>
    /// 把 tmp 文件的系统缓存刷到磁盘。
    ///
    /// ★ 必须以**可写**句柄打开：FileStream.Flush(true) 内部是
    ///   <c>if (flushToDisk &amp;&amp; CanWrite) FlushFileBuffers()</c>，
    ///   用 FileAccess.Read 打开时 CanWrite=false，这一句等于什么都没做 ——
    ///   断电时数据还在系统缓存里，替换完就是一份空白文件。
    /// </summary>
    static void FlushToDisk(string tmp)
    {
        try
        {
            using var fs = new FileStream(tmp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            fs.Flush(true);
        }
        catch (IOException) { /* 刷盘失败不影响替换语义，但不能因此不写盘 */ }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* 忽略 */ }
    }

    /// <summary>
    /// 清掉上一次进程**写到一半崩溃**留下的同名残留 tmp。
    /// 只删超过 10 分钟的：正常写盘毫秒级完成，正在被别的进程写的 tmp 绝不会这么老。
    /// </summary>
    static void CleanupStaleTmp(string full, string dir, string currentTmp)
    {
        try
        {
            var name = Path.GetFileName(full) + ".";
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var leaf = Path.GetFileName(file);
                if (string.Equals(file, currentTmp, StringComparison.OrdinalIgnoreCase)) continue;
                if (!leaf.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!leaf.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                if ((DateTime.Now - File.GetLastWriteTime(file)).TotalMinutes < 10) continue;
                TryDelete(file);
            }
        }
        catch { /* 清残留失败不影响本次写盘 */ }
    }

    /// <summary>
    /// 读一个文件的全部文本。返回值是**对结论的置信度**，不是文件内容本身：
    /// true = 拿到了确定结论（out text 为 null 表示文件确实不存在，可安全地按"首次运行"处理）；
    /// false = 暂时读不动（杀软扫描、同步盘临时占用、权限抖动），**绝不能**把数据缺失当成文件不存在。
    /// 注意不能改用 File.Exists 判断：它在权限抖动/网盘占位符异常时也返回 false，等于把 C2 类覆盖事故换个门进来。
    /// </summary>
    static bool TryReadAllText(string full, out string? text)
    {
        try
        {
            text = File.ReadAllText(full, Encoding.UTF8);
            return true;
        }
        catch (FileNotFoundException) { text = null; return true; }      // 真不存在
        catch (DirectoryNotFoundException) { text = null; return true; }  // 目录都没建，同样是"首次"语义
        catch (IOException) { text = null; return false; }                // 占用/IO 抖动
        catch (UnauthorizedAccessException) { text = null; return false; }
    }

    /// <summary>读并反序列化；文件不存在或损坏时返回 default 并把坏文件改名备份。</summary>
    public static T Read<T>(string path, Func<T> factory, bool quarantineBad = true) => Read(path, factory, out _, quarantineBad);

    /// <summary>
    /// 同上，但通过 <paramref name="failed"/> 区分"文件缺失/损坏"（failed=false，可放心回写默认值）
    /// 与"暂时读不动"（failed=true，调用方必须阻止后续 Save 覆盖，直到重新读到）——
    /// 否则杀软/同步盘一次瞬时占用就会让默认值静默覆盖用户的完好文件。
    /// </summary>
    public static T Read<T>(string path, Func<T> factory, out bool failed, bool quarantineBad = true)
    {
        var full = Path.GetFullPath(path);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        failed = false;
        for (var attempt = 1; ; attempt++)
        {
            if (!TryReadAllText(full, out var text))
            {
                if (attempt <= 3) { Thread.Sleep(60); continue; }
                // ★ 读不动 ≠ 文件坏了。旧写法只重试 3 次就悄悄返回默认值，
                //   调用方把默认值当真随后一次 Save 就覆盖了完好文件（课表/设置凭空变默认）。
                Logger.Current?.Error($"[文件读] {full} 暂时读不出来（IO 持续失败），" +
                                      "本次用默认值但不隔离原文件，且调用方应阻止回写直到文件重新可读");
                failed = true;
                return factory();
            }
            if (text is null)
            {
                Logger.Current?.Info($"[文件读] 缺失 {full}，使用默认 {typeof(T).Name}");
                return factory();
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                Logger.Current?.Trace($"[文件读] {full} 为空白，使用默认 {typeof(T).Name}");
                return factory();
            }
            try
            {
                var node = JsonNode.Parse(text);
                if (node is null)
                {
                    Logger.Current?.Trace($"[文件读] {full} 解析为 null，使用默认 {typeof(T).Name}");
                    return factory();
                }
                var result = node.Deserialize<T>(Options) ?? factory();
                Logger.Current?.Trace($"[文件读] 完成 {full}（{text.Length} 字符 → {typeof(T).Name}，{sw.ElapsedMilliseconds}ms）");
                return result;
            }
            catch (JsonException ex)
            {
                // 真的是坏内容：隔离 + 回默认值（这是 quarantine 这个机制存在的唯一理由）
                Logger.Current?.Warn($"[文件读] {full} 内容损坏（{ex.Message}），回退默认值" +
                                     (quarantineBad ? "，原文件隔离为 .bad" : ""));
                if (quarantineBad)
                {
                    try { File.Move(full, full + ".bad", overwrite: true); } catch { }
                }
                return factory();
            }
        }
    }

    /// <summary>读 settings.json 这类需要逐键校验的扁平对象；返回原始键值（JsonElement 已降级）。</summary>
    public static Dictionary<string, object?> ReadFlat(string path) => ReadFlat(path, out _);

    /// <summary>同上；<paramref name="failed"/>=true 表示"暂时读不动"，空键值集**不代表**用户没有设置。</summary>
    public static Dictionary<string, object?> ReadFlat(string path, out bool failed)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var full = Path.GetFullPath(path);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        failed = false;
        for (var attempt = 1; ; attempt++)
        {
            if (!TryReadAllText(full, out var text))
            {
                if (attempt <= 3) { Thread.Sleep(60); continue; }
                // 设置文件是启动链路上第一份数据：这里让异常冒出去 = 整个程序起不来。
                // 读不动时返回空集并置 failed，由调用方（SettingsManager）阻止回写，绝不能覆盖。
                Logger.Current?.Error($"[文件读] {full} 暂时读不出来（IO 持续失败），本次按空设置处理且禁止回写");
                failed = true;
                break;
            }
            if (text is null)
            {
                Logger.Current?.Info($"[文件读] 缺失 {full}，返回空键值集");
                break;
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                Logger.Current?.Trace($"[文件读] {full} 为空白，返回空键值集");
                break;
            }
            try
            {
                var node = JsonNode.Parse(text) as JsonObject;
                if (node is null)
                {
                    Logger.Current?.Trace($"[文件读] {full} 不是 JSON 对象，返回空键值集");
                    break;
                }
                foreach (var kv in node)
                    result[kv.Key] = Unwrap(kv.Value);
                Logger.Current?.Trace($"[文件读] 完成 {full}（{text.Length} 字符 → {result.Count} 个键，{sw.ElapsedMilliseconds}ms）");
                break;
            }
            catch (JsonException ex)
            {
                Logger.Current?.Warn($"[文件读] {full} JSON 解析失败（{ex.Message}），原文件隔离为 .bad");
                try { File.Move(full, full + ".bad", overwrite: true); } catch { }
                break;
            }
        }
        return result;
    }

    static object? Unwrap(JsonNode? node)
    {
        if (node is null) return null;
        var v = node.GetValueKind();
        switch (v)
        {
            case JsonValueKind.True: return node.GetValue<bool>();
            case JsonValueKind.False: return node.GetValue<bool>();
            case JsonValueKind.Number:
                var d = node.GetValue<double>();
                if (d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue) return (int)d;
                return d;
            case JsonValueKind.String: return node.GetValue<string>();
            case JsonValueKind.Array: return node.AsArray().Select(Unwrap).ToList();
            case JsonValueKind.Object:
                return node.AsObject().ToDictionary(p => p.Key, p => Unwrap(p.Value), StringComparer.Ordinal);
            default: return node.ToJsonString();
        }
    }

    public static void WriteJsonDoc(string path, JsonObject obj) => Write(path, obj);
}
