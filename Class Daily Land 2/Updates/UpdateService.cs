using ClassDailyLand2.Core;
using ClassDailyLand2.Core.Managers;
using ClassDailyLand2.Core.Storage;
using ClassDailyLand2.UpdateContract;
using System.IO.Compression;
using System.Net.Http;

namespace ClassDailyLand2.App.Updates;

/// <summary>
/// 检查更新的编排：拉 version.json → 校验 → 比版本 → 产出 <see cref="UpdateOffer"/>；
/// 用户点「立即更新」时启动**预复制**到 %Temp% 的更新器（检查阶段就并行复制好了）。
///
/// 两个进程的分工：
///   · 本类（主程序）负责"发现 + 询问 + 起更新器"，全程在设置窗口里给反馈；
///   · 更新器负责"下载 + 解压 + 备份 + 替换 + 拉起"，替换前才强杀主程序。
/// </summary>
public sealed class UpdateService
{
    readonly SettingsManager _settings;
    readonly DataPaths _paths;
    readonly Action<string>? _log;

    int _inFlight;

    /// <summary>检查更新时预复制好的更新器 exe（%Temp%\CDL_UpdateTemp\Updater.exe）。</summary>
    string? _preparedUpdaterExe;

    /// <summary>预复制目录名（%Temp% 下）。更新器收尾时会把整个目录删掉。</summary>
    const string PreparedUpdaterFolderName = "CDL_UpdateTemp";

    public UpdateService(SettingsManager settings, DataPaths paths, Action<string>? log = null)
    {
        _settings = settings;
        _paths = paths;
        _log = log;
    }

    /// <summary>
    /// 按设置里的「更新源」排出尝试顺序，去重去空。
    /// <list type="bullet">
    ///   <item><c>auto</c>：jsDelivr 镜像优先，失败/没有就换 GitHub raw</item>
    ///   <item><c>github</c>：只走 GitHub raw</item>
    ///   <item><c>gitee</c>：历史值，现在同样指向 GitHub（镜像源），保留只为兼容旧配置</item>
    /// </list>
    /// 顺序即优先级：<see cref="UpdateSources.FetchAsync"/> 就是按这个顺序逐个试的。
    /// </summary>
    static string[] BuildVersionUrls(string preference)
    {
        var preferred = (preference ?? "").Trim().ToLowerInvariant();
        var order = preferred switch
        {
            // 更新只走 GitHub 原链接：raw.githubusercontent 优先，失败再试 github.com/raw
            "github" => new[] { VersionInfo.VersionUrl, VersionInfo.VersionUrlFallback },
            // gitee：历史值，保留兼容，同样指向 GitHub 原链接
            "gitee" => new[] { VersionInfo.VersionUrl, VersionInfo.VersionUrlFallback },
            _ => new[] { VersionInfo.VersionUrl, VersionInfo.VersionUrlFallback },
        };

        var list = new List<string>();
        foreach (var url in order)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            if (list.Any(x => string.Equals(x, url, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(url.Trim());
        }
        return list.ToArray();
    }

    /// <summary>最近一次检查结果（关于页据此渲染）。</summary>
    public UpdateStatus Status { get; private set; } = UpdateStatus.Idle;

    /// <summary>状态变化（UI 订阅它刷新按钮与 InfoBar）。</summary>
    public event Action<UpdateStatus>? StatusChanged;

    /// <summary>当前要跟踪的通道（stable / beta）。</summary>
    public string Channel =>
        string.Equals(_settings.Str("update_channel"), "beta", StringComparison.OrdinalIgnoreCase) ? "beta" : "stable";

    // ─────────────────────────── 检查 ───────────────────────────

    /// <summary>
    /// 检查更新。<paramref name="silent"/> = true 时"已最新/失败"只写日志不改 UI 状态（启动检查用）。
    /// 并发调用会直接返回上一次的结果（按钮连点 5 次只发 1 个请求）。
    /// </summary>
    /// <param name="userInitiated">
    /// 用户主动点「检查更新」。此时**不应用**「稍后再说」的跳过记录 —— 他就是在问"有没有新版本"，
    /// 藏着不给看等于把这个按钮变成摆设（旧行为：关一次弹窗之后，手动检查永远显示"已是最新"）。
    /// 启动自动检查仍然遵守跳过记录。
    /// </param>
    public async Task<UpdateStatus> CheckAsync(bool silent = false, CancellationToken ct = default,
                                               bool forceOffer = false, bool userInitiated = false)
    {
        if (Interlocked.Exchange(ref _inFlight, 1) == 1)
        {
            _log?.Invoke("检查更新正在进行中，忽略本次调用");
            return Status;
        }

        // 声明提到 try 外面：finally 要统一收尾观察它（下面有解释）
        Task<string?>? prepareTask = null;

        try
        {
            // 顺手清上次换出来的独立临时更新器目录（CDL_UpdateTemp-xxxx，只有固定目录
            // 被占用时才会生成，之后没人清）—— 启动时的静默检查也会走到这里。
            CleanupStalePreparedDirs();

            // 用户主动检查时：网络请求与"把 Update\ 整目录复制到 %Temp%"并行做。
            // 两边都完成才亮出「立即更新」，这样点下去只是启动 temp 里的副本 —— 界面秒开。
            prepareTask = silent ? null : PrepareUpdaterAsync(ct);

            if (!silent) SetStatus(UpdateStage.Checking, "正在检查更新…", clear: true);

            // 每次检查都按当前设置重排：用户改了更新源不必重启
            var urls = BuildVersionUrls(_settings.Str("update_source"));
            var (file, source, servedUrl, error) = await UpdateSources.FetchAsync(urls, ct).ConfigureAwait(false);

            if (file is null)
            {
                var message = string.IsNullOrWhiteSpace(error) ? "无法连接更新源" : error;
                _log?.Invoke($"检查更新失败：{message}");
                if (!silent) SetStatus(UpdateStage.Failed, message);
                // 静默失败也要把上一轮的 offer 清掉：否则关于页会拿旧结果渲染，
                // ApplyAsync / ReinstallLatestAsync 还会读到过期的资源包与版本信息。
                else Status = new UpdateStatus(UpdateStage.Failed, message, DateTime.Now, null, null, message);
                return Status;
            }

            // ★ 兜底源必须是「真正没成功的那个」，不是偏好序里的第二个：
            //   主源超时、备源顶上时，按位置取会把成功的那颗源当成兜底 —— 等于没有兜底。
            var primaryUrl = string.IsNullOrWhiteSpace(servedUrl) ? (urls.Count() > 0 ? urls[0] : "") : servedUrl;
            var fallbackUrl = urls.FirstOrDefault(u => !string.Equals(u, primaryUrl, StringComparison.OrdinalIgnoreCase))
                              ?? primaryUrl;

            var channel = Channel;
            var local = AppVersion.Value;

            // ── 程序本体 ──
            // forceOffer：重装场景。远端版本 ≤ 本机也照常给 offer —— 重装就是"同版本再装一遍"。
            var appBlock = string.Equals(channel, "beta", StringComparison.OrdinalIgnoreCase)
                ? file.Beta
                : file.Stable;
            var appOffer = BuildOffer(appBlock, channel, UpdateKind.App, source, primaryUrl, fallbackUrl, local,
                includeSameVersion: forceOffer, log: _log);

            // 被「稍后再说」跳过的版本不再自动提示，除非它是强制更新（重装 / 用户主动检查时也不跳）
            if (!forceOffer && !userInitiated && appOffer is not null && !appOffer.IsMandatory &&
                string.Equals(_settings.Str("update_skipped_version"), appOffer.Version.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                _log?.Invoke($"跳过版本 {appOffer.Version}（用户点过稍后再说，启动检查不再提示；手动检查仍会显示）");
                appOffer = null;
            }

            // ── 资源包（独立判定：没装过就当作 0.0.0，只要远端有就提示） ──
            var installedResources = SemVer.ParseOrZero(_settings.Str("resources_version"));
            var resourcesOffer = BuildOffer(file.Resources, "resources", UpdateKind.Resources, source, primaryUrl, fallbackUrl, installedResources, log: _log);

            var now = DateTime.Now;
            var hasAny = appOffer is not null || resourcesOffer is not null;

            if (hasAny)
            {
                // 等预复制收尾：复制失败就别亮「立即更新」，否则点下去只会失败
                if (prepareTask is not null && await prepareTask.ConfigureAwait(false) is null)
                {
                    const string prepareError = "更新器准备失败：无法把 Update 目录复制到临时目录，暂时不能更新。";
                    _log?.Invoke(prepareError);
                    SetStatus(UpdateStage.Failed, prepareError);
                    return Status;
                }

                var text = appOffer is not null
                    ? $"发现新版本 {appOffer.Version}（{appOffer.ReleaseDate}）"
                    : $"已是最新 {local}；资源包 {resourcesOffer!.Version} 可更新";
                if (appOffer is not null && resourcesOffer is not null)
                    text += $" · 资源包 {resourcesOffer.Version}";
                if (appOffer?.IsMandatory == true) text += " · 强制更新";

                SetStatus(UpdateStage.Available, text, appOffer, resourcesOffer);
            }
            else
            {
                if (!silent) SetStatus(UpdateStage.UpToDate, $"已是最新 {local}（检查于 {now:HH:mm}）");
                // 静默路径同样清掉上一轮的 offer：状态里不该同时出现「已是最新」和一条旧 offer
                else Status = new UpdateStatus(UpdateStage.UpToDate, $"已是最新 {local}", now, null, null, null);
            }

            // last_update_check 只在成功时写：失败不该覆盖上一次成功的时间（关于页要展示它）
            try
            {
                _settings.Set("last_update_check", now.ToString("yyyy-MM-dd HH:mm:ss"), broadcast: false);
            }
            catch { /* 落盘失败不影响本次结果 */ }

            return Status;
        }
        catch (OperationCanceledException)
        {
            if (!silent) SetStatus(UpdateStage.Idle, "");
            return Status;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"检查更新异常：{ex}");
            if (!silent) SetStatus(UpdateStage.Failed, ex.Message);
            else Status = new UpdateStatus(UpdateStage.Failed, ex.Message, DateTime.Now, null, null, ex.Message);
            return Status;
        }
        finally
        {
            // ★ prepareTask 只在"有更新"分支被 await：无更新 / 拉取失败 / 中途抛异常时
            //   它可能被取消成 Faulted，却没有任何人观察 —— 未观察的取消任务在调试器里
            //   会炸、日志里也查不到。这里补一次观察（只记日志，不影响返回值）。
            if (prepareTask is not null)
            {
                _ = prepareTask.ContinueWith(
                    t => _log?.Invoke("更新器预复制失败：" +
                                      (t.Exception?.GetBaseException().Message ?? "未知原因")),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            Interlocked.Exchange(ref _inFlight, 0);
        }
    }

    /// <summary>
    /// 校验一块更新信息并组装 <see cref="UpdateOffer"/>；不满足条件返回 null。
    ///
    /// <para><b>为什么要把拒绝原因写进日志</b>：这一层的拒绝是**静默**的 —— 发版时漏写
    /// sha256、download_url 少个 https、版本号写成「1.8.8.1-hotfix」之类，客户端只会
    /// 显示「已是最新」，日志里一行可疑记录都没有，等于把发布事故吞掉。所以每条拒绝都带上
    /// 通道名与具体原因（只记日志，不改变返回值）。</para>
    /// </summary>
    static UpdateOffer? BuildOffer(object? block, string channel, UpdateKind kind, string source,
                                   string primaryUrl, string fallbackUrl, SemVer baseline,
                                   bool includeSameVersion = false, Action<string>? log = null)
    {
        string version, releaseDate, downloadUrl, sha256;
        List<string> changelog;
        bool mandatory;
        long size = 0;

        // 只记日志、不改返回值：调用方照旧按 null 处理
        UpdateOffer? Reject(string why)
        {
            log?.Invoke($"[更新] {channel} 通道被忽略：{why}");
            return null;
        }

        switch (block)
        {
            case RemoteChannel app:
                if (string.IsNullOrWhiteSpace(app.Version)) return Reject("远端没有写 version");
                version = app.Version.Trim();
                releaseDate = app.ReleaseDate ?? "";
                downloadUrl = app.DownloadUrl ?? "";
                sha256 = app.Sha256 ?? "";
                changelog = app.Changelog;
                mandatory = app.IsMandatory;
                break;

            case RemoteResourceChannel res:
                if (string.IsNullOrWhiteSpace(res.Version)) return Reject("远端没有写 version");
                version = res.Version.Trim();
                releaseDate = res.ReleaseDate ?? "";
                downloadUrl = res.DownloadUrl ?? "";
                sha256 = res.Sha256 ?? "";
                changelog = res.Changelog;
                mandatory = res.IsMandatory ?? false;
                break;

            default:
                // 这个通道压根没写（beta 块常常没有）——正常情况，不记日志
                return null;
        }

        if (!SemVer.TryParse(version, out var ver)) return Reject($"版本号「{version}」不是合法版本号");

        if (!downloadUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Reject($"download_url 不是 http(s) 地址：「{downloadUrl}」");

        // 哈希缺失/格式错 = 这条更新没法安全安装，直接不当作"有更新"
        if (!Hashing.LooksLikeSha256(sha256)) return Reject("sha256 缺失或不是 64 位十六进制");

        // 正常升级：远端必须比本机新。重装（includeSameVersion）例外 —— 同版本也要给 offer。
        // 这条是"确实没有新版本"，不是发布配置错了，不记日志。
        if (!includeSameVersion && ver <= baseline) return null;

        return new UpdateOffer(kind, channel, ver, releaseDate, changelog, mandatory,
            downloadUrl, sha256, size, source, primaryUrl, "", fallbackUrl);
    }

    /// <summary>用户点「稍后再说」：记住这个版本，下次检查不再提示（除非它是强制更新）。</summary>
    public void SkipVersion(UpdateOffer offer)
    {
        if (offer is null) return;
        try
        {
            _settings.Set("update_skipped_version", offer.Version.ToString(), broadcast: true);
            _log?.Invoke($"已跳过版本 {offer.Version}");
        }
        catch (Exception ex)
        {
            _log?.Invoke("记录跳过版本失败：" + ex.Message);
        }
    }

    void SetStatus(UpdateStage stage, string message, UpdateOffer? app = null, UpdateOffer? resources = null, bool clear = false)
    {
        var status = new UpdateStatus(stage, message, DateTime.Now, app, resources, null);
        if (clear) status = status with { App = null, Resources = null };
        Status = status;
        StatusChanged?.Invoke(status);
    }

    // ─────────────────────────── 预复制更新器 ───────────────────────────

    /// <summary>
    /// 把 <c>Update\</c> 整目录复制到 <c>%Temp%\CDL_UpdateTemp</c>，返回 Updater.exe 的完整路径。
    ///
    /// 检查更新时与网络请求**并行**执行；点「立即更新」时直接启动这个副本，
    /// 省掉"临时目录 + 复制 + 启动"那几百毫秒，窗口就是秒开的。
    /// 失败返回 null（调用方据此压住「立即更新」按钮）。
    /// </summary>
    public async Task<string?> PrepareUpdaterAsync(CancellationToken ct = default)
    {
        try
        {
            // 更新器组件可能压根不在（1.8.3 的包就漏了 Update\）：先补，再复制
            await RepairUpdaterIfMissingAsync(ct).ConfigureAwait(false);

            var prepared = await Task.Run(() => CopyUpdaterToTemp(ct), ct).ConfigureAwait(false);
            _preparedUpdaterExe = prepared;
            return prepared;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke("准备更新器失败：" + ex.Message);
            _preparedUpdaterExe = null;
            return null;
        }
    }

    /// <summary>
    /// 更新器组件自愈：安装目录里没有 <c>Update\Updater.exe</c> 时，从**更新包**里把它捞回来。
    ///
    /// 为什么需要：更新器自己就是"更新"的执行者，缺了它「立即更新 / 重装」都只能报错，
    /// 用户没有任何自救入口（1.8.3 发包时漏了 Update\，所有装上的客户端就卡死在
    /// 「更新器准备失败：无法把 Update 目录复制到临时目录」）。所以这里补一条兜底：
    /// 缺了就按检查更新同一套源顺序拉 version.json，把对应通道的包下下来，
    /// 只解出 <c>Update/</c> 下的条目写进安装目录，然后照常预复制。
    ///
    /// 只在缺失时才走这条路，正常用户一行都不会多花。
    /// </summary>
    async Task RepairUpdaterIfMissingAsync(CancellationToken ct)
    {
        var target = UpdateEnvironment.PrimaryUpdaterPath;
        if (File.Exists(target)) return;

        _log?.Invoke("更新器缺失：" + target + "，尝试从更新包补回");

        try
        {
            var urls = BuildVersionUrls(_settings.Str("update_source"));
            var (file, _, _, error) = await UpdateSources.FetchAsync(urls, ct).ConfigureAwait(false);
            if (file is null)
            {
                _log?.Invoke("更新器自愈放弃：拿不到 version.json（" + error + "）");
                return;
            }

            var block = string.Equals(Channel, "beta", StringComparison.OrdinalIgnoreCase)
                ? file.Beta
                : file.Stable;

            if (block is null || string.IsNullOrWhiteSpace(block.DownloadUrl))
            {
                _log?.Invoke("更新器自愈放弃：version.json 里没有可用的下载地址");
                return;
            }

            var bytes = await DownloadBytesAsync(block.DownloadUrl, ct).ConfigureAwait(false);

            // ★ 自愈是"往安装目录写可执行文件"的路径，必须 fail-closed：
            //   缺 sha256 或被改成非 64 位十六进制一律放弃（与 BuildOffer 同一口径）。
            //   旧写法"有就校验、没有照装"，等于给更新源劫持留了后门。
            if (!Hashing.LooksLikeSha256(block.Sha256))
            {
                _log?.Invoke("更新器自愈放弃：version.json 没有提供完整 sha256");
                return;
            }
            {
                var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                if (!Hashing.Sha256Equals(block.Sha256, actual))
                {
                    _log?.Invoke("更新器自愈放弃：更新包 sha256 不匹配");
                    return;
                }
            }

            var count = ExtractUpdaterEntries(bytes, UpdateEnvironment.InstallDir, out var extractError);
            if (count < 0)
                _log?.Invoke("更新器自愈放弃：" + extractError);
            else
                _log?.Invoke(count > 0
                    ? $"更新器自愈完成：补回 {count} 个文件"
                    : @"更新器自愈放弃：包里没有 Update\ 目录");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke("更新器自愈失败：" + ex.Message);
        }
    }

    /// <summary>自愈下载上限：真实包远小于此，超出即视为异常源（zip 炸弹/劫持灌数据）。</summary>
    const long SelfHealMaxBytes = 256L * 1024 * 1024;

    static async Task<byte[]> DownloadBytesAsync(string url, CancellationToken ct)
    {
        // ★ 与提权侧 JobGuard 同口径：https 必须（回环 http 只留给本地演练）
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) ||
            !(u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)))
            throw new InvalidOperationException("自愈下载只允许 https（或回环 http）地址：" + url);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ClassDailyLand2-Updater/1.0");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // 旧写法 ReadAsByteArrayAsync 无上限：恶意/劫持源返回超大响应直接把内存打爆
        if (response.Content.Headers.ContentLength is long len && len > SelfHealMaxBytes)
            throw new InvalidOperationException($"更新包声称过大（{len} 字节），已拒绝");

        await using var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (total > SelfHealMaxBytes)
                throw new InvalidOperationException("更新包实际字节数超出上限，已中止下载");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// 从更新包里只解出更新器（<c>Update/</c> 下的条目）。返回补回的文件数，-1 = 包不可信（error 给原因）；
    /// 返回 -1 时安装目录保证未被改动（解包与校验全在 %Temp% 暂存目录里完成）。
    /// 兼容两种包：标准包（条目带 <c>Update/</c> 前缀）和单独的更新器包（条目是平铺的）。
    ///
    /// ★ 这里曾经是手写解压循环里唯一没接 <see cref="SafeRelativePath"/> 的旁路：
    ///   <c>Update/../../evil.dll</c> 能直接写出安装目录。现在与 PayloadExtractor 同闸门：
    ///   逐条 TryNormalize + 落盘前 IsInside 二次校验 + 条目/总解压量上限，并且整体是
    ///   "全绿才落盘"的两段式，不再边验边写。
    /// </summary>
    static int ExtractUpdaterEntries(byte[] zipBytes, string installDir, out string? error)
    {
        error = null;
        // ★ 整包先解到 %Temp% 里的暂存目录，全部条目通过四道闸门之后才一次性搬进
        //   安装目录的 Update\。原来 root 直接就是线上 Update\、边验边写：任何一条中途
        //   拒绝（穿越条目 / 体积超限）都会留下"前几个文件已覆盖、后面还是旧的"的混装更新器，
        //   而调用方读到的只是一句"整包放弃"；紧接着 CopyUpdaterToTemp 就把这个半新半旧的
        //   目录当完好副本复制去提权运行 —— 恰恰是 fail-closed 想挡住的那一步。
        //   顺带：包里没有 Update\ 时也不再在安装目录建出一个空 Update 文件夹。
        var staging = Path.Combine(Path.GetTempPath(),
            "CDL_SelfHeal-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            return ExtractAndStage(zipBytes, staging, installDir, out error);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { /* 暂存目录残留无害 */ }
        }
    }

    /// <summary>
    /// 解包到暂存目录并逐条校验，全绿才拷进安装目录的 Update\。
    /// 返回补回的文件数：0 = 包里没有 Update\ 目录，-1 = 整包不可信（此时安装目录分毫未动）。
    /// </summary>
    static int ExtractAndStage(byte[] zipBytes, string staging, string installDir, out string? error)
    {
        error = null;
        using var stream = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        // ★ tar/bsdtar 打出来的条目名带 "./" 前缀（"./Update/Updater.exe"），
        //   不先削掉它，"Update/" 就永远对不上，整个自愈会被静默跳过。
        static string Normalize(string raw)
        {
            var name = raw.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            return name;
        }

        var prefixed = zip.Entries.Any(e =>
            Normalize(e.FullName).StartsWith("Update/", StringComparison.OrdinalIgnoreCase));

        var root = Path.GetFullPath(staging);
        Directory.CreateDirectory(root);

        const long MaxEntryBytes = 64L * 1024 * 1024;
        long totalWritten = 0;
        var written = 0;
        foreach (var entry in zip.Entries)
        {
            var name = Normalize(entry.FullName);
            if (prefixed)
            {
                const string prefix = "Update/";
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                name = name[prefix.Length..];
            }

            if (name.Length == 0 || name.EndsWith("/", StringComparison.Ordinal)) continue;

            // 第一道闸：纯字符串归一化（拒 .. / 盘符 / 数据流 / 保留名）
            if (!SafeRelativePath.TryNormalize(name, out var rel, out var why))
            {
                error = $"更新包里存在非法条目「{entry.FullName}」（{why}），整包放弃";
                return -1;
            }

            // 第二道闸：拼接后的绝对路径必须仍在 Update\ 之内
            var dest = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!SafeRelativePath.IsInside(root, dest))
            {
                error = $"更新包里存在穿越条目「{entry.FullName}」，整包放弃";
                return -1;
            }

            // zip 炸弹防护：单条目与总量上限
            if (entry.Length > MaxEntryBytes || totalWritten + entry.Length > SelfHealMaxBytes)
            {
                error = $"更新包条目「{entry.FullName}」解压体积超限，整包放弃";
                return -1;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using (var src = entry.Open())
            using (var dst = File.Create(dest))
            {
                src.CopyTo(dst);
                totalWritten += dst.Length;   // 用实际落盘字节数（entry.Length 是头部声明值，可被伪造）
                written++;

                // 声明值造假时（头部写小、实际解压巨大）在落盘后立刻截断判定
                if (dst.Length > MaxEntryBytes || totalWritten > SelfHealMaxBytes)
                {
                    error = $"更新包条目「{entry.FullName}」实际解压体积超限，整包放弃";
                    return -1;
                }
            }
        }

        if (written == 0) return 0;   // 包里没有 Update\：安装目录一个字节都不碰

        // ── 整包已验完，这时才允许往线上 Update\ 写 ──
        var live = Path.GetFullPath(Path.Combine(installDir, UpdateEnvironment.NewUpdaterDir));
        try
        {
            Directory.CreateDirectory(live);
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                var target = Path.GetFullPath(Path.Combine(live, Path.GetRelativePath(root, file)));
                if (!SafeRelativePath.IsInside(live, target))   // 暂存目录里也不该出现穿越名
                    throw new IOException("暂存目录里存在异常条目：" + file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            error = "把更新器写进安装目录失败：" + ex.Message;
            return -1;
        }

        return written;
    }

    string? CopyUpdaterToTemp(CancellationToken ct)
    {
        var sourceDir = Path.Combine(UpdateEnvironment.InstallDir, UpdateEnvironment.NewUpdaterDir);
        var sourceExe = Path.Combine(sourceDir, UpdateEnvironment.UpdaterExeName);

        if (!File.Exists(sourceExe))
        {
            _log?.Invoke(@"没有找到 Update\Updater.exe，跳过预复制");
            return null;
        }

        var targetDir = Path.Combine(Path.GetTempPath(), PreparedUpdaterFolderName);

        // 复制前强制清空：新旧文件混在一起 = 拿半个旧更新器去替换程序。
        // 上次的更新器可能还在运行 / 文件被占用，所以删除失败时逐个文件再清一遍。
        ForceResetDirectory(targetDir);

        try
        {
            CopyUpdaterFiles(sourceDir, targetDir, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 固定目录仍被占用（例如上一个更新器没退干净）：换一个全新的临时目录再复制，
            // 保证「立即更新」不会因为一个删不掉的 temp 文件而永远不可用。
            _log?.Invoke("覆盖临时更新器失败，改用独立临时目录：" + ex.Message);

            targetDir = Path.Combine(Path.GetTempPath(),
                PreparedUpdaterFolderName + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(targetDir);
            CopyUpdaterFiles(sourceDir, targetDir, ct);
        }

        var preparedExe = Path.Combine(targetDir, UpdateEnvironment.UpdaterExeName);
        if (!File.Exists(preparedExe)) return null;

        _log?.Invoke("更新器已预复制：" + preparedExe);
        return preparedExe;
    }

    /// <summary>
    /// 清掉过期的"独立临时更新器目录"（<c>CDL_UpdateTemp-xxxx</c>）。
    ///
    /// <para>固定目录 <c>CDL_UpdateTemp</c> 每次预复制都会 ForceResetDirectory，
    /// 但因为被占用而临时换出来的带后缀目录谁都不管 —— 跨会话只增不减。
    /// 24 小时这个阈值很保守：正在跑的更新器绝不会用到前一天复制出来的目录。</para>
    /// </summary>
    void CleanupStalePreparedDirs()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), PreparedUpdaterFolderName);
            var parent = Path.GetDirectoryName(root);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;

            foreach (var dir in Directory.EnumerateDirectories(parent, PreparedUpdaterFolderName + "-*"))
            {
                if ((DateTime.Now - Directory.GetLastWriteTime(dir)).TotalHours < 24) continue;
                try { Directory.Delete(dir, recursive: true); }
                catch { /* 还被占用就下次检查时再试 */ }
            }
        }
        catch { /* 清理失败绝不能影响检查更新本身 */ }
    }

    /// <summary>
    /// 强制清空目标目录：先整目录删除，失败就逐个文件（去掉只读属性）再删；
    /// 最后无论如何都保证目录存在，让后面的覆盖复制至少有落点。
    /// </summary>
    void ForceResetDirectory(string targetDir)
    {
        try
        {
            if (File.Exists(targetDir))
            {
                File.SetAttributes(targetDir, FileAttributes.Normal);
                File.Delete(targetDir);
            }
            else if (Directory.Exists(targetDir))
            {
                Directory.Delete(targetDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke("清理旧的临时更新器失败，改为逐个删除：" + ex.Message);

            try
            {
                if (Directory.Exists(targetDir))
                {
                    foreach (var file in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            File.SetAttributes(file, FileAttributes.Normal);
                            File.Delete(file);
                        }
                        catch (Exception fileEx)
                        {
                            _log?.Invoke("删除临时文件失败（稍后覆盖）：" + file + " → " + fileEx.Message);
                        }
                    }
                }
            }
            catch (Exception walkEx)
            {
                _log?.Invoke("遍历旧临时目录失败（稍后覆盖）：" + walkEx.Message);
            }
        }

        Directory.CreateDirectory(targetDir);
    }

    /// <summary>把整个 Update 目录复制到临时目录；目标文件被占用时稍等重试一次。</summary>
    static void CopyUpdaterFiles(string sourceDir, string targetDir, CancellationToken ct)
    {
        // 框架依赖的更新器是一整坨文件（exe + 依赖 dll + deps.json + runtimeconfig.json），必须整目录搬
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();

            var relative = Path.GetRelativePath(sourceDir, file);
            var destination = Path.Combine(targetDir, relative);

            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            if (File.Exists(destination))
            {
                try { File.SetAttributes(destination, FileAttributes.Normal); }
                catch { /* 覆盖失败时下面会给出真正原因 */ }
            }

            try
            {
                File.Copy(file, destination, overwrite: true);
            }
            catch (IOException)
            {
                // 旧的更新器进程可能刚刚退出，给它一点时间释放文件句柄
                Thread.Sleep(300);
                File.Copy(file, destination, overwrite: true);
            }
        }
    }

    // ─────────────────────────── 启动更新器 ───────────────────────────

    /// <summary>
    /// 重新安装最新版本：**不比较版本号**，把最新的包重新下载并替换一遍。
    /// 给"程序文件疑似损坏 / 更新到一半断了 / 想要干净文件"的自救用 —— 正常升级别走这里。
    /// 手里没有 offer 时会先检查一次；两个源都不可达就失败。
    /// </summary>
    public async Task<UpdateLaunchResult> ReinstallLatestAsync(CancellationToken ct = default)
    {
        var offer = Status.App;
        if (offer is null)
        {
            _log?.Invoke("[重装] 手里没有版本信息，先检查一次（forceOffer：同版本也给 offer）");
            var status = await CheckAsync(silent: false, ct: ct, forceOffer: true).ConfigureAwait(false);
            offer = status.App;
        }

        if (offer is null)
            return UpdateLaunchResult.Fail("没能获取最新版本信息（检查失败或更新源上没有可用的包），无法重装");

        _log?.Invoke($"[重装] 重新安装 v{offer.Version}（本机 v{AppVersion.Current}，来自 {offer.Source}）");
        return await ApplyAsync(offer, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 用户点「立即更新」后调用：优先启动预复制好的副本（四个参数，秒开）；
    /// 没准备好就退回"补兜底地址 → 写 job.json → 复制更新器 → 启动"这条慢路径。
    /// 启动成功后主程序继续在后台运行，下载与解压由更新器完成，替换前才由更新器关闭主程序。
    /// </summary>
    public async Task<UpdateLaunchResult> ApplyAsync(UpdateOffer offer, CancellationToken ct = default)
    {
        if (offer is null) return UpdateLaunchResult.Fail("没有要安装的更新");

        if (!UpdateEnvironment.IsDirectoryWritable(UpdateEnvironment.InstallDir, out var writeError) &&
            !UpdateEnvironment.IsElevated)
        {
            // 不可写但没关系 —— 上面会以 runas 启动更新器；这里只是把日志写清楚
            _log?.Invoke($"安装目录不可写（{writeError}），将以管理员权限运行更新器");
        }

        // ── 快速路径：检查更新时已经预复制到 %Temp%\CDL_UpdateTemp ──
        //
        // ★ 快速路径的启动参数只有「下载地址 / sha256 / 安装目录 / exe 名」四个，
        //   资源包和备用下载地址都带不过去。原来无条件走快速路径，导致
        //   ① 资源包永远装不上（下次照样提示有资源包更新）；② 主源挂了不会用备用地址。
        //   所以：有资源包待装、或 offer 里带着**另一个**备用地址时，老老实实走 job.json 路径。
        //
        //   ★ 判断的是「有没有额外备用地址要带」，不是「缺不缺备用地址」。
        //     **目前 BuildOffer 恒传 ""，所以这条护栏不会触发**（快速路径正常生效）：
        //     备用地址是慢路径里现查另一源的 version.json 得到的（见下面第 2 步），
        //     查之前无从得知，留这个判断是为了将来把备用地址前移到 offer 里时自动生效。
        var pendingResources = Status.Resources is { } pendingRes &&
                               pendingRes.Version > SemVer.ParseOrZero(_settings.Str("resources_version"));
        var hasSeparateFallback = !string.IsNullOrWhiteSpace(offer.DownloadUrlFallback) &&
                                  !string.Equals(offer.DownloadUrlFallback, offer.DownloadUrl,
                                                 StringComparison.OrdinalIgnoreCase);

        var preparedExe = _preparedUpdaterExe;
        if (preparedExe is not null && File.Exists(preparedExe) && !pendingResources && !hasSeparateFallback)
        {
            var elevate = !UpdateEnvironment.IsElevated &&
                          !UpdateEnvironment.IsDirectoryWritable(UpdateEnvironment.InstallDir, out _);

            try
            {
                var startedPid = UpdateEnvironment.LaunchUpdater(
                    preparedExe, offer.DownloadUrl, offer.Sha256,
                    UpdateEnvironment.InstallDir, VersionInfo.ExeName, elevate);

                if (startedPid is null) return UpdateLaunchResult.Fail("更新器未能启动");

                _log?.Invoke($"更新器已启动（快速路径，PID {startedPid}）：{preparedExe}");
                UpdateEnvironment.AppendAppLog(Path.Combine(_paths.Root, "app.log"),
                    $"[update] 开始更新到 {offer.Version}（{offer.Channel}），更新器 PID {startedPid}");

                return UpdateLaunchResult.Success(preparedExe, startedPid ?? 0);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return UpdateLaunchResult.Fail("已取消（用户拒绝了管理员授权）");
            }
            catch (Exception ex)
            {
                _log?.Invoke("快速路径启动更新器失败，改用 job.json 路径：" + ex.Message);
            }
        }

        var jobId = DateTime.Now.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N")[..6];
        var workDir = Path.Combine(Path.GetTempPath(), "ClassDailyLand2.Update", jobId);
        Directory.CreateDirectory(workDir);

        // ★ 慢路径上任何一步失败都要把这次的任务目录删掉：原来只有更新器跑成功才用得上
        //   它，中途失败（复制更新器 / 写 job.json / 用户在 UAC 上点了否 / 起不来）
        //   就原地留一个目录 —— %Temp%\ClassDailyLand2.Update 只增不减。
        UpdateLaunchResult FailSlow(string message)
        {
            try { Directory.Delete(workDir, recursive: true); }
            catch { /* 可能被占用或已被更新器接管：删不掉就留着，别盖住真正的错误提示 */ }
            return UpdateLaunchResult.Fail(message);
        }

        // 1) 更新器复制到 temp（避开「替换时锁住自己」）
        var updaterExe = UpdateEnvironment.StageUpdater(
            UpdateEnvironment.InstallDir, workDir, out var stageError);
        if (updaterExe is null)
            return FailSlow(stageError ?? "更新器准备失败");

        // 2) 补下载兜底地址：另一源的 version.json 里可能写的是 GitHub 的包地址
        var download = offer.DownloadUrl;
        var downloadFallback = offer.DownloadUrlFallback;
        if (string.IsNullOrWhiteSpace(downloadFallback) || downloadFallback == download)
        {
            var (other, _) = await UpdateSources
                .TryGetDownloadUrlAsync(offer.FallbackVersionJsonUrl, offer.Channel, ct)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(other) && !string.Equals(other, download, StringComparison.OrdinalIgnoreCase))
                downloadFallback = other;
        }

        // 3) 组装 job.json
        var job = new UpdateJob
        {
            Schema = UpdateJob.CurrentSchema,
            JobId = jobId,
            Action = JobAction.Update,
            Channel = offer.Channel,
            CreatedAt = DateTime.Now.ToString("o"),
            App = new JobApp
            {
                ExeName = VersionInfo.ExeName,
                InstallDir = UpdateEnvironment.InstallDir,
                Pid = Environment.ProcessId,
                CurrentVersion = AppVersion.Current,
                TargetVersion = offer.Version.ToString(),
                Mandatory = offer.IsMandatory,
            },
            Download = new JobDownload
            {
                Url = download,
                UrlFallback = downloadFallback,
                Sha256 = offer.Sha256,
                Size = offer.Size,
            },
            Paths = new JobPaths
            {
                WorkDir = workDir,
                AppLog = Path.Combine(_paths.Root, "app.log"),
            },
        };

        // 资源包一起带上（若有）—— 更新器按需处理，没有就跳过
        if (Status.Resources is { } res && res.Version > SemVer.ParseOrZero(_settings.Str("resources_version")))
        {
            job.Resources = new JobResources
            {
                Version = res.Version.ToString(),
                Download = new JobDownload
                {
                    Url = res.DownloadUrl,
                    UrlFallback = res.DownloadUrlFallback,
                    Sha256 = res.Sha256,
                    Size = res.Size,
                },
                InstallDir = Path.Combine(UpdateEnvironment.InstallDir, VersionInfo.AssetsDir),
                NotifyEvent = "Local\\ClassDailyLand2.Update.Resources.v1",
            };
        }

        job.Normalize();

        var jobPath = Path.Combine(workDir, "job.json");
        try
        {
            UpdateJson.Write(jobPath, job);
        }
        catch (Exception ex)
        {
            return FailSlow("写更新任务失败：" + ex.Message);
        }

        // 4) 启动（装在 Program Files 时要提权）
        var needElevate = !UpdateEnvironment.IsElevated &&
                          !UpdateEnvironment.IsDirectoryWritable(UpdateEnvironment.InstallDir, out _);

        int? pid;
        try
        {
            pid = UpdateEnvironment.LaunchUpdater(updaterExe, jobPath, job, needElevate);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return FailSlow("已取消（用户拒绝了管理员授权）");
        }
        catch (Exception ex)
        {
            return FailSlow("启动更新器失败：" + ex.Message);
        }

        if (pid is null) return FailSlow("更新器未能启动");

        _log?.Invoke($"更新已开始（目标 {offer.Version}），更新器 PID {pid}，任务文件 {jobPath}");
        UpdateEnvironment.AppendAppLog(Path.Combine(_paths.Root, "app.log"),
            $"[update] 开始更新到 {offer.Version}（{offer.Channel}），更新器 PID {pid}");

        return UpdateLaunchResult.Success(jobPath, pid ?? 0);
    }
}

/// <summary>更新结果文件（<c>last-update.json</c>）的读取与消费入口。</summary>
public static class LastUpdate
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClassDailyLand2", "last-update.json");

    public static LastUpdateResult? Read(string? path = null)
    {
        try
        {
            return UpdateJson.Read<LastUpdateResult>(path ?? DefaultPath);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>消费一次结果（标记 consumed=true 写回），返回给用户看的那句话；没有待消费的返回 null。</summary>
    public static string? Consume(out LastUpdateResult? result, string? path = null)
    {
        result = Read(path);
        if (result is null || result.Consumed) return null;

        var message = result.Ok
            ? $"已更新到 {result.To}（{result.FinishedAt}）"
            : (string.IsNullOrWhiteSpace(result.Message) ? "上次更新未完成" : result.Message);

        try
        {
            result.Consumed = true;
            UpdateJson.Write(path ?? DefaultPath, result);
        }
        catch { /* 只是标记，失败也不影响提示 */ }

        return message;
    }
}
