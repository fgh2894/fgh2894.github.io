using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.IO;
using PCRefresh.AgentDesktop.AgentCore;
using PCRefresh.Shared;

namespace PCRefresh.AgentDesktop;

internal sealed class EmbeddedAgentHost : IAsyncDisposable
{
    private WebApplication? _app;
    private readonly SemaphoreSlim _syncRoot = new(1, 1);

    public bool IsRunning => _app is not null;
    public IReadOnlyList<string> Urls => _app?.Urls.ToArray() ?? [];

    public async Task StartAsync(AgentNetworkConfig networkConfig)
    {
        if (_app is not null)
        {
            return;
        }

        await _syncRoot.WaitAsync();
        try
        {
            if (_app is not null)
            {
                return;
            }

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = [],
                ContentRootPath = AppContext.BaseDirectory
            });

            builder.WebHost.UseUrls(NetworkConfigurationStore.BuildAgentListenUris(networkConfig).Select(uri => uri.ToString()).ToArray());
            builder.Services.AddSingleton<AgentStatusService>();
            builder.Services.AddSingleton<PairingCodeService>();
            builder.Services.AddSingleton<AgentScanService>();
            builder.Services.AddSingleton<TransferManifestService>();
            builder.Services.AddSingleton<AgentDiagnosticService>();

            var app = builder.Build();
            MapEndpoints(app);

            var statusService = app.Services.GetRequiredService<AgentStatusService>();
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                AgentRuntimeLog.Write($"Embedded Agent started. URLs={string.Join(", ", app.Urls)}; Machine={Environment.MachineName}; User={Environment.UserDomainName}\\{Environment.UserName}");
                statusService.MarkStarted();
            });
            app.Lifetime.ApplicationStopping.Register(() =>
            {
                AgentRuntimeLog.Write("Embedded Agent stopping.");
                statusService.MarkStopping();
            });

            await app.StartAsync();
            _app = app;
        }
        finally
        {
            _syncRoot.Release();
        }
    }

    public async Task StopAsync()
    {
        await _syncRoot.WaitAsync();
        try
        {
            if (_app is null)
            {
                return;
            }

            await _app.StopAsync(TimeSpan.FromSeconds(5));
            await _app.DisposeAsync();
            _app = null;
        }
        finally
        {
            _syncRoot.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _syncRoot.Dispose();
    }

    private static void MapEndpoints(WebApplication app)
    {
        var activeTokens = new Dictionary<string, PairRequest>(StringComparer.OrdinalIgnoreCase);

        app.MapGet("/", () => Results.Ok(new
        {
            service = "PCRefresh Embedded Agent",
            status = "Running",
            version = "0.2.0",
            health = "/health",
            log = AgentRuntimeLog.GetLogPath()
        }));

        app.MapGet("/health", () => Results.Ok(new AgentHealth(
            Version: "0.2.0",
            ComputerName: Environment.MachineName,
            DomainName: Environment.UserDomainName,
            CurrentUser: Environment.UserName,
            ServerTime: DateTimeOffset.Now,
            PairingRequired: true)));

        app.MapGet("/status", (AgentStatusService status) => Results.Ok(status.GetSnapshot()));
        app.MapGet("/pairing-code", (PairingCodeService pairingCode) => Results.Ok(pairingCode.GetCurrent()));
        app.MapGet("/diagnostics/agent", (AgentDiagnosticService diagnostics) =>
        {
            return Results.Ok(diagnostics.RunAgentDiagnostics(NetworkConfigurationStore.LoadAgentConfig()));
        });

        app.MapGet("/diagnostics/network-stream", (long? bytes) =>
        {
            var length = Math.Clamp(bytes ?? 128L * 1024 * 1024, 1024 * 1024, 512L * 1024 * 1024);
            return Results.File(new GeneratedByteStream(length), "application/octet-stream", enableRangeProcessing: false);
        });

        app.MapGet("/diagnostics/file-stream", (long? bytes, AgentDiagnosticService diagnostics) =>
        {
            return Results.File(diagnostics.OpenDiagnosticFileStream(bytes), "application/octet-stream", enableRangeProcessing: false);
        });

        app.MapPost("/pairing-code/regenerate", (PairingCodeService pairingCode) =>
        {
            var code = pairingCode.Regenerate();
            AgentRuntimeLog.Write("Pairing code regenerated.");
            return Results.Ok(code);
        });

        app.MapPost("/disconnect", (AgentStatusService status) =>
        {
            activeTokens.Clear();
            status.ResetConnection();
            AgentRuntimeLog.Write("Connection reset by request.");
            return Results.Ok(status.GetSnapshot());
        });

        app.MapPost("/pair", (PairRequest request, HttpContext context, AgentStatusService status, PairingCodeService pairingCode) =>
        {
            if (string.IsNullOrWhiteSpace(request.DomainUser) ||
                string.IsNullOrWhiteSpace(request.TargetComputer) ||
                string.IsNullOrWhiteSpace(request.PairingCode))
            {
                return Results.BadRequest(new PairResponse(false, string.Empty, "配对请求不完整。"));
            }

            if (!pairingCode.Verify(request.PairingCode))
            {
                return Results.Unauthorized();
            }

            var token = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
            activeTokens[token] = request;
            status.MarkConnected(request.TargetComputer, context.Connection.RemoteIpAddress?.ToString());
            AgentRuntimeLog.Write($"Pairing accepted. Target={request.TargetComputer}; User={request.DomainUser}");
            return Results.Ok(new PairResponse(true, token, "配对成功。"));
        });

        app.MapPost("/scan", (ScanRequest request, AgentScanService scanner, AgentStatusService status) =>
        {
            if (!activeTokens.ContainsKey(request.TaskToken))
            {
                return Results.Unauthorized();
            }

            status.MarkScanStarted(request.TargetComputer);
            var result = scanner.Scan(request);
            status.MarkScanCompleted(result.Items.Count, result.EstimatedBytes);
            AgentRuntimeLog.Write($"Scan completed. Task={result.TaskId}; Items={result.Items.Count}; Bytes={result.EstimatedBytes}");
            return Results.Ok(result);
        });

        app.MapPost("/transfer/manifest", (TransferManifestRequest request, TransferManifestService transferService) =>
        {
            if (!activeTokens.ContainsKey(request.TaskToken))
            {
                return Results.Unauthorized();
            }

            var manifest = transferService.CreateManifest(request);
            AgentRuntimeLog.Write($"Transfer manifest created. Manifest={manifest.ManifestId}; Files={manifest.Files.Count}; Bytes={manifest.TotalBytes}");
            return Results.Ok(manifest);
        });

        app.MapGet("/data-partitions/folders", (TransferManifestService transferService) =>
        {
            var response = transferService.GetDataPartitionFolders();
            AgentRuntimeLog.Write($"Data partition folders listed. Count={response.Folders.Count}");
            return Results.Ok(response);
        });

        app.MapGet("/disks", (TransferManifestService transferService) =>
        {
            var response = transferService.GetDiskSummaries();
            AgentRuntimeLog.Write($"Disk summaries listed. Count={response.Disks.Count}");
            return Results.Ok(response);
        });

        app.MapGet("/disks/{driveName}/nodes", (string driveName, string? parentPath, TransferManifestService transferService) =>
        {
            var response = transferService.GetDiskNodes(driveName, parentPath);
            AgentRuntimeLog.Write($"Disk nodes listed. Drive={driveName}; Parent={response.ParentPath}; Count={response.Nodes.Count}");
            return Results.Ok(response);
        });

        app.MapGet("/migration-items/{itemId}/nodes", (string itemId, string? parentPath, TransferManifestService transferService) =>
        {
            var response = transferService.GetUserMigrationNodes(itemId, parentPath);
            AgentRuntimeLog.Write($"User migration nodes listed. Item={itemId}; Parent={response.ParentPath}; Count={response.Nodes.Count}");
            return Results.Ok(response);
        });

        app.MapGet("/transfer/files/{fileId}/stream", (
            string fileId,
            long? offset,
            long? length,
            TransferManifestService transferService) =>
        {
            if (!transferService.TryOpenReadStream(fileId, Math.Max(0, offset ?? 0), length, out var file, out var stream, out _)
                || file is null
                || stream is null)
            {
                stream?.Dispose();
                return Results.NotFound();
            }

            return Results.File(stream, "application/octet-stream", enableRangeProcessing: false);
        });

        app.MapPost("/transfer/files/batch", (TransferFileBatchRequest request, TransferManifestService transferService) =>
        {
            return Results.Ok(transferService.ReadBatch(request));
        });

        app.MapPost("/transfer/complete", (AgentTransferCompletionReport report, AgentStatusService status) =>
        {
            status.MarkTransferCompleted(report);
            AgentRuntimeLog.Write($"Transfer completion reported. Manifest={report.ManifestId}; Succeeded={report.Succeeded}; Files={report.SucceededFiles}/{report.TotalFiles}; Bytes={report.TransferredBytes}/{report.TotalBytes}");
            return Results.Ok(status.GetSnapshot());
        });
    }

    private sealed class GeneratedByteStream : Stream
    {
        private static readonly byte[] Buffer = CreateBuffer();
        private readonly long _length;
        private long _position;
        private long _remainingBytes;

        public GeneratedByteStream(long length)
        {
            _length = length;
            _remainingBytes = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remainingBytes <= 0)
            {
                return 0;
            }

            var toCopy = (int)Math.Min(count, Math.Min(Buffer.Length, _remainingBytes));
            Buffer.AsSpan(0, toCopy).CopyTo(buffer.AsSpan(offset, toCopy));
            _remainingBytes -= toCopy;
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remainingBytes <= 0)
            {
                return ValueTask.FromResult(0);
            }

            var toCopy = (int)Math.Min(buffer.Length, Math.Min(Buffer.Length, _remainingBytes));
            Buffer.AsMemory(0, toCopy).CopyTo(buffer);
            _remainingBytes -= toCopy;
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private static byte[] CreateBuffer()
        {
            var buffer = new byte[1024 * 1024];
            for (var i = 0; i < buffer.Length; i++)
            {
                buffer[i] = (byte)(i % 251);
            }

            return buffer;
        }
    }
}
