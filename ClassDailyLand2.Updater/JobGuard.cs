using System.Security.Cryptography;
using ClassDailyLand2.UpdateContract;

namespace ClassDailyLand2.Updater;

/// <summary>
/// 提权侧对 <see cref="UpdateJob"/> 的敌意输入校验 —— 本地提权链的主防线。
///
/// ★ 背景：job.json 放在用户可写的 %Temp% 里，从主程序写文件到用户点 UAC 之间，
///   同用户恶意进程有充裕时间改写 url / sha256 / install_dir / work_dir / paths.*
///   全部字段。提权后的更新器若照单执行，就是"用户态 → 管理员任意写"。
///   同用户攻击无法从根上杜绝（文件总在对方手里），但可以把"能被驱动的破坏面"
///   收到最小：目标目录必须是含主 exe 的真实安装目录、下载必须 https + 强制
///   sha256（fail-closed）、所有落点必须钉在 %TEMP%/%LOCALAPPDATA% 内、
///   路径必须能安全嵌进清理脚本（禁 cmd 元字符与控制字符）。
/// </summary>
internal static class JobGuard
{
    /// <summary>job_id 直接参与目录名推导：只允许安全字符集（与插件 Id 同规格）。</summary>
    static bool IsSafeId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        if (!(char.IsAsciiLetterOrDigit(id[0]))) return false;
        foreach (var c in id)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        return true;
    }

    /// <summary>
    /// cmd 清理脚本以引号包裹路径，路径里出现引号/命令分隔符/重定向符/变量符就是注入点；
    /// 控制字符（含换行）能提前终止命令。空格在引号内是安全的，允许。
    /// </summary>
    public static bool IsCmdPathSafe(string? path)
    {
        if (string.IsNullOrEmpty(path)) return true;   // 空路径由各自的必填检查处理
        foreach (var c in path)
        {
            if (c < 0x20) return false;                        // 控制字符（CR/LF/TAB/NUL…）
            if ("\"&|<>^%`!".IndexOf(c) >= 0) return false;    // cmd 元字符
        }
        return true;
    }

    /// <summary>candidate 是否位于 root 目录之下（含自身），不区分大小写、先 GetFullPath 归一。</summary>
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

    /// <summary>https 必须；http 仅放行回环地址（tools\serve.mjs 的本地演练）。</summary>
    static bool IsHttpsOrLoopback(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        if (u.Scheme == Uri.UriSchemeHttps) return true;
        if (u.Scheme == Uri.UriSchemeHttp)
            return u.IsLoopback;
        return false;
    }

    /// <summary>
    /// 更新器（可能被提权运行）在动手前对 job 做的全量校验。
    /// 返回 false 时 error 已备好给用户看的中文原因。
    /// </summary>
    public static bool Validate(UpdateJob job, out string error)
    {
        error = CheckJob(job) ?? "";
        return error.Length == 0;
    }

    // 本地函数摸不到外层 out 参数（CS1628），所以校验体写成"返回错误消息、null=通过"，
    // 由上面的薄封装填出 error。
    static string? CheckJob(UpdateJob job)
    {

        // —— 1. 标识与所有路径的字符安全（清理脚本嵌入前提） ——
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

        // —— 2. 工作目录必须真实落在 %TEMP% 之下（它是纯暂存区，没有理由去别处） ——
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

        // —— 3. 备份/日志/结果落点钉死在 LOCALAPPDATA（防"提权往启动目录写小文件"式持久化） ——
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
            Path.GetFileName(job.App.ExeName) != job.App.ExeName)   // exe_name 只收文件名
            return Bad("任务里的程序名带了路径，已拒绝。");
        var appExe = Path.Combine(install, job.App.ExeName);
        if (!File.Exists(appExe))
            return Bad("安装目录里找不到主程序「" + job.App.ExeName + "」，不是合法的安装位置：" + install);

        // —— 5. 下载与校验：非回滚动作一律 fail-closed（防 job 篡改后投毒/降级） ——
        if (!string.Equals(job.Action, JobAction.Rollback, StringComparison.OrdinalIgnoreCase))
        {
            if (!IsHttpsOrLoopback(job.Download.Url))
                return Bad("下载地址必须是 https（本地演练的回环 http 除外）。");
            if (!string.IsNullOrWhiteSpace(job.Download.UrlFallback) && !IsHttpsOrLoopback(job.Download.UrlFallback))
                return Bad("备用下载地址必须是 https（本地演练的回环 http 除外）。");
            if (!Hashing.LooksLikeSha256(job.Download.Sha256))
                return Bad("任务缺少完整 sha256（64 位十六进制），为保证更新包可信已拒绝执行。");

            if (job.Resources is { } res)
            {
                if (!string.IsNullOrWhiteSpace(res.Download.Url) && !IsHttpsOrLoopback(res.Download.Url))
                    return Bad("资源包下载地址必须是 https。");
                if (!string.IsNullOrWhiteSpace(res.Download.Url) && !Hashing.LooksLikeSha256(res.Download.Sha256))
                    return Bad("资源包缺少完整 sha256，已拒绝。");
                if (!string.IsNullOrWhiteSpace(res.InstallDir))
                {
                    if (!IsCmdPathSafe(res.InstallDir))
                        return Bad("资源包安装目录含有非法字符。");
                    try
                    {
                        var resDir = Path.GetFullPath(res.InstallDir);
                        if (!IsUnder(install, resDir))
                            return Bad("资源包安装目录必须位于主程序安装目录之内：" + resDir);
                    }
                    catch (Exception ex) { return Bad("资源包安装目录不合法：" + ex.Message); }
                }
            }
        }

        return null;
    }

    static string Bad(string msg) => msg;

    /// <summary>
    /// ★ 身份自检：主程序把整个 Update\ 复制到 %Temp% 再从那里提权启动。
    /// 同用户攻击者可以在等待 UAC 期间替换 temp 副本里的**任何一个文件**
    /// （换 exe、换依赖 dll 都一样是管理员代码执行）。因此在干活之前，
    /// 把运行位置所在的目录与安装目录的 Update\ 原件逐文件比对 SHA-256：
    /// 安装目录在 Program Files 下时用户态写不进去，比对结果就是可信的"未被换包"证据。
    /// 非 %TEMP% 下运行（开发者直接跑 bin、手动救援 --target 指到源码目录等）跳过。
    /// </summary>
    public static bool VerifyRunningBinary(UpdateJob job, JobLog log, out string error)
    {
        error = VerifyRunning(job, log) ?? "";
        return error.Length == 0;
    }

    static string? VerifyRunning(UpdateJob job, JobLog log)
    {
        var self = Environment.ProcessPath ?? "";
        var selfDir = self.Length > 0 ? Path.GetDirectoryName(self) : null;
        if (self.Length == 0 || selfDir is null) return null;
        if (!IsUnder(Path.GetTempPath(), selfDir)) return null;   // 就地运行/调试运行：没有"副本被换"问题

        var originalDir = Path.Combine(Path.GetFullPath(job.App.InstallDir), "Update");
        if (!Directory.Exists(originalDir) ||
            string.Equals(Path.GetFullPath(selfDir).TrimEnd(Path.DirectorySeparatorChar),
                          originalDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return null;   // 原件不在（罕见）或就是同一个目录：无法比对，交由后续护栏兜底

        try
        {
            var mine = Snapshot(selfDir);
            var theirs = Snapshot(originalDir);
            if (mine.Count != theirs.Count)
                return Reject($"临时副本与安装目录的更新器文件数不一致（{mine.Count} vs {theirs.Count}）。");
            foreach (var (name, hash) in mine)
            {
                if (!theirs.TryGetValue(name, out var o) || o != hash)
                    return Reject($"临时副本与安装目录的更新器内容不一致：{name}");
            }
            log.Write("更新器临时副本与安装目录原件比对一致。");
            return null;
        }
        catch (Exception ex)
        {
            // 比对本身失败（原件被占用读不动等）：宁可拒绝提权执行，也不带着"可能被换过"的副本干活
            return Reject("无法完成更新器身份比对：" + ex.Message);
        }
    }

    static string Reject(string why) =>
        "更新器临时副本校验失败，已拒绝执行（可能存在提权攻击或文件损坏）：" + why;

    static Dictionary<string, string> Snapshot(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir, file);
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            map[rel] = Convert.ToHexString(SHA256.HashData(fs));
        }
        return map;
    }
}
