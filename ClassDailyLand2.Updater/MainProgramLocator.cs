namespace ClassDailyLand2.Updater;

/// <summary>
/// 在安装目录里定位「主程序 exe」。
///
/// <para><b>为什么不写死文件名</b>：主程序 exe 名里带版本号（<c>Class Daily Land 2.exe</c>），
/// 下一代会叫 <c>…3.exe</c> / <c>…4.exe</c>。而更新器是**独立发布、文件名恒为 Updater.exe**
/// 的组件（靠安装目录下的 <c>Update\</c> 分发，见 <c>Updates\UpdateEnvironment</c>），
/// 它不会跟着主程序改名。一旦把 <c>Class Daily Land 2.exe</c> 钉在这里，
/// 3.0 的安装包换成 <c>Class Daily Land 3.exe</c> 之后，更新器就再也拉不起主程序 ——
/// 用户看到的现象是"更新成功，但点完成后什么都没发生"。</para>
///
/// <para><b>匹配口径</b>：目标目录**第一层**、扩展名 <c>.exe</c>、文件名以
/// <see cref="NamePrefix"/> 开头（忽略大小写）；同前缀的辅助程序
/// （Uninstall / Updater / Setup / Installer）排除，免得更新完去启动卸载器。</para>
///
/// <para><b>多份命中</b>时先认 job 里声明的 exe 名（精确、向后兼容），
/// 其次取**最后写入**的那份：刚替换完的那份一定是最新的，残留的旧副本不会比它更新。</para>
/// </summary>
internal static class MainProgramLocator
{
    /// <summary>主程序文件名前缀（<c>Class Daily Land 2.exe</c> / <c>…3.exe</c> / <c>…4.exe</c>）。</summary>
    public const string NamePrefix = "Class Daily Land";

    /// <summary>同前缀但不是主程序的辅助程序，命中即跳过。</summary>
    static readonly string[] HelperMarkers = { "uninstall", "updater", "setup", "installer" };

    /// <summary>
    /// 在 <paramref name="directory"/> 的第一层找主程序，返回绝对路径；找不到返回 null。
    /// </summary>
    /// <param name="directory">搜索目录：安装目录（启动主程序）或解压后的 staging 目录（校验包完整性）。</param>
    /// <param name="preferredName">job 里声明的 exe 名，可为空；文件存在时优先采用。</param>
    /// <param name="note">给人看的补充说明：找不到的原因，或多份命中时到底取了哪一份。</param>
    public static string? Find(string? directory, string? preferredName, out string note)
    {
        note = "";

        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            note = "目录不存在：" + (directory ?? "(空)");
            return null;
        }

        // 1) job 里写明的那份优先：向后兼容，也避免"多份命中"时的歧义
        var preferred = (preferredName ?? "").Trim();
        if (preferred.Length > 0 && Path.GetFileName(preferred) == preferred)
        {
            var exact = Path.Combine(directory, preferred);
            if (File.Exists(exact)) return exact;
        }

        // 2) 按前缀扫第一层（不递归：主程序永远和安装目录同级）
        var candidates = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!name.StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsHelper(name)) continue;
                candidates.Add(file);
            }
        }
        catch (Exception ex)
        {
            note = "枚举目录失败：" + ex.Message;
            return null;
        }

        if (candidates.Count == 0)
        {
            note = $"目录里没有以「{NamePrefix}」开头的 exe";
            return null;
        }

        if (candidates.Count == 1) return candidates[0];

        // 3) 多份（旧版本残留 / 用户自己拷的副本）：取最后写入的那份
        var best = candidates[0];
        var bestTime = SafeWriteTime(best);
        foreach (var file in candidates.Skip(1))
        {
            var time = SafeWriteTime(file);
            if (time <= bestTime) continue;
            best = file;
            bestTime = time;
        }

        note = $"命中多份主程序，取最后写入的一份：{Path.GetFileName(best)}" +
               $"（候选：{string.Join("、", candidates.Select(Path.GetFileName))}）";
        return best;
    }

    static bool IsHelper(string nameWithoutExtension) =>
        HelperMarkers.Any(marker => nameWithoutExtension.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>取写入时间；读不到（占用 / 权限）时返回最小值，让它排在最后而不是抛异常。</summary>
    static DateTime SafeWriteTime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }
}
