using System.IO.Compression;

namespace ClassDailyLand2.Core.Plugins;

/// <summary>安装 / 卸载结果。<see cref="Error"/> 非空时 <see cref="Ok"/> 必为 false。</summary>
public sealed record InstallOutcome(bool Ok, string? PluginId, string? Error, string? InstalledPath = null)
{
    public static InstallOutcome Fail(string error) => new(false, null, error);
    public static InstallOutcome Good(string id, string path) => new(true, id, null, path);
}

/// <summary>
/// 插件安装与卸载。
///
/// 支持的来源：
///   · <c>.cblplugin</c> / <c>.zip</c> 压缩包（plugin.json 在根，或在唯一的一级子目录里）
///   · 一个本地文件夹（开发时直接把输出目录发过来）
///
/// 安全约束（都是实打实的检查，不是注释）：
///   · 解压逐条校验落点必须在临时目录内，挡掉 <c>../</c> 与绝对路径
///   · 限制条目数与总字节数，挡掉解压炸弹
///   · 安装目录名取清单里的 id，且 id 只能含字母数字与 . _ -
///   · 覆盖安装先把旧目录改名备份，成功了才真删；中途失败会还原
/// </summary>
public static class PluginInstaller
{
    public const string PackageExtension = ".cblplugin";
    const int MaxEntries = 2000;
    const long MaxTotalBytes = 64L * 1024 * 1024;

    // ————————————————————— 安装 —————————————————————

    public static InstallOutcome Install(string sourcePath, string pluginsRoot, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return InstallOutcome.Fail("没有指定要安装的文件或文件夹。");

        Logger.Current?.Info($"[插件安装] 开始：{sourcePath} → {pluginsRoot}（覆盖={overwrite}）");

        if (!Directory.Exists(pluginsRoot))
        {
            Logger.Current?.Info($"[插件安装] 插件目录不存在，创建：{pluginsRoot}");
            try { Directory.CreateDirectory(pluginsRoot); }
            catch (Exception ex)
            {
                Logger.Current?.Error($"[插件安装] 创建插件目录失败：{pluginsRoot}（{ex.Message}）");
                return InstallOutcome.Fail("创建插件目录失败：" + ex.Message);
            }
        }

        try
        {
            if (Directory.Exists(sourcePath))
                return InstallFromFolder(sourcePath, pluginsRoot, overwrite);
            if (File.Exists(sourcePath))
                return InstallFromPackage(sourcePath, pluginsRoot, overwrite);

            Logger.Current?.Warn($"[插件安装] 源路径不存在：{sourcePath}");
            return InstallOutcome.Fail("路径不存在：" + sourcePath);
        }
        catch (Exception ex)
        {
            Logger.Current?.Error($"[插件安装] 失败：{sourcePath}（{ex.GetType().Name}: {ex.Message}）");
            return InstallOutcome.Fail("安装失败：" + ex.Message);
        }
    }

    static InstallOutcome InstallFromPackage(string packagePath, string pluginsRoot, bool overwrite)
    {
        var ext = Path.GetExtension(packagePath);
        if (!ext.Equals(PackageExtension, StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            return InstallOutcome.Fail($"不认识的包类型「{ext}」，请用 {PackageExtension} 或 .zip。");

        var sandbox = Path.Combine(pluginsRoot, "._install_" + Guid.NewGuid().ToString("N"));
        try
        {
            Logger.Current?.Trace($"[插件安装] 解压 {packagePath} → {sandbox}");
            Directory.CreateDirectory(sandbox);
            var extracted = ExtractSafely(packagePath, sandbox, out var error);
            if (extracted is null)
            {
                Logger.Current?.Warn($"[插件安装] 解压失败：{packagePath}（{error ?? "未知原因"}）");
                return InstallOutcome.Fail(error ?? "解压失败。");
            }

            // 插件根：解压目录本身，或唯一的一级子目录（打 zip 时多套了一层文件夹很常见）
            var root = extracted;
            if (!PluginCatalog.LooksLikePlugin(root))
            {
                var children = Directory.GetDirectories(root);
                if (children.Length == 1 && PluginCatalog.LooksLikePlugin(children[0])) root = children[0];
                else
                {
                    Logger.Current?.Warn($"[插件安装] {packagePath} 里找不到 plugin.json（解压到 {root}）；" +
                                        $"一级子目录 {children.Length} 个");
                    return InstallOutcome.Fail("包里找不到 plugin.json（应在压缩包根目录或唯一子目录下）。");
                }
            }

            return PlaceInto(root, pluginsRoot, overwrite);
        }
        finally
        {
            TryDeleteDirectory(sandbox);
        }
    }

    static InstallOutcome InstallFromFolder(string folder, string pluginsRoot, bool overwrite)
    {
        if (!PluginCatalog.LooksLikePlugin(folder))
        {
            // 允许传上一层（比如 bin/Debug/net10.0/），自动往下找一层
            var children = Directory.GetDirectories(folder)
                .Where(PluginCatalog.LooksLikePlugin).ToList();
            if (children.Count != 1)
                return InstallOutcome.Fail("这个文件夹里没有 plugin.json。");
            folder = children[0];
        }
        return PlaceInto(folder, pluginsRoot, overwrite);
    }

    /// <summary>把已解压 / 已定位好的插件目录搬到 plugins/&lt;id&gt;/。</summary>
    static InstallOutcome PlaceInto(string sourceDir, string pluginsRoot, bool overwrite)
    {
        if (!PluginManifest.TryLoad(sourceDir, out var manifest, out var error))
            return InstallOutcome.Fail(error ?? "插件清单不合法。");

        var target = Path.Combine(pluginsRoot, manifest.Id);
        var backup = target + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
        var hadOld = Directory.Exists(target);
        var moved = false;   // Move 备份是否真的发生了（决定失败时要不要删 target）

        if (hadOld && !overwrite)
            // 带上 id：界面要按它问"用新包覆盖吗"
            return new InstallOutcome(false, manifest.Id,
                $"已经装过「{manifest.Id}」了。要升级请覆盖安装，或先卸载。");

        try
        {
            if (hadOld)
            {
                // 备份名带 GUID：同一秒内两次安装（或残留同名 .bak）会让 Move 直接抛异常，
                // 时间戳不够唯一。
                backup = target + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" +
                         Guid.NewGuid().ToString("N")[..8];
                Logger.Current?.Trace($"[插件安装] 目标已存在，先备份：{target} → {backup}");
                Directory.Move(target, backup);
                moved = true;
            }

            Logger.Current?.Trace($"[插件安装] 复制 {sourceDir} → {target}");
            CopyDirectory(sourceDir, target);
        }
        catch (Exception ex)
        {
            Logger.Current?.Error($"[插件安装] 写入插件目录失败：{target}（{ex.Message}）");
            // 还原：宁可回到装之前的样子，也不要留一个半截目录。
            // ★ 只删"确定是本次复制弄出来的"target：如果 Move 备份这一步就失败了
            //   （目录被占用、跨盘等），target 里还是**完整的旧插件**，删掉它就是
            //   "升级失败反而把用户的插件弄没了"。
            if (moved)
                TryDeleteDirectory(target);
            if (moved && hadOld && Directory.Exists(backup))
            {
                try { Directory.Move(backup, target); }
                catch (Exception restoreEx) { Logger.Current?.Error($"[插件安装] 还原失败：{backup} → {target}（{restoreEx.Message}）"); }
            }
            return InstallOutcome.Fail("写入插件目录失败：" + ex.Message);
        }

        if (hadOld && moved) Retire(backup, pluginsRoot);
        Logger.Current?.Info($"[插件安装] 完成 {manifest.Id} v{manifest.Version} → {target}");
        return InstallOutcome.Good(manifest.Id, target);
    }

    // ————————————————————— 卸载 —————————————————————

    public static InstallOutcome Uninstall(string pluginId, string pluginsRoot)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return InstallOutcome.Fail("没有指定插件 id。");

        var id = pluginId.Trim();
        if (id.Contains('/') || id.Contains('\\') || id.Contains("..") ||
            Path.IsPathRooted(id) || (id.Length >= 2 && id[1] == ':'))
            return InstallOutcome.Fail($"插件 id「{id}」不合法。");

        // ★ Path.Combine 的坑：第二参数是"盘符相对路径"（C:xxx）或以 \ 开头时，
        //   它会**直接返回第二参数**，target 就脱离 pluginsRoot 了 —— 下面的递归删除
        //   会删到别的目录去。除了上面的写法拦截，再用规范化后的路径复核一次。
        string target;
        try
        {
            target = Path.GetFullPath(Path.Combine(pluginsRoot, id));
        }
        catch (Exception ex)
        {
            return InstallOutcome.Fail($"插件 id「{id}」不合法：{ex.Message}");
        }

        var rootPrefix = Path.GetFullPath(pluginsRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            return InstallOutcome.Fail($"插件 id「{id}」指向了插件目录之外，已拒绝。");
        if (!Directory.Exists(target))
        {
            Logger.Current?.Warn($"[插件卸载] 目录不存在，无需卸载：{target}");
            return InstallOutcome.Fail($"没有找到插件目录：{target}");
        }

        Logger.Current?.Info($"[插件卸载] 开始：{target}");

        try
        {
            if (Directory.Exists(target) && !DeleteWithRetry(target))
            {
                // 删不掉（旧 dll 句柄还没释放）：改名成扫描会忽略的 _trash-，下次启动清。
                // 改名也可能因占用失败，那就如实告诉用户。
                if (!Retire(target, pluginsRoot))
                    return InstallOutcome.Fail("删除失败（插件文件仍被占用，重启后再卸载即可）：" + target);
            }
            return InstallOutcome.Good(id, target);
        }
        catch (Exception ex)
        {
            if (Retire(target, pluginsRoot)) return InstallOutcome.Good(id, target);
            return InstallOutcome.Fail("删除失败（可能文件被占用，先禁用或重启后重试）：" + ex.Message);
        }
    }

    // ————————————————————— 残留清理 —————————————————————

    /// <summary>
    /// 带重试的整目录删除。杀软/索引/刚卸载的 ALC 都可能短暂占着文件，
    /// 退避重试三次比"一次失败就放弃"靠谱得多。
    /// </summary>
    static bool DeleteWithRetry(string directory, int attempts = 3, int delayMs = 120)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return true;
            }
            catch (Exception)
            {
                if (attempt == attempts) return false;
                try { Thread.Sleep(delayMs * attempt); } catch { /* 忽略 */ }
            }
        }
        return false;
    }

    /// <summary>
    /// 让一个目录"退役"：能直接删就删；删不掉（文件被占用）就改名成 <c>_trash-xxxxxxxx</c>，
    /// 这样 <see cref="PluginCatalog.Scan"/> 不会再把它当插件，下次启动也会被清掉。
    /// 返回 true 表示已经不再是一个"插件目录"（删掉或改名成功都算）。
    /// </summary>
    static bool Retire(string directory, string pluginsRoot)
    {
        if (!Directory.Exists(directory)) return true;

        // 先老老实实删（带重试），成功后什么残留都没有
        if (DeleteWithRetry(directory)) return true;

        // 删不掉：改名成扫描会忽略的 _trash-。注意 Windows 下"含被独占文件的目录"
        // 连改名都会被拒（rename 需要 DELETE 共享），所以这一步系于句柄已经释放。
        try
        {
            var trash = Path.Combine(pluginsRoot, "_trash-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.Move(directory, trash);
            if (!DeleteWithRetry(trash)) { /* 名字已经是 _trash-，扫描忽略，启动时再清 */ }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 启动时清一遍上次留下的 <c>*.bak-*</c>（覆盖安装的备份）与 <c>_trash-*</c>（卸载待删）。
    /// 返回清掉的个数 —— 这些目录不该让用户看见，更不该出现在插件列表里。
    /// </summary>
    public static int SweepLeftovers(string pluginsRoot)
    {
        if (string.IsNullOrWhiteSpace(pluginsRoot) || !Directory.Exists(pluginsRoot)) return 0;

        var cleaned = 0;
        try
        {
            foreach (var dir in Directory.GetDirectories(pluginsRoot))
            {
                if (!PluginCatalog.IsLeftover(Path.GetFileName(dir))) continue;
                if (Retire(dir, pluginsRoot)) cleaned++;
            }
        }
        catch (Exception)
        {
            // 扫描失败不影响启动
        }
        return cleaned;
    }

    // ————————————————————— 解压（带安全校验） —————————————————————

    /// <summary>返回实际解压目录；失败返回 null。</summary>
    static string? ExtractSafely(string packagePath, string sandbox, out string? error)
    {
        error = null;
        var root = Path.GetFullPath(sandbox) + Path.DirectorySeparatorChar;

        try
        {
            using var zip = ZipFile.OpenRead(packagePath);
            long declaredTotal = 0;   // 压缩包自报的大小（快速拒绝用）
            long total = 0;           // 真实写入的字节数（最终预算以它为准）
            var count = 0;

            foreach (var entry in zip.Entries)
            {
                if (++count > MaxEntries)
                {
                    error = $"包内文件超过 {MaxEntries} 个，已拒绝安装。";
                    return null;
                }

                var relative = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (relative.Length == 0) continue;

                var dest = Path.GetFullPath(Path.Combine(sandbox, relative));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"包内路径越界：「{entry.FullName}」，已拒绝安装。";
                    return null;
                }

                if (entry.FullName.EndsWith('/') || entry.Name.Length == 0)
                {
                    Directory.CreateDirectory(dest);
                    continue;
                }

                // entry.Length 是 zip **自报**的：改一下头部就能声明 1MB、实际解出几 GB。
                // 先拿声明值做一次快速拒绝（诚实的包到这就够了），预算最终以真实写入为准。
                declaredTotal += entry.Length;
                if (declaredTotal > MaxTotalBytes)
                {
                    error = "包解压后超过 64 MB，已拒绝安装。";
                    return null;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

                // ★ 边解边数**实际写进磁盘**的字节数：声明值和真实值可以不一致，
                //   只信声明 = 解压炸弹能绕过 64MB 限制把磁盘写满。
                var overBudget = false;
                using (var src = entry.Open())
                using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write))
                {
                    var buffer = new byte[8192];
                    while (true)
                    {
                        var read = src.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        total += read;
                        if (total > MaxTotalBytes) { overBudget = true; break; }
                        dst.Write(buffer, 0, read);
                    }
                }

                if (overBudget)
                {
                    try { File.Delete(dest); } catch { /* 交给外层 sandbox 整体清理 */ }
                    error = "包解压后超过 64 MB（实际内容与压缩包声明不符），已拒绝安装。";
                    return null;
                }
            }
            return sandbox;
        }
        catch (InvalidDataException)
        {
            error = "压缩包已损坏或不是 zip 格式。";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "解压失败：" + ex.Message;
            return null;
        }
    }

    static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            // data/ 是插件运行期数据，升级时不要覆盖用户已有的
            Directory.CreateDirectory(Path.Combine(target, rel));
        }
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var dest = Path.Combine(target, rel);
            if (File.Exists(dest) && rel.StartsWith("data" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { /* 清理失败不影响主流程 */ }
    }
}
