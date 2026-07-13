using System.Diagnostics;
using System.IO;
using PCRefresh.Shared;

namespace PCRefresh.AgentDesktop.AgentCore;

public sealed class TransferManifestService
{
    private readonly Dictionary<string, TransferFile> _filesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly AgentStatusService _statusService;
    private static readonly EnumerationOptions VisibleFileSystemOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        ReturnSpecialDirectories = false,
        RecurseSubdirectories = false
    };

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "$WinREAgent", "System Volume Information", "Windows",
        "Program Files", "Program Files (x86)", "ProgramData", "AppData",
        "Recovery", "PerfLogs", "MSOCache", "Temp", "Tmp", "Cache", "Caches",
        "Code Cache", "GPUCache", "ShaderCache", "Crashpad", "blob_storage",
        "DawnCache", "GrShaderCache", "INetCache", "Temporary Internet Files",
        "node_modules", ".git", ".vs", "bin", "obj"
    };

    private static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log",
        "DumpStack.log.tmp", "desktop.ini", "thumbs.db"
    };

    private static readonly string[] ExcludedFileExtensions =
    [
        ".tmp", ".temp", ".log", ".etl", ".dmp", ".bak"
    ];

    public TransferManifestService(AgentStatusService statusService)
    {
        _statusService = statusService;
    }

    public TransferManifest CreateManifest(TransferManifestRequest request)
    {
        var totalWatch = Stopwatch.StartNew();
        var files = new List<TransferFile>();
        var selectedIds = request.SelectedItemIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        AgentRuntimeLog.Write($"Manifest build started. Selected={string.Join(",", selectedIds)}; DiskSelections={request.DiskSelections.Count}; UserSelections={request.UserSelections.Count}");
        if (selectedIds.Contains("known-folders")) Measure("known-folders", files, () => AddKnownFolderFiles(files));
        if (selectedIds.Contains("browser-bookmarks")) Measure("browser-bookmarks", files, () => AddBrowserBookmarkFiles(files));
        if (selectedIds.Contains("outlook-signatures-pst")) Measure("outlook-signatures-pst", files, () => AddOutlookFiles(files));
        if (selectedIds.Contains("chat-records")) Measure("chat-records", files, () => AddChatRecordFiles(files));
        if (selectedIds.Contains("data-partitions")) Measure("data-partitions", files, () => AddDiskSelectionFiles(files, request.DiskSelections));

        var beforeFilter = files.Count;
        files = ApplyUserSelections(files, request.UserSelections).ToList();
        foreach (var file in files)
        {
            _filesById[file.FileId] = file;
        }

        var manifest = new TransferManifest(
            Guid.NewGuid(),
            Environment.MachineName,
            request.TargetComputer,
            request.DomainUser,
            DateTimeOffset.Now,
            files.Sum(file => file.SizeBytes),
            files,
            ["生成清单时仅统计文件路径和大小，传输后按大小校验。"]);

        _statusService.MarkManifestCreated(manifest.ManifestId, manifest.Files.Count, manifest.TotalBytes);
        AgentRuntimeLog.Write($"Manifest build completed. BeforeFilter={beforeFilter}; Files={manifest.Files.Count}; Bytes={manifest.TotalBytes}; ElapsedMs={totalWatch.ElapsedMilliseconds}");
        return manifest;
    }

    private static void Measure(string name, ICollection<TransferFile> files, Action action)
    {
        var before = files.Count;
        var watch = Stopwatch.StartNew();
        action();
        AgentRuntimeLog.Write($"Manifest section {name}: Added={files.Count - before}; Total={files.Count}; ElapsedMs={watch.ElapsedMilliseconds}");
    }

    public bool TryOpenReadStream(string fileId, long offset, long? length, out TransferFile? file, out Stream? stream, out string? error)
    {
        file = null;
        stream = null;
        error = null;
        if (!_filesById.TryGetValue(fileId, out file))
        {
            error = "File id is not present in the active manifest.";
            return false;
        }

        try
        {
            var fileStream = new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 4 * 1024 * 1024, useAsync: true);
            stream = fileStream;
            var safeOffset = Math.Min(Math.Max(0, offset), stream.Length);
            if (safeOffset > 0)
            {
                stream.Seek(safeOffset, SeekOrigin.Begin);
            }

            var remainingBytes = Math.Max(0, stream.Length - safeOffset);
            var requestedBytes = length is > 0 ? Math.Min(length.Value, remainingBytes) : remainingBytes;
            if (requestedBytes < remainingBytes)
            {
                stream = new LimitedReadStream(fileStream, requestedBytes);
            }

            var relativeTargetPath = file.RelativeTargetPath;
            stream = new ProgressReadStream(stream, bytesRead => _statusService.MarkChunkRead(relativeTargetPath, safeOffset, bytesRead, _statusService.TotalBytes));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _statusService.MarkTransferError($"打开文件流失败：{file.RelativeTargetPath}，{ex.Message}");
            file = null;
            stream = null;
            return false;
        }
    }

    private sealed class ProgressReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action<int> _onRead;

        public ProgressReadStream(Stream inner, Action<int> onRead)
        {
            _inner = inner;
            _onRead = onRead;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0)
            {
                _onRead(read);
            }

            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            if (read > 0)
            {
                _onRead(read);
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                _onRead(read);
            }

            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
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

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_remainingBytes <= 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer.AsMemory(offset, (int)Math.Min(count, _remainingBytes)), cancellationToken);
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

    public TransferFileBatchResponse ReadBatch(TransferFileBatchRequest request, long maxFileBytes = 2 * 1024 * 1024, long maxTotalBytes = 32 * 1024 * 1024)
    {
        var files = new List<TransferFileBatchItem>();
        var failed = new List<TransferFileResult>();
        long total = 0;
        foreach (var fileId in request.FileIds)
        {
            if (!_filesById.TryGetValue(fileId, out var file))
            {
                failed.Add(new TransferFileResult(fileId, string.Empty, false, 0, "文件不在当前清单中。"));
                continue;
            }

            if (file.SizeBytes > maxFileBytes || total + file.SizeBytes > maxTotalBytes)
            {
                failed.Add(new TransferFileResult(file.FileId, file.RelativeTargetPath, false, file.SizeBytes, "文件超过批量传输限制。"));
                continue;
            }

            try
            {
                var data = File.ReadAllBytes(file.SourcePath);
                files.Add(new TransferFileBatchItem(file.FileId, file.RelativeTargetPath, file.SizeBytes, data));
                total += data.Length;
                _statusService.MarkChunkRead(file.RelativeTargetPath, 0, data.Length, data.Length);
            }
            catch (Exception ex)
            {
                failed.Add(new TransferFileResult(file.FileId, file.RelativeTargetPath, false, file.SizeBytes, ex.Message));
            }
        }

        return new TransferFileBatchResponse(files, failed);
    }

    public DiskMigrationSummariesResponse GetDiskSummaries()
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        var disks = DriveInfo.GetDrives()
            .Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady)
            .Select(drive =>
            {
                var driveName = drive.Name.TrimEnd('\\');
                var isSystem = string.Equals(drive.Name, systemRoot, StringComparison.OrdinalIgnoreCase);
                return new DiskMigrationSummary(
                    driveName,
                    string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel,
                    drive.TotalSize,
                    drive.TotalSize - drive.AvailableFreeSpace,
                    EstimateMigratableBytesFast(drive),
                    ResolveDefaultTargetPath(driveName, isSystem),
                    isSystem,
                    true,
                    isSystem ? "系统盘仅迁移非排除目录。" : "默认迁移该盘根目录下的非排除文件。");
            })
            .ToArray();

        return new DiskMigrationSummariesResponse(Environment.MachineName, disks, []);
    }

    public DiskMigrationNodesResponse GetDiskNodes(string driveName, string? parentPath)
    {
        var root = NormalizeDriveRoot(driveName);
        var parent = string.IsNullOrWhiteSpace(parentPath) ? root : parentPath;
        return new DiskMigrationNodesResponse(driveName, parent, ListNodes(parent), []);
    }

    public UserMigrationNodesResponse GetUserMigrationNodes(string itemId, string? parentPath)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            var nodes = GetUserMigrationRoots(itemId)
                .Select(root => CreateNode(root.Path, root.DisplayName, Directory.Exists(root.Path), false))
                .ToArray();
            IReadOnlyList<string> warnings = nodes.Length == 0 ? ["该迁移项当前没有可浏览的文件目录。"] : [];
            return new UserMigrationNodesResponse(itemId, string.Empty, nodes, warnings);
        }

        return new UserMigrationNodesResponse(itemId, parentPath, ListNodes(parentPath), []);
    }

    public DataPartitionFoldersResponse GetDataPartitionFolders() => new(Environment.MachineName, [], []);

    private static IReadOnlyList<DiskMigrationNode> ListNodes(string parent)
    {
        var nodes = new List<DiskMigrationNode>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                var excluded = IsExcludedPath(directory, true);
                nodes.Add(CreateNode(directory, Path.GetFileName(directory.TrimEnd('\\')), true, excluded));
            }

            foreach (var file in Directory.EnumerateFiles(parent))
            {
                var excluded = IsExcludedPath(file, false);
                nodes.Add(CreateNode(file, Path.GetFileName(file), false, excluded));
            }
        }
        catch
        {
        }

        return nodes;
    }

    private static DiskMigrationNode CreateNode(string path, string name, bool isDirectory, bool excluded)
    {
        return new DiskMigrationNode(path, name, isDirectory, isDirectory ? 0 : GetFileSizeSafe(path), !excluded, excluded, excluded ? "系统或排除项" : "可迁移");
    }

    private static void AddKnownFolderFiles(ICollection<TransferFile> files)
    {
        foreach (var folder in UserKnownFolders.GetExisting())
        {
            foreach (var file in EnumerateFileInfosSafe(folder.Path))
            {
                AddFile(files, "known-folders", file, Path.Combine(folder.Key, Path.GetRelativePath(folder.Path, file.FullName)));
            }
        }
    }

    private static void AddBrowserBookmarkFiles(ICollection<TransferFile> files)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        AddFile(files, "browser-bookmarks", Path.Combine(local, "Google", "Chrome", "User Data", "Default", "Bookmarks"), Path.Combine("Browsers", "Chrome", "Default", "Bookmarks"));
        AddFile(files, "browser-bookmarks", Path.Combine(local, "Microsoft", "Edge", "User Data", "Default", "Bookmarks"), Path.Combine("Browsers", "Edge", "Default", "Bookmarks"));
    }

    private static void AddOutlookFiles(ICollection<TransferFile> files)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        AddDirectory(files, "outlook-signatures-pst", Path.Combine(appData, "Microsoft", "Signatures"), Path.Combine("Outlook", "Signatures"));
        foreach (var root in new[] { Path.Combine(documents, "Outlook Files"), Path.Combine(local, "Microsoft", "Outlook") }.Where(Directory.Exists))
        {
            foreach (var file in EnumerateFileInfosSafe(root, "*.pst"))
            {
                AddFile(files, "outlook-signatures-pst", file, Path.Combine("Outlook", "PST", Path.GetRelativePath(root, file.FullName)));
            }
        }
    }

    private static void AddChatRecordFiles(ICollection<TransferFile> files)
    {
        foreach (var root in ChatAppLocations.GetExistingRoots())
        {
            foreach (var file in ChatAppLocations.EnumerateMigratableFiles(root.Path))
            {
                AddFile(files, "chat-records", file, Path.Combine(root.TargetRelativeRoot, Path.GetRelativePath(root.Path, file)));
            }
        }
    }

    private static void AddDiskSelectionFiles(ICollection<TransferFile> files, IReadOnlyList<DiskMigrationSelection> selections)
    {
        foreach (var selection in selections.Where(item => item.IsSelected))
        {
            var root = NormalizeDriveRoot(selection.DriveName);
            foreach (var includePath in selection.IncludedPaths.Count > 0 ? selection.IncludedPaths : [root])
            {
                AddSelectedPath(files, "data-partitions", includePath, selection.TargetPath, selection.ExcludedPaths);
            }
        }
    }

    private static void AddSelectedPath(ICollection<TransferFile> files, string itemId, string sourcePath, string targetRoot, IReadOnlyList<string> excludedPaths)
    {
        var excludedSet = excludedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(sourcePath))
        {
            if (!IsPathUnderAny(sourcePath, excludedSet) && !IsExcludedPath(sourcePath, false))
            {
                AddFile(files, itemId, sourcePath, Path.Combine(targetRoot, Path.GetFileName(sourcePath)));
            }

            return;
        }

        if (!Directory.Exists(sourcePath))
        {
            return;
        }

        var sourceRoot = sourcePath.TrimEnd('\\');
        foreach (var file in EnumerateMigratableFileInfosSafe(sourceRoot).Where(file => !IsPathUnderAny(file.FullName, excludedSet)))
        {
            var rootName = IsDriveRoot(sourceRoot) ? string.Empty : Path.GetFileName(sourceRoot);
            AddFile(files, itemId, file, Path.Combine(targetRoot, rootName, Path.GetRelativePath(sourceRoot, file.FullName)));
        }
    }

    private static IEnumerable<TransferFile> ApplyUserSelections(IEnumerable<TransferFile> files, IReadOnlyList<UserMigrationSelection> selections)
    {
        var map = selections
            .Where(item => !string.IsNullOrWhiteSpace(item.ItemId))
            .ToDictionary(item => item.ItemId, StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            if (!map.TryGetValue(file.MigrationItemId, out var selection))
            {
                yield return file;
                continue;
            }

            if (!selection.IsSelected)
            {
                continue;
            }

            var included = selection.IncludedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var excluded = selection.ExcludedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (included.Count > 0 && !IsPathUnderAny(file.SourcePath, included))
            {
                continue;
            }

            if (IsPathUnderAny(file.SourcePath, excluded))
            {
                continue;
            }

            yield return file;
        }
    }

    private static IReadOnlyList<(string Path, string DisplayName)> GetUserMigrationRoots(string itemId)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return itemId switch
        {
            "known-folders" => UserKnownFolders.GetExisting().Select(item => (item.Path, item.DisplayName)).ToArray(),
            "browser-bookmarks" =>
            [
                (Path.Combine(local, "Google", "Chrome", "User Data", "Default", "Bookmarks"), "Chrome 书签"),
                (Path.Combine(local, "Microsoft", "Edge", "User Data", "Default", "Bookmarks"), "Edge 书签")
            ],
            "outlook-signatures-pst" =>
            [
                (Path.Combine(appData, "Microsoft", "Signatures"), "Outlook 签名"),
                (Path.Combine(documents, "Outlook Files"), "Outlook Files"),
                (Path.Combine(local, "Microsoft", "Outlook"), "Outlook 本地数据")
            ],
            "chat-records" => ChatAppLocations.GetExistingRoots().Select(item => (item.Path, item.DisplayName)).ToArray(),
            _ => []
        };
    }

    private static void AddDirectory(ICollection<TransferFile> files, string itemId, string root, string targetRoot)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var file in EnumerateFileInfosSafe(root))
        {
            AddFile(files, itemId, file, Path.Combine(targetRoot, Path.GetRelativePath(root, file.FullName)));
        }
    }

    private static void AddFile(ICollection<TransferFile> files, string itemId, string sourcePath, string targetPath)
    {
        if (!File.Exists(sourcePath))
        {
            return;
        }

        try
        {
            var info = new FileInfo(sourcePath);
            AddFile(files, itemId, info, targetPath);
        }
        catch
        {
        }
    }

    private static void AddFile(ICollection<TransferFile> files, string itemId, FileInfo info, string targetPath)
    {
        try
        {
            files.Add(new TransferFile(CreateFileId(itemId, files.Count), itemId, info.FullName, targetPath, info.Length, info.LastWriteTimeUtc, string.Empty));
        }
        catch
        {
        }
    }

    private static IEnumerable<FileInfo> EnumerateFileInfosSafe(string path, string searchPattern = "*")
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<FileInfo> files;
            try { files = current.EnumerateFiles(searchPattern, VisibleFileSystemOptions); } catch { files = []; }
            foreach (var file in files)
            {
                yield return file;
            }

            IEnumerable<DirectoryInfo> dirs;
            try { dirs = current.EnumerateDirectories("*", VisibleFileSystemOptions); } catch { dirs = []; }
            foreach (var dir in dirs)
            {
                if (!IsExcludedDirectoryNameOrTemp(dir.FullName))
                {
                    pending.Push(dir);
                }
            }
        }
    }

    private static IEnumerable<FileInfo> EnumerateMigratableFileInfosSafe(string path)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (IsExcludedDirectoryNameOrTemp(current.FullName))
            {
                continue;
            }

            IEnumerable<FileInfo> files;
            try { files = current.EnumerateFiles("*", VisibleFileSystemOptions); } catch { files = []; }
            foreach (var file in files)
            {
                if (!IsExcludedFileNameOrTemp(file.FullName))
                {
                    yield return file;
                }
            }

            IEnumerable<DirectoryInfo> dirs;
            try { dirs = current.EnumerateDirectories("*", VisibleFileSystemOptions); } catch { dirs = []; }
            foreach (var dir in dirs)
            {
                if (!IsExcludedDirectoryNameOrTemp(dir.FullName))
                {
                    pending.Push(dir);
                }
            }
        }
    }

    private static long EstimateMigratableBytesFast(DriveInfo drive) => Math.Max(0, drive.TotalSize - drive.AvailableFreeSpace);
    private static string ResolveDefaultTargetPath(string driveName, bool isSystemDrive) => isSystemDrive ? Path.Combine("C:\\MigratedData", driveName.TrimEnd(':')) : NormalizeDriveRoot(driveName);
    private static string NormalizeDriveRoot(string driveName) => driveName.EndsWith("\\", StringComparison.Ordinal) ? driveName : driveName + "\\";
    private static bool IsDriveRoot(string path) => string.Equals(Path.GetPathRoot(path)?.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    private static long GetFileSizeSafe(string path) { try { return new FileInfo(path).Length; } catch { return 0; } }
    private static string CreateFileId(string itemId, int index) => $"{itemId}-{index + 1:D8}";

    private static bool IsExcludedPath(string path, bool isDirectory)
    {
        var name = isDirectory ? Path.GetFileName(path.TrimEnd('\\')) : Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (isDirectory)
        {
            return IsExcludedDirectoryNameOrTemp(path) || IsHiddenOrSystem(path);
        }

        return IsExcludedFileNameOrTemp(path) || IsHiddenOrSystem(path);
    }

    private static bool IsExcludedDirectoryNameOrTemp(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return !string.IsNullOrWhiteSpace(name)
            && (ExcludedDirectoryNames.Contains(name) || IsTempPath(path));
    }

    private static bool IsExcludedFileNameOrTemp(string path)
    {
        var name = Path.GetFileName(path);
        return !string.IsNullOrWhiteSpace(name)
            && (ExcludedFileNames.Contains(name)
                || ExcludedFileExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)
                || IsTempPath(path));
    }

    private static bool IsHiddenOrSystem(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return attributes.HasFlag(FileAttributes.Hidden) || attributes.HasFlag(FileAttributes.System);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTempPath(string path)
    {
        var normalized = path.Replace('/', '\\');
        return normalized.Contains("\\AppData\\Local\\Temp\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Windows\\Temp\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Microsoft\\Windows\\INetCache\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Microsoft\\Windows\\WebCache\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Google\\Chrome\\User Data\\Default\\Cache\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Microsoft\\Edge\\User Data\\Default\\Cache\\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathUnderAny(string path, HashSet<string> roots)
    {
        return roots.Any(root => path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }
}
