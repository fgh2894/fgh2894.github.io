using System.IO;

namespace PCRefresh.AgentDesktop;

internal static class AgentDesktopLog
{
    public static void Write(string message)
    {
        try
        {
            var path = GetLogPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // The status UI must keep running even when logging fails.
        }
    }

    public static string GetLogPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRefresh",
            "Logs",
            "agent-desktop.log");
    }

    public static string GetAgentLogPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRefresh",
            "Logs",
            "agent.log");
    }
}
