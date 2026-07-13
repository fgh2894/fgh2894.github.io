using System.IO;

namespace PCRefresh.AgentDesktop.AgentCore;

internal static class ChatAppLocations
{
    public sealed record ChatAppRoot(string AppKey, string DisplayName, string Path, string TargetRelativeRoot);

    public static IReadOnlyList<ChatAppRoot> GetExistingRoots()
    {
        var roots = GetCandidateRoots()
            .Where(item => Directory.Exists(item.Path))
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var selectedWeChat = SelectMostRecentWeChatRoot(roots.Where(item => item.AppKey.Equals("wechat", StringComparison.OrdinalIgnoreCase)));
        return roots
            .Where(item => !item.AppKey.Equals("wechat", StringComparison.OrdinalIgnoreCase))
            .Concat(selectedWeChat is null ? [] : [selectedWeChat])
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<ChatAppRoot> GetCandidateRoots()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var roots = new List<ChatAppRoot>
        {
            new("wechat", "微信", Path.Combine(documents, "WeChat Files"), Path.Combine("ChatApps", "WeChat", "Documents", "WeChat Files")),
            new("wechat", "微信", Path.Combine(profile, "Documents", "WeChat Files"), Path.Combine("ChatApps", "WeChat", "Documents", "WeChat Files")),
            new("wechat", "微信", Path.Combine(profile, "WeChat Files"), Path.Combine("ChatApps", "WeChat", "Documents", "WeChat Files")),
            new("wechat", "微信", Path.Combine(appData, "Tencent", "WeChat"), Path.Combine("ChatApps", "WeChat", "Roaming", "Tencent", "WeChat")),
            new("wechat", "微信", Path.Combine(local, "Tencent", "WeChat"), Path.Combine("ChatApps", "WeChat", "Local", "Tencent", "WeChat")),
            new("wechat", "微信", Path.Combine(appData, "Tencent", "xwechat"), Path.Combine("ChatApps", "WeChat", "Roaming", "Tencent", "xwechat")),
            new("wechat", "微信", Path.Combine(local, "Tencent", "xwechat"), Path.Combine("ChatApps", "WeChat", "Local", "Tencent", "xwechat")),

            new("wxwork", "企业微信", Path.Combine(documents, "WXWork"), Path.Combine("ChatApps", "WXWork", "Documents", "WXWork")),
            new("wxwork", "企业微信", Path.Combine(profile, "Documents", "WXWork"), Path.Combine("ChatApps", "WXWork", "Documents", "WXWork")),
            new("wxwork", "企业微信", Path.Combine(appData, "Tencent", "WXWork"), Path.Combine("ChatApps", "WXWork", "Roaming", "Tencent", "WXWork")),
            new("wxwork", "企业微信", Path.Combine(local, "Tencent", "WXWork"), Path.Combine("ChatApps", "WXWork", "Local", "Tencent", "WXWork")),

            new("feishu", "飞书", Path.Combine(appData, "LarkShell"), Path.Combine("ChatApps", "Feishu", "Roaming", "LarkShell")),
            new("feishu", "飞书", Path.Combine(appData, "Feishu"), Path.Combine("ChatApps", "Feishu", "Roaming", "Feishu")),
            new("feishu", "飞书", Path.Combine(local, "LarkShell"), Path.Combine("ChatApps", "Feishu", "Local", "LarkShell")),

            new("dingtalk", "钉钉", Path.Combine(appData, "DingTalk"), Path.Combine("ChatApps", "DingTalk", "Roaming", "DingTalk")),
            new("dingtalk", "钉钉", Path.Combine(local, "DingTalk"), Path.Combine("ChatApps", "DingTalk", "Local", "DingTalk"))
        };

        roots.AddRange(FindWeChatFilesOnFixedDrives());
        return roots
            .Where(item => !string.IsNullOrWhiteSpace(item.Path))
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static long EstimateMigratableBytesFast(ChatAppRoot root)
    {
        const int maxFiles = 5_000;
        long total = 0;
        var counted = 0;
        foreach (var file in EnumerateMigratableFiles(root.Path))
        {
            try
            {
                total += new FileInfo(file).Length;
                counted++;
                if (counted >= maxFiles)
                {
                    break;
                }
            }
            catch
            {
                // Ignore files that disappear or cannot be read during scanning.
            }
        }

        return total;
    }

    public static IEnumerable<string> EnumerateMigratableFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current);
            }
            catch
            {
                files = [];
            }

            foreach (var file in files)
            {
                if (!IsExcludedChatPath(file))
                {
                    yield return file;
                }
            }

            IEnumerable<string> directories;
            try
            {
                directories = Directory.EnumerateDirectories(current);
            }
            catch
            {
                directories = [];
            }

            foreach (var directory in directories)
            {
                if (!IsExcludedChatPath(directory))
                {
                    pending.Push(directory);
                }
            }
        }
    }

    private static ChatAppRoot? SelectMostRecentWeChatRoot(IEnumerable<ChatAppRoot> roots)
    {
        var candidates = new List<(ChatAppRoot Root, DateTime LastActivityUtc)>();
        foreach (var root in roots)
        {
            foreach (var candidate in ExpandWeChatRoot(root))
            {
                candidates.Add((candidate, GetLastActivityUtc(candidate.Path)));
            }
        }

        return candidates
            .OrderByDescending(item => item.LastActivityUtc)
            .ThenBy(item => item.Root.Path.Length)
            .Select(item => item.Root)
            .FirstOrDefault();
    }

    private static IEnumerable<ChatAppRoot> ExpandWeChatRoot(ChatAppRoot root)
    {
        if (IsXWeChatRoot(root.Path))
        {
            yield return root;
            yield break;
        }

        var accountDirectories = GetWeChatAccountDirectories(root.Path);
        if (accountDirectories.Count == 0)
        {
            yield return root;
            yield break;
        }

        foreach (var accountDirectory in accountDirectories)
        {
            var accountName = Path.GetFileName(accountDirectory.TrimEnd('\\'));
            yield return new ChatAppRoot(root.AppKey, $"{root.DisplayName} - {accountName}", accountDirectory, Path.Combine(root.TargetRelativeRoot, accountName));
        }
    }

    private static IReadOnlyList<string> GetWeChatAccountDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root)
                .Where(IsWeChatAccountDirectory)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static bool IsWeChatAccountDirectory(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return name.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("WeChat_", StringComparison.OrdinalIgnoreCase)
            || Directory.Exists(Path.Combine(path, "FileStorage"))
            || Directory.Exists(Path.Combine(path, "Msg"));
    }

    private static bool IsXWeChatRoot(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return name.Equals("xwechat", StringComparison.OrdinalIgnoreCase)
            || Directory.Exists(Path.Combine(path, "ilink"))
            || Directory.Exists(Path.Combine(path, "storage"));
    }

    private static DateTime GetLastActivityUtc(string path)
    {
        var latest = DateTime.MinValue;
        try
        {
            latest = Directory.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return latest;
        }

        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((path, 0));
        var visited = 0;
        while (pending.Count > 0 && visited < 300)
        {
            var (current, depth) = pending.Dequeue();
            visited++;
            try
            {
                latest = Max(latest, Directory.GetLastWriteTimeUtc(current));
            }
            catch { }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current).Take(40); } catch { files = []; }
            foreach (var file in files)
            {
                try { latest = Max(latest, File.GetLastWriteTimeUtc(file)); } catch { }
            }

            if (depth >= 3)
            {
                continue;
            }

            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(current).Take(40); } catch { directories = []; }
            foreach (var directory in directories)
            {
                if (!IsExcludedChatPath(directory))
                {
                    pending.Enqueue((directory, depth + 1));
                }
            }
        }

        return latest;
    }

    private static DateTime Max(DateTime left, DateTime right) => left >= right ? left : right;

    private static IEnumerable<ChatAppRoot> FindWeChatFilesOnFixedDrives()
    {
        foreach (var drive in DriveInfo.GetDrives().Where(item => item.DriveType == DriveType.Fixed && item.IsReady))
        {
            foreach (var directory in EnumerateDirectoriesLimited(drive.RootDirectory.FullName, maxDepth: 5))
            {
                if (LooksLikeWeChatFilesRoot(directory))
                {
                    var targetName = string.Equals(Path.GetFileName(directory.TrimEnd('\\')), "xwechat", StringComparison.OrdinalIgnoreCase)
                        ? "xwechat"
                        : "WeChat Files";
                    yield return new ChatAppRoot("wechat", "微信", directory, Path.Combine("ChatApps", "WeChat", "Discovered", targetName));
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesLimited(string root, int maxDepth)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$Recycle.Bin",
            "System Volume Information",
            "Windows",
            "Program Files",
            "Program Files (x86)",
            "ProgramData",
            "node_modules",
            ".git"
        };

        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));
        while (pending.Count > 0)
        {
            var (current, depth) = pending.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var child in children)
            {
                var name = Path.GetFileName(child.TrimEnd('\\'));
                if (excluded.Contains(name))
                {
                    continue;
                }

                yield return child;
                pending.Enqueue((child, depth + 1));
            }
        }
    }

    private static bool LooksLikeWeChatFilesRoot(string path)
    {
        try
        {
            if (Directory.Exists(Path.Combine(path, "All Users")))
            {
                return true;
            }

            var directoryName = Path.GetFileName(path.TrimEnd('\\'));
            if (string.Equals(directoryName, "xwechat", StringComparison.OrdinalIgnoreCase) &&
                (Directory.Exists(Path.Combine(path, "ilink")) || Directory.Exists(Path.Combine(path, "storage"))))
            {
                return true;
            }

            return Directory.EnumerateDirectories(path).Any(child =>
            {
                var name = Path.GetFileName(child.TrimEnd('\\'));
                return name.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("WeChat_", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("xwechat", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("ilink", StringComparison.OrdinalIgnoreCase)
                    || Directory.Exists(Path.Combine(child, "FileStorage"))
                    || Directory.Exists(Path.Combine(child, "Msg"));
            });
        }
        catch
        {
            return false;
        }
    }

    private static bool IsExcludedChatPath(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return name.Equals("Cache", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Caches", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Code Cache", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GPUCache", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Temp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("tmp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Logs", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Log", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Crashpad", StringComparison.OrdinalIgnoreCase)
            || name.Equals("blob_storage", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }
}
