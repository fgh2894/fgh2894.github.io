using System.Net.Http;
using System.Net.Http.Json;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using PCRefresh.Shared;
using WpfButton = System.Windows.Controls.Button;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfListBox = System.Windows.Controls.ListBox;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace PCRefresh.Client;

public sealed class NetworkSettingsWindow : Window
{
    private readonly WpfComboBox _localIpBox = new();
    private readonly WpfTextBox _agentIpBox = new();
    private readonly WpfTextBox _agentPortBox = new();
    private readonly WpfListBox _discoveredAgentsList = new();
    private readonly TextBlock _statusText = new();

    public ClientNetworkConfig? SavedConfig { get; private set; }

    public NetworkSettingsWindow(ClientNetworkConfig currentConfig)
    {
        Title = "网络配置";
        Width = 500;
        Height = 470;
        MinWidth = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var root = new Grid { Margin = new Thickness(16) };
        for (var i = 0; i < 10; i++)
        {
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        AddLabel(root, "本机 IP 地址（通信标识）", 0);
        _localIpBox.IsEditable = true;
        var addressOptions = NetworkConfigurationStore.GetAvailableIPv4Addresses();
        foreach (var option in addressOptions)
        {
            _localIpBox.Items.Add($"{option.Address} - {option.Name} ({GetAddressLabel(option)})");
        }

        _localIpBox.Text = SelectInitialLocalIp(currentConfig.LocalIpAddress, addressOptions);
        _localIpBox.Margin = new Thickness(0, 6, 0, 12);
        Grid.SetRow(_localIpBox, 1);
        root.Children.Add(_localIpBox);

        AddLabel(root, "目标旧机 Agent IP 地址", 2);
        _agentIpBox.Text = ResolveInitialAgentIp(currentConfig.AgentIpAddress, ExtractIpAddress(_localIpBox.Text));
        _agentIpBox.Margin = new Thickness(0, 6, 0, 12);
        Grid.SetRow(_agentIpBox, 3);
        root.Children.Add(_agentIpBox);

        AddLabel(root, "Agent 端口", 4);
        _agentPortBox.Text = currentConfig.AgentPort.ToString();
        _agentPortBox.Margin = new Thickness(0, 6, 0, 12);
        Grid.SetRow(_agentPortBox, 5);
        root.Children.Add(_agentPortBox);

        AddLabel(root, "发现的 Agent", 6);
        _discoveredAgentsList.Height = 86;
        _discoveredAgentsList.Margin = new Thickness(0, 6, 0, 12);
        _discoveredAgentsList.SelectionChanged += (_, _) =>
        {
            if (_discoveredAgentsList.SelectedItem is DiscoveredAgent agent)
            {
                _agentIpBox.Text = agent.IpAddress;
                _agentPortBox.Text = agent.Port.ToString();
            }
        };
        Grid.SetRow(_discoveredAgentsList, 7);
        root.Children.Add(_discoveredAgentsList);

        _statusText.Foreground = System.Windows.Media.Brushes.DimGray;
        _statusText.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetRow(_statusText, 8);
        root.Children.Add(_statusText);

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        var discoverButton = new WpfButton { Content = "扫描本网段", Width = 100, Height = 32, Margin = new Thickness(0, 0, 8, 0) };
        var directButton = new WpfButton { Content = "直连自动发现", Width = 110, Height = 32, Margin = new Thickness(0, 0, 8, 0) };
        var saveButton = new WpfButton { Content = "保存并使用", Width = 100, Height = 32, Margin = new Thickness(0, 0, 8, 0) };
        var cancelButton = new WpfButton { Content = "取消", Width = 80, Height = 32 };
        discoverButton.Click += async (_, _) => await DiscoverAsync();
        directButton.Click += async (_, _) => await DiscoverDirectCableAsync();
        saveButton.Click += (_, _) => Save();
        cancelButton.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(directButton);
        buttons.Children.Add(discoverButton);
        buttons.Children.Add(saveButton);
        buttons.Children.Add(cancelButton);
        Grid.SetRow(buttons, 9);
        root.Children.Add(buttons);

        Content = root;
    }

    private static void AddLabel(Grid root, string text, int row)
    {
        var label = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold };
        Grid.SetRow(label, row);
        root.Children.Add(label);
    }

    private static string SelectInitialLocalIp(string currentIp, IReadOnlyList<NetworkAddressOption> options)
    {
        var current = options.FirstOrDefault(item => string.Equals(item.Address, currentIp, StringComparison.OrdinalIgnoreCase));
        var preferred = PickPreferredLocalAddress(options);
        if (current is not null && current.IsWired && string.Equals(current.Address, preferred, StringComparison.OrdinalIgnoreCase))
        {
            return current.Address;
        }

        return preferred
            ?? currentIp;
    }

    private static string? PickPreferredLocalAddress(IReadOnlyList<NetworkAddressOption> options)
    {
        return options.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual && item.HasGateway && !item.IsApipa)?.Address
            ?? options.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual && !item.IsApipa)?.Address
            ?? options.FirstOrDefault(item => item.IsWired && !item.IsLikelyVirtual)?.Address
            ?? options.FirstOrDefault(item => item.IsWired && !item.IsApipa)?.Address
            ?? options.FirstOrDefault(item => item.IsWired)?.Address;
    }

    private static string ResolveInitialAgentIp(string currentAgentIp, string localIp)
    {
        if (!NetworkConfigurationStore.IsValidIPv4(currentAgentIp) ||
            string.Equals(currentAgentIp, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(currentAgentIp, localIp, StringComparison.OrdinalIgnoreCase))
        {
            return SuggestPeerIp(localIp) ?? currentAgentIp;
        }

        return currentAgentIp;
    }

    private static string GetAddressLabel(NetworkAddressOption option)
    {
        var labels = new List<string>();
        if (option.IsWired && !option.IsLikelyVirtual && (option.HasGateway || option.HasDns)) labels.Add("正在使用");
        if (option.IsWired) labels.Add("有线");
        if (option.IsWireless) labels.Add("无线");
        if (option.IsLikelyVirtual) labels.Add("虚拟");
        if (option.IsApipa) labels.Add("169.254直连");
        labels.Add(option.NetworkType);
        return string.Join("/", labels.Distinct());
    }

    private void Save()
    {
        var localIp = ExtractIpAddress(_localIpBox.Text);
        var agentIp = _agentIpBox.Text.Trim();
        if (!NetworkConfigurationStore.IsValidIPv4(localIp))
        {
            System.Windows.MessageBox.Show("请选择或输入有效的本机 IPv4 地址。", "网络配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!NetworkConfigurationStore.IsValidIPv4(agentIp))
        {
            System.Windows.MessageBox.Show("请输入有效的旧机 Agent IPv4 地址。", "网络配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(_agentPortBox.Text.Trim(), out var port) || !NetworkConfigurationStore.IsValidPort(port))
        {
            System.Windows.MessageBox.Show("请输入 1-65535 之间的 Agent 端口。", "网络配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SavedConfig = new ClientNetworkConfig(localIp, agentIp, port);
        NetworkConfigurationStore.SaveClientConfig(SavedConfig);
        DialogResult = true;
    }

    private async Task DiscoverAsync()
    {
        var localIp = ExtractIpAddress(_localIpBox.Text);
        if (!NetworkConfigurationStore.IsValidIPv4(localIp))
        {
            System.Windows.MessageBox.Show("请先选择有效的本机 IPv4 地址。", "网络配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(_agentPortBox.Text.Trim(), out var port) || !NetworkConfigurationStore.IsValidPort(port))
        {
            System.Windows.MessageBox.Show("请输入有效的 Agent 端口后再扫描。", "网络配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _statusText.Text = "正在扫描本网段 Agent...";
        _discoveredAgentsList.ItemsSource = null;

        var prefix = GetSubnetPrefix(localIp);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromMilliseconds(650)
        };

        var probes = Enumerable.Range(1, 254)
            .Select(index => ProbeAsync(client, $"{prefix}.{index}", port))
            .ToArray();
        var results = await Task.WhenAll(probes);
        var found = results
            .OfType<DiscoveredAgent>()
            .OrderBy(item => item.IpAddress, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _discoveredAgentsList.ItemsSource = found;
        if (found.Length == 0)
        {
            _statusText.Text = "未发现 Agent，可手动输入旧机 IP。";
            return;
        }

        _discoveredAgentsList.SelectedIndex = 0;
        _statusText.Text = $"已发现 {found.Length} 台 Agent，请选择后保存。";
    }

    private async Task DiscoverDirectCableAsync()
    {
        if (!int.TryParse(_agentPortBox.Text.Trim(), out var port) || !NetworkConfigurationStore.IsValidPort(port))
        {
            System.Windows.MessageBox.Show("请输入有效的 Agent 端口后再扫描。", "网络配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var localIp = ExtractIpAddress(_localIpBox.Text);
        if (!NetworkConfigurationStore.IsValidIPv4(localIp))
        {
            System.Windows.MessageBox.Show("请先选择有效的本机有线 IPv4 地址。", "网络配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var apipaOptions = NetworkConfigurationStore.GetAvailableIPv4Addresses()
            .Where(item => item.IsApipa)
            .ToArray();

        if (NetworkConfigurationStore.IsApipaAddress(localIp) && apipaOptions.Length > 0)
        {
            _localIpBox.Text = apipaOptions[0].Address;
            localIp = apipaOptions[0].Address;
        }

        _statusText.Text = "正在快速扫描直连同网段 Agent...";
        _discoveredAgentsList.ItemsSource = null;

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromMilliseconds(180)
        };

        var candidates = BuildDirectCableCandidates(localIp, _agentIpBox.Text.Trim()).ToArray();
        var found = await ProbeManyAsync(client, candidates, port, maxConcurrency: 128);

        _discoveredAgentsList.ItemsSource = found;
        if (found.Length == 0)
        {
            _statusText.Text = "未发现直连 Agent。请确认旧机 AgentDesktop 已启动、防火墙已放行；如旧机 IP 已知，请手动输入。";
            return;
        }

        _discoveredAgentsList.SelectedIndex = 0;
        _statusText.Text = $"直连发现 {found.Length} 台 Agent，请选择后保存。";
    }

    private static async Task<DiscoveredAgent[]> ProbeManyAsync(HttpClient client, IReadOnlyList<string> candidates, int port, int maxConcurrency)
    {
        using var gate = new SemaphoreSlim(maxConcurrency);
        var tasks = candidates.Select(async ip =>
        {
            await gate.WaitAsync();
            try
            {
                return await ProbeAsync(client, ip, port);
            }
            finally
            {
                gate.Release();
            }
        });

        var results = await Task.WhenAll(tasks);
        return results
            .OfType<DiscoveredAgent>()
            .OrderBy(item => item.IpAddress, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<string> BuildDirectCableCandidates(string localIp, string configuredAgentIp)
    {
        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in new[] { configuredAgentIp, SuggestPeerIp(localIp) }
                     .Where(candidate => !string.IsNullOrWhiteSpace(candidate) && NetworkConfigurationStore.IsValidIPv4(candidate))
                     .Select(candidate => candidate!))
        {
            if (!string.Equals(candidate, localIp, StringComparison.OrdinalIgnoreCase) && yielded.Add(candidate))
            {
                yield return candidate;
            }
        }

        var prefix = GetSubnetPrefix(localIp);
        for (var last = 1; last <= 254; last++)
        {
            var ip = $"{prefix}.{last}";
            if (!string.Equals(ip, localIp, StringComparison.OrdinalIgnoreCase) && yielded.Add(ip))
            {
                yield return ip;
            }
        }
    }

    private static async Task<DiscoveredAgent?> ProbeAsync(HttpClient client, string ipAddress, int port)
    {
        try
        {
            var health = await client.GetFromJsonAsync<AgentHealth>($"http://{ipAddress}:{port}/health");
            return health is null ? null : new DiscoveredAgent(ipAddress, health.ComputerName, port);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractIpAddress(string value)
    {
        var text = value.Trim();
        var separator = text.IndexOf(" - ", StringComparison.Ordinal);
        return separator > 0 ? text[..separator].Trim() : text;
    }

    private static string GetSubnetPrefix(string ipAddress)
    {
        var parts = ipAddress.Split('.');
        return $"{parts[0]}.{parts[1]}.{parts[2]}";
    }

    private static string? SuggestPeerIp(string localIp)
    {
        var parts = localIp.Split('.');
        if (parts.Length != 4 || !int.TryParse(parts[3], out var last))
        {
            return null;
        }

        var peerLast = last == 1 ? 2 : 1;
        return $"{parts[0]}.{parts[1]}.{parts[2]}.{peerLast}";
    }

    private sealed record DiscoveredAgent(string IpAddress, string ComputerName, int Port)
    {
        public override string ToString()
        {
            return $"{IpAddress}:{Port} - {ComputerName}";
        }
    }
}
