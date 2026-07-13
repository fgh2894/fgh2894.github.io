using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using PCRefresh.Shared;

namespace PCRefresh.Client;

public partial class MainWindow : Window
{
    private readonly HttpClient _httpClient = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMinutes(30)
    };
    private readonly ClientPreflightService _preflightService = new();
    private readonly ObservableCollection<LogEntryViewModel> _logEntries = [];
    private ClientNetworkConfig _networkConfig;
    private string? _lastTaskToken;
    private string? _lastDomainUser;
    private Guid? _lastTaskId;
    private List<MigrationItemViewModel> _lastScanItems = [];
    private List<DiskMigrationViewModel> _diskItems = [];
    private TransferSession? _transferSession;
    private bool _isTransferRunning;
    private bool _isTransferPaused;
    private Task? _transferTask;
    private string _confirmedMigrationSummaryBase = string.Empty;
    private readonly object _transferSpeedLock = new();
    private DateTimeOffset _transferSpeedWindowStartedAt = DateTimeOffset.MinValue;
    private long _transferSpeedWindowBytes;
    private string _lastTransferSpeedText = "0 B/s";
    private readonly object _progressUpdateLock = new();
    private DateTimeOffset _lastProgressUiAt = DateTimeOffset.MinValue;
    private double _smoothedTransferBytesPerSecond;

    public MainWindow()
    {
        InitializeComponent();
        PreflightList.ItemsSource = _logEntries;
        _networkConfig = NetworkConfigurationStore.LoadClientConfig();
        ApplyNetworkConfig();
        LocalAuditLog.Write("ClientStarted", "新电脑主程序启动。", new
        {
            _networkConfig.LocalIpAddress,
            _networkConfig.AgentIpAddress,
            _networkConfig.AgentPort
        });
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        KeepWindowInsideWorkArea();
        WindowState = WindowState.Normal;
        ShowInTaskbar = true;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        App.Log($"Main window loaded. IsVisible={IsVisible}; IsActive={IsActive}; Left={Left}; Top={Top}; Width={Width}; Height={Height}; WindowState={WindowState}");
        _ = RunLocalPreflightAsync();
    }

    private void KeepWindowInsideWorkArea()
    {
        var area = SystemParameters.WorkArea;
        const int margin = 20;

        if (Width > area.Width - margin * 2)
        {
            Width = Math.Max(MinWidth, area.Width - margin * 2);
        }

        if (Height > area.Height - margin * 2)
        {
            Height = Math.Max(MinHeight, area.Height - margin * 2);
        }

        if (Left < area.Left + margin || Left + Width > area.Right - margin)
        {
            Left = area.Left + Math.Max(margin, (area.Width - Width) / 2);
        }

        if (Top < area.Top + margin || Top + Height > area.Bottom - margin)
        {
            Top = area.Top + Math.Max(margin, (area.Height - Height) / 2);
        }
    }

    private void NetworkSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NetworkSettingsWindow(_networkConfig) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SavedConfig is not null)
        {
            _networkConfig = dialog.SavedConfig;
            ApplyNetworkConfig();
            LocalAuditLog.Write("NetworkConfigUpdated", "新电脑网络配置已更新。", new
            {
                _networkConfig.LocalIpAddress,
                _networkConfig.AgentIpAddress,
                _networkConfig.AgentPort
            });
            StatusText.Text = "网络配置已更新，后续连接将使用新的旧机 Agent 地址和端口。";
        }
    }

    private void ApplyNetworkConfig()
    {
        AgentUrlBox.Text = NetworkConfigurationStore.BuildAgentUri(_networkConfig.AgentIpAddress, _networkConfig.AgentPort).ToString();
    }

    private string? PromptForPairingCode()
    {
        var dialog = new PairingCodeWindow { Owner = this };
        return dialog.ShowDialog() == true ? dialog.PairingCode : null;
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        ScanButton.IsEnabled = false;
        StatusText.Text = "正在连接 Agent...";

        try
        {
            var agentBaseUri = NormalizeBaseUri(AgentUrlBox.Text);
            LocalAuditLog.Write("ConnectionStarted", "开始连接旧机 Agent。", new { AgentUrl = agentBaseUri.ToString() });

            var health = await _httpClient.GetFromJsonAsync<AgentHealth>(new Uri(agentBaseUri, "health"));
            if (health is null)
            {
                StatusText.Text = "Agent 未返回有效健康检查响应。";
                return;
            }

            StatusText.Text = $"已连接 {health.ComputerName}，正在配对...";
            var pairingCode = PromptForPairingCode();
            if (pairingCode is null)
            {
                StatusText.Text = "已取消连接。";
                return;
            }

            var domainUser = $"{Environment.UserDomainName}\\{Environment.UserName}";
            var pairResponse = await PostJsonAsync<PairResponse>(
                new Uri(agentBaseUri, "pair"),
                new PairRequest(Environment.MachineName, domainUser, pairingCode));

            if (pairResponse is null || !pairResponse.Accepted)
            {
                StatusText.Text = pairResponse?.Message ?? "配对失败，请检查旧机 Agent 上显示的 6 位连接码。";
                LocalAuditLog.Write("PairingFailed", "配对失败。", new { AgentUrl = agentBaseUri.ToString(), Message = pairResponse?.Message });
                return;
            }

            _lastTaskToken = pairResponse.TaskToken;
            _lastDomainUser = domainUser;
            LocalAuditLog.Write("PairingSucceeded", "配对成功。", new { AgentUrl = agentBaseUri.ToString(), health.ComputerName, DomainUser = domainUser });
            await RunAutomaticSpeedDiagnosticsAsync(agentBaseUri);
            StatusText.Text = "配对成功，正在扫描旧机...";

            var scanResult = await PostJsonAsync<ScanResult>(
                new Uri(agentBaseUri, "scan"),
                new ScanRequest(domainUser, Environment.MachineName, pairResponse.TaskToken));

            if (scanResult is null)
            {
                StatusText.Text = "扫描失败。";
                return;
            }

            _lastTaskId = scanResult.TaskId;
            _lastScanItems = scanResult.Items.Select(MigrationItemViewModel.FromItem).ToList();
            MigrationItemsGrid.ItemsSource = _lastScanItems;
            await LoadDiskItemsAsync(agentBaseUri);

            TaskSummaryText.Text = $"{scanResult.SourceComputer} -> {scanResult.TargetComputer}，{scanResult.Items.Count} 项，预计 {FormatBytes(scanResult.EstimatedBytes)}";
            ProgressBar.Value = 0;
            StartMigrationButton.IsEnabled = true;

            LocalAuditLog.Write("ScanCompleted", "旧机扫描完成，迁移任务已记录到本地审计日志。", new
            {
                scanResult.TaskId,
                scanResult.SourceComputer,
                scanResult.TargetComputer,
                ItemCount = scanResult.Items.Count,
                scanResult.EstimatedBytes,
                WarningCount = scanResult.Warnings.Count
            });
            AppendLog("通过", "旧机扫描完成", $"发现 {scanResult.Items.Count} 个迁移项，预计 {FormatBytes(scanResult.EstimatedBytes)}。", scanResult.Warnings.Count == 0 ? string.Empty : string.Join("；", scanResult.Warnings));

            StatusText.Text = scanResult.Warnings.Count == 0
                ? "扫描完成，本地审计日志已记录。"
                : $"扫描完成，存在 {scanResult.Warnings.Count} 条提醒，本地审计日志已记录。";
        }
        catch (HttpRequestException ex)
        {
            StatusText.Text = $"连接失败：{ex.Message}。请检查 Agent 地址，并确认旧机 AgentDesktop 正在运行。";
            LocalAuditLog.Write("ConnectionFailed", "连接旧机 Agent 失败。", new { Error = ex.Message, AgentUrl = AgentUrlBox.Text });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"操作失败：{ex.Message}";
            LocalAuditLog.Write("ScanException", "扫描流程出现异常。", new { Error = ex.ToString(), AgentUrl = AgentUrlBox.Text });
        }
        finally
        {
            ScanButton.IsEnabled = true;
        }
    }

    private void StartMigrationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isTransferRunning && !_isTransferPaused)
        {
            PauseTransfer();
            return;
        }

        if (_isTransferPaused)
        {
            ResumeTransfer();
            return;
        }

        StartTransfer();
    }

    private async Task RunAutomaticSpeedDiagnosticsAsync(Uri agentBaseUri)
    {
        StatusText.Text = "配对成功，正在自动测速诊断...";
        AppendLog("信息", "自动测速诊断开始", "配对成功后自动测试 Agent 链路、网络下载和本机写盘速度。", string.Empty);

        try
        {
            var report = await RunSpeedDiagnosticsAsync(agentBaseUri);
            AppendLog(report.Level, "自动测速诊断完成", report.Evidence, report.Recommendation);
            StatusText.Text = report.Status;
            LocalAuditLog.Write("SpeedDiagnosticsCompleted", "测速与瓶颈诊断完成。", new
            {
                report.AgentLinkSpeedBytesPerSecond,
                report.AgentDiskReadBytesPerSecond,
                report.GeneratedStreamBytesPerSecond,
                report.FileStreamBytesPerSecond,
                report.ClientDiskWriteBytesPerSecond,
                report.Bottleneck
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"测速诊断失败：{ex.Message}";
            AppendLog("提醒", "自动测速诊断失败", ex.Message, "自动测速失败不影响继续扫描，可稍后检查旧机 Agent 诊断接口。");
            LocalAuditLog.Write("SpeedDiagnosticsFailed", "测速与瓶颈诊断失败。", new { Error = ex.ToString(), AgentUrl = AgentUrlBox.Text });
        }
    }

    private void StartTransfer()
    {
        if (string.IsNullOrWhiteSpace(_lastTaskToken) || string.IsNullOrWhiteSpace(_lastDomainUser))
        {
            StatusText.Text = "请先完成扫描，再开始传输。";
            ProgressBar.Value = 0;
            return;
        }

        if (!_lastScanItems.Any(item => item.IsSelected) && !_diskItems.Any(item => item.IsSelected))
        {
            System.Windows.MessageBox.Show("请至少选择一个迁移项。", "未选择迁移内容", MessageBoxButton.OK, MessageBoxImage.Information);
            StatusText.Text = "未选择迁移内容。";
            ProgressBar.Value = 0;
            return;
        }

        _transferTask = RunTransferAsync(resumeExisting: false);
    }

    private void PauseTransfer()
    {
        if (_transferSession is null || !_isTransferRunning)
        {
            return;
        }

        _transferSession.PauseRequested = true;
        _isTransferPaused = true;
        StartMigrationButton.Content = "继续传输";
        StatusText.Text = "正在暂停传输，当前文件写入完成后会停止。";
        AppendLog("提醒", "传输已请求暂停", "当前文件写入完成后停止，已传输文件会保留用于断点恢复。", string.Empty);
    }

    private void ResumeTransfer()
    {
        if (_transferSession is null || !_isTransferPaused)
        {
            return;
        }

        _transferSession.PauseRequested = false;
        _isTransferPaused = false;
        _isTransferRunning = true;
        StartMigrationButton.Content = "暂停传输";
        StatusText.Text = "正在从断点继续传输...";
        AppendLog("信息", "继续传输", "从已写入文件长度恢复传输。", string.Empty);
        _transferTask = ContinueTransferAsync(_transferSession);
    }

    private async Task RunTransferAsync(bool resumeExisting)
    {
        var domainUser = _lastDomainUser ?? throw new InvalidOperationException("请先完成扫描，再开始传输。");
        var taskToken = _lastTaskToken ?? throw new InvalidOperationException("请先完成扫描，再开始传输。");
        StartMigrationButton.IsEnabled = false;
        ScanButton.IsEnabled = false;
        ProgressBar.Value = 0;
        Uri? agentBaseUri = null;
        TransferManifest? manifest = null;

        try
        {
            agentBaseUri = NormalizeBaseUri(AgentUrlBox.Text);
            _isTransferRunning = true;
            _isTransferPaused = false;
            StartMigrationButton.Content = "暂停传输";
            StartMigrationButton.IsEnabled = true;
            var selectedItemIds = GetSelectedMigrationItemIds();
            var diskSelections = GetDiskSelections();
            var userSelections = GetUserSelections();
            if (!ConfirmTransferEstimate())
            {
                StatusText.Text = "已取消传输。";
                ProgressBar.Value = 0;
                ResetTransferButton();
                return;
            }

            StatusText.Text = "正在生成传输清单...";
            AppendLog("信息", "开始生成传输清单", "正在枚举已确认选择的文件，整盘或大目录会耗时较长。", "若长时间等待，请减少磁盘数据选择范围。");
            LocalAuditLog.Write("TransferStarted", "开始生成传输清单。", new
            {
                AgentUrl = agentBaseUri.ToString(),
                SelectedItemIds = selectedItemIds,
                DiskSelections = diskSelections,
                UserSelections = userSelections
            });

            manifest = await PostJsonAsync<TransferManifest>(
                new Uri(agentBaseUri, "transfer/manifest"),
                new TransferManifestRequest(
                    domainUser,
                    Environment.MachineName,
                    taskToken,
                    selectedItemIds,
                    diskSelections,
                    userSelections));

            if (manifest is null)
            {
                StatusText.Text = "生成传输清单失败。";
                ProgressBar.Value = 0;
                ResetTransferButton();
                return;
            }

            if (manifest.Files.Count == 0)
            {
                StatusText.Text = "传输清单中没有文件。";
                ProgressBar.Value = 0;
                ResetTransferButton();
                return;
            }

            UpdateConfirmedMigrationSummary(manifest);
            _transferSession = new TransferSession(agentBaseUri, manifest);
            await ContinueTransferAsync(_transferSession);
        }
        catch (Exception ex)
        {
            if (agentBaseUri is not null && manifest is not null)
            {
                await NotifyAgentTransferCompletionAsync(agentBaseUri, null, ex.Message);
            }

            StatusText.Text = $"传输失败：{ex.Message}";
            ProgressBar.Value = 0;
            LocalAuditLog.Write("TransferException", "迁移传输出现异常。", new { Error = ex.ToString(), ManifestId = manifest?.ManifestId });
            AppendLog("阻断", "传输失败", ex.Message, "请查看本地审计日志中的 TransferException 记录。");
            ResetTransferButton();
        }
        finally
        {
            if (!_isTransferRunning && !_isTransferPaused)
            {
                ScanButton.IsEnabled = true;
            }
        }
    }

    private async Task ContinueTransferAsync(TransferSession session)
    {
        try
        {
            _isTransferRunning = true;
            StartMigrationButton.IsEnabled = true;
            StartMigrationButton.Content = "暂停传输";
            ScanButton.IsEnabled = false;

            var summary = await TransferFilesAsync(session);
            if (summary is null)
            {
                _isTransferRunning = false;
                _isTransferPaused = true;
                StartMigrationButton.Content = "继续传输";
                StatusText.Text = "传输已暂停，可点击继续传输从断点恢复。";
                return;
            }

            var knownFolderRestore = await RestoreKnownFoldersAsync(session.Manifest, summary);
            var browserRestore = await RestoreBrowserBookmarksAsync(session.Manifest, summary);
            var emailRestore = await RestoreEmailConfigurationAsync(session.Manifest, summary);
            var chatRestore = await RestoreChatRecordsAsync(session.Manifest, summary);
            await NotifyAgentTransferCompletionAsync(session.AgentBaseUri, summary, null);
            LocalAuditLog.Write("TransferCompleted", "迁移传输完成。", new
            {
                summary.ManifestId,
                summary.TotalFiles,
                summary.SucceededFiles,
                summary.FailedFiles,
                summary.TotalBytes,
                summary.TransferredBytes,
                KnownFolderRestore = new
                {
                    knownFolderRestore.Succeeded,
                    knownFolderRestore.RestoredFiles,
                    knownFolderRestore.Messages
                },
                EmailRestore = new
                {
                    emailRestore.Succeeded,
                    emailRestore.SignatureFiles,
                    emailRestore.PstFiles,
                    emailRestore.Messages
                },
                BrowserRestore = new
                {
                    browserRestore.Succeeded,
                    browserRestore.ChromeFiles,
                    browserRestore.EdgeFiles,
                    browserRestore.Messages
                },
                ChatRestore = new
                {
                    chatRestore.Succeeded,
                    chatRestore.RestoredFiles,
                    chatRestore.Messages
                }
            });
            var firstFailure = summary.Results.FirstOrDefault(result => !result.Succeeded);
            var failureDetail = firstFailure is null
                ? string.Empty
                : $"首个失败：{firstFailure.RelativeTargetPath}，原因：{firstFailure.Message}";
            AppendLog(summary.FailedFiles == 0 ? "通过" : "提醒", "迁移传输完成", $"{summary.SucceededFiles}/{summary.TotalFiles} 个文件成功，已复制 {FormatBytes(summary.TransferredBytes)}。", summary.FailedFiles == 0 ? string.Empty : $"失败 {summary.FailedFiles} 个文件。{failureDetail}");
            AppendLog(knownFolderRestore.Succeeded ? "通过" : "提醒", "用户个人文件夹恢复", knownFolderRestore.Summary, string.Join("；", knownFolderRestore.Messages));
            AppendLog(browserRestore.Succeeded ? "通过" : "提醒", "浏览器收藏夹恢复", browserRestore.Summary, string.Join("；", browserRestore.Messages));
            AppendLog(emailRestore.Succeeded ? "通过" : "提醒", "邮箱配置恢复", emailRestore.Summary, string.Join("；", emailRestore.Messages));
            AppendLog(chatRestore.Succeeded ? "通过" : "提醒", "通讯软件聊天记录恢复", chatRestore.Summary, string.Join("；", chatRestore.Messages));

            StatusText.Text = summary.FailedFiles == 0
                ? $"传输完成：{summary.SucceededFiles}/{summary.TotalFiles} 个文件成功，已复制 {FormatBytes(summary.TransferredBytes)}。"
                : $"传输完成但有失败：成功 {summary.SucceededFiles} 个，失败 {summary.FailedFiles} 个。{failureDetail}";
            ProgressBar.Value = summary.TotalFiles == 0
                ? 0
                : summary.FailedFiles == 0
                    ? 100
                    : Math.Min(99, summary.TransferredBytes * 100.0 / Math.Max(1, summary.TotalBytes));
            _transferSession = null;
            ResetTransferButton();
        }
        catch (Exception ex)
        {
            await NotifyAgentTransferCompletionAsync(session.AgentBaseUri, null, ex.Message);
            StatusText.Text = $"传输失败：{ex.Message}";
            ProgressBar.Value = 0;
            LocalAuditLog.Write("TransferException", "迁移传输出现异常。", new { Error = ex.ToString(), session.Manifest.ManifestId });
            AppendLog("阻断", "传输失败", ex.Message, "请查看本地审计日志中的 TransferException 或 TransferFileFailed 记录。");
            _transferSession = null;
            ResetTransferButton();
        }
    }

    private void ResetTransferButton()
    {
        _isTransferRunning = false;
        _isTransferPaused = false;
        StartMigrationButton.Content = "开始传输";
        StartMigrationButton.IsEnabled = _lastTaskToken is not null;
        ScanButton.IsEnabled = true;
    }

    private async void DiskItemsGrid_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (IsFromSelectionColumn(e.OriginalSource as DependencyObject))
        {
            e.Handled = true;
            return;
        }

        if (DiskItemsGrid.SelectedItem is not DiskMigrationViewModel disk)
        {
            return;
        }

        try
        {
            var agentBaseUri = NormalizeBaseUri(AgentUrlBox.Text);
            var response = await _httpClient.GetFromJsonAsync<DiskMigrationNodesResponse>(
                new Uri(agentBaseUri, $"disks/{Uri.EscapeDataString(disk.DriveName)}/nodes"));

            if (response is null)
            {
                StatusText.Text = "读取磁盘目录失败。";
                return;
            }

            var dialog = new DiskSelectionWindow(_httpClient, agentBaseUri, disk, response.Nodes) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                disk.IncludedPaths = dialog.IncludedPaths;
                disk.ExcludedPaths = dialog.ExcludedPaths;
                disk.TargetPath = dialog.TargetPath;
                disk.IsSelected = dialog.IsSelected;
                DiskItemsGrid.Items.Refresh();
                StatusText.Text = $"已更新 {disk.DisplayName} 的迁移选择。";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"读取磁盘目录失败：{ex.Message}";
        }
    }

    private async void MigrationItemsGrid_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (IsFromSelectionColumn(e.OriginalSource as DependencyObject))
        {
            e.Handled = true;
            return;
        }

        if (MigrationItemsGrid.SelectedItem is not MigrationItemViewModel item)
        {
            return;
        }

        try
        {
            var agentBaseUri = NormalizeBaseUri(AgentUrlBox.Text);
            var response = await _httpClient.GetFromJsonAsync<UserMigrationNodesResponse>(
                new Uri(agentBaseUri, $"migration-items/{Uri.EscapeDataString(item.Id)}/nodes"));

            if (response is null || response.Nodes.Count == 0)
            {
                StatusText.Text = response?.Warnings.Count > 0
                    ? string.Join("；", response.Warnings)
                    : "该迁移项当前没有可浏览的文件。";
                return;
            }

            var dialog = new UserDataSelectionWindow(_httpClient, agentBaseUri, item, response.Nodes) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                item.IncludedPaths = dialog.IncludedPaths;
                item.ExcludedPaths = dialog.ExcludedPaths;
                item.IsSelected = dialog.IsSelected;
                MigrationItemsGrid.Items.Refresh();
                StatusText.Text = $"已更新 {item.Name} 的迁移选择。";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"读取用户数据目录失败：{ex.Message}";
        }
    }

    private async Task RunLocalPreflightAsync()
    {
        StatusText.Text = "正在后台执行新机预检...";
        AppendLog("信息", "新机预检开始", "程序启动后自动执行新机预检。", string.Empty);

        try
        {
            var result = await Task.Run(() => _preflightService.Run());
            var blockingCount = result.Checks.Count(check => check.IsBlocking && !check.Passed);

            foreach (var check in result.Checks)
            {
                AppendLogFromPreflight(check);
            }

            StatusText.Text = blockingCount == 0
                ? "新机预检完成：无阻断项。"
                : $"新机预检完成：存在 {blockingCount} 个阻断项。";
            LocalAuditLog.Write("PreflightCompleted", "新机预检完成。", new
            {
                result.ComputerName,
                result.DomainName,
                result.CurrentUser,
                BlockingCount = blockingCount,
                CheckCount = result.Checks.Count
            });
            AppendLog(blockingCount == 0 ? "通过" : "阻断", "新机预检完成", $"共检查 {result.Checks.Count} 项，阻断项 {blockingCount} 个。", blockingCount == 0 ? string.Empty : "请先处理阻断项再执行正式迁移。");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"新机预检失败：{ex.Message}";
            LocalAuditLog.Write("PreflightFailed", "新机预检失败。", new { Error = ex.ToString() });
            AppendLog("阻断", "新机预检失败", ex.Message, "请查看本地审计日志。");
        }
    }

    private async Task<T?> PostJsonAsync<T>(Uri uri, object payload)
    {
        using var response = await _httpClient.PostAsJsonAsync(uri, payload);
        if (!response.IsSuccessStatusCode)
        {
            StatusText.Text = $"请求失败：{(int)response.StatusCode} {response.ReasonPhrase}";
            return default;
        }

        return await response.Content.ReadFromJsonAsync<T>();
    }

    private async Task LoadDiskItemsAsync(Uri agentBaseUri)
    {
        var disks = await _httpClient.GetFromJsonAsync<DiskMigrationSummariesResponse>(new Uri(agentBaseUri, "disks"));
        _diskItems = disks?.Disks.Select(DiskMigrationViewModel.FromSummary).ToList() ?? [];
        DiskItemsGrid.ItemsSource = _diskItems;
    }

    private async Task NotifyAgentTransferCompletionAsync(Uri agentBaseUri, TransferSummary? summary, string? errorMessage)
    {
        var report = summary is null
            ? new AgentTransferCompletionReport(Guid.Empty, false, 0, 0, 1, 0, 0, $"传输失败：{errorMessage ?? "未知错误"}")
            : new AgentTransferCompletionReport(
                summary.ManifestId,
                summary.FailedFiles == 0,
                summary.TotalFiles,
                summary.SucceededFiles,
                summary.FailedFiles,
                summary.TotalBytes,
                summary.TransferredBytes,
                summary.FailedFiles == 0
                    ? $"传输完成：{summary.SucceededFiles}/{summary.TotalFiles} 个文件成功。"
                    : $"传输完成但有错误：成功 {summary.SucceededFiles} 个，失败 {summary.FailedFiles} 个。");

        await _httpClient.PostAsJsonAsync(new Uri(agentBaseUri, "transfer/complete"), report);
    }

    private async Task<SpeedDiagnosticViewModel> RunSpeedDiagnosticsAsync(Uri agentBaseUri)
    {
        const long networkTestBytes = 32L * 1024 * 1024;
        const long writeTestBytes = 32L * 1024 * 1024;

        var agentReport = await _httpClient.GetFromJsonAsync<AgentDiagnosticReport>(new Uri(agentBaseUri, "diagnostics/agent"))
            ?? new AgentDiagnosticReport("未知", string.Empty, 0, 0, string.Empty, ["Agent 未返回诊断数据。"]);
        var generatedStreamBytesPerSecond = await MeasureNetworkDownloadAsync(new Uri(agentBaseUri, $"diagnostics/network-stream?bytes={networkTestBytes}"));
        var fileStreamBytesPerSecond = await MeasureNetworkDownloadAsync(new Uri(agentBaseUri, $"diagnostics/file-stream?bytes={networkTestBytes}"));
        var clientWriteBytesPerSecond = await MeasureClientDiskWriteAsync(writeTestBytes);
        var linkBytesPerSecond = agentReport.LinkSpeedBitsPerSecond > 0
            ? agentReport.LinkSpeedBitsPerSecond / 8.0
            : 0;

        var bottleneck = ResolveBottleneck(agentReport, generatedStreamBytesPerSecond, fileStreamBytesPerSecond, clientWriteBytesPerSecond);
        var evidence = $"旧机链路 {FormatLinkSpeed(agentReport.LinkSpeedBitsPerSecond)}；动态流 {FormatBytes((long)generatedStreamBytesPerSecond)}/s；真实文件流 {FormatBytes((long)fileStreamBytesPerSecond)}/s；旧机读盘 {FormatBytes((long)agentReport.DiskReadBytesPerSecond)}/s；新机写盘 {FormatBytes((long)clientWriteBytesPerSecond)}/s。";
        var recommendation = BuildDiagnosticRecommendation(agentReport, generatedStreamBytesPerSecond, fileStreamBytesPerSecond, clientWriteBytesPerSecond, bottleneck);
        var level = bottleneck == "链路速率偏低" || bottleneck == "网络吞吐偏低" ? "阻断" : "提醒";
        var status = $"测速完成：瓶颈判断为 {bottleneck}。";

        return new SpeedDiagnosticViewModel(
            level,
            status,
            evidence,
            recommendation,
            linkBytesPerSecond,
            agentReport.DiskReadBytesPerSecond,
            generatedStreamBytesPerSecond,
            fileStreamBytesPerSecond,
            clientWriteBytesPerSecond,
            bottleneck);
    }

    private async Task<double> MeasureNetworkDownloadAsync(Uri uri)
    {
        using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[4 * 1024 * 1024];
        long total = 0;
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        watch.Stop();
        return total / Math.Max(0.001, watch.Elapsed.TotalSeconds);
    }

    private static async Task<double> MeasureClientDiskWriteAsync(long bytes)
    {
        const int bufferBytes = 4 * 1024 * 1024;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCRefresh", "Diagnostics");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "client-write-test.bin");
        var buffer = new byte[bufferBytes];
        new Random(9527).NextBytes(buffer);

        try
        {
            var remaining = bytes;
            var watch = Stopwatch.StartNew();
            await using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferBytes, useAsync: true))
            {
                while (remaining > 0)
                {
                    var write = (int)Math.Min(buffer.Length, remaining);
                    await output.WriteAsync(buffer.AsMemory(0, write));
                    remaining -= write;
                }

                await output.FlushAsync();
            }

            watch.Stop();
            return bytes / Math.Max(0.001, watch.Elapsed.TotalSeconds);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static string ResolveBottleneck(
        AgentDiagnosticReport agentReport,
        double generatedStreamBytesPerSecond,
        double fileStreamBytesPerSecond,
        double clientWriteBytesPerSecond)
    {
        if (agentReport.LinkSpeedBitsPerSecond > 0 && agentReport.LinkSpeedBitsPerSecond <= 100_000_000)
        {
            return "链路速率偏低";
        }

        if (fileStreamBytesPerSecond < 20 * 1024 * 1024)
        {
            return "网络吞吐偏低";
        }

        if (fileStreamBytesPerSecond < generatedStreamBytesPerSecond * 0.65)
        {
            return "真实文件流吞吐偏低";
        }

        if (agentReport.DiskReadBytesPerSecond > 0 && agentReport.DiskReadBytesPerSecond < fileStreamBytesPerSecond * 0.75)
        {
            return "旧机读盘偏慢";
        }

        if (clientWriteBytesPerSecond > 0 && clientWriteBytesPerSecond < fileStreamBytesPerSecond * 0.75)
        {
            return "新机写盘偏慢";
        }

        return "未发现明显单点瓶颈";
    }

    private static string BuildDiagnosticRecommendation(
        AgentDiagnosticReport agentReport,
        double generatedStreamBytesPerSecond,
        double fileStreamBytesPerSecond,
        double clientWriteBytesPerSecond,
        string bottleneck)
    {
        var notes = new List<string>(agentReport.Notes);
        switch (bottleneck)
        {
            case "链路速率偏低":
                notes.Add("优先检查两端网卡 LinkSpeed、网线规格、双工模式和节能网卡选项。");
                break;
            case "网络吞吐偏低":
                notes.Add("真实文件流测速低，建议检查是否协商到百兆、是否走无线/虚拟网卡、防火墙或杀毒是否拦截。");
                break;
            case "真实文件流吞吐偏低":
                notes.Add("动态流明显高于真实文件流，说明真实文件读取或文件响应路径存在额外开销，建议后续优先优化大文件 FileStream 传输路径。");
                break;
            case "旧机读盘偏慢":
                notes.Add("旧机读盘低于真实文件流吞吐，建议关闭占用磁盘的软件，排查机械硬盘、坏道或杀毒实时扫描。");
                break;
            case "新机写盘偏慢":
                notes.Add("新机写盘低于真实文件流吞吐，建议检查目标盘剩余空间、U盘/移动硬盘、BitLocker 或杀毒实时扫描。");
                break;
            default:
                notes.Add("当前测速未发现明显单点瓶颈，可继续观察真实迁移时是否受大量小文件影响。");
                break;
        }

        notes.Add($"动态流约 {FormatBytesStatic((long)generatedStreamBytesPerSecond)}/s，真实文件流约 {FormatBytesStatic((long)fileStreamBytesPerSecond)}/s，新机写盘约 {FormatBytesStatic((long)clientWriteBytesPerSecond)}/s。");
        return string.Join("；", notes.Distinct());
    }

    private static string FormatLinkSpeed(long bitsPerSecond)
    {
        if (bitsPerSecond <= 0)
        {
            return "未知";
        }

        return bitsPerSecond >= 1_000_000_000
            ? $"{bitsPerSecond / 1_000_000_000.0:0.##} Gbps"
            : $"{bitsPerSecond / 1_000_000.0:0.##} Mbps";
    }

    private static string FormatBytesStatic(long bytes)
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

    private async Task<TransferSummary?> TransferFilesAsync(TransferSession session)
    {
        const int smallFileThreshold = 2 * 1024 * 1024;
        const int smallBatchMaxBytes = 32 * 1024 * 1024;
        const int largeFileConcurrency = 2;
        var manifest = session.Manifest;
        long transferredBytes = session.Results.Where(result => result.Succeeded).Sum(result => result.SizeBytes);
        var totalBytes = Math.Max(1, manifest.TotalBytes);
        ResetTransferSpeed(transferredBytes);
        var targetRoot = GetTransferRoot(manifest.ManifestId);
        var succeededFileIds = session.Results
            .Where(result => result.Succeeded)
            .Select(result => result.FileId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingFiles = manifest.Files
            .Where(file => !succeededFileIds.Contains(file.FileId))
            .ToArray();
        var results = new ConcurrentBag<TransferFileResult>();

        foreach (var batch in BuildSmallFileBatches(pendingFiles.Where(file => file.SizeBytes <= smallFileThreshold), smallBatchMaxBytes))
        {
            if (session.PauseRequested)
            {
                return null;
            }

            try
            {
                var response = await _httpClient.PostAsJsonAsync(new Uri(session.AgentBaseUri, "transfer/files/batch"), new TransferFileBatchRequest(batch.Select(file => file.FileId).ToArray()));
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"小文件批量传输失败：{(int)response.StatusCode} {response.ReasonPhrase}");
                }

                var batchResponse = await response.Content.ReadFromJsonAsync<TransferFileBatchResponse>();
                var batchFileMap = batch.ToDictionary(file => file.FileId, StringComparer.OrdinalIgnoreCase);
                foreach (var failed in batchResponse?.FailedFiles ?? [])
                {
                    results.Add(failed);
                }

                foreach (var item in batchResponse?.Files ?? [])
                {
                    if (!batchFileMap.TryGetValue(item.FileId, out var file))
                    {
                        continue;
                    }

                    var targetPath = ResolveActualTargetPath(targetRoot, manifest, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    await File.WriteAllBytesAsync(targetPath, item.Data);
                    results.Add(ValidateCopiedFile(file, targetPath));
                    var current = Interlocked.Add(ref transferredBytes, item.Data.Length);
                    RecordTransferSpeedBytes(item.Data.Length);
                    UpdateTransferProgress(item.RelativeTargetPath, current, totalBytes);
                }
            }
            catch (Exception ex)
            {
                foreach (var file in batch)
                {
                    results.Add(LogTransferFailure(file, ex.Message));
                }
            }
        }

        var largeFiles = pendingFiles.Where(file => file.SizeBytes > smallFileThreshold).ToArray();
        using var gate = new SemaphoreSlim(largeFileConcurrency);
        var largeTasks = largeFiles.Select(async file =>
        {
            await gate.WaitAsync();
            try
            {
                if (session.PauseRequested)
                {
                    return;
                }

                var result = await TransferSingleFileAsync(session, file, targetRoot, totalBytes, value => Interlocked.Add(ref transferredBytes, value));
                results.Add(result);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(largeTasks);
        if (session.PauseRequested)
        {
            return null;
        }

        foreach (var result in results)
        {
            session.Results.RemoveAll(existing => existing.FileId == result.FileId);
            session.Results.Add(result);
        }

        return new TransferSummary(
            manifest.ManifestId,
            manifest.Files.Count,
            session.Results.Count(result => result.Succeeded),
            session.Results.Count(result => !result.Succeeded),
            manifest.TotalBytes,
            session.Results.Where(result => result.Succeeded).Sum(result => result.SizeBytes),
            session.Results);
    }

    private async Task<TransferFileResult> TransferSingleFileAsync(TransferSession session, TransferFile file, string targetRoot, long totalBytes, Func<long, long> addTransferredBytes)
    {
        const int streamBufferSize = 4 * 1024 * 1024;
        const long parallelThresholdBytes = 256L * 1024 * 1024;
        UpdateTransferProgress(file.RelativeTargetPath, addTransferredBytes(0), totalBytes);

        try
        {
            var targetPath = ResolveActualTargetPath(targetRoot, session.Manifest, file);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            var existingBytes = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0;
            if (existingBytes == 0 && file.SizeBytes >= parallelThresholdBytes)
            {
                return await TransferLargeFileInParallelAsync(session, file, targetPath, totalBytes, addTransferredBytes);
            }

            if (existingBytes > file.SizeBytes)
            {
                File.Delete(targetPath);
                existingBytes = 0;
            }

            await using var output = new FileStream(targetPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, bufferSize: streamBufferSize, useAsync: true);
            output.Seek(existingBytes, SeekOrigin.Begin);

            var offset = existingBytes;
            if (existingBytes > 0)
            {
                addTransferredBytes(existingBytes);
            }

            if (offset >= file.SizeBytes)
            {
                return ValidateCopiedFile(file, targetPath);
            }

            var streamUri = new Uri(session.AgentBaseUri, $"transfer/files/{Uri.EscapeDataString(file.FileId)}/stream?offset={offset}");
            using var response = await _httpClient.GetAsync(streamUri, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"文件流传输失败：{(int)response.StatusCode} {response.ReasonPhrase}");
            }

            await using var input = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[streamBufferSize];
            while (offset < file.SizeBytes)
            {
                if (session.PauseRequested)
                {
                    await output.FlushAsync();
                    return new TransferFileResult(file.FileId, file.RelativeTargetPath, false, file.SizeBytes, "传输已暂停。");
                }

                var read = await input.ReadAsync(buffer);
                if (read <= 0)
                {
                    break;
                }

                await output.WriteAsync(buffer.AsMemory(0, read));
                offset += read;
                var current = addTransferredBytes(read);
                RecordTransferSpeedBytes(read);
                UpdateTransferProgress(file.RelativeTargetPath, current, totalBytes);
            }

            await output.FlushAsync();
            return ValidateCopiedFile(file, targetPath);
        }
        catch (Exception ex)
        {
            return LogTransferFailure(file, ex.Message);
        }
    }

    private async Task<TransferFileResult> TransferLargeFileInParallelAsync(TransferSession session, TransferFile file, string targetPath, long totalBytes, Func<long, long> addTransferredBytes)
    {
        const int streamBufferSize = 4 * 1024 * 1024;
        const int rangeConcurrency = 2;
        const long rangeSizeBytes = 64L * 1024 * 1024;

        var tempPath = $"{targetPath}.pcrefresh-part";
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            File.Create(tempPath).Dispose();

            var ranges = BuildTransferRanges(file.SizeBytes, rangeSizeBytes);
            var nextRangeIndex = -1;
            var workers = Enumerable.Range(0, Math.Min(rangeConcurrency, ranges.Count))
                .Select(_ => Task.Run(async () =>
                {
                    while (!session.PauseRequested)
                    {
                        var rangeIndex = Interlocked.Increment(ref nextRangeIndex);
                        if (rangeIndex >= ranges.Count)
                        {
                            return;
                        }

                        var range = ranges[rangeIndex];
                        await TransferFileRangeAsync(session, file, tempPath, range.Offset, range.Length, streamBufferSize, totalBytes, addTransferredBytes);
                    }
                }))
                .ToArray();

            await Task.WhenAll(workers);
            if (session.PauseRequested)
            {
                DeleteIfExists(tempPath);
                return new TransferFileResult(file.FileId, file.RelativeTargetPath, false, file.SizeBytes, "传输已暂停。");
            }

            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            File.Move(tempPath, targetPath);
            return ValidateCopiedFile(file, targetPath);
        }
        catch (Exception ex)
        {
            DeleteIfExists(tempPath);
            return LogTransferFailure(file, ex.Message);
        }
    }

    private async Task TransferFileRangeAsync(
        TransferSession session,
        TransferFile file,
        string tempPath,
        long offset,
        long length,
        int streamBufferSize,
        long totalBytes,
        Func<long, long> addTransferredBytes)
    {
        var streamUri = new Uri(session.AgentBaseUri, $"transfer/files/{Uri.EscapeDataString(file.FileId)}/stream?offset={offset}&length={length}");
        using var response = await _httpClient.GetAsync(streamUri, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"文件区间传输失败：{(int)response.StatusCode} {response.ReasonPhrase}");
        }

        await using var input = await response.Content.ReadAsStreamAsync();
        using var outputHandle = File.OpenHandle(
            tempPath,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite,
            FileOptions.Asynchronous);

        var remaining = length;
        var writeOffset = offset;
        var buffer = new byte[streamBufferSize];
        while (remaining > 0)
        {
            if (session.PauseRequested)
            {
                return;
            }

            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
            if (read <= 0)
            {
                throw new EndOfStreamException($"文件区间提前结束：{file.RelativeTargetPath}，offset={offset}，剩余={remaining}。");
            }

            await RandomAccess.WriteAsync(outputHandle, buffer.AsMemory(0, read), writeOffset);
            writeOffset += read;
            remaining -= read;
            var current = addTransferredBytes(read);
            RecordTransferSpeedBytes(read);
            UpdateTransferProgress(file.RelativeTargetPath, current, totalBytes);
        }
    }

    private static IReadOnlyList<(long Offset, long Length)> BuildTransferRanges(long totalBytes, long rangeSizeBytes)
    {
        var ranges = new List<(long Offset, long Length)>();
        for (long offset = 0; offset < totalBytes; offset += rangeSizeBytes)
        {
            ranges.Add((offset, Math.Min(rangeSizeBytes, totalBytes - offset)));
        }

        return ranges;
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup only.
        }
    }

    private static IReadOnlyList<IReadOnlyList<TransferFile>> BuildSmallFileBatches(IEnumerable<TransferFile> files, int maxBatchBytes)
    {
        var batches = new List<IReadOnlyList<TransferFile>>();
        var current = new List<TransferFile>();
        long currentBytes = 0;
        foreach (var file in files.OrderBy(file => file.RelativeTargetPath, StringComparer.OrdinalIgnoreCase))
        {
            if (current.Count > 0 && currentBytes + file.SizeBytes > maxBatchBytes)
            {
                batches.Add(current.ToArray());
                current.Clear();
                currentBytes = 0;
            }

            current.Add(file);
            currentBytes += file.SizeBytes;
        }

        if (current.Count > 0)
        {
            batches.Add(current.ToArray());
        }

        return batches;
    }

    private string ResolveActualTargetPath(string targetRoot, TransferManifest manifest, TransferFile file)
    {
        var targetPath = ResolveTransferTargetPath(targetRoot, file.RelativeTargetPath);
        return IsCurrentComputerManifest(manifest) && IsSameFullPath(targetPath, file.SourcePath)
            ? Path.Combine(GetSelfTestTransferRoot(manifest.ManifestId), SanitizeRelativePath(file.RelativeTargetPath))
            : targetPath;
    }

    private TransferFileResult ValidateCopiedFile(TransferFile file, string targetPath)
    {
        var copiedSize = new FileInfo(targetPath).Length;
        if (copiedSize != file.SizeBytes)
        {
            LocalAuditLog.Write("TransferFileFailed", "单文件传输大小校验失败。", new { file.FileId, file.MigrationItemId, file.RelativeTargetPath, file.SizeBytes, ActualBytes = copiedSize });
            return new TransferFileResult(file.FileId, file.RelativeTargetPath, false, file.SizeBytes, $"文件大小不一致，预期 {file.SizeBytes} 字节，实际 {copiedSize} 字节。");
        }

        return new TransferFileResult(file.FileId, file.RelativeTargetPath, true, file.SizeBytes, "已复制并通过大小校验。");
    }

    private static TransferFileResult LogTransferFailure(TransferFile file, string message)
    {
        LocalAuditLog.Write("TransferFileFailed", "单文件传输失败。", new { file.FileId, file.MigrationItemId, file.RelativeTargetPath, file.SizeBytes, Error = message });
        return new TransferFileResult(file.FileId, file.RelativeTargetPath, false, file.SizeBytes, message);
    }

    private void UpdateTransferProgress(string relativeTargetPath, long transferredBytes, long totalBytes)
    {
        var now = DateTimeOffset.Now;
        lock (_progressUpdateLock)
        {
            if (transferredBytes < totalBytes && (now - _lastProgressUiAt).TotalMilliseconds < 250)
            {
                return;
            }

            _lastProgressUiAt = now;
        }

        var progressValue = totalBytes <= 0
            ? 0
            : Math.Min(99, transferredBytes * 100.0 / totalBytes);
        var shortPath = ShortenTransferPath(relativeTargetPath);
        var speedText = FormatTransferSpeed();

        Dispatcher.BeginInvoke(new Action(() =>
        {
            StatusText.Text = $"正在传输 {shortPath}";
            StatusText.ToolTip = relativeTargetPath;
            ProgressBar.Value = Math.Max(ProgressBar.Value, progressValue);
            if (!string.IsNullOrWhiteSpace(_confirmedMigrationSummaryBase))
            {
                TaskSummaryText.Text = $"{_confirmedMigrationSummaryBase}，实时速度 {speedText}";
            }
        }));
    }

    private async Task<EmailRestoreResult> RestoreEmailConfigurationAsync(TransferManifest manifest, TransferSummary summary)
    {
        var succeededFileIds = summary.Results
            .Where(result => result.Succeeded)
            .Select(result => result.FileId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outlookFiles = manifest.Files
            .Where(file => string.Equals(file.MigrationItemId, "outlook-signatures-pst", StringComparison.OrdinalIgnoreCase))
            .Where(file => succeededFileIds.Contains(file.FileId))
            .ToArray();

        if (outlookFiles.Length == 0)
        {
            return new EmailRestoreResult(true, 0, 0, ["未选择或未成功传输 Outlook 邮箱配置文件，跳过自动恢复。"]);
        }

        return await Task.Run(() =>
        {
            var messages = new List<string>();
            var transferRoot = GetTransferRoot(manifest.ManifestId);
            var signatureTarget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Signatures");
            var pstTarget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Outlook Files");
            var signatureFiles = 0;
            var pstFiles = 0;

            try
            {
                foreach (var file in outlookFiles)
                {
                    var sourcePath = Path.Combine(transferRoot, SanitizeRelativePath(file.RelativeTargetPath));
                    if (!File.Exists(sourcePath))
                    {
                        continue;
                    }

                    if (TryGetRelativeChild(file.RelativeTargetPath, Path.Combine("Outlook", "Signatures"), out var signatureChild))
                    {
                        CopyRestoredFile(sourcePath, Path.Combine(signatureTarget, SanitizeRelativePath(signatureChild)));
                        signatureFiles++;
                        continue;
                    }

                    if (TryGetRelativeChild(file.RelativeTargetPath, Path.Combine("Outlook", "PST"), out var pstChild))
                    {
                        CopyRestoredFile(sourcePath, Path.Combine(pstTarget, SanitizeRelativePath(pstChild)));
                        pstFiles++;
                    }
                }

                messages.Add(signatureFiles > 0 ? $"Outlook 签名已恢复到 {signatureTarget}，文件 {signatureFiles} 个。" : "未发现已成功传输的 Outlook 签名文件。");
                messages.Add(pstFiles > 0 ? $"PST 文件已恢复到 {pstTarget}，文件 {pstFiles} 个。" : "未发现已成功传输的 PST 文件。");
                messages.Add("OST 缓存文件按设计不迁移，需要由邮箱重新同步生成。");

                return new EmailRestoreResult(true, signatureFiles, pstFiles, messages);
            }
            catch (Exception ex)
            {
                messages.Add($"邮箱配置恢复失败：{ex.Message}");
                return new EmailRestoreResult(false, signatureFiles, pstFiles, messages);
            }
        });
    }

    private async Task<KnownFolderRestoreResult> RestoreKnownFoldersAsync(TransferManifest manifest, TransferSummary summary)
    {
        var succeededFileIds = summary.Results
            .Where(result => result.Succeeded)
            .Select(result => result.FileId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownFolderFiles = manifest.Files
            .Where(file => string.Equals(file.MigrationItemId, "known-folders", StringComparison.OrdinalIgnoreCase))
            .Where(file => succeededFileIds.Contains(file.FileId))
            .ToArray();

        if (knownFolderFiles.Length == 0)
        {
            return new KnownFolderRestoreResult(true, 0, ["未选择或未成功传输用户个人文件夹，跳过自动恢复。"]);
        }

        return await Task.Run(() =>
        {
            var messages = new List<string>();
            var transferRoot = GetTransferRoot(manifest.ManifestId);
            var restoredFiles = 0;
            var skippedFiles = 0;

            try
            {
                foreach (var file in knownFolderFiles)
                {
                    var sourcePath = Path.Combine(transferRoot, SanitizeRelativePath(file.RelativeTargetPath));
                    if (!File.Exists(sourcePath))
                    {
                        skippedFiles++;
                        continue;
                    }

                    if (!TryResolveKnownFolderTarget(file.RelativeTargetPath, out var targetPath))
                    {
                        skippedFiles++;
                        continue;
                    }

                    CopyRestoredFileWithBackup(sourcePath, targetPath);
                    restoredFiles++;
                }

                messages.Add(restoredFiles > 0 ? $"用户个人文件夹已恢复 {restoredFiles} 个文件。" : "未恢复任何用户个人文件夹文件。");
                if (skippedFiles > 0)
                {
                    messages.Add($"跳过 {skippedFiles} 个无法匹配目标目录或源缓存不存在的文件。");
                }

                return new KnownFolderRestoreResult(true, restoredFiles, messages);
            }
            catch (Exception ex)
            {
                messages.Add($"用户个人文件夹恢复失败：{ex.Message}");
                return new KnownFolderRestoreResult(false, restoredFiles, messages);
            }
        });
    }

    private async Task<BrowserRestoreResult> RestoreBrowserBookmarksAsync(TransferManifest manifest, TransferSummary summary)
    {
        var succeededFileIds = summary.Results
            .Where(result => result.Succeeded)
            .Select(result => result.FileId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var browserFiles = manifest.Files
            .Where(file => string.Equals(file.MigrationItemId, "browser-bookmarks", StringComparison.OrdinalIgnoreCase))
            .Where(file => succeededFileIds.Contains(file.FileId))
            .ToArray();

        if (browserFiles.Length == 0)
        {
            return new BrowserRestoreResult(true, 0, 0, ["未选择或未成功传输浏览器收藏夹文件，跳过自动恢复。"]);
        }

        return await Task.Run(() =>
        {
            var messages = new List<string>();
            var transferRoot = GetTransferRoot(manifest.ManifestId);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var chromeTarget = Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Bookmarks");
            var edgeTarget = Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Bookmarks");
            var chromeFiles = 0;
            var edgeFiles = 0;

            try
            {
                foreach (var file in browserFiles)
                {
                    var sourcePath = Path.Combine(transferRoot, SanitizeRelativePath(file.RelativeTargetPath));
                    if (!File.Exists(sourcePath))
                    {
                        continue;
                    }

                    if (file.RelativeTargetPath.Replace('/', '\\').StartsWith(@"Browsers\Chrome\", StringComparison.OrdinalIgnoreCase))
                    {
                        CopyRestoredFileWithBackup(sourcePath, chromeTarget);
                        chromeFiles++;
                        continue;
                    }

                    if (file.RelativeTargetPath.Replace('/', '\\').StartsWith(@"Browsers\Edge\", StringComparison.OrdinalIgnoreCase))
                    {
                        CopyRestoredFileWithBackup(sourcePath, edgeTarget);
                        edgeFiles++;
                    }
                }

                messages.Add(chromeFiles > 0 ? $"Chrome 收藏夹已恢复到 {chromeTarget}。" : "未发现已成功传输的 Chrome 收藏夹文件。");
                messages.Add(edgeFiles > 0 ? $"Edge 收藏夹已恢复到 {edgeTarget}。" : "未发现已成功传输的 Edge 收藏夹文件。");
                messages.Add("浏览器已保存密码不迁移，需要通过浏览器账号同步或手工重新登录。");

                return new BrowserRestoreResult(true, chromeFiles, edgeFiles, messages);
            }
            catch (Exception ex)
            {
                messages.Add($"浏览器收藏夹恢复失败：{ex.Message}");
                return new BrowserRestoreResult(false, chromeFiles, edgeFiles, messages);
            }
        });
    }

    private static void CopyRestoredFile(string sourcePath, string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.Copy(sourcePath, targetPath, overwrite: true);
    }

    private async Task<ChatRestoreResult> RestoreChatRecordsAsync(TransferManifest manifest, TransferSummary summary)
    {
        var succeededFileIds = summary.Results
            .Where(result => result.Succeeded)
            .Select(result => result.FileId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chatFiles = manifest.Files
            .Where(file => string.Equals(file.MigrationItemId, "chat-records", StringComparison.OrdinalIgnoreCase))
            .Where(file => succeededFileIds.Contains(file.FileId))
            .ToArray();

        if (chatFiles.Length == 0)
        {
            return new ChatRestoreResult(true, 0, ["未选择或未成功传输通讯软件聊天记录，跳过自动恢复。"]);
        }

        return await Task.Run(() =>
        {
            var messages = new List<string>();
            var transferRoot = GetTransferRoot(manifest.ManifestId);
            var restoredFiles = 0;
            var skippedFiles = 0;

            foreach (var file in chatFiles)
            {
                var sourcePath = Path.Combine(transferRoot, SanitizeRelativePath(file.RelativeTargetPath));
                if (!File.Exists(sourcePath) || !TryResolveChatRecordTarget(file.RelativeTargetPath, out var targetPath))
                {
                    skippedFiles++;
                    continue;
                }

                CopyRestoredFileWithBackup(sourcePath, targetPath);
                restoredFiles++;
            }

            messages.Add(restoredFiles > 0 ? $"已恢复通讯软件聊天记录文件 {restoredFiles} 个。" : "未恢复任何通讯软件聊天记录文件。");
            if (skippedFiles > 0)
            {
                messages.Add($"跳过 {skippedFiles} 个无法匹配目标路径或源缓存不存在的文件。");
            }

            return new ChatRestoreResult(true, restoredFiles, messages);
        });
    }

    private static void CopyRestoredFileWithBackup(string sourcePath, string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        if (File.Exists(targetPath))
        {
            var backupPath = $"{targetPath}.pcrefresh-backup-{DateTime.Now:yyyyMMddHHmmss}";
            File.Copy(targetPath, backupPath, overwrite: false);
        }

        File.Copy(sourcePath, targetPath, overwrite: true);
    }

    private static bool TryResolveKnownFolderTarget(string relativeTargetPath, out string targetPath)
    {
        var normalized = relativeTargetPath.Replace('/', '\\').TrimStart('\\');
        var mappings = new (string Prefix, string TargetRoot)[]
        {
            ("Desktop", ResolveCurrentUserShellFolder("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))),
            ("Documents", ResolveCurrentUserShellFolder("Personal", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))),
            ("Downloads", ResolveCurrentUserShellFolder("{374DE290-123F-4565-9164-39C4925E467B}", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"))),
            ("Pictures", ResolveCurrentUserShellFolder("My Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures))),
            ("Music", ResolveCurrentUserShellFolder("My Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic))),
            ("Videos", ResolveCurrentUserShellFolder("My Video", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)))
        };

        foreach (var mapping in mappings)
        {
            if (TryGetRelativeChild(normalized, mapping.Prefix, out var childPath))
            {
                targetPath = Path.Combine(mapping.TargetRoot, SanitizeRelativePath(childPath));
                return true;
            }
        }

        targetPath = string.Empty;
        return false;
    }

    private static bool TryResolveChatRecordTarget(string relativeTargetPath, out string targetPath)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var documents = ResolveCurrentUserShellFolder("Personal", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        var mappings = new (string Prefix, string TargetRoot)[]
        {
            (Path.Combine("ChatApps", "WeChat", "Documents", "WeChat Files"), Path.Combine(documents, "WeChat Files")),
            (Path.Combine("ChatApps", "WeChat", "Roaming", "Tencent", "WeChat"), Path.Combine(appData, "Tencent", "WeChat")),
            (Path.Combine("ChatApps", "WeChat", "Local", "Tencent", "WeChat"), Path.Combine(local, "Tencent", "WeChat")),
            (Path.Combine("ChatApps", "WeChat", "Roaming", "Tencent", "xwechat"), Path.Combine(appData, "Tencent", "xwechat")),
            (Path.Combine("ChatApps", "WeChat", "Local", "Tencent", "xwechat"), Path.Combine(local, "Tencent", "xwechat")),
            (Path.Combine("ChatApps", "WeChat", "Discovered", "WeChat Files"), Path.Combine(documents, "WeChat Files")),
            (Path.Combine("ChatApps", "WeChat", "Discovered", "xwechat"), Path.Combine(appData, "Tencent", "xwechat")),
            (Path.Combine("ChatApps", "WXWork", "Documents", "WXWork"), Path.Combine(documents, "WXWork")),
            (Path.Combine("ChatApps", "WXWork", "Roaming", "Tencent", "WXWork"), Path.Combine(appData, "Tencent", "WXWork")),
            (Path.Combine("ChatApps", "WXWork", "Local", "Tencent", "WXWork"), Path.Combine(local, "Tencent", "WXWork")),
            (Path.Combine("ChatApps", "Feishu", "Roaming", "LarkShell"), Path.Combine(appData, "LarkShell")),
            (Path.Combine("ChatApps", "Feishu", "Roaming", "Feishu"), Path.Combine(appData, "Feishu")),
            (Path.Combine("ChatApps", "Feishu", "Local", "LarkShell"), Path.Combine(local, "LarkShell")),
            (Path.Combine("ChatApps", "DingTalk", "Roaming", "DingTalk"), Path.Combine(appData, "DingTalk")),
            (Path.Combine("ChatApps", "DingTalk", "Local", "DingTalk"), Path.Combine(local, "DingTalk"))
        };

        foreach (var mapping in mappings)
        {
            if (TryGetRelativeChild(relativeTargetPath, mapping.Prefix, out var childPath))
            {
                targetPath = Path.Combine(mapping.TargetRoot, SanitizeRelativePath(childPath));
                return true;
            }
        }

        targetPath = string.Empty;
        return false;
    }

    private static string ResolveCurrentUserShellFolder(string valueName, string fallback)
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

    private static bool TryGetRelativeChild(string relativeTargetPath, string parentPath, out string childPath)
    {
        var normalizedTarget = relativeTargetPath.Replace('/', '\\').TrimStart('\\');
        var normalizedParent = parentPath.Replace('/', '\\').TrimEnd('\\') + "\\";
        if (!normalizedTarget.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase))
        {
            childPath = string.Empty;
            return false;
        }

        childPath = normalizedTarget[normalizedParent.Length..];
        return !string.IsNullOrWhiteSpace(childPath);
    }

    private IReadOnlyList<string> GetSelectedMigrationItemIds()
    {
        var ids = _lastScanItems.Where(item => item.IsSelected).Select(item => item.Id).ToList();
        if (_diskItems.Any(disk => disk.IsSelected))
        {
            ids.Add("data-partitions");
        }

        return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private IReadOnlyList<DiskMigrationSelection> GetDiskSelections()
    {
        return _diskItems
            .Where(disk => disk.IsSelected)
            .Select(disk => new DiskMigrationSelection(
                disk.DriveName,
                disk.IsSelected,
                disk.TargetPath,
                disk.IncludedPaths.Count > 0 ? disk.IncludedPaths : [NormalizeDriveRoot(disk.DriveName)],
                disk.ExcludedPaths))
            .ToArray();
    }

    private IReadOnlyList<UserMigrationSelection> GetUserSelections()
    {
        return _lastScanItems
            .Where(item => item.IsSelected)
            .Select(item => new UserMigrationSelection(
                item.Id,
                item.IsSelected,
                item.IncludedPaths,
                item.ExcludedPaths))
            .ToArray();
    }

    private bool ConfirmTransferEstimate()
    {
        var selectedUserItems = _lastScanItems.Where(item => item.IsSelected).Cast<object>().ToArray();
        var selectedDiskItems = _diskItems.Where(item => item.IsSelected).Cast<object>().ToArray();
        if (selectedUserItems.Length == 0 && selectedDiskItems.Length == 0)
        {
            System.Windows.MessageBox.Show("请至少选择一个迁移项。", "未选择迁移内容", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var estimatedBytes = _lastScanItems.Where(item => item.IsSelected).Sum(item => item.EstimatedBytes)
            + _diskItems.Where(item => item.IsSelected).Sum(item => item.MigratableBytes);
        var summary = $"已选择 {selectedUserItems.Length} 个用户数据项、{selectedDiskItems.Length} 个磁盘数据项。预计大小 {FormatBytes(estimatedBytes)}，预计时间 {EstimateTransferTimeText(estimatedBytes)}。确认后才会生成完整传输清单。";
        var dialog = new TransferConfirmationWindow(selectedUserItems, selectedDiskItems, summary) { Owner = this };
        return dialog.ShowDialog() == true;
    }

    private void UpdateConfirmedMigrationSummary(TransferManifest manifest)
    {
        _confirmedMigrationSummaryBase = $"已确认迁移：{manifest.Files.Count} 个文件，预计大小 {FormatBytes(manifest.TotalBytes)}，预计时间 {EstimateTransferTimeText(manifest.TotalBytes)}";
        TaskSummaryText.Text = $"{_confirmedMigrationSummaryBase}，实时速度 0 B/s";
    }

    private void ResetTransferSpeed(long currentTransferredBytes)
    {
        lock (_transferSpeedLock)
        {
            _transferSpeedWindowStartedAt = DateTimeOffset.Now;
            _transferSpeedWindowBytes = 0;
            _smoothedTransferBytesPerSecond = 0;
            _lastTransferSpeedText = "0 B/s";
        }

        lock (_progressUpdateLock)
        {
            _lastProgressUiAt = DateTimeOffset.MinValue;
        }
    }

    private void RecordTransferSpeedBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        lock (_transferSpeedLock)
        {
            if (_transferSpeedWindowStartedAt == DateTimeOffset.MinValue)
            {
                _transferSpeedWindowStartedAt = DateTimeOffset.Now;
            }

            _transferSpeedWindowBytes += bytes;
        }
    }

    private string FormatTransferSpeed()
    {
        lock (_transferSpeedLock)
        {
            if (_transferSpeedWindowStartedAt == DateTimeOffset.MinValue)
            {
                return "0 B/s";
            }

            var now = DateTimeOffset.Now;
            var elapsedSeconds = (now - _transferSpeedWindowStartedAt).TotalSeconds;
            if (elapsedSeconds < 1.5)
            {
                return _lastTransferSpeedText;
            }

            var instantBytesPerSecond = _transferSpeedWindowBytes / Math.Max(0.001, elapsedSeconds);
            _smoothedTransferBytesPerSecond = _smoothedTransferBytesPerSecond <= 0
                ? instantBytesPerSecond
                : _smoothedTransferBytesPerSecond * 0.7 + instantBytesPerSecond * 0.3;
            _lastTransferSpeedText = $"{FormatBytes((long)_smoothedTransferBytesPerSecond)}/s";
            _transferSpeedWindowBytes = 0;
            _transferSpeedWindowStartedAt = now;
            return _lastTransferSpeedText;
        }
    }

    private static string ShortenTransferPath(string relativeTargetPath)
    {
        var normalized = relativeTargetPath.Replace('/', '\\');
        if (normalized.Length <= 96)
        {
            return normalized;
        }

        var fileName = Path.GetFileName(normalized);
        var root = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return string.IsNullOrWhiteSpace(fileName)
            ? $"{root}\\...\\{normalized[^48..]}"
            : $"{root}\\...\\{fileName}";
    }
    private static string EstimateTransferTimeText(long bytes)
    {
        if (bytes <= 0)
        {
            return "少于 1 分钟";
        }

        const double assumedBytesPerSecond = 60 * 1024 * 1024;
        var seconds = Math.Max(1, (int)Math.Ceiling(bytes / assumedBytesPerSecond));
        var time = TimeSpan.FromSeconds(seconds);
        if (time.TotalMinutes < 1)
        {
            return "少于 1 分钟";
        }

        if (time.TotalHours < 1)
        {
            return $"约 {Math.Ceiling(time.TotalMinutes):0} 分钟";
        }

        return $"约 {(int)time.TotalHours} 小时 {time.Minutes} 分钟";
    }

    private static string GetTransferRoot(Guid manifestId)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRefresh",
            "Transfers",
            manifestId.ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string GetSelfTestTransferRoot(Guid manifestId)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "PCRefresh-SelfTest",
            manifestId.ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string ResolveTransferTargetPath(string transferRoot, string targetPath)
    {
        if (Path.IsPathFullyQualified(targetPath))
        {
            return targetPath;
        }

        return Path.Combine(transferRoot, SanitizeRelativePath(targetPath));
    }

    private static bool IsCurrentComputerManifest(TransferManifest manifest)
    {
        return string.Equals(manifest.SourceComputer, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameFullPath(string firstPath, string secondPath)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(firstPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(secondPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeRelativePath(string relativePath)
    {
        if (Path.IsPathFullyQualified(relativePath))
        {
            var root = Path.GetPathRoot(relativePath) ?? string.Empty;
            relativePath = relativePath[root.Length..];
        }

        var invalidChars = Path.GetInvalidPathChars();
        var sanitized = new string(relativePath.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
        sanitized = sanitized.Replace("...", "_", StringComparison.Ordinal);
        return sanitized.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private void AppendLogFromPreflight(PreflightCheck check)
    {
        var level = check.Passed
            ? "通过"
            : check.IsBlocking
                ? "阻断"
                : "提醒";

        AppendLog(level, $"新机预检 - {check.Name}", check.Evidence, check.Recommendation);
    }

    private void AppendLog(string level, string message, string evidence, string recommendation)
    {
        _logEntries.Insert(0, new LogEntryViewModel(
            $"[{DateTime.Now:HH:mm:ss}] {message}",
            level,
            ResolveStatusBrush(level),
            evidence,
            recommendation));
    }

    private static bool IsFromSelectionColumn(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.CheckBox)
            {
                return true;
            }

            if (source is System.Windows.Controls.DataGridCell cell &&
                (cell.Column is System.Windows.Controls.DataGridCheckBoxColumn ||
                 string.Equals(cell.Column.Header?.ToString(), "选择", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            var parent = TryGetParent(source);
            if (parent is null)
            {
                return false;
            }

            source = parent;
        }

        return false;
    }

    private static DependencyObject? TryGetParent(DependencyObject source)
    {
        try
        {
            return VisualTreeHelper.GetParent(source)
                ?? (source as FrameworkElement)?.Parent
                ?? (source as FrameworkContentElement)?.Parent;
        }
        catch
        {
            return (source as FrameworkElement)?.Parent
                ?? (source as FrameworkContentElement)?.Parent;
        }
    }

    private static System.Windows.Media.Brush ResolveStatusBrush(string level)
    {
        return level switch
        {
            "通过" => System.Windows.Media.Brushes.SeaGreen,
            "阻断" => System.Windows.Media.Brushes.Firebrick,
            "提醒" => System.Windows.Media.Brushes.DarkOrange,
            _ => System.Windows.Media.Brushes.SlateGray
        };
    }

    private static Uri NormalizeBaseUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("请输入有效的 Agent 地址，例如 http://旧机IP:9527。");
        }

        var text = uri.ToString();
        return text.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(text + "/");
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

    private static string NormalizeDriveRoot(string driveName)
    {
        return driveName.EndsWith("\\", StringComparison.Ordinal) ? driveName : driveName + "\\";
    }

    public sealed class MigrationItemViewModel
    {
        public required string Id { get; init; }
        public bool IsSelected { get; set; }
        public required string Name { get; init; }
        public required string Category { get; init; }
        public required string PriorityText { get; init; }
        public long EstimatedBytes { get; init; }
        public required string EstimatedSizeText { get; init; }
        public required string StatusText { get; init; }
        public required string SourceSummary { get; init; }
        public required string TargetSummary { get; init; }
        public required string Message { get; init; }
        public IReadOnlyList<string> IncludedPaths { get; set; } = [];
        public IReadOnlyList<string> ExcludedPaths { get; set; } = [];

        public static MigrationItemViewModel FromItem(MigrationItem item)
        {
            return new MigrationItemViewModel
            {
                Id = item.Id,
                IsSelected = item.Status != MigrationItemStatus.Skipped,
                Name = item.Name,
                Category = item.Category,
                PriorityText = item.Priority switch
                {
                    MigrationPriority.Required => "必选",
                    MigrationPriority.BestEffort => "尽量迁移",
                    MigrationPriority.Optional => "可选",
                    MigrationPriority.Excluded => "排除",
                    _ => item.Priority.ToString()
                },
                EstimatedBytes = item.EstimatedBytes,
                EstimatedSizeText = FormatBytes(item.EstimatedBytes),
                StatusText = item.Status switch
                {
                    MigrationItemStatus.Pending => "待处理",
                    MigrationItemStatus.InProgress => "进行中",
                    MigrationItemStatus.Succeeded => "成功",
                    MigrationItemStatus.Failed => "失败",
                    MigrationItemStatus.Skipped => "跳过",
                    _ => item.Status.ToString()
                },
                SourceSummary = item.SourceSummary,
                TargetSummary = item.TargetSummary,
                Message = item.Message ?? string.Empty
            };
        }
    }

    public sealed class DiskMigrationViewModel
    {
        public bool IsSelected { get; set; }
        public required string DriveName { get; init; }
        public required string DisplayName { get; init; }
        public long TotalBytes { get; init; }
        public long UsedBytes { get; init; }
        public long MigratableBytes { get; init; }
        public required string TotalSizeText { get; init; }
        public required string UsedSizeText { get; init; }
        public required string MigratableSizeText { get; init; }
        public required string TargetPath { get; set; }
        public required string Message { get; init; }
        public IReadOnlyList<string> IncludedPaths { get; set; } = [];
        public IReadOnlyList<string> ExcludedPaths { get; set; } = [];

        public static DiskMigrationViewModel FromSummary(DiskMigrationSummary summary)
        {
            var label = string.IsNullOrWhiteSpace(summary.VolumeLabel) ? string.Empty : $" {summary.VolumeLabel}";
            return new DiskMigrationViewModel
            {
                IsSelected = summary.IsSelected,
                DriveName = summary.DriveName,
                DisplayName = $"{summary.DriveName}{label}",
                TotalBytes = summary.TotalBytes,
                UsedBytes = summary.UsedBytes,
                MigratableBytes = summary.MigratableBytes,
                TotalSizeText = FormatBytes(summary.TotalBytes),
                UsedSizeText = FormatBytes(summary.UsedBytes),
                MigratableSizeText = FormatBytes(summary.MigratableBytes),
                TargetPath = summary.DefaultTargetPath,
                Message = summary.Message
            };
        }
    }

    private sealed record LogEntryViewModel(
        string Name,
        string StatusText,
        System.Windows.Media.Brush StatusBrush,
        string Evidence,
        string Recommendation);

    private sealed record SpeedDiagnosticViewModel(
        string Level,
        string Status,
        string Evidence,
        string Recommendation,
        double AgentLinkSpeedBytesPerSecond,
        double AgentDiskReadBytesPerSecond,
        double GeneratedStreamBytesPerSecond,
        double FileStreamBytesPerSecond,
        double ClientDiskWriteBytesPerSecond,
        string Bottleneck);

    private sealed record EmailRestoreResult(
        bool Succeeded,
        int SignatureFiles,
        int PstFiles,
        IReadOnlyList<string> Messages)
    {
        public string Summary => $"签名 {SignatureFiles} 个文件，PST {PstFiles} 个文件。";
    }

    private sealed record KnownFolderRestoreResult(
        bool Succeeded,
        int RestoredFiles,
        IReadOnlyList<string> Messages)
    {
        public string Summary => $"已恢复 {RestoredFiles} 个文件。";
    }

    private sealed record BrowserRestoreResult(
        bool Succeeded,
        int ChromeFiles,
        int EdgeFiles,
        IReadOnlyList<string> Messages)
    {
        public string Summary => $"Chrome {ChromeFiles} 个文件，Edge {EdgeFiles} 个文件。";
    }


    private sealed record ChatRestoreResult(
        bool Succeeded,
        int RestoredFiles,
        IReadOnlyList<string> Messages)
    {
        public string Summary => $"已恢复 {RestoredFiles} 个聊天记录文件。";
    }
    private sealed class TransferSession
    {
        public TransferSession(Uri agentBaseUri, TransferManifest manifest)
        {
            AgentBaseUri = agentBaseUri;
            Manifest = manifest;
        }

        public Uri AgentBaseUri { get; }
        public TransferManifest Manifest { get; }
        public List<TransferFileResult> Results { get; } = [];
        public bool PauseRequested { get; set; }
    }
}



