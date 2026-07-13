using System.IO;
using System.Text.Json;

namespace PCRefresh.Client;

internal static class LocalAuditLog
{
    private static readonly object SyncRoot = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static void Write(string eventType, string message, object? details = null)
    {
        try
        {
            var logPath = GetCurrentLogPath();
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var entry = new
            {
                timestamp = DateTimeOffset.Now,
                machine = Environment.MachineName,
                user = $"{Environment.UserDomainName}\\{Environment.UserName}",
                eventType,
                message,
                details
            };

            lock (SyncRoot)
            {
                File.AppendAllText(logPath, JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            App.Log($"Local audit log write failed. Event={eventType}; Error={ex.Message}");
        }
    }

    public static string GetLogDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRefresh",
            "Logs");
    }

    private static string GetCurrentLogPath()
    {
        return Path.Combine(GetLogDirectory(), $"client-audit-{DateTime.Now:yyyyMMdd}.jsonl");
    }
}
