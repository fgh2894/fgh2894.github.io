using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using PCRefresh.Shared;
using Forms = System.Windows.Forms;

namespace PCRefresh.Client;

public partial class DiskSelectionWindow : Window
{
    private readonly HttpClient _httpClient;
    private readonly Uri _agentBaseUri;
    private readonly MainWindow.DiskMigrationViewModel _disk;
    private readonly ObservableCollection<DiskNodeViewModel> _nodes;

    public DiskSelectionWindow(
        HttpClient httpClient,
        Uri agentBaseUri,
        MainWindow.DiskMigrationViewModel disk,
        IReadOnlyList<DiskMigrationNode> nodes)
    {
        InitializeComponent();
        _httpClient = httpClient;
        _agentBaseUri = agentBaseUri;
        _disk = disk;
        _nodes = new ObservableCollection<DiskNodeViewModel>(
            nodes.Select(node => DiskNodeViewModel.FromNode(node, disk.ExcludedPaths, disk.IncludedPaths)));

        TitleText.Text = $"{disk.DisplayName} 数据选择";
        TargetPathBox.Text = disk.TargetPath;
        NodesTree.ItemsSource = _nodes;
    }

    public bool IsSelected { get; private set; }
    public string TargetPath { get; private set; } = string.Empty;
    public IReadOnlyList<string> IncludedPaths { get; private set; } = [];
    public IReadOnlyList<string> ExcludedPaths { get; private set; } = [];

    private async void TreeViewItem_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem item ||
            item.DataContext is not DiskNodeViewModel node ||
            !node.IsDirectory ||
            node.ChildrenLoaded)
        {
            return;
        }

        await LoadChildrenAsync(node);
    }

    private async Task LoadChildrenAsync(DiskNodeViewModel node)
    {
        node.Children.Clear();
        node.Children.Add(DiskNodeViewModel.Loading());

        try
        {
            var uri = new Uri(_agentBaseUri, $"disks/{Uri.EscapeDataString(_disk.DriveName)}/nodes?parentPath={Uri.EscapeDataString(node.Path)}");
            var response = await _httpClient.GetFromJsonAsync<DiskMigrationNodesResponse>(uri);
            node.Children.Clear();

            foreach (var child in response?.Nodes ?? [])
            {
                var childNode = DiskNodeViewModel.FromNode(child, _disk.ExcludedPaths, _disk.IncludedPaths, node);
                if (node.IsChecked.HasValue)
                {
                    childNode.SetCheckedFromParent(node.IsChecked.Value);
                }

                node.Children.Add(childNode);
            }

            node.ChildrenLoaded = true;
            node.RefreshFromChildren();
        }
        catch (Exception ex)
        {
            node.Children.Clear();
            node.Children.Add(DiskNodeViewModel.Error(ex.Message, node));
            node.RefreshFromChildren();
        }
    }

    private void NodeCheckBox_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void NodeCheckBox_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "选择迁移目标路径",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(TargetPathBox.Text) ? TargetPathBox.Text : string.Empty
        };

        if (dialog.ShowDialog() == Forms.DialogResult.OK)
        {
            TargetPathBox.Text = dialog.SelectedPath;
        }
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var node in Flatten(_nodes).Where(node => node.CanSelect))
        {
            node.IsChecked = true;
        }
    }

    private void SelectNoneButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var node in Flatten(_nodes).Where(node => node.CanSelect))
        {
            node.IsChecked = false;
        }
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        var targetPath = TargetPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetPath) || targetPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            System.Windows.MessageBox.Show("请输入合法的迁移目标路径。", "目标路径无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var selectableNodes = Flatten(_nodes)
            .Where(node => node.CanSelect)
            .ToArray();

        var includedPaths = GetIncludedPaths(_nodes).ToArray();
        var excludedPaths = GetExcludedPaths(_nodes, ancestorIncluded: false).ToArray();

        IsSelected = includedPaths.Length > 0 || selectableNodes.Any(node => node.IsChecked is true or null);
        TargetPath = targetPath;
        IncludedPaths = includedPaths;
        ExcludedPaths = excludedPaths;

        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static IEnumerable<DiskNodeViewModel> Flatten(IEnumerable<DiskNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;

            foreach (var child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }

    private static IEnumerable<string> GetIncludedPaths(IEnumerable<DiskNodeViewModel> nodes)
    {
        foreach (var node in nodes.Where(node => node.CanSelect))
        {
            if (node.IsChecked == true)
            {
                yield return node.Path;
                continue;
            }

            if (node.IsChecked == null)
            {
                if (node.IncludeWhenPartial)
                {
                    yield return node.Path;
                    continue;
                }

                foreach (var childPath in GetIncludedPaths(node.Children))
                {
                    yield return childPath;
                }
            }
        }
    }

    private static IEnumerable<string> GetExcludedPaths(IEnumerable<DiskNodeViewModel> nodes, bool ancestorIncluded)
    {
        foreach (var node in nodes.Where(node => node.CanSelect))
        {
            if (ancestorIncluded && node.IsChecked == false)
            {
                yield return node.Path;
                continue;
            }

            var nextAncestorIncluded = ancestorIncluded || node.IsChecked == true || (node.IsChecked == null && node.IncludeWhenPartial);
            foreach (var childPath in GetExcludedPaths(node.Children, nextAncestorIncluded))
            {
                yield return childPath;
            }
        }
    }

    private sealed class DiskNodeViewModel : INotifyPropertyChanged
    {
        private bool? _isChecked;
        private bool _isUpdating;

        public event PropertyChangedEventHandler? PropertyChanged;

        public required string Path { get; init; }
        public required string Name { get; init; }
        public required string TypeText { get; init; }
        public required string SizeText { get; init; }
        public required bool IsDirectory { get; init; }
        public required bool IsExcluded { get; init; }
        public required bool CanSelect { get; init; }
        public required string Message { get; init; }
        public DiskNodeViewModel? Parent { get; init; }
        public bool IncludeWhenPartial { get; private set; }
        public bool ChildrenLoaded { get; set; }
        public ObservableCollection<DiskNodeViewModel> Children { get; } = [];

        public bool? IsChecked
        {
            get => _isChecked;
            set
            {
                SetChecked(value, updateChildren: true, updateParent: true);
            }
        }

        public static DiskNodeViewModel FromNode(
            DiskMigrationNode node,
            IReadOnlyList<string> excludedPaths,
            IReadOnlyList<string> includedPaths,
            DiskNodeViewModel? parent = null)
        {
            var excluded = excludedPaths.Contains(node.Path, StringComparer.OrdinalIgnoreCase);
            var includedMode = includedPaths.Count > 0;
            var selected = !node.IsExcluded && !excluded && (!includedMode || includedPaths.Contains(node.Path, StringComparer.OrdinalIgnoreCase));

            var viewModel = new DiskNodeViewModel
            {
                Path = node.Path,
                Name = node.Name,
                TypeText = node.IsDirectory ? "文件夹" : "文件",
                SizeText = node.IsDirectory && node.SizeBytes == 0 ? "未计算" : FormatBytes(node.SizeBytes),
                IsDirectory = node.IsDirectory,
                IsExcluded = node.IsExcluded,
                CanSelect = !node.IsExcluded,
                Message = node.Message,
                Parent = parent,
                IncludeWhenPartial = selected,
                ChildrenLoaded = !node.IsDirectory,
                IsChecked = selected
            };

            if (node.IsDirectory && !node.IsExcluded)
            {
                viewModel.Children.Add(Loading(viewModel));
            }

            return viewModel;
        }

        public static DiskNodeViewModel Loading(DiskNodeViewModel? parent = null)
        {
            return new DiskNodeViewModel
            {
                Path = string.Empty,
                Name = "加载中...",
                TypeText = string.Empty,
                SizeText = string.Empty,
                IsDirectory = false,
                IsExcluded = true,
                CanSelect = false,
                Message = string.Empty,
                Parent = parent,
                IncludeWhenPartial = false,
                ChildrenLoaded = true,
                IsChecked = false
            };
        }

        public static DiskNodeViewModel Error(string message, DiskNodeViewModel? parent = null)
        {
            return new DiskNodeViewModel
            {
                Path = string.Empty,
                Name = "加载失败",
                TypeText = string.Empty,
                SizeText = string.Empty,
                IsDirectory = false,
                IsExcluded = true,
                CanSelect = false,
                Message = message,
                Parent = parent,
                IncludeWhenPartial = false,
                ChildrenLoaded = true,
                IsChecked = false
            };
        }

        public void SetCheckedFromParent(bool value)
        {
            SetChecked(value, updateChildren: true, updateParent: false);
        }

        public void RefreshFromChildren()
        {
            if (_isUpdating)
            {
                return;
            }

            var selectableChildren = Children.Where(child => child.CanSelect).ToArray();
            if (selectableChildren.Length == 0)
            {
                return;
            }

            bool? newValue;
            if (selectableChildren.All(child => child.IsChecked == true))
            {
                newValue = true;
            }
            else if (selectableChildren.All(child => child.IsChecked == false))
            {
                newValue = false;
            }
            else
            {
                newValue = null;
            }

            if (newValue.HasValue)
            {
                IncludeWhenPartial = newValue.Value;
            }
            else if (_isChecked.HasValue)
            {
                IncludeWhenPartial = _isChecked.Value;
            }

            SetChecked(newValue, updateChildren: false, updateParent: true);
        }

        private void SetChecked(bool? value, bool updateChildren, bool updateParent)
        {
            if (_isUpdating || _isChecked == value)
            {
                return;
            }

            _isUpdating = true;
            _isChecked = value;
            if (value.HasValue)
            {
                IncludeWhenPartial = value.Value;
            }

            OnPropertyChanged(nameof(IsChecked));

            if (updateChildren && value.HasValue)
            {
                foreach (var child in Children.Where(child => child.CanSelect))
                {
                    child.SetChecked(value.Value, updateChildren: true, updateParent: false);
                }
            }

            _isUpdating = false;

            if (updateParent)
            {
                Parent?.RefreshFromChildren();
            }
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            var size = (double)bytes;
            var unit = 0;

            while (size >= 1024 && unit < units.Length - 1)
            {
                size /= 1024;
                unit++;
            }

            return $"{size:0.##} {units[unit]}";
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
