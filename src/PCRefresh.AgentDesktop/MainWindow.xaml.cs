using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;
using PCRefresh.Shared;
using System.Windows;
using System.Windows.Threading;

namespace PCRefresh.AgentDesktop;

public partial class MainWindow : Window
{
    private readonly HttpClient _httpClient = new(new HttpClientHandler { UseProxy = false });
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly EmbeddedAgentHost _embeddedAgentHost = new();
    private AgentNetworkConfig _networkConfig;
    private DateTimeOffset _lastLogRead = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPairingCodeRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset _lastLogRefresh = DateTimeOffset.MinValue;
    private bool _autoStartAttempted;
    private bool _isShuttingDown;

    public MainWindow()
    {
        InitializeComponent();
        _networkConfig = ResolveStartupNetworkConfig();
        LoadDeviceInfo();
        ConfigureTimer();
        _ = InitializeAgentAsync();
        AgentDesktopLog.Write("Agent desktop UI started.");
    }

    public void ActivateExistingWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private AgentNetworkConfig ResolveStartupNetworkConfig()
    {
        var saved = NetworkConfigurationStore.LoadAgentConfig();
        var preferred = PickPreferredWiredAddress();
        if (preferred is null || string.Equals(saved.BindIpAddress, preferred.Address, StringComparison.OrdinalIgnoreCase))
        {
            return saved;
        }

        var config = new AgentNetworkConfig(preferred.Address, saved.Port);
        NetworkConfigurationStore.SaveAgentConfig(config);
        return config;
    }

    private async Task InitializeAgentAsync()
    {
        await EnsureAgentRunningAsync();
        await RefreshAsync();
    }

    private async Task EnsureAgentRunningAsync()
    {
        if (_autoStartAttempted)
        {
            return;
        }

        _autoStartAttempted = true;
        try
        {
            await _embeddedAgentHost.StartAsync(_networkConfig);
            AgentDesktopLog.Write($"Embedded Agent auto-started. URLs={string.Join(", ", _embeddedAgentHost.Urls)}");
            await Task.Delay(200);
        }
        catch (Exception ex)
        {
            AgentDesktopLog.Write(ex.ToString());
            PairingCodeText.Text = "启动失败";
        }
    }

    private void ConfigureTimer()
    {
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(250);
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _refreshTimer.Start();
    }

    private void LoadDeviceInfo()
    {
        var adapter = FindAdapterByAddress(_networkConfig.BindIpAddress);
        ComputerNameText.Text = Environment.MachineName;
        DomainUserText.Text = $"{Environment.UserDomainName}\\{Environment.UserName}";
        OsText.Text = GetWindowsVersionLabel();
        AgentUrlText.Text = GetAgentBaseUri().ToString();
        IpAddressText.Text = _networkConfig.BindIpAddress;
        MacAddressText.Text = adapter is null ? "-" : FormatMacAddress(adapter.GetPhysicalAddress().ToString());
    }

    private async Task RefreshAsync()
    {
        await RefreshAgentStatusAsync();
        var now = DateTimeOffset.Now;
        if ((now - _lastPairingCodeRefresh).TotalSeconds >= 2)
        {
            _lastPairingCodeRefresh = now;
            await RefreshPairingCodeAsync();
        }

        if ((now - _lastLogRefresh).TotalSeconds >= 2)
        {
            _lastLogRefresh = now;
            RefreshLogs();
        }
    }

    private async Task RefreshPairingCodeAsync()
    {
        var code = await GetFromAgentAsync<PairingCodeResponse>("pairing-code");
        if (code is null || string.IsNullOrWhiteSpace(code.PairingCode))
        {
            PairingCodeText.Text = "------";
            AgentDesktopLog.Write($"Pairing code refresh failed. Probed={string.Join(", ", GetAgentProbeUris())}");
            return;
        }

        PairingCodeText.Text = code.PairingCode;
    }

    private async Task RefreshAgentStatusAsync()
    {
        try
        {
            var status = await GetFromAgentAsync<AgentStatusSnapshot>("status");
            if (status is not null)
            {
                ApplyStatus(status);
                return;
            }

            var health = await GetFromAgentAsync<AgentHealth>("health");
            if (health is null)
            {
                SetDisconnected("Agent 未返回健康检查结果。");
                return;
            }

            AgentStatusBadge.Text = "Agent 运行中";
            ConnectionStatusText.Text = "未连接";
            TargetComputerText.Text = "-";
            CurrentTaskText.Text = "空闲";
            TransferProgressBar.Value = 0;
            TransferSummaryText.Text = "等待新电脑连接。";
            FooterText.Text = $"Agent 版本 {health.Version}，最后刷新 {DateTime.Now:HH:mm:ss}";
            AppendAgentStateToFooter();
        }
        catch
        {
            SetDisconnected("Agent 未运行或端口不可达。");
        }
    }

    private void ApplyStatus(AgentStatusSnapshot status)
    {
        AgentStatusBadge.Text = status.ConnectionState == "已连接" ? "新电脑已连接" : "Agent 运行中";
        ConnectionStatusText.Text = status.ConnectionState;
        TargetComputerText.Text = string.IsNullOrWhiteSpace(status.TargetComputer)
            ? "-"
            : $"{status.TargetComputer}{FormatAddress(status.TargetAddress)}";
        CurrentTaskText.Text = string.IsNullOrWhiteSpace(status.CurrentFileName)
            ? status.CurrentTask
            : $"{status.CurrentTask}：{status.CurrentFileName}";
        TransferProgressBar.Value = Math.Clamp(status.ProgressPercent, 0, 100);
        TransferSummaryText.Text = $"{status.ProgressPercent:0.##}% ，已传输 {FormatBytes(status.TransferredBytes)} / {FormatBytes(status.TotalBytes)}，速度 {FormatBytes((long)status.TransferRateBytesPerSecond)}/s";
        FooterText.Text = $"Agent 状态更新时间 {status.LastUpdated.LocalDateTime:HH:mm:ss}";
        AppendAgentStateToFooter();

        if (status.RecentEvents.Count > 0)
        {
            LogList.ItemsSource = status.RecentEvents
                .Select(item => $"[{item.Timestamp.LocalDateTime:HH:mm:ss}] {item.Level} {item.Message}")
                .ToArray();
        }
    }

    private void SetDisconnected(string message)
    {
        AgentStatusBadge.Text = "Agent 未连接";
        ConnectionStatusText.Text = "未连接";
        TargetComputerText.Text = "-";
        CurrentTaskText.Text = "空闲";
        TransferProgressBar.Value = 0;
        TransferSummaryText.Text = message;
        FooterText.Text = $"最后刷新 {DateTime.Now:HH:mm:ss}";
        AppendAgentStateToFooter();
    }

    private void RefreshLogs()
    {
        var logPath = AgentDesktopLog.GetAgentLogPath();
        if (!File.Exists(logPath))
        {
            logPath = AgentDesktopLog.GetLogPath();
        }

        if (!File.Exists(logPath))
        {
            return;
        }

        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(logPath);
            if (lastWrite <= _lastLogRead)
            {
                return;
            }

            _lastLogRead = lastWrite;
            LogList.ItemsSource = File.ReadLines(logPath).Reverse().Take(6).Reverse().ToArray();
        }
        catch
        {
            // Agent 正在写日志时，本次刷新可以跳过。
        }
    }

    private void RegeneratePairingCodeButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RegeneratePairingCodeAsync();
    }

    private async Task RegeneratePairingCodeAsync()
    {
        var code = await PostJsonToAgentAsync<PairingCodeResponse>("pairing-code/regenerate");
        PairingCodeText.Text = code?.PairingCode ?? "------";
    }

    private async void NetworkSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NetworkSettingsWindow(_networkConfig)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true && dialog.SavedConfig is not null)
        {
            _networkConfig = dialog.SavedConfig;
            LoadDeviceInfo();
            AgentDesktopLog.Write($"Agent network settings saved. Url={GetAgentBaseUri()}");
            if (_embeddedAgentHost.IsRunning)
            {
                await _embeddedAgentHost.StopAsync();
                await _embeddedAgentHost.StartAsync(_networkConfig);
                AgentDesktopLog.Write("Embedded Agent restarted after network settings changed.");
            }

            System.Windows.MessageBox.Show("网络设置已保存并已应用。", "网络设置", MessageBoxButton.OK, MessageBoxImage.Information);
            await RefreshAgentStatusAsync();
        }
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isShuttingDown)
        {
            return;
        }

        e.Cancel = true;
        BeginShutdown();
    }

    private void BeginShutdown()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        IsEnabled = false;
        AgentStatusBadge.Text = "正在退出";
        TransferSummaryText.Text = "正在停止 Agent 并退出...";
        _refreshTimer.Stop();
        _ = ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        try
        {
            AgentDesktopLog.Write("Agent desktop shutdown requested.");
            await _embeddedAgentHost.StopAsync();
        }
        catch (Exception ex)
        {
            AgentDesktopLog.Write($"Embedded Agent stop failed during shutdown. {ex}");
        }
        finally
        {
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                System.Windows.Application.Current.Shutdown();
            });
        }
    }

    private Uri GetAgentBaseUri()
    {
        return NetworkConfigurationStore.BuildAgentUri(_networkConfig.BindIpAddress, _networkConfig.Port);
    }

    private async Task<T?> GetFromAgentAsync<T>(string relativePath)
    {
        foreach (var baseUri in GetAgentProbeUris())
        {
            try
            {
                return await _httpClient.GetFromJsonAsync<T>(new Uri(baseUri, relativePath));
            }
            catch
            {
                // Try the next local endpoint before reporting disconnected.
            }
        }

        return default;
    }

    private async Task<T?> PostJsonToAgentAsync<T>(string relativePath)
    {
        foreach (var baseUri in GetAgentProbeUris())
        {
            try
            {
                var response = await _httpClient.PostAsync(new Uri(baseUri, relativePath), content: null);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>();
                }
            }
            catch
            {
                // Try the next local endpoint before reporting disconnected.
            }
        }

        return default;
    }

    private IReadOnlyList<Uri> GetAgentProbeUris()
    {
        var configured = NetworkConfigurationStore.BuildAgentListenUris(_networkConfig);
        var legacyLoopback = NetworkConfigurationStore.BuildAgentUri("127.0.0.1", 5000);
        return configured
            .Append(legacyLoopback)
            .DistinctBy(uri => uri.ToString())
            .ToArray();
    }

    private void AppendAgentStateToFooter()
    {
        FooterText.Text = $"{FooterText.Text}；内嵌 Agent：{(_embeddedAgentHost.IsRunning ? "运行中" : "已停止")}";
    }

    private static NetworkAddressOption? PickPreferredWiredAddress()
    {
        var options = NetworkConfigurationStore.GetAvailableIPv4Addresses();
        return options.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual && item.HasGateway && !item.IsApipa)
            ?? options.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual && !item.IsApipa)
            ?? options.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual)
            ?? options.FirstOrDefault(item => item.IsWired && !item.IsApipa)
            ?? options.FirstOrDefault(item => item.IsWired)
            ?? options.FirstOrDefault(item => !item.IsApipa)
            ?? options.FirstOrDefault();
    }

    private static NetworkInterface? FindAdapterByAddress(string ipAddress)
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .FirstOrDefault(item => item.GetIPProperties().UnicastAddresses.Any(address =>
                address.Address.AddressFamily == AddressFamily.InterNetwork &&
                string.Equals(address.Address.ToString(), ipAddress, StringComparison.OrdinalIgnoreCase)));
    }

    private static string GetWindowsVersionLabel()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var productName = key?.GetValue("ProductName")?.ToString() ?? "Windows";
            var displayVersion = key?.GetValue("DisplayVersion")?.ToString()
                ?? key?.GetValue("ReleaseId")?.ToString()
                ?? string.Empty;
            var currentBuild = key?.GetValue("CurrentBuildNumber")?.ToString();

            var family = productName.Contains("Windows 11", StringComparison.OrdinalIgnoreCase) ||
                         (int.TryParse(currentBuild, out var build) && build >= 22000)
                ? "windows11"
                : productName.Contains("Windows 10", StringComparison.OrdinalIgnoreCase)
                    ? "windows10"
                    : NormalizeVersionToken(productName);

            return string.IsNullOrWhiteSpace(displayVersion)
                ? family
                : $"{family}_{NormalizeVersionToken(displayVersion)}";
        }
        catch
        {
            return NormalizeVersionToken(Environment.OSVersion.VersionString);
        }
    }

    private static string NormalizeVersionToken(string value)
    {
        var chars = value
            .Trim()
            .Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '_')
            .ToArray();
        return string.Join("_", new string(chars).Split('_', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FormatMacAddress(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "-";
        }

        return string.Join("-", Enumerable.Range(0, value.Length / 2).Select(index => value.Substring(index * 2, 2)));
    }

    private static string FormatAddress(string? address)
    {
        return string.IsNullOrWhiteSpace(address) ? string.Empty : $" ({address})";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var size = (double)Math.Max(0, bytes);
        var unit = 0;

        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.##} {units[unit]}";
    }
}
