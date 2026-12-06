using ClassDailyLand2.UpdateContract;

namespace IDEUpdater;

/// <summary>
/// 对 <see cref="UpdateJob"/> 的敌意输入校验（DeveloperTool 更新器版）。
///
/// 主程序更新器那份（ClassDailyLand2.Updater\JobGuard.cs）防的是**提权后**的破坏；
/// 这里不跨 UAC，但 job.json 同样躺在用户可写的 %Temp% 里：同用户恶意进程在
/// IDE 写文件到更新器干活之间可以整份改写它。没有这层校验，被篡改的 job 能让
/// 更新器把攻击者的包解进**任意目录**（等于任意文件写），Cleanup 的 cmd 脚本
/// 还有路径注入。校验口径与主程序更新器一致。
/// </summary>
internal static class JobGuard
{
    static bool IsSafeId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        if (!char.IsAsciiLetterOrDigit(id[0])) return false;
        foreach (var c in id)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        return true;
    }

    /// <summary>路径要能安全嵌进 cmd 清理脚本：禁引号/命令分隔/重定向/变量符与控制字符。</summary>
    public static bool IsCmdPathSafe(string? path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        foreach (var c in path)
        {
            if (c < 0x20) return false;
            if ("\"&|<>^%`!".IndexOf(c) >= 0) return false;
        }
        return true;
    }

    static bool IsUnder(string root, string candidate)
    {
        try
        {
            var r = Path.GetFullPath(root);
            if (!r.EndsWith(Path.DirectorySeparatorChar)) r += Path.DirectorySeparatorChar;
            var c = Path.GetFullPath(candidate);
            return c.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>https 必须；http 仅放行回环地址（本地演练）。</summary>
    static bool IsHttpsOrLoopback(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        if (u.Scheme == Uri.UriSchemeHttps) return true;
        if (u.Scheme == Uri.UriSchemeHttp) return u.IsLoopback;
        return false;
    }

    public static bool Validate(UpdateJob job, out string error)
    {
        error = CheckJob(job) ?? "";
        return error.Length == 0;
    }

    // 本地函数不能写外层 out 参数（CS1628），校验体返回"错误消息 / null=通过"。
    static string? CheckJob(UpdateJob job)
    {
        // —— 1. 标识与路径字符安全 ——
        if (!IsSafeId(job.JobId))
            return Bad("任务 ID 含有非法字符（只允许字母数字与 . _ -）。");
        foreach (var (name, value) in new (string, string)[]
                 {
                     ("work_dir", job.Paths.WorkDir),
                     ("backup_root", job.Paths.BackupRoot),
                     ("log", job.Paths.Log),
                     ("app_log", job.Paths.AppLog),
                     ("result", job.Paths.Result),
                 })
        {
            if (!IsCmdPathSafe(value))
                return Bad($"任务里的 {name} 含有清理脚本禁用字符，已拒绝执行。");
        }

        // —— 2. 工作目录必须在 %TEMP% 之内（IDE 侧就是从那启动的） ——
        var temp = Path.GetTempPath();
        try
        {
            var work = Path.GetFullPath(job.Paths.WorkDir);
            if (!IsUnder(temp, work) ||
                string.Equals(work.TrimEnd(Path.DirectorySeparatorChar),
                              temp.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return Bad("任务的工作目录不在 %TEMP% 之内：" + work);
        }
        catch (Exception ex) { return Bad("工作目录不合法：" + ex.Message); }

        // —— 3. 备份/日志/结果钉死在 LOCALAPPDATA（防借更新器往启动项等位置写文件） ——
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!IsUnder(local, job.Paths.BackupRoot) && !IsUnder(temp, job.Paths.BackupRoot))
            return Bad("备份目录必须位于 %LOCALAPPDATA% 之内：" + job.Paths.BackupRoot);
        if (!IsUnder(local, job.Paths.Log) && !IsUnder(temp, job.Paths.Log))
            return Bad("更新器日志必须位于 %LOCALAPPDATA% 之内：" + job.Paths.Log);
        if (!IsUnder(local, job.Paths.Result) && !IsUnder(temp, job.Paths.Result))
            return Bad("结果文件必须位于 %LOCALAPPDATA% 之内：" + job.Paths.Result);

        // —— 4. 安装目录：存在、含主 exe、不是盘根/系统目录/临时目录 ——
        string install;
        try { install = Path.GetFullPath(job.App.InstallDir); }
        catch (Exception ex) { return Bad("安装目录不合法：" + ex.Message); }

        if (!Directory.Exists(install))
            return Bad("安装目录不存在：" + install);
        var driveRoot = Path.GetPathRoot(install);
        if (string.Equals(install.TrimEnd(Path.DirectorySeparatorChar),
                          driveRoot?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return Bad("安装目录不能是盘根：" + install);
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (IsUnder(windir, install))
            return Bad("安装目录不能是 Windows 目录：" + install);
        if (IsUnder(temp, install))
            return Bad("安装目录不能是临时目录：" + install);
        if (!string.IsNullOrWhiteSpace(job.App.ExeName) &&
            Path.GetFileName(job.App.ExeName) != job.App.ExeName)
            return Bad("任务里的程序名带了路径，已拒绝。");
        // exe 名按 Program.ResolveExeName 同款语义求有效值：契约 Normalize 填的默认值
        // （主程序名）在这里等同"没填"，否则漏填 exe_name 的合法 job 会被存在性检查误杀。
        var exeName = job.App.ExeName?.Trim() ?? "";
        if (exeName.Length == 0 ||
            string.Equals(exeName, "Class Daily Land 2.exe", StringComparison.OrdinalIgnoreCase))
            exeName = "DeveloperTool.exe";
        var appExe = Path.Combine(install, exeName);
        if (!File.Exists(appExe))
            return Bad("安装目录里找不到主程序「" + exeName + "」，不是合法的安装位置：" + install);

        // —— 5. 下载与校验：非回滚一律 fail-closed ——
        if (!string.Equals(job.Action, JobAction.Rollback, StringComparison.OrdinalIgnoreCase))
        {
            if (!IsHttpsOrLoopback(job.Download.Url))
                return Bad("下载地址必须是 https（本地演练的回环 http 除外）。");
            if (!string.IsNullOrWhiteSpace(job.Download.UrlFallback) && !IsHttpsOrLoopback(job.Download.UrlFallback))
                return Bad("备用下载地址必须是 https（本地演练的回环 http 除外）。");
            if (!Hashing.LooksLikeSha256(job.Download.Sha256))
                return Bad("任务缺少完整 sha256（64 位十六进制），为保证更新包可信已拒绝执行。");
        }

        return null;
    }

    static string Bad(string msg) => msg;
}
