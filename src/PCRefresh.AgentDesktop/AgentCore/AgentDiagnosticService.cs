using System.Diagnostics;
using System.IO;
using PCRefresh.Shared;

namespace PCRefresh.AgentDesktop.AgentCore;

public sealed class AgentDiagnosticService
{
    private const int TestBytes = 32 * 1024 * 1024;
    private const int BufferBytes = 4 * 1024 * 1024;

    public AgentDiagnosticReport RunAgentDiagnostics(AgentNetworkConfig networkConfig)
    {
        var options = NetworkConfigurationStore.GetAvailableIPv4Addresses();
        var active = options.FirstOrDefault(item => string.Equals(item.Address, networkConfig.BindIpAddress, StringComparison.OrdinalIgnoreCase));
        var notes = new List<string>();
        if (active is null)
        {
            notes.Add("未找到与 Agent 绑定 IP 匹配的活动网卡。");
        }
        else if (active.Speed > 0 && active.Speed <= 100_000_000)
        {
            notes.Add("当前链路速率约为 100 Mbps，实际传输通常只有 8-11 MB/s。");
        }
        else if (active.Speed >= 1_000_000_000)
        {
            notes.Add("当前链路速率达到千兆或以上。");
        }

        var testFilePath = EnsureDiagnosticTestFile();
        var diskReadBytesPerSecond = MeasureDiskReadBytesPerSecond(testFilePath);
        if (diskReadBytesPerSecond > 0 && diskReadBytesPerSecond < 30 * 1024 * 1024)
        {
            notes.Add("旧机本地读盘速度偏低，可能受机械硬盘、杀毒软件或磁盘繁忙影响。");
        }

        return new AgentDiagnosticReport(
            Environment.MachineName,
            networkConfig.BindIpAddress,
            active?.Speed ?? 0,
            diskReadBytesPerSecond,
            testFilePath,
            notes);
    }

    public Stream OpenDiagnosticFileStream(long? bytes)
    {
        var path = EnsureDiagnosticTestFile();
        var length = Math.Clamp(bytes ?? TestBytes, 1024 * 1024, TestBytes);
        var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
        return length < fileStream.Length ? new LimitedReadStream(fileStream, length) : fileStream;
    }

    private static double MeasureDiskReadBytesPerSecond(string path)
    {
        try
        {
            var buffer = new byte[BufferBytes];
            var totalRead = 0L;
            var watch = Stopwatch.StartNew();
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, FileOptions.SequentialScan))
            {
                while (true)
                {
                    var read = input.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    totalRead += read;
                }
            }

            watch.Stop();
            return totalRead / Math.Max(0.001, watch.Elapsed.TotalSeconds);
        }
        catch
        {
            return 0;
        }
    }

    private static string EnsureDiagnosticTestFile()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCRefresh", "Diagnostics");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "agent-file-stream-test.bin");
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length == TestBytes)
            {
                return path;
            }

            var buffer = new byte[BufferBytes];
            new Random(9527).NextBytes(buffer);
            using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.SequentialScan);
            var remaining = TestBytes;
            while (remaining > 0)
            {
                var write = Math.Min(buffer.Length, remaining);
                output.Write(buffer, 0, write);
                remaining -= write;
            }
        }
        catch
        {
        }

        return path;
    }

    private sealed class LimitedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _position;
        private long _remainingBytes;

        public LimitedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _length = length;
            _remainingBytes = length;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remainingBytes <= 0)
            {
                return 0;
            }

            var read = _inner.Read(buffer, offset, (int)Math.Min(count, _remainingBytes));
            _remainingBytes -= read;
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remainingBytes <= 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remainingBytes)], cancellationToken);
            _remainingBytes -= read;
            _position += read;
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_remainingBytes <= 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer, offset, (int)Math.Min(count, _remainingBytes), cancellationToken);
            _remainingBytes -= read;
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
