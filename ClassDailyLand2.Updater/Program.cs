using ClassDailyLand2.Shared;
using ClassDailyLand2.UpdateContract;
using System.Diagnostics;
using System.Windows;

namespace ClassDailyLand2.Updater;

/// <summary>
/// 更新器入口与编排。
///
/// 它在主程序仍在后台运行时开始下载，只有替换文件前才强杀主程序；每一步都要能独立失败、
/// 并把原因落到 <c>last-update.json</c> 与日志里；失败时还会在屏幕上给红字 + 重试。
///
/// 主干：下载 → 校验 → 强杀主程序并等文件释放 → 清空目标目录（保留 settings / plugins）
/// → 解压到目标目录 → 写结果 → 等待用户点「完成」（按复选框决定是否启动主程序）。
/// </summary>
internal static class Program
{
    private const string MutexName = @"Local\ClassDailyLand2.Updater.SingleInstance.v1";
    private const string WakeEventName = @"Local\ClassDailyLand2.Updater.Wake.v1";

    [STAThread]
    private static int Main(string[] args)
    {
        var log = new JobLog();
        App.Attach(log);

        // 单实例锁：两个更新器同时替换同一个程序目录 = 灾难（互相删对方刚解压的文件、
        // 抢同一份 last-update.json）。撞锁的不弹窗，把正在跑的进度窗捞回前台后退出。
        if (!SingleInstanceLock.TryAcquire(MutexName))
        {
            log.Write("单实例锁被另一个更新器持有：唤醒其实例后退出");
            SingleInstanceLock.SignalWake(WakeEventName);
            return UpdateExitCode.BadJob;
        }

        try
        {
            log.Write("===== 更新器启动 =====");
            log.Write("参数：" + string.Join(' ', args));

            var cli = CommandLine.Parse(args);

            // 一个参数都没有 = 用户直接双击了 Updater.exe。
            // 以前这里直接 return BadJob（双击后"什么都没发生"），现在弹一张提示卡片说清楚它是更新组件。
            if (!cli.HasJob && !cli.HasUrl)
            {
                log.Write("没有启动参数：按「请勿直接运行」提示模式启动");
                return RunWindow(null, null, directLaunch: true, log);
            }

            // 不再自我复制到 %Temp%：主程序在"检查更新"时已经把整个 Update\ 目录复制到
            // %Temp%\CDL_UpdateTemp 并从那里启动，更新器就地运行即可（少一次复制 + 一次进程启动）。

            var job = JobLoader.Load(cli, out var loadError);

            // ★ 从 %Temp% 副本运行（快速路径）时先做身份自检：副本在等待 UAC 期间可被
            //   同用户进程整体换掉，与安装目录 Update\ 原件逐文件比对哈希才敢以管理员身份干活。
            if (job is not null && !JobGuard.VerifyRunningBinary(job, log, out var identityError))
            {
                log.Write("拒绝执行：" + identityError);
                loadError = identityError;
                job = null;
            }

            if (job is not null)
            {
                log.Attach(job.Paths.Log);
                log.Write($"任务 {job.JobId}：{job.App.CurrentVersion} → {job.App.TargetVersion}（{job.Channel}）");
                log.Write($"程序目录：{job.App.InstallDir}");
            }

            return RunWindow(job, loadError, directLaunch: false, log);
        }
        catch (Exception ex)
        {
            log.Write("更新器入口异常：" + ex);
            App.Report(ex, "更新器启动失败");
            return UpdateExitCode.ReplaceFailed;
        }
    }

    /// <summary>建 Application + 窗口并跑消息循环；返回更新器的退出码。</summary>
    private static int RunWindow(UpdateJob? job, string? loadError, bool directLaunch, JobLog log)
    {
        // 没有 App.xaml 内容：App 只负责挂全局异常；入口仍在 Main，避免和 SDK 生成的 Main 撞车。
        var app = new App { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) =>
        {
            log.Write("UI 线程异常：" + e.Exception);
            App.Report(e.Exception, "UI 线程异常");
            e.Handled = true;
        };
        UpdaterTheme.Apply(UpdaterTheme.IsSystemDark());

        // 触屏：关掉"按住弹圆圈"的系统反馈（更新器卡片是全自绘的，圈圈会糊上去）
        System.Windows.EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new System.Windows.RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window) System.Windows.Input.Stylus.SetIsPressAndHoldEnabled(window, false);
            }));

        try
        {
            var window = new MainWindow(job, loadError, directLaunch, log);
            app.MainWindow = window;

            // 首实例挂唤醒监听：第二个更新器实例撞锁后只 Set 事件，由这里把进度窗捞回前台
            SingleInstanceLock.ListenWake(WakeEventName, () =>
            {
                try { app.Dispatcher.BeginInvoke(() => SingleInstanceLock.Activate(window)); }
                catch (InvalidOperationException) { /* 进程已经在收尾 */ }
            });

            app.Run(window);
        }
        catch (Exception ex)
        {
            // 界面自己起不来（XAML 解析失败之类）时至少留下日志，别静默死掉
            log.Write("更新器界面启动失败：" + ex);
            App.Report(ex, "更新器界面启动失败");
            return UpdateExitCode.ReplaceFailed;
        }

        return MainWindow.LastExitCode;
    }

    /// <summary>
    /// 界面调用的入口：把"意外异常"也翻译成界面上的红字 + 结果文件，而不是让 Task 带着异常跑掉。
    /// 取消照旧往上抛（界面自己会切到"已取消"）。
    /// </summary>
    internal static async Task<int> RunAsync(UpdateJob job, JobLog log, IUpdateUi ui, CancellationToken ct)
    {
        try
        {
            return await RunCoreAsync(job, log, ui, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail(job, log, ui, UpdateExitCode.AccessDenied, "没有写入权限：" + ex.Message);
        }
        catch (IOException ex)
        {
            return Fail(job, log, ui, IsDiskFull(ex) ? UpdateExitCode.DiskFull : UpdateExitCode.ReplaceFailed,
                "文件操作失败：" + ex.Message);
        }
        catch (Exception ex)
        {
            return Fail(job, log, ui, UpdateExitCode.ReplaceFailed, "更新器异常：" + ex);
        }
    }

    private static async Task<int> RunCoreAsync(UpdateJob job, JobLog log, IUpdateUi ui, CancellationToken ct)
    {
        Directory.CreateDirectory(job.Paths.WorkDir);

        // 下载 / 校验阶段允许用户取消（失败或取消后点「重试」再跑一遍时也要先恢复成可取消）
        ui.SetCancelable(true);

        // ① 先把路径钉死：--target 必须是安装目录，绝不能是 %Temp% / 更新器工作目录。
        if (!IsSafeInstallTarget(job.App.InstallDir, job.Paths.WorkDir, out var targetError))
            return Fail(job, log, ui, UpdateExitCode.BadJob, targetError);

        // ② 下载（此时主程序还在跑：我们不碰它的目录，它也不挡下载）
        var zipPath = Path.Combine(job.Paths.WorkDir, "payload.zip");

        // 下载期间主程序仍在运行（窗口先亮"正在连接服务器…"，见 MainWindow.Window_Loaded）
        ui.Status("正在下载更新…");
        ui.SetProgress(0);

        var (downloaded, downloadCode, downloadError) =
            await Downloader.DownloadAsync(job.Download, zipPath, log, ui.Download, ct).ConfigureAwait(true);

        if (downloaded is null) return Fail(job, log, ui, downloadCode, downloadError ?? "下载失败");

        // ② 校验
        ui.Status("正在校验安装包…");

        if (!string.IsNullOrWhiteSpace(job.Download.Sha256))
        {
            var actual = await Task.Run(() => Hashing.ComputeFileSha256(downloaded), ct).ConfigureAwait(true);

            if (!Hashing.Sha256Equals(job.Download.Sha256, actual))
            {
                return Fail(job, log, ui, UpdateExitCode.HashMismatch,
                    $"安装包校验失败（期望 {Hashing.Normalize(job.Download.Sha256)}，实际 {actual}）");
            }

            log.Write("SHA-256 校验通过：" + actual);
        }
        else
        {
            log.Write("任务没有提供 sha256，跳过校验");
        }

        // ★ 下载与校验都过了，下面就要关主程序、解压、替换 —— 从这里起**不允许取消**。
        //   半路停在替换中间 = 程序目录残缺。所以先把还没处理的取消请求在这里结掉，
        //   再让界面锁掉 ✕（此后界面不会再 Cancel 这个 ct）。
        ct.ThrowIfCancellationRequested();
        ui.SetCancelable(false);

        // ③ 关掉主程序：从这里开始独占程序目录里的文件（解压与替换是同一批文件）
        ui.DownloadFinished();
        ui.Status("下载完成，正在准备安装…");
        ui.SetProgress(90);

        var appClosed = await Task.Run(() => KillRunningApp(job, log), ct).ConfigureAwait(true);
        if (!appClosed)
        {
            return Fail(job, log, ui, UpdateExitCode.AppStillRunning,
                "没能关闭主程序（可能权限不足）。请手动退出 Class Daily Land 2 后点「重试」。");
        }

        // Kill 返回只代表进程被请求结束，文件句柄未必已经释放完。这里再等一段，
        // 然后才进入清理 / 解压，避免"进程还在退出"和"ZipFile.ExtractToDirectory"抢同一批文件。
        await Task.Delay(1500, ct).ConfigureAwait(true);

        // ⑤ 先落一份「正在替换」：断电 / 被硬杀时，新程序启动能看出上次没做完
        WriteResult(job, ok: false, stage: "replacing", message: "正在替换文件…", backupDir: "");

        var targetDir = job.App.InstallDir;

        // ⑥ ★ 先解到**临时目录**，确认这个包是完整的，再动程序目录。
        //    以前是"先把目标目录清空再解压进去"：包一旦不完整（1.8.5 就是这么发的），
        //    旧文件已经删了、新的又没有，用户直接少一个程序，而且没有任何回滚余地。
        ui.Status("正在解压安装包…");
        ui.SetProgress(92);

        var staging = Path.Combine(job.Paths.WorkDir, "payload");
        try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        catch { /* 删不掉就复用，下面 Extract 会覆盖 */ }
        Directory.CreateDirectory(staging);

        List<string>? payload = null;
        string? extractError = null;

        await Task.Run(() =>
        {
            payload = PayloadExtractor.Extract(downloaded, staging, job, log, out extractError,
                (done, total) => ui.SetProgress(92 + 3.0 * done / Math.Max(1, total)));
        }, ct).ConfigureAwait(true);

        if (payload is null || payload.Count == 0)
        {
            await Task.Run(() => TryDeleteDownloadedZip(downloaded, log), ct).ConfigureAwait(true);
            return Fail(job, log, ui, UpdateExitCode.ExtractFailed, extractError ?? "解压失败");
        }

        log.Write($"解压完成：{payload.Count} 个文件 → {staging}");

        // ⑦ 关键文件先验一遍：包里连主程序都没有，就别去碰程序目录。
        //    与「完成后启动」用同一套定位口径（见 MainProgramLocator）：换了名字的下一代
        //    主 exe 也要认出来，否则 3.0 / 4.0 的包会被误判成"不完整"而整包中止。
        var stagedExe = MainProgramLocator.Find(staging, job.App.ExeName, out var stagedReason);
        if (stagedExe is null)
        {
            await Task.Run(() => TryDeleteDownloadedZip(downloaded, log), ct).ConfigureAwait(true);
            log.Write("安装包不完整：" + stagedReason);
            return Fail(job, log, ui, UpdateExitCode.ExtractFailed,
                $"安装包不完整：里面没有主程序（应以「{MainProgramLocator.NamePrefix}」开头的 exe）。" +
                "已中止更新，现有程序没有任何改动。");
        }

        // ⑧ 交给 Replacer：计划 → 备份 → 覆盖 → 关键文件校验 → 失败自动回滚。
        //    这条路径本来只用在资源包上，其实程序本体更需要它。
        ui.Status("正在替换文件…");
        ui.SetProgress(95);

        ReplaceOutcome? outcome = null;
        await Task.Run(() => outcome = Replacer.Apply(job, staging, targetDir, payload!, log), ct)
            .ConfigureAwait(true);

        if (outcome is null || !outcome.Ok)
        {
            await Task.Run(() => TryDeleteDownloadedZip(downloaded, log), ct).ConfigureAwait(true);
            return Fail(job, log, ui, UpdateExitCode.ReplaceFailed,
                outcome?.Message ?? "替换文件失败（已尝试回滚）");
        }

        await Task.Run(() => TryDeleteDownloadedZip(downloaded, log), ct).ConfigureAwait(true);

        WriteResult(job, ok: true, stage: "done", message: "更新完成", backupDir: "");
        AppendAppLog(job, $"[update] 已更新到 {job.App.TargetVersion}（{job.Channel}）");

        // ⑧ 资源包：失败只记日志，主程序已经更新成功，不能反过来算失败
        if (job.Resources is not null && !string.IsNullOrWhiteSpace(job.Resources.Download.Url))
            await UpdateResourcesAsync(job, log, ui, ct).ConfigureAwait(true);

        // ⑨ 不自动重启：等用户在界面上点「完成」，再按复选框决定是否启动程序
        ui.Status("安装完成，请点击「完成」。");
        ui.SetProgress(100);

        log.Write("更新成功");
        return UpdateExitCode.Success;
    }

    /// <summary>资源包（<c>assets\</c>）单独更新：失败不回滚主程序，只记一笔。</summary>
    private static async Task UpdateResourcesAsync(UpdateJob job, JobLog log, IUpdateUi ui, CancellationToken ct)
    {
        var resources = job.Resources!;

        try
        {
            ui.Status($"正在更新资源包 {resources.Version}…");
            log.Write($"开始更新资源包 {resources.Version}");

            var zipPath = Path.Combine(job.Paths.WorkDir, "resources.zip");
            var (downloaded, _, error) =
                await Downloader.DownloadAsync(resources.Download, zipPath, log, null, ct).ConfigureAwait(true);

            if (downloaded is null)
            {
                log.Write("资源包下载失败（主程序已更新，本次跳过资源）：" + error);
                return;
            }

            if (!string.IsNullOrWhiteSpace(resources.Download.Sha256))
            {
                var actual = await Task.Run(() => Hashing.ComputeFileSha256(downloaded), ct).ConfigureAwait(true);
                if (!Hashing.Sha256Equals(resources.Download.Sha256, actual))
                {
                    log.Write("资源包校验失败，本次跳过资源更新");
                    return;
                }
            }

            var staging = Path.Combine(job.Paths.WorkDir, "resources");
            ResetDirectory(staging);

            List<string>? payload = null;
            string? extractError = null;

            await Task.Run(() =>
            {
                payload = PayloadExtractor.Extract(downloaded, staging, job, log, out extractError);
            }, ct).ConfigureAwait(true);

            if (payload is null)
            {
                await Task.Run(() => TryDeleteDownloadedZip(downloaded, log), ct).ConfigureAwait(true);
                log.Write("资源包解压失败，本次跳过资源更新：" + extractError);
                return;
            }

            await Task.Run(() => TryDeleteDownloadedZip(downloaded, log), ct).ConfigureAwait(true);

            ReplaceOutcome? outcome = null;
            await Task.Run(() => outcome = Replacer.Apply(job, staging, resources.InstallDir, payload!, log), ct)
                .ConfigureAwait(true);

            if (outcome is null || !outcome.Ok)
            {
                log.Write("资源包替换失败：" + (outcome?.Message ?? "未知原因"));
                return;
            }

            // ★ 先回写版本号再通知：不回写的话主程序下次检查仍按「没装过」处理，
            //   于是每次都会提示同一个资源包，点了也白点（装了却不认）。
            WriteResourcesVersion(job, resources.Version, log);

            NotifyResources(resources.NotifyEvent, log);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Write("更新资源包时出错（忽略）：" + ex);
        }
    }

    /// <summary>
    /// 把已装好的资源包版本写回主程序的 <c>settings.json</c>（键 <c>resources_version</c>）。
    ///
    /// <para>数据根从 <see cref="JobPaths.AppLog"/> 的目录反推（就是主程序的 <c>_paths.Root</c>）：
    /// 主程序可能因为程序目录不可写而把数据放在 <c>%LOCALAPPDATA%</c>，只有它能准确告诉我们。
    /// 此时主程序已被关闭（替换阶段之前就杀了），不存在并发写。</para>
    ///
    /// <para>只改这一个键，其余键（含主程序保留的未知键）原样写回；任何失败只记日志 ——
    /// 版本号没写回去最多下次再提示一次，不能反过来把一次成功的资源更新算成失败。</para>
    /// </summary>
    private static void WriteResourcesVersion(UpdateJob job, string version, JobLog log)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            log.Write("资源包版本回写跳过：任务里没有版本号");
            return;
        }

        try
        {
            var dataRoot = Path.GetDirectoryName(job.Paths.AppLog ?? "");
            if (string.IsNullOrWhiteSpace(dataRoot))
            {
                log.Write("资源包版本回写跳过：任务里没有 app.log 路径，无法定位数据目录");
                return;
            }

            var settingsPath = Path.Combine(dataRoot, "settings.json");
            if (!File.Exists(settingsPath))
            {
                log.Write("资源包版本回写跳过：没有 settings.json（" + settingsPath + "）");
                return;
            }

            if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settingsPath))
                is not System.Text.Json.Nodes.JsonObject root)
            {
                log.Write("资源包版本回写跳过：settings.json 不是 JSON 对象");
                return;
            }

            root["resources_version"] = version;
            UpdateJson.Write(settingsPath, root);
            log.Write($"已回写 resources_version = {version}");
        }
        catch (Exception ex)
        {
            log.Write("资源包版本回写失败（忽略）：" + ex.Message);
        }
    }

    /// <summary>资源替换完 Set 一下命名事件，让仍在运行的主程序热刷新（程序已退出时自然失败，忽略）。</summary>
    private static void NotifyResources(string? eventName, JobLog log)
    {
        if (string.IsNullOrWhiteSpace(eventName)) return;

        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out var handle))
            {
                using (handle) handle.Set();
                log.Write("已通知运行中的主程序热刷新资源");
            }
        }
        catch (Exception ex)
        {
            log.Write("通知资源刷新失败（忽略）：" + ex.Message);
        }
    }

    /// <summary>
    /// 清空 <c>--target</c>：只保留根目录下的 settings / plugins 两个文件夹，
    /// 其余文件和文件夹递归删除 —— 新包解压后就是一份完全干净的程序目录。
    /// </summary>
    private static bool ClearTarget(string targetDir, JobLog log)
    {
        var target = Path.GetFullPath(targetDir);
        if (!Directory.Exists(target))
        {
            log.Write("目标目录不存在：" + target);
            return false;
        }

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "settings", "plugins" };
        var deletedFiles = 0;
        var deletedDirs = 0;

        foreach (var entry in Directory.EnumerateFileSystemEntries(target))
        {
            var name = Path.GetFileName(entry);
            if (keep.Contains(name))
            {
                log.Write("保留用户数据：" + entry);
                continue;
            }

            try
            {
                if (Directory.Exists(entry))
                {
                    deletedFiles += DeleteDirectoryTree(entry);
                    deletedDirs++;
                }
                else
                {
                    DeleteFile(entry);
                    deletedFiles++;
                }
            }
            catch (Exception ex)
            {
                log.Write($"清理失败：{entry} → {ex.Message}");
                return false;
            }
        }

        log.Write($"已清理目标目录：删除 {deletedFiles} 个文件、{deletedDirs} 个文件夹（保留 settings / plugins）");
        return true;
    }

    private static int DeleteDirectoryTree(string dir)
    {
        var files = 0;

        // ★ 目录也会带 ReadOnly（OneDrive 托管的桌面 / 部分解压工具都会留这个属性），
        //   而 Directory.Delete 遇到只读目录是直接抛 "Access to the path is denied" 的 ——
        //   以前只清了文件的属性，就死在这一步（DeveloperTool\runtimes\win-x64\native）。
        ClearReadOnly(dir);

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            DeleteFile(file);
            files++;
        }

        foreach (var sub in Directory.EnumerateDirectories(dir))
            files += DeleteDirectoryTree(sub);

        DeleteDirectory(dir);
        return files;
    }

    private static void DeleteDirectory(string dir)
    {
        // OneDrive 同步引擎、杀毒软件、索引服务常常只"按住"几百毫秒：
        // 一次失败不代表删不掉，退避重试几次，别让一次握手没成功把整个更新判死。
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                ClearReadOnly(dir);
                Directory.Delete(dir, recursive: false);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception) when (attempt < 4 && IsTransientDeleteError(dir))
            {
                Thread.Sleep(200 * (attempt + 1));
            }
        }
    }

    private static void DeleteFile(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // 只读文件（例如从某些压缩包解出来的）先恢复属性，否则 Delete 会被拒绝
                ClearReadOnly(path);
                File.Delete(path);
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception) when (attempt < 4 && IsTransientDeleteError(path))
            {
                Thread.Sleep(200 * (attempt + 1));
            }
        }
    }

    /// <summary>重试的判据：还"存在"就说明是占用 / 属性问题，值得再等一会儿。</summary>
    private static bool IsTransientDeleteError(string path) =>
        File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// 去掉 ReadOnly。★ 文件和**目录**都要清 —— 目录带只读属性时 Directory.Delete 会报
    /// AccessDenied，而 OneDrive 桌面里的文件夹常年是 ReadOnly + ReparsePoint。
    /// </summary>
    private static void ClearReadOnly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                info.Attributes &= ~FileAttributes.ReadOnly;
            }
            else if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }
        catch
        {
            // 清不掉就让后面真正的删除动作去报错，别在这里把现场掩盖掉
        }
    }

    /// <summary>
    /// 覆盖 <c>--target</c> 之前强杀仍在运行的主程序。
    ///
    /// 下载和校验都在主程序**活着**的时候完成 —— 只有替换这一步需要独占程序目录里的文件，
    /// 所以"关程序"要留到最后一刻，而不是一开头就等它退出。
    ///
    /// 按进程名遍历 <see cref="Process.GetProcessesByName(string)"/> 并逐个 <see cref="Process.Kill()"/>，
    /// 每次 Kill 后 <see cref="Process.WaitForExit(int)"/>；返回后由调用方 <see cref="Task.Delay(int)"/> 等文件句柄释放。
    /// </summary>
    private static bool KillRunningApp(UpdateJob job, JobLog log)
    {
        var names = new List<string>();

        var configured = Path.GetFileNameWithoutExtension(job.App.ExeName ?? "");
        if (!string.IsNullOrWhiteSpace(configured)) names.Add(configured);

        // 程序改名前后都覆盖，避免配置里的 exe 名与实际进程对不上
        names.Add("Class Daily Land");
        names.Add("Class Daily Land 2");

        var uniqueNames = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var killed = 0;

        foreach (var name in uniqueNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (Exception ex)
            {
                log.Write($"按名字查找主程序 {name} 失败：{ex.Message}");
                continue;
            }

            foreach (var proc in processes)
            {
                using (proc)
                {
                    try
                    {
                        if (proc.HasExited) continue;

                        proc.Kill();
                        var exited = proc.WaitForExit(3000);
                        killed++;
                        log.Write($"已强杀主程序进程：{name}（PID {proc.Id}），WaitForExit(3000)={exited}");
                    }
                    catch (Exception ex)
                    {
                        log.Write($"强杀主程序 {name}（PID {proc.Id}）失败：{ex.Message}");
                    }
                }
            }
        }

        log.Write($"关闭主程序：共结束 {killed} 个进程");

        foreach (var name in uniqueNames)
        {
            try
            {
                var remaining = Process.GetProcessesByName(name);
                if (remaining.Length == 0) continue;

                foreach (var proc in remaining) proc.Dispose();
                log.Write($"仍有主程序进程在运行：{name}");
                return false;
            }
            catch (Exception ex)
            {
                log.Write($"复查主程序 {name} 失败（按已关闭处理）：{ex.Message}");
            }
        }

        return true;
    }

    /// <summary>
    /// 用户点「完成」且勾选了自动运行时调用：启动更新后的主程序。
    ///
    /// <para>路径只由 --target（job.App.InstallDir）决定，绝不能用 AppContext.BaseDirectory
    /// —— 更新器运行在 %Temp% 的副本里。</para>
    ///
    /// <para>★ 文件名**不写死**：主程序叫 <c>Class Daily Land 2.exe</c>，下一代会是 …3 / …4，
    /// 而更新器的文件名恒为 Updater.exe、不会跟着改。统一交给
    /// <see cref="MainProgramLocator"/> 按「Class Daily Land」前缀在安装目录里找，
    /// 这样以后主程序改名也不必再动更新器。</para>
    /// </summary>
    internal static bool LaunchApp(UpdateJob job, JobLog log, out string error)
    {
        error = "";

        var target = job.App.InstallDir?.Trim() ?? "";
        if (target.Length == 0)
        {
            error = "更新任务里没有安装目录（--target）";
            log.Write("启动主程序失败：" + error);
            return false;
        }

        var exe = MainProgramLocator.Find(target, job.App.ExeName, out var reason);
        if (exe is null)
        {
            error = $"安装目录里找不到主程序（应以「{MainProgramLocator.NamePrefix}」开头的 exe）：{reason}";
            log.Write("启动主程序失败：" + error);
            return false;
        }

        // 多份命中 / 走了前缀匹配时留一条痕迹，方便对"到底启动了哪一个"有据可查
        if (reason.Length > 0) log.Write("[启动] " + reason);

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = target,
                UseShellExecute = true,
            });
            log.Write("已启动主程序：" + exe);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            log.Write("启动主程序失败：" + ex);
            return false;
        }
    }

    private static int Fail(UpdateJob job, JobLog log, IUpdateUi ui, int code, string message)
    {
        log.Write($"失败（{UpdateExitCode.Describe(code)}，退出码 {code}）：{message}");

        WriteResult(job, ok: false, stage: "failed",
            message: $"{UpdateExitCode.Describe(code)}：{message}", backupDir: "");

        AppendAppLog(job, $"[update] 失败：{UpdateExitCode.Describe(code)} —— {message}");
        ui.Fail($"{UpdateExitCode.Describe(code)}：{message}");

        return code;
    }

    private static void WriteResult(UpdateJob job, bool ok, string stage, string message, string backupDir)
    {
        try
        {
            UpdateJson.Write(job.Paths.Result, new LastUpdateResult
            {
                JobId = job.JobId,
                From = job.App.CurrentVersion,
                To = job.App.TargetVersion,
                Ok = ok,
                Stage = stage,
                Message = message,
                FinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                BackupDir = backupDir,
                Consumed = false,
            });
        }
        catch (Exception)
        {
            // 结果文件写不进去也要继续：剩下的步骤比这份记录重要
        }
    }

    private static void AppendAppLog(UpdateJob job, string line)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(job.Paths.AppLog)) return;

            var dir = Path.GetDirectoryName(job.Paths.AppLog);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            File.AppendAllText(job.Paths.AppLog,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}",
                System.Text.Encoding.UTF8);
        }
        catch
        {
            // 见类注释：留痕失败不影响更新
        }
    }

    private static void ResetDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* 删不掉就让后面的覆盖写兜住 */ }

        Directory.CreateDirectory(path);
    }

    private static bool IsSafeInstallTarget(string? installDir, string? workDir, out string error)
    {
        error = "";

        if (string.IsNullOrWhiteSpace(installDir))
        {
            error = "更新任务里的安装目录为空（--target）。";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(installDir);
        }
        catch (Exception ex)
        {
            error = "安装目录不合法：" + ex.Message;
            return false;
        }

        var temp = Path.GetTempPath();
        var work = string.IsNullOrWhiteSpace(workDir) ? "" : Path.GetFullPath(workDir!);

        if (full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            (work.Length > 0 && full.StartsWith(work, StringComparison.OrdinalIgnoreCase)))
        {
            error = "解压目标不能是 %Temp% / 更新器工作目录：" + full;
            return false;
        }

        if (!Directory.Exists(full))
        {
            error = "安装目录不存在：" + full;
            return false;
        }

        return true;
    }

    private static void TryDeleteDownloadedZip(string zipPath, JobLog log)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(zipPath)) return;

                File.SetAttributes(zipPath, FileAttributes.Normal);
                File.Delete(zipPath);
                log.Write("已删除下载的临时包：" + zipPath);
                return;
            }
            catch (Exception ex)
            {
                log.Write($"删除临时包失败（第 {attempt + 1} 次）：{ex.Message}");
                Thread.Sleep(500);
            }
        }

        log.Write("临时包仍然被占用，交给退出清理流程处理：" + zipPath);
    }

    private static bool IsDiskFull(IOException ex)
    {
        const int ErrorDiskFull = unchecked((int)0x80070070);
        const int ErrorHandleDiskFull = unchecked((int)0x80070027);
        return ex.HResult == ErrorDiskFull || ex.HResult == ErrorHandleDiskFull;
    }
}
