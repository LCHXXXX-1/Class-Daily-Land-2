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
    volatile string _lastKey = "";

    /// <summary>
    /// 当前已经成功写上封面的曲目 key。空串 = 当前这首的封面还没拿到。
    /// 换歌时播放器通常先报标题/歌手，缩略图要过几百毫秒才挂上会话 ——
    /// 所以不能只在 key 变化的那一次取图，没拿到就要在后续采样 / 短重试里继续取。
    /// </summary>
    volatile string _artKey = "";

    /// <summary>短重试链已经跑完仍没有封面的 key：免得无图歌曲每次暂停/播放都再排一轮。</summary>
    volatile string _artGaveUpKey = "";

    /// <summary>封面短重试链是否已在跑（0/1，Interlocked）。</summary>
    int _artRetryScheduled;

    /// <summary>换歌后封面还没就绪时的重试间隔（毫秒）：覆盖播放器把缩略图挂上会话的那段时间。</summary>
    static readonly int[] ArtRetryDelaysMs = { 150, 300, 600, 1200, 2000 };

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
        // 重启后对同一首歌也重新校验一次封面（封面文件被清掉 / 没拿到时能自愈）
        _artKey = "";
        _artGaveUpKey = "";
        Interlocked.Exchange(ref _artRetryScheduled, 0);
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
        string key;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync().AsTask().ConfigureAwait(false);
            title = (props?.Title ?? "").Trim();
            artist = (props?.Artist ?? "").Trim();

            var playback = session.GetPlaybackInfo();
            playing = playback?.PlaybackStatus
                      == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            key = title + "|" + artist;
            var keyChanged = key != _lastKey;

            if (keyChanged)
            {
                // 换歌：旧封面先作废（不然新歌会配上一首的图），序号换一个新的让界面立刻放下旧图；
                // 新封面拿到后会再换一次序号。
                _lastKey = key;
                _artKey = "";
                _artGaveUpKey = "";
                WriteArt(null);
                _revision = NewRevision();
            }

            // ★ 封面不能只在"key 变了的那一次"取：切歌瞬间播放器往往先更新标题/歌手，
            //   props.Thumbnail 还是 null（或流还是空的），几百毫秒后才挂上缩略图。
            //   以前把 key 记下就不再取 —— 表现就是「第一首有封面，后面全没有」。
            //   现在只要这首的封面还没拿到（_artKey != key），每次采样都再试；
            //   写盘成功之后才标记 _artKey 并换序号（宿主按序号缓存，顺序不能反）。
            if (title.Length > 0 && !string.Equals(_artKey, key, StringComparison.Ordinal))
            {
                var art = await ReadThumbnailAsync(props).ConfigureAwait(false);
                if (art is { Length: > 0 } && WriteArt(art))
                {
                    _artKey = key;
                    _revision = NewRevision();
                    _log.Trace($"[媒体] 封面已更新：{title}（{art.Length} 字节，revision {_revision}）");
                }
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

        // 封面还没着落：隔一会儿再取（播放器把缩略图挂上后不一定还会发事件）
        if (title.Length > 0
            && !string.Equals(_artKey, key, StringComparison.Ordinal)
            && !string.Equals(_artGaveUpKey, key, StringComparison.Ordinal))
            ScheduleArtRetry(key);
    }

    /// <summary>
    /// 封面短重试链：换歌后的一小段时间里反复触发采样，直到拿到缩略图 / 又换歌 / 桥被停掉 /
    /// 次数用完（标记 <see cref="_artGaveUpKey"/>，之后再遇到播放/暂停事件仍会单次尝试）。
    /// </summary>
    void ScheduleArtRetry(string key)
    {
        if (Interlocked.Exchange(ref _artRetryScheduled, 1) == 1) return;
        var generation = _generation;

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var delayMs in ArtRetryDelaysMs)
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    if (!_running || generation != _generation) return;
                    if (!string.Equals(_lastKey, key, StringComparison.Ordinal)) return;     // 已经换歌
                    if (string.Equals(_artKey, key, StringComparison.Ordinal)) return;       // 已经拿到

                    await RefreshAsync().ConfigureAwait(false);
                }

                if (_running && generation == _generation
                    && string.Equals(_lastKey, key, StringComparison.Ordinal)
                    && !string.Equals(_artKey, key, StringComparison.Ordinal))
                {
                    _artGaveUpKey = key;
                    _log.Trace($"[媒体] 封面重试后仍不可用：{key}");
                }
            }
            catch (Exception ex)
            {
                _log.Trace("媒体桥封面重试异常：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _artRetryScheduled, 0);
            }
        });
    }

    /// <summary>
    /// 把缩略图读成字节数组。用 <see cref="DataReader"/> 而不是 <c>AsStreamForRead</c>：
    /// 后者在 .NET 5+ 里要额外引 System.Runtime.WindowsRuntime，这里没必要。
    /// </summary>
    async Task<byte[]?> ReadThumbnailAsync(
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
                var loaded = await reader.LoadAsync((uint)size).AsTask().ConfigureAwait(false);
                if (loaded != size) return null;      // 没一次读全：先放弃这次，重试链会再来
                var bytes = new byte[(int)size];
                reader.ReadBytes(bytes);
                reader.DetachStream();      // 流交给外层 using 关，别让 reader 代劳
                return bytes;
            }
        }
        catch (Exception ex)
        {
            _log.Trace("媒体桥读取缩略图失败：" + ex.Message);
            return null;   // 缩略图拿不到就只显示文字，下次采样/重试再试
        }
    }

    bool WriteArt(byte[]? bytes)
    {
        try
        {
            var path = ArtPath;
            if (bytes is null || bytes.Length == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return true;
            }

            // 先写 .tmp 再改名：读的一侧（AudioService / 媒体卡）永远拿不到半张图
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            _log.Trace("媒体桥写封面失败：" + ex.Message);
            return false;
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

    /// <summary>上一首（异步，不阻塞调用方）。播放器不支持时只记一条 trace。</summary>
    public void SkipPrevious()
    {
        var session = _session;
        if (session is null) return;
        _ = SkipAsync(session, previous: true);
    }

    /// <summary>下一首（异步，不阻塞调用方）。</summary>
    public void SkipNext()
    {
        var session = _session;
        if (session is null) return;
        _ = SkipAsync(session, previous: false);
    }

    async Task SkipAsync(GlobalSystemMediaTransportControlsSession session, bool previous)
    {
        try
        {
            var ok = previous
                ? await session.TrySkipPreviousAsync().AsTask().ConfigureAwait(false)
                : await session.TrySkipNextAsync().AsTask().ConfigureAwait(false);
            // 返回 false = 播放器没声明支持这个按钮（例如直播源）：不报错，留条 trace 方便排查
            if (!ok) _log.Trace($"媒体桥切歌：播放器不支持「{(previous ? "上一首" : "下一首")}」");
        }
        catch (Exception ex)
        {
            _log.Warn($"媒体桥切歌（{(previous ? "上一首" : "下一首")}）失败：" + ex.Message);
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
