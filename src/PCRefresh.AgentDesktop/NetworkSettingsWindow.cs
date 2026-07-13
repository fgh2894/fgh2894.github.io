using System.Windows;
using System.Windows.Controls;
using PCRefresh.Shared;
using WpfButton = System.Windows.Controls.Button;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace PCRefresh.AgentDesktop;

public sealed class NetworkSettingsWindow : Window
{
    private readonly WpfComboBox _ipBox = new();
    private readonly WpfTextBox _portBox = new();

    public AgentNetworkConfig? SavedConfig { get; private set; }

    public NetworkSettingsWindow(AgentNetworkConfig currentConfig)
    {
        Title = "Agent 网络设置";
        Width = 420;
        Height = 240;
        MinWidth = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        AddLabel(root, "绑定 IP 地址", 0);
        _ipBox.IsEditable = true;
        _ipBox.Margin = new Thickness(0, 6, 0, 12);
        foreach (var option in NetworkConfigurationStore.GetAvailableIPv4Addresses())
        {
            _ipBox.Items.Add($"{option.Address} - {option.Name} ({option.NetworkType})");
        }

        _ipBox.Text = currentConfig.BindIpAddress;
        Grid.SetRow(_ipBox, 1);
        root.Children.Add(_ipBox);

        AddLabel(root, "监听端口", 2);
        _portBox.Text = currentConfig.Port.ToString();
        _portBox.Margin = new Thickness(0, 6, 0, 12);
        Grid.SetRow(_portBox, 3);
        root.Children.Add(_portBox);

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        var saveButton = new WpfButton { Content = "保存并应用", Width = 100, Height = 32, Margin = new Thickness(0, 0, 8, 0) };
        var cancelButton = new WpfButton { Content = "取消", Width = 80, Height = 32 };
        saveButton.Click += (_, _) => Save();
        cancelButton.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(saveButton);
        buttons.Children.Add(cancelButton);
        Grid.SetRow(buttons, 4);
        root.Children.Add(buttons);

        Content = root;
    }

    private static void AddLabel(Grid root, string text, int row)
    {
        var label = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold };
        Grid.SetRow(label, row);
        root.Children.Add(label);
    }

    private void Save()
    {
        var ipAddress = ExtractIpAddress(_ipBox.Text);
        if (!NetworkConfigurationStore.IsValidIPv4(ipAddress))
        {
            System.Windows.MessageBox.Show("请输入有效的 IPv4 地址。", "网络设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(_portBox.Text.Trim(), out var port) || !NetworkConfigurationStore.IsValidPort(port))
        {
            System.Windows.MessageBox.Show("请输入 1-65535 之间的监听端口。", "网络设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SavedConfig = new AgentNetworkConfig(ipAddress, port);
        NetworkConfigurationStore.SaveAgentConfig(SavedConfig);
        DialogResult = true;
    }

    private static string ExtractIpAddress(string value)
    {
        var text = value.Trim();
        var separator = text.IndexOf(" - ", StringComparison.Ordinal);
        return separator > 0 ? text[..separator].Trim() : text;
    }
}
