namespace ClassDailyLand2.Core;

/// <summary>
/// 全局版本号与部署配置的唯一真源：发版只改这一处。
/// 主程序、安装器、插件 IDE 都直接读这里的常量；
/// 文件属性（Version / FileVersion / ProductVersion）由仓库根的
/// <c>Directory.Build.props</c> 用正则从本文件读出，不要再在 csproj 里另写一遍。
/// </summary>
public static class VersionInfo
{
    public const string Version = "1.9.10";

    /// <summary>主更新源（version.json）：GitHub 的 update 分支，原链接直连。</summary>
    public const string VersionUrl =
        "https://raw.githubusercontent.com/LCHXXXX-1/Class-Daily-Land-2/update/version.json";

    /// <summary>备用更新源：走 github.com 的 /raw/ 路径（同一个仓库，换条路试试）。</summary>
    public const string VersionUrlFallback =
        "https://github.com/LCHXXXX-1/Class-Daily-Land-2/raw/update/version.json";

    // ———————————————————— 插件市场 ————————————————————
    //
    // 索引与安装包都放在 GitHub 的 plugins 分支上，不依赖任何服务器：
    //   · 主源 raw.githubusercontent（原链接直连），备源 github.com/raw（同仓库的另一条路）；
    //   · 索引里的 path 是相对路径，主备源共用同一条记录 —— 换域名不用改索引。
    //
    // ★ github.com/.../raw/ 会 302 到 raw.githubusercontent.com，
    //   HttpClient 必须 AllowAutoRedirect（MarketClient 里已开）。

    /// <summary>插件市场索引（主源）。</summary>
    public const string MarketIndexUrl =
        "https://raw.githubusercontent.com/LCHXXXX-1/Class-Daily-Land-2/plugins/index.json";

    /// <summary>插件市场索引（备用源）。</summary>
    public const string MarketIndexUrlFallback =
        "https://github.com/LCHXXXX-1/Class-Daily-Land-2/raw/plugins/index.json";

    /// <summary>安装包相对路径的拼接根（与主源对应）。</summary>
    public const string MarketRawRoot =
        "https://raw.githubusercontent.com/LCHXXXX-1/Class-Daily-Land-2/plugins/";

    /// <summary>安装包相对路径的拼接根（与备用源对应）。</summary>
    public const string MarketRawRootFallback =
        "https://github.com/LCHXXXX-1/Class-Daily-Land-2/raw/plugins/";

    /// <summary>主程序 exe 文件名。</summary>
    public const string ExeName = "Class Daily Land 2.exe";

    /// <summary>更新器所在子目录（程序目录下）。</summary>
    public const string UpdaterDir = "Update";

    /// <summary>资源包目录（程序目录下）。</summary>
    public const string AssetsDir = "assets";
}
