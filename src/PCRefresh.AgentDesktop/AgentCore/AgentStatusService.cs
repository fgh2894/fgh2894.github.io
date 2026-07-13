using PCRefresh.Shared;

namespace PCRefresh.AgentDesktop.AgentCore;

public sealed class AgentStatusService
{
    private readonly object _gate = new();
    private readonly Queue<AgentStatusEvent> _events = new();
    private DateTimeOffset _lastBytesAt = DateTimeOffset.Now;
    private long _rateWindowBytes;
    private string _connectionState = "未连接";
    private string _targetComputer = string.Empty;
    private string _targetAddress = string.Empty;
    private string _currentTask = "空闲";
    private string _currentFileName = string.Empty;
    private long _totalBytes;
    private long _transferredBytes;
    private double _rate;

    public long TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    public AgentStatusSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new AgentStatusSnapshot(
                Environment.MachineName,
                $"{Environment.UserDomainName}\\{Environment.UserName}",
                _connectionState,
                _targetComputer,
                _targetAddress,
                _currentTask,
                _currentFileName,
                _totalBytes <= 0 ? 0 : Math.Min(100, _transferredBytes * 100.0 / _totalBytes),
                _transferredBytes,
                _totalBytes,
                _rate,
                DateTimeOffset.Now,
                _events.ToArray());
        }
    }

    public void MarkStarted()
    {
        lock (_gate)
        {
            _currentTask = "空闲";
            AddEvent("信息", "Agent 已启动。");
        }
    }

    public void MarkStopping()
    {
        lock (_gate)
        {
            _currentTask = "正在停止";
            AddEvent("信息", "Agent 正在停止。");
        }
    }

    public void MarkConnected(string targetComputer, string? targetAddress)
    {
        MarkPaired(targetComputer, targetAddress ?? string.Empty);
    }

    public void MarkPaired(string targetComputer, string targetAddress)
    {
        lock (_gate)
        {
            _connectionState = "已连接";
            _targetComputer = targetComputer;
            _targetAddress = targetAddress;
            _currentTask = "空闲";
            AddEvent("信息", $"新电脑已连接：{targetComputer} {targetAddress}");
        }
    }

    public void ResetConnection()
    {
        lock (_gate)
        {
            _connectionState = "未连接";
            _targetComputer = string.Empty;
            _targetAddress = string.Empty;
            _currentTask = "空闲";
            _currentFileName = string.Empty;
            AddEvent("信息", "连接已断开。");
        }
    }

    public void MarkScanStarted(string targetComputer)
    {
        lock (_gate)
        {
            _currentTask = "正在扫描";
            _targetComputer = targetComputer;
            AddEvent("信息", "开始扫描迁移项。");
        }
    }

    public void MarkScanCompleted(int count, long bytes)
    {
        lock (_gate)
        {
            _currentTask = "扫描完成";
            _totalBytes = bytes;
            AddEvent("信息", $"扫描完成：{count} 项，{bytes} 字节。");
        }
    }

    public void MarkManifestCreated(Guid manifestId, int files, long bytes)
    {
        lock (_gate)
        {
            _currentTask = "清单已生成";
            _totalBytes = bytes;
            _transferredBytes = 0;
            _rateWindowBytes = 0;
            _rate = 0;
            _lastBytesAt = DateTimeOffset.Now;
            AddEvent("信息", $"传输清单已生成：{files} 个文件。");
        }
    }

    public void MarkChunkRead(string fileName, long offset, int length, long totalBytes)
    {
        lock (_gate)
        {
            _currentTask = "正在传输";
            _currentFileName = fileName;
            _transferredBytes = Math.Min(_totalBytes, _transferredBytes + Math.Max(0, length));
            _rateWindowBytes += Math.Max(0, length);
            var now = DateTimeOffset.Now;
            var seconds = (now - _lastBytesAt).TotalSeconds;
            if (seconds >= 1.5)
            {
                var instantRate = _rateWindowBytes / Math.Max(0.001, seconds);
                _rate = _rate <= 0 ? instantRate : _rate * 0.7 + instantRate * 0.3;
                _rateWindowBytes = 0;
                _lastBytesAt = now;
            }
        }
    }

    public void MarkTransferError(string message)
    {
        lock (_gate)
        {
            _currentTask = "传输异常";
            AddEvent("错误", message);
        }
    }

    public void MarkTransferCompleted(AgentTransferCompletionReport report)
    {
        lock (_gate)
        {
            _currentTask = report.Succeeded ? "迁移完成" : "迁移完成但有错误";
            _transferredBytes = report.TransferredBytes;
            _totalBytes = report.TotalBytes;
            AddEvent(report.Succeeded ? "信息" : "提醒", report.Message);
        }
    }

    private void AddEvent(string level, string message)
    {
        _events.Enqueue(new AgentStatusEvent(DateTimeOffset.Now, level, message));
        while (_events.Count > 8)
        {
            _events.Dequeue();
        }
    }
}
