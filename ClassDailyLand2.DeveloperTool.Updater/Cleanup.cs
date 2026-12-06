using System.Diagnostics;

namespace IDEUpdater;

/// <summary>
/// 收尾清理：把下载的包、临时工作目录和更新器自己删掉。
///
/// 必须借 cmd 延迟执行 —— 更新器不能删除**正在运行的自己**，
/// 所以拉起一个 cmd，先 ping 几秒（那时本进程已退出、句柄已释放）再删。
/// </summary>
internal static class Cleanup
{
    public static void Schedule(string workDir, string zipPath, JobLog log)
    {
        var self = Environment.ProcessPath ?? "";
        var selfDir = self.Length > 0 ? Path.GetDirectoryName(self) : null;

        // ★ 脚本拼给 cmd.exe 执行：路径里只要有引号/控制字符/cmd 元字符，闭合引号后
        //   就是命令注入（JobGuard 已验过 job 字段，这里是最后一道闸）：
        //   不安全的路径宁可不删，也绝不拼进脚本。
        static bool Safe(string? p) => p is { Length: > 0 } && JobGuard.IsCmdPathSafe(p);

        var script = "ping 127.0.0.1 -n 3 > nul";
        if (Safe(zipPath))
            script += $" & del /f /q \"{zipPath}\" > nul 2>&1";
        if (Safe(workDir))
            script += $" & rd /s /q \"{workDir}\" > nul 2>&1";

        if (Safe(self))
            script += $" & del /f /q \"{self}\" > nul 2>&1";

        // 更新器是"整坨文件"：exe 删掉后它所在的临时目录也要一并清掉（含依赖 dll）。
        // 只清理"确实位于 %Temp%"的自身目录，避免把安装目录自身整个 rd 掉。
        if (Safe(selfDir) &&
            selfDir!.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            script += $" & rd /s /q \"{selfDir}\" > nul 2>&1";
        else if (!string.IsNullOrWhiteSpace(selfDir))
            log.Write("更新器不在临时目录下运行，跳过其所在目录的清理");

        try
        {
            var info = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(script);

            Process.Start(info);
            log.Write("已安排清理：下载包、临时工作目录与更新器自身");
        }
        catch (Exception ex)
        {
            // 清理失败不影响「更新已经成功」这个事实；残留文件下次更新会被覆盖
            log.Write("安排清理失败（忽略）：" + ex.Message);
        }
    }
}
