using Microsoft.Win32;
using System.IO;

namespace PCRefresh.AgentDesktop.AgentCore;

internal static class UserKnownFolders
{
    public sealed record KnownFolder(string Key, string DisplayName, string Path);

    public static IReadOnlyList<KnownFolder> GetExisting()
    {
        return GetAll()
            .Where(item => Directory.Exists(item.Path))
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<KnownFolder> GetAll()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return
        [
            new("Desktop", "桌面", ResolveShellFolder("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))),
            new("Documents", "文档", ResolveShellFolder("Personal", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))),
            new("Downloads", "下载", ResolveShellFolder("{374DE290-123F-4565-9164-39C4925E467B}", Path.Combine(profile, "Downloads"))),
            new("Pictures", "图片", ResolveShellFolder("My Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures))),
            new("Music", "音乐", ResolveShellFolder("My Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic))),
            new("Videos", "视频", ResolveShellFolder("My Video", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)))
        ];
    }

    private static string ResolveShellFolder(string valueName, string fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            var value = key?.GetValue(valueName)?.ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return Environment.ExpandEnvironmentVariables(value);
            }
        }
        catch
        {
            // Fall back to the shell API path below.
        }

        return fallback;
    }
}
