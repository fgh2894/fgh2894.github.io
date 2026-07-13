using System.IO;
using PCRefresh.Shared;

namespace PCRefresh.AgentDesktop.AgentCore;

public sealed class AgentScanService
{
    public ScanResult Scan(ScanRequest request)
    {
        var items = new[]
        {
            ScanKnownFolders(),
            ScanBrowserBookmarks(),
            ScanOutlook(),
            ScanChatRecords(),
            CreatePlaceholder("printers-network-drives", "打印机与网络驱动器映射", "系统配置", "后续通过脚本或手工恢复。")
        };

        return new ScanResult(
            Guid.NewGuid(),
            Environment.MachineName,
            request.TargetComputer,
            request.DomainUser,
            items.Sum(item => item.EstimatedBytes),
            items,
            []);
    }

    private static MigrationItem ScanKnownFolders()
    {
        var folders = UserKnownFolders.GetExisting();
        return new MigrationItem(
            "known-folders",
            "用户个人文件夹",
            "用户数据",
            MigrationPriority.Required,
            MigrationItemStatus.Pending,
            folders.Sum(item => GetDirectorySizeSafe(item.Path)),
            string.Join("；", folders.Select(item => $"{item.DisplayName}: {item.Path}")),
            "新电脑当前账号对应用户目录",
            "按当前登录账号实际使用的桌面、文档、下载、图片、音乐、视频路径迁移。");
    }

    private static MigrationItem ScanBrowserBookmarks()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var files = new[]
        {
            Path.Combine(local, "Google", "Chrome", "User Data", "Default", "Bookmarks"),
            Path.Combine(local, "Microsoft", "Edge", "User Data", "Default", "Bookmarks")
        }.Where(File.Exists).ToArray();

        return new MigrationItem(
            "browser-bookmarks",
            "浏览器收藏夹/书签",
            "用户数据",
            MigrationPriority.BestEffort,
            MigrationItemStatus.Pending,
            files.Sum(GetFileSizeSafe),
            string.Join("；", files),
            "新电脑浏览器用户配置目录",
            "仅迁移收藏夹/书签，不迁移浏览器密码。");
    }

    private static MigrationItem ScanOutlook()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new[]
        {
            Path.Combine(appData, "Microsoft", "Signatures"),
            Path.Combine(documents, "Outlook Files"),
            Path.Combine(local, "Microsoft", "Outlook")
        }.Where(Directory.Exists).ToArray();

        return new MigrationItem(
            "outlook-signatures-pst",
            "Outlook 数据",
            "用户数据",
            MigrationPriority.BestEffort,
            MigrationItemStatus.Pending,
            roots.Sum(GetDirectorySizeSafe),
            string.Join("；", roots),
            "新电脑 Outlook 相关目录",
            "迁移签名和 PST 文件；OST 缓存按设计不迁移。");
    }

    private static MigrationItem ScanChatRecords()
    {
        var roots = ChatAppLocations.GetExistingRoots();
        return new MigrationItem(
            "chat-records",
            "通讯软件聊天记录",
            "用户数据",
            MigrationPriority.BestEffort,
            MigrationItemStatus.Pending,
            roots.Sum(ChatAppLocations.EstimateMigratableBytesFast),
            string.Join("；", roots.Select(item => $"{item.DisplayName}: {item.Path}")),
            "新电脑当前账号下对应应用数据目录",
            "扫描微信、企业微信、飞书、钉钉当前账号聊天记录文件夹。");
    }

    private static MigrationItem CreatePlaceholder(string id, string name, string category, string message)
    {
        return new MigrationItem(
            id,
            name,
            category,
            MigrationPriority.Optional,
            MigrationItemStatus.Pending,
            0,
            "系统配置",
            "新电脑对应配置",
            message);
    }

    private static long GetDirectorySizeSafe(string path)
    {
        try { return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(GetFileSizeSafe); }
        catch { return 0; }
    }

    private static long GetFileSizeSafe(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }
}
