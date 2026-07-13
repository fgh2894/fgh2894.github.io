using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace PCRefresh.Shared;

public sealed record AgentHealth(string Version, string ComputerName, string DomainName, string CurrentUser, DateTimeOffset ServerTime, bool PairingRequired)
{
    public DateTimeOffset StartedAt => ServerTime;
}
public sealed record PairingCodeResponse(string PairingCode, DateTimeOffset GeneratedAt);
public sealed record PairRequest(string TargetComputer, string DomainUser, string PairingCode);
public sealed record PairResponse(bool Succeeded, string TaskToken, string Message)
{
    public bool Accepted => Succeeded;
}
public sealed record ScanRequest(string DomainUser, string TargetComputer, string TaskToken);
public sealed record ScanResult(Guid TaskId, string SourceComputer, string TargetComputer, string DomainUser, long EstimatedBytes, IReadOnlyList<MigrationItem> Items, IReadOnlyList<string> Warnings);
public sealed record MigrationItem(string Id, string Name, string Category, MigrationPriority Priority, MigrationItemStatus Status, long EstimatedBytes, string SourceSummary, string TargetSummary, string? Message);
public enum MigrationPriority { Required, BestEffort, Optional, Excluded }
public enum MigrationItemStatus { Pending, InProgress, Succeeded, Failed, Skipped }
public sealed record PreflightResult(string ComputerName, string DomainName, string CurrentUser, DateTimeOffset CheckedAt, IReadOnlyList<PreflightCheck> Checks);
public sealed record PreflightCheck(string Id, string Name, bool IsBlocking, bool Passed, string Evidence, string Recommendation);

public sealed record TransferManifestRequest(string DomainUser, string TargetComputer, string TaskToken, IReadOnlyList<string> SelectedItemIds, IReadOnlyList<DiskMigrationSelection> DiskSelections, IReadOnlyList<UserMigrationSelection> UserSelections);
public sealed record TransferManifest(Guid ManifestId, string SourceComputer, string TargetComputer, string DomainUser, DateTimeOffset CreatedAt, long TotalBytes, IReadOnlyList<TransferFile> Files, IReadOnlyList<string> Warnings);
public sealed record TransferFile(string FileId, string MigrationItemId, string SourcePath, string RelativeTargetPath, long SizeBytes, DateTimeOffset LastWriteTime, string Sha256);
public sealed record TransferFileBatchRequest(IReadOnlyList<string> FileIds);
public sealed record TransferFileBatchItem(string FileId, string RelativeTargetPath, long SizeBytes, byte[] Data);
public sealed record TransferFileBatchResponse(IReadOnlyList<TransferFileBatchItem> Files, IReadOnlyList<TransferFileResult> FailedFiles);
public sealed record TransferSummary(Guid ManifestId, int TotalFiles, int SucceededFiles, int FailedFiles, long TotalBytes, long TransferredBytes, IReadOnlyList<TransferFileResult> Results);
public sealed record TransferFileResult(string FileId, string RelativeTargetPath, bool Succeeded, long SizeBytes, string Message);
public sealed record DataPartitionFolder(string Path, string Name, string DriveName, long EstimatedBytes, bool IsExcludedByDefault, string Message);
public sealed record DataPartitionFoldersResponse(string SourceComputer, IReadOnlyList<DataPartitionFolder> Folders, IReadOnlyList<string> Warnings);
public sealed record DiskMigrationSummary(string DriveName, string VolumeLabel, long TotalBytes, long UsedBytes, long MigratableBytes, string DefaultTargetPath, bool IsSystemDrive, bool IsSelected, string Message);
public sealed record DiskMigrationNode(string Path, string Name, bool IsDirectory, long SizeBytes, bool IsSelected, bool IsExcluded, string Message);
public sealed record DiskMigrationSelection(string DriveName, bool IsSelected, string TargetPath, IReadOnlyList<string> IncludedPaths, IReadOnlyList<string> ExcludedPaths);
public sealed record UserMigrationSelection(string ItemId, bool IsSelected, IReadOnlyList<string> IncludedPaths, IReadOnlyList<string> ExcludedPaths);
public sealed record DiskMigrationSummariesResponse(string SourceComputer, IReadOnlyList<DiskMigrationSummary> Disks, IReadOnlyList<string> Warnings);
public sealed record DiskMigrationNodesResponse(string DriveName, string ParentPath, IReadOnlyList<DiskMigrationNode> Nodes, IReadOnlyList<string> Warnings);
public sealed record UserMigrationNodesResponse(string ItemId, string ParentPath, IReadOnlyList<DiskMigrationNode> Nodes, IReadOnlyList<string> Warnings);
public sealed record AgentTransferCompletionReport(Guid ManifestId, bool Succeeded, int TotalFiles, int SucceededFiles, int FailedFiles, long TotalBytes, long TransferredBytes, string Message);

public sealed record AgentStatusSnapshot(
    string ComputerName,
    string DomainUser,
    string ConnectionState,
    string TargetComputer,
    string TargetAddress,
    string CurrentTask,
    string CurrentFileName,
    double ProgressPercent,
    long TransferredBytes,
    long TotalBytes,
    double TransferRateBytesPerSecond,
    DateTimeOffset LastUpdated,
    IReadOnlyList<AgentStatusEvent> RecentEvents);

public sealed record AgentStatusEvent(DateTimeOffset Timestamp, string Level, string Message);
public sealed record AgentDiagnosticReport(
    string ComputerName,
    string BindIpAddress,
    long LinkSpeedBitsPerSecond,
    double DiskReadBytesPerSecond,
    string TestFilePath,
    IReadOnlyList<string> Notes);
public sealed record AgentNetworkConfig(string BindIpAddress, int Port);
public sealed record ClientNetworkConfig(string LocalIpAddress, string AgentIpAddress, int AgentPort);
public sealed record NetworkAddressOption(
    string Address,
    string Name,
    string NetworkType,
    bool IsWired,
    bool IsWireless,
    bool IsApipa,
    bool HasGateway,
    bool HasDns,
    bool IsLikelyVirtual,
    long Speed);

public static class NetworkConfigurationStore
{
    private const int DefaultPort = 9527;

    public static AgentNetworkConfig LoadAgentConfig()
    {
        var path = GetConfigPath("agent-network.json");
        if (File.Exists(path))
        {
            return JsonSerializer.Deserialize<AgentNetworkConfig>(File.ReadAllText(path)) ?? CreateDefaultAgentConfig();
        }

        return CreateDefaultAgentConfig();
    }

    public static ClientNetworkConfig LoadClientConfig()
    {
        var path = GetConfigPath("client-network.json");
        var defaultConfig = CreateDefaultClientConfig();
        if (File.Exists(path))
        {
            var saved = JsonSerializer.Deserialize<ClientNetworkConfig>(File.ReadAllText(path));
            if (saved is not null)
            {
                var localOption = GetAvailableIPv4Addresses().FirstOrDefault(item => string.Equals(item.Address, saved.LocalIpAddress, StringComparison.OrdinalIgnoreCase));
                var preferred = PickPreferredAddress();
                if (localOption is null || !localOption.IsWired || !string.Equals(saved.LocalIpAddress, preferred, StringComparison.OrdinalIgnoreCase))
                {
                    return defaultConfig;
                }

                return saved;
            }
        }

        return defaultConfig;
    }

    public static void SaveAgentConfig(AgentNetworkConfig config) => SaveConfig("agent-network.json", config);
    public static void SaveClientConfig(ClientNetworkConfig config) => SaveConfig("client-network.json", config);
    public static Uri BuildAgentUri(string ipAddress, int port) => new($"http://{ipAddress}:{port}/");

    public static IReadOnlyList<Uri> BuildAgentListenUris(AgentNetworkConfig config)
    {
        var uris = new List<Uri> { BuildAgentUri(config.BindIpAddress, config.Port) };
        if (!string.Equals(config.BindIpAddress, "127.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            uris.Add(BuildAgentUri("127.0.0.1", config.Port));
        }

        return uris;
    }

    public static IReadOnlyList<NetworkAddressOption> GetAvailableIPv4Addresses()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(item => item.GetIPProperties().UnicastAddresses.Select(address => new { Interface = item, address.Address }))
            .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item.Address))
            .Select(item =>
            {
                var address = item.Address.ToString();
                var type = item.Interface.NetworkInterfaceType;
                var properties = item.Interface.GetIPProperties();
                return new NetworkAddressOption(
                    address,
                    item.Interface.Name,
                    type.ToString(),
                    IsWiredInterface(type, item.Interface.Name),
                    IsWirelessInterface(type, item.Interface.Name),
                    IsApipaAddress(address),
                    properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any)),
                    properties.DnsAddresses.Any(dns => dns.AddressFamily == AddressFamily.InterNetwork),
                    IsLikelyVirtualInterface(item.Interface.Name, item.Interface.Description),
                    item.Interface.Speed);
            })
            .OrderByDescending(item => item.IsWired)
            .ThenBy(item => item.IsLikelyVirtual)
            .ThenByDescending(item => item.HasGateway)
            .ThenByDescending(item => item.HasDns)
            .ThenBy(item => item.IsWireless)
            .ThenBy(item => item.IsApipa)
            .ThenByDescending(item => item.Speed)
            .DistinctBy(item => item.Address)
            .ToArray();
    }

    public static bool IsValidIPv4(string value) => IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork;
    public static bool IsValidPort(int port) => port is > 0 and <= 65535;
    public static bool IsApipaAddress(string ipAddress) => ipAddress.StartsWith("169.254.", StringComparison.Ordinal);

    private static AgentNetworkConfig CreateDefaultAgentConfig()
    {
        var ip = PickPreferredAddress() ?? "127.0.0.1";
        return new AgentNetworkConfig(ip, DefaultPort);
    }

    private static ClientNetworkConfig CreateDefaultClientConfig()
    {
        var ip = PickPreferredAddress() ?? "127.0.0.1";
        return new ClientNetworkConfig(ip, SuggestPeerAddress(ip) ?? "127.0.0.1", DefaultPort);
    }

    private static string? PickPreferredAddress()
    {
        var addresses = GetAvailableIPv4Addresses();
        return addresses.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual && item.HasGateway && !item.IsApipa)?.Address
            ?? addresses.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual && !item.IsApipa)?.Address
            ?? addresses.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual)?.Address
            ?? addresses.FirstOrDefault(item => item.IsWired && !item.IsApipa)?.Address
            ?? addresses.FirstOrDefault(item => item.IsWired)?.Address
            ?? addresses.FirstOrDefault(item => !item.IsApipa)?.Address
            ?? addresses.FirstOrDefault()?.Address;
    }

    private static bool IsWiredInterface(NetworkInterfaceType type, string name)
    {
        return type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT
            || name.Contains("Ethernet", StringComparison.OrdinalIgnoreCase)
            || name.Contains("以太网", StringComparison.OrdinalIgnoreCase)
            || name.Contains("有线", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWirelessInterface(NetworkInterfaceType type, string name)
    {
        return type == NetworkInterfaceType.Wireless80211
            || name.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
            || name.Contains("WLAN", StringComparison.OrdinalIgnoreCase)
            || name.Contains("无线", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyVirtualInterface(string name, string description)
    {
        var text = $"{name} {description}";
        string[] markers =
        [
            "Virtual",
            "VMware",
            "Hyper-V",
            "VirtualBox",
            "Loopback",
            "TAP",
            "TUN",
            "VPN",
            "vEthernet",
            "WSL",
            "蓝牙",
            "Bluetooth"
        ];

        return markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static string? SuggestPeerAddress(string localIp)
    {
        var parts = localIp.Split('.');
        if (parts.Length != 4 || !int.TryParse(parts[3], out var last))
        {
            return null;
        }

        return $"{parts[0]}.{parts[1]}.{parts[2]}.{(last == 1 ? 2 : 1)}";
    }

    private static string GetConfigPath(string fileName)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCRefresh");
        Directory.CreateDirectory(root);
        return Path.Combine(root, fileName);
    }

    private static void SaveConfig<T>(string fileName, T config)
    {
        File.WriteAllText(GetConfigPath(fileName), JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
    }
}
