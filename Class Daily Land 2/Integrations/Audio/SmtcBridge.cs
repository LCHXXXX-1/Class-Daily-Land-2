using ClassDailyLand2.Core;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace ClassDailyLand2.App.Integrations.Audio;

/// <summary>一次 SMTC 采样结果。<see cref="Revision"/> 全局单调递增，变化表示封面文件换过了。</summary>
public sealed record MediaInfo(string Title, string Artist, bool Playing, int Revision, string? ArtPath)
{
    public bool HasContent => !string.IsNullOrWhiteSpace(Title);
}

/// <summary>
/// Windows 媒体会话（SMTC）桥 —— <b>直接调用 WinRT 系统 API</b>。
///
/// <para><b>为什么不再起独立进程做轮询</b>：旧实现常驻一个脚本进程，每秒打印一行 JSON。
/// 它带来三个不可控因素：</para>
/// <list type="number">
///   <item><b>脚本可能根本起不来</b>：组策略 / 安全软件拦掉脚本运行时（例如禁止 <c>Add-Type</c>）时，
///         进程一启动就退出，而调用方每秒重试一次 —— 表现成"每秒一个进程"，CPU、句柄、日志全部失控；</item>
///   <item><b>多一层进程就多一层状态</b>：封面靠脚本写文件、序号靠脚本自己数，
///         脚本重启后序号归零，宿主"按序号缓存封面"会串成上一首的封面；</item>
///   <item><b>上课期间反复启停</b>时，每次都要付一次进程创建 + 运行时初始化的代价。</item>
/// </list>
///
/// <para>本项目目标框架是 <c>net10.0-windows10.0.19041.0</c>，CsWinRT 投影随 SDK 一起提供，
/// <c>Windows.Media.Control</c> 可以直接用：不需要额外依赖、不需要 P/Invoke、不需要子进程。
/// 改成<b>事件驱动</b>之后，换歌 / 播放暂停由系统回调；封面由宿主自己写盘，
/// 序号由宿主发放（<see cref="NewRevision"/>，全局单调，永不回退）。</para>
///
/// <para>生命周期：<see cref="Start"/> 是异步初始化的入口，重复调用安全（有在途标志与失败冷却）；
/// <see cref="Stop"/> 退订并释放会话；<see cref="Dispose"/> 等价于 Stop。</para>
/// </summary>
public sealed class SmtcBridge : IDisposable
{
    /// <summary>初始化失败后的冷却时间：避免调用方每秒重试、把日志刷成一片。</summary>
    static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);

    /// <summary>封面体积上限（8MB）：异常素材不至于把内存打爆。</summary>
    const long MaxArtBytes = 8L * 1024 * 1024;

    /// <summary>全局单调序号：跨实例、跨启停都不回退，宿主按它缓存封面就不会串图。</summary>
    static int _revisionSeed;

    static int NewRevision() => Interlocked.Increment(ref _revisionSeed);

    readonly string _dir;
    readonly Logger _log;

    /// <summary>系统媒体会话管理器（一个进程只有一个）。</summary>
    GlobalSystemMediaTransportControlsSessionManager? _manager;

    volatile GlobalSystemMediaTransportControlsSession? _session;

    int _generation;
    volatile bool _running;
    bool _initializing;
    DateTime _retryAtUtc = DateTime.MinValue;

    /// <summary>当前曲目的 "标题|歌手"：变了才换封面、换序号。</summary>
    string _lastKey = "";
    int _revision;

    /// <summary>采样串行化：事件可能连发（换歌与播放状态同时变），重叠会写两次封面。</summary>
    int _refreshing;
    bool _refreshAgain;

    public SmtcBridge(string directory, Logger log)
    {
        _dir = directory;
        _log = log;
        try { Directory.CreateDirectory(_dir); } catch { /* 建不出来在写封面时再报 */ }
        CleanupLegacyScripts();
    }

    /// <summary>封面文件路径（宿主读它建 BitmapImage）。</summary>
    public string ArtPath => Path.Combine(_dir, "art.png");

    public bool Running => _running;

    /// <summary>系统是否提供该 API：需要 Windows 10 1809（17763）及以上。</summary>
    public static bool Available => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

    /// <summary>每采样到一次就回调（<b>在线程池线程</b>，调用方自己切 UI 线程）。</summary>
    public event Action<MediaInfo>? Sampled;

    // ————————————————————— 启停 —————————————————————

    /// <summary>
    /// 启动（异步初始化）。返回 true 表示本次真的发起了初始化 —— 调用方据此只记一条日志，
    /// 而不是每秒喊一次"启动"（冷却/在途时这里返回 false，且不开新任务）。
    /// </summary>
    public bool Start()
    {
        if (_running || _initializing || !Available) return false;
        if (DateTime.UtcNow < _retryAtUtc) return false;   // 冷却中：静默跳过

        _initializing = true;
        var generation = ++_generation;

        // ★ 走 Task.Run 而不是直接 `_ = InitAsync(...)`：WinRT 的 RequestAsync 在返回
        //   Task 之前有一段**同步**激活开销（实测 200ms 上下），直接调会落在调用方线程上。
        //   调用方是"每秒 tick 的 UI 线程"，那 200ms 就是启动瞬间可见的一次卡顿。
        _ = Task.Run(() => InitAsync(generation));
        return true;
    }

    async Task InitAsync(int generation)
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                .AsTask().ConfigureAwait(false);

            if (generation != _generation) return;   // 初始化期间被 Stop 了

            _manager = manager;
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            _running = true;
            _log.Info("媒体桥：已接管系统媒体会话（WinRT 事件驱动，无子进程）");

            AttachSession(SafeCurrentSession());
        }
        catch (Exception ex)
        {
            // 失败就进冷却：调用方每秒调 Start 也只会在 5 分钟后重试一次
            _retryAtUtc = DateTime.UtcNow + RetryAfterFailure;
            _log.Warn($"媒体桥初始化失败（{RetryAfterFailure.TotalMinutes:0} 分钟内不再重试）：" +
                      $"{ex.GetType().Name}：{ex.Message}");
        }
        finally
        {
            // ★ 必须无条件清：初始化途中被 Stop() 打断时 generation 已经变了，
            //   若这里跟着条件跳过，_initializing 会永久停在 true —— 于是"进教室时正好在
            //   初始化"这一下之后，桥就再也起不来了（Start 被这个标志挡住）。
            //   这个标志只是"别开第二个初始化"，而 Start 的入口判断已经保证不会有第二个。
            _initializing = false;
        }
    }

    public void Stop()
    {
        if (!_running && _manager is null && _session is null) return;

        _running = false;
        _generation++;              // 让在途初始化作废
        DetachSession();

        if (_manager is not null)
        {
            try { _manager.CurrentSessionChanged -= OnCurrentSessionChanged; }
            catch { /* 会话管理器归系统管，退订失败不影响后续 */ }
            _manager = null;
        }

        _log.Info("媒体桥：已释放系统媒体会话");
    }

    public void Dispose() => Stop();

    // ————————————————————— 会话订阅 —————————————————————

    GlobalSystemMediaTransportControlsSession? SafeCurrentSession()
    {
        try { return _manager?.GetCurrentSession(); }
        catch { return null; }
    }

    void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender,
                                 CurrentSessionChangedEventArgs args)
    {
        if (!_running) return;
        AttachSession(SafeCurrentSession());
    }

    void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        DetachSession();
        _session = session;

        if (session is null)
        {
            // 没有会话（没开播放器）：主动推一条空采样，让界面走"停止 N 秒后收起"的规则
            Publish("", "", false);
            return;
        }

        try
        {
            session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        }
        catch (Exception ex)
        {
            _log.Trace("媒体桥订阅会话事件失败：" + ex.Message);
        }

        _ = RefreshAsync();     // 新会话先取一次当前状态
    }

    void DetachSession()
    {
        var session = _session;
        _session = null;
        if (session is null) return;
        try { session.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
        try { session.PlaybackInfoChanged -= OnPlaybackInfoChanged; } catch { }
    }

    void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender,
                                  MediaPropertiesChangedEventArgs args) => _ = RefreshAsync();

    void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender,
                               PlaybackInfoChangedEventArgs args) => _ = RefreshAsync();

    // ————————————————————— 采样 —————————————————————

    async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
        {
            _refreshAgain = true;      // 合并连发事件：当前这次跑完再补一次
            return;
        }

        try
        {
            do
            {
                _refreshAgain = false;
                await FetchOnceAsync().ConfigureAwait(false);
            }
            while (_refreshAgain);
        }
        catch (Exception ex)
        {
            _log.Trace("媒体桥采样异常：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    async Task FetchOnceAsync()
    {
        var session = _session;
        if (session is null)
        {
            Publish("", "", false);
            return;
        }

        string title;
        string artist;
        var playing = false;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync().AsTask().ConfigureAwait(false);
            title = (props?.Title ?? "").Trim();
            artist = (props?.Artist ?? "").Trim();

            var playback = session.GetPlaybackInfo();
            playing = playback?.PlaybackStatus
                      == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            // 换歌才换封面：同一首暂停/播放不重复读缩略图
            var key = title + "|" + artist;
            var keyChanged = key != _lastKey;
            if (keyChanged)
            {
                // ★ 顺序不能反：先把封面读出来写进文件，再换序号、再回调。
                //   反过来（先换序号）会有一瞬间"新序号 + 旧封面"，宿主按序号缓存之后
                //   这一首就再也不会重新加载封面了。
                var art = await ReadThumbnailAsync(props).ConfigureAwait(false);
                WriteArt(art);
                _lastKey = key;
                _revision = NewRevision();
            }
        }
        catch (Exception ex)
        {
            // 会话可能在取属性的一瞬间被关掉（播放器退出）：按"没有内容"处理即可
            _log.Trace("媒体桥读取会话失败：" + ex.Message);
            Publish("", "", false);
            return;
        }

        Publish(title, artist, playing);
    }

    /// <summary>
    /// 把缩略图读成字节数组。用 <see cref="DataReader"/> 而不是 <c>AsStreamForRead</c>：
    /// 后者在 .NET 5+ 里要额外引 System.Runtime.WindowsRuntime，这里没必要。
    /// </summary>
    static async Task<byte[]?> ReadThumbnailAsync(
        GlobalSystemMediaTransportControlsSessionMediaProperties? props)
    {
        var thumb = props?.Thumbnail;
        if (thumb is null) return null;

        try
        {
            var stream = await thumb.OpenReadAsync().AsTask().ConfigureAwait(false);
            if (stream is null) return null;

            var size = stream.Size;
            if (size == 0 || size > MaxArtBytes) return null;

            using (stream)
            using (var reader = new DataReader(stream))
            {
                await reader.LoadAsync((uint)size).AsTask().ConfigureAwait(false);
                var bytes = new byte[size];
                reader.ReadBytes(bytes);
                reader.DetachStream();      // 流交给外层 using 关，别让 reader 代劳
                return bytes;
            }
        }
        catch
        {
            return null;   // 缩略图拿不到就只显示文字
        }
    }

    void WriteArt(byte[]? bytes)
    {
        try
        {
            var path = ArtPath;
            if (bytes is null || bytes.Length == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            // 先写 .tmp 再改名：读的一侧（AudioService / 媒体卡）永远拿不到半张图
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Trace("媒体桥写封面失败：" + ex.Message);
        }
    }

    void Publish(string title, string artist, bool playing)
    {
        bool hasArt;
        try { hasArt = File.Exists(ArtPath); } catch { hasArt = false; }

        var info = new MediaInfo(title, artist, playing, _revision, hasArt ? ArtPath : null);
        try { Sampled?.Invoke(info); }
        catch (Exception ex) { _log.Trace("媒体桥回调异常：" + ex.Message); }
    }

    // ————————————————————— 播放/暂停 —————————————————————

    /// <summary>切换播放/暂停（异步，不阻塞调用方）。</summary>
    public void TogglePlayPause()
    {
        var session = _session;
        if (session is null) return;
        _ = ToggleAsync(session);
    }

    async Task ToggleAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("媒体桥切换播放失败：" + ex.Message);
        }
    }

    // ————————————————————— 旧实现的残留 —————————————————————

    /// <summary>
    /// 删掉旧版（脚本轮询）在数据目录里留下的两个脚本文件。
    /// 不删也无害，但它们会让下次排查的人以为"这里还在跑脚本"。
    /// </summary>
    void CleanupLegacyScripts()
    {
        foreach (var name in new[] { "poll.ps1", "toggle.ps1" })
        {
            try
            {
                var path = Path.Combine(_dir, name);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { /* 删不掉就算了 */ }
        }
    }
}
