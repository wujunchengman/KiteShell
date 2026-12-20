using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KiteShell.Models;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace KiteShell.Services;

public sealed record TransferProgress(
    TransferDirection Direction,
    string FileName,
    ulong Transferred,
    ulong Total,
    double BytesPerSecond,
    TimeSpan? Remaining);

public enum TransferDirection
{
    Upload,
    Download,
}

/// <summary>
/// SFTP 文件服务。使用独立连接，与终端 Shell 互不影响。
/// 文件传输支持进度回报、取消、断点续传与“临时文件 + 原子改名”提交，
/// 避免覆盖过程中留下半截文件。
/// </summary>
public sealed class SftpService : IDisposable
{
    public const string PartSuffix = ".kiteshell-part";
    private const int CopyBufferSize = 96 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(120);

    private readonly object _gate = new();
    private SftpClient? _client;
    private bool _disposed;

    public string HomePath { get; private set; } = "/";

    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _client?.IsConnected == true;
            }
        }
    }

    public async Task ConnectAsync(ConnectionSettings settings, SshInteraction interaction)
    {
        await Task.Run(() =>
        {
            Disconnect();

            var connectionInfo = SshConnectionFactory.Build(settings, interaction);
            var client = new SftpClient(connectionInfo)
            {
                OperationTimeout = TimeSpan.FromSeconds(30),
            };
            SshConnectionFactory.AttachHostKeyVerification(client, interaction);

            try
            {
                client.Connect();
                string home;
                try
                {
                    client.ChangeDirectory(".");
                    home = string.IsNullOrWhiteSpace(client.WorkingDirectory) ? "/" : client.WorkingDirectory;
                }
                catch
                {
                    home = "/";
                }

                lock (_gate)
                {
                    if (_disposed)
                    {
                        client.Dispose();
                        throw new ObjectDisposedException(nameof(SftpService));
                    }

                    _client = client;
                    HomePath = home;
                }
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }).ConfigureAwait(false);
    }

    public Task<List<RemoteEntry>> ListAsync(string path)
    {
        return Task.Run(() =>
        {
            var client = GetClient();
            var entries = new List<RemoteEntry>();
            foreach (var file in client.ListDirectory(path))
            {
                if (file.Name is "." or "..")
                {
                    continue;
                }

                entries.Add(new RemoteEntry
                {
                    Name = file.Name,
                    FullPath = JoinRemotePath(path, file.Name),
                    IsDirectory = file.IsDirectory,
                    IsSymbolicLink = file.IsSymbolicLink,
                    Size = file.IsDirectory ? 0 : file.Length,
                    Modified = file.LastWriteTimeUtc.Kind == DateTimeKind.Unspecified
                        ? DateTime.SpecifyKind(file.LastWriteTimeUtc, DateTimeKind.Utc).ToLocalTime()
                        : file.LastWriteTimeUtc.ToLocalTime(),
                    PermissionsText = FormatPermissions(file),
                });
            }

            return entries
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        });
    }

    /// <summary>查询远端路径的属性；不存在时返回 null。</summary>
    public Task<SftpFileAttributes?> GetAttributesAsync(string path)
    {
        return Task.Run(() =>
        {
            var client = GetClient();
            try
            {
                return client.Exists(path) ? client.GetAttributes(path) : null;
            }
            catch (SftpPathNotFoundException)
            {
                return null;
            }
        });
    }

    /// <summary>
    /// 若同一目录下已存在 <paramref name="fileName"/>，返回 “name (1).ext” 形式的不冲突文件名。
    /// </summary>
    public Task<string> FindAvailableNameAsync(string directory, string fileName)
    {
        return Task.Run(() =>
        {
            var client = GetClient();
            var candidate = fileName;
            var index = 1;
            while (client.Exists(JoinRemotePath(directory, candidate)))
            {
                candidate = BuildConflictName(fileName, index++);
                if (index > 10_000)
                {
                    break;
                }
            }

            return candidate;
        });
    }

    /// <summary>
    /// 上传文件。先写入 <c>remotePath + ".kiteshell-part"</c>，完成后原子改名覆盖目标。
    /// <paramref name="allowResume"/> 为 true 且存在未完成的临时文件时自动续传。
    /// 取消或出错时保留临时文件，下一次可继续。
    /// </summary>
    public Task UploadAsync(
        Stream source,
        long sourceLength,
        string remotePath,
        bool allowResume,
        IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            var client = GetClient();
            var tempPath = remotePath + PartSuffix;
            var knownLength = sourceLength >= 0;
            var total = knownLength ? (ulong)sourceLength : 0UL;
            if (!knownLength && source.CanSeek)
            {
                total = (ulong)source.Length;
                knownLength = true;
            }

            token.ThrowIfCancellationRequested();
            var offset = ResolveResumeOffset(client, tempPath, knownLength ? (long)total : -1, allowResume);

            if (offset > 0)
            {
                if (source.CanSeek)
                {
                    source.Seek(offset, SeekOrigin.Begin);
                }
                else
                {
                    SkipStream(source, offset, token);
                }
            }

            var tracker = new TransferTracker(TransferDirection.Upload, Path.GetFileName(remotePath), total, progress, (ulong)offset);

            using (var remote = offset > 0
                       ? client.Open(tempPath, FileMode.Append, FileAccess.Write)
                       : client.Open(tempPath, FileMode.Create, FileAccess.Write))
            {
                var buffer = new byte[CopyBufferSize];
                var bytesSinceReport = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var read = source.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    remote.Write(buffer, 0, read);
                    tracker.Advance((ulong)read);
                    bytesSinceReport += read;
                    // 小块文件避免每次循环都看时间，累计到一定量再判断。
                    if (bytesSinceReport >= 256 * 1024)
                    {
                        bytesSinceReport = 0;
                        tracker.MaybeReport();
                    }
                }

                remote.Flush();
                tracker.Complete();
            }

            token.ThrowIfCancellationRequested();
            CommitRemoteFile(client, tempPath, remotePath);
        }, token);
    }

    /// <summary>
    /// 下载文件。先写入 <c>localPath + ".kiteshell-part"</c>，完成后改名覆盖本地目标。
    /// 取消或出错时保留未完成文件，下一次可续传。
    /// </summary>
    public Task DownloadAsync(
        string remotePath,
        string localPath,
        bool allowResume,
        IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            var client = GetClient();
            token.ThrowIfCancellationRequested();

            using var remote = client.OpenRead(remotePath);
            var total = (ulong)Math.Max(remote.Length, 0);
            var partPath = localPath + PartSuffix;
            var offset = ResolveLocalResumeOffset(partPath, (long)total, allowResume);

            var directory = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (offset > 0)
            {
                if (remote.CanSeek)
                {
                    remote.Seek(offset, SeekOrigin.Begin);
                }
                else
                {
                    SkipStream(remote, offset, token);
                }
            }

            var tracker = new TransferTracker(TransferDirection.Download, Path.GetFileName(remotePath), total, progress, (ulong)offset);

            using (var local = offset > 0
                       ? new FileStream(partPath, FileMode.Append, FileAccess.Write, FileShare.None)
                       : new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[CopyBufferSize];
                var bytesSinceReport = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var read = remote.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    local.Write(buffer, 0, read);
                    tracker.Advance((ulong)read);
                    bytesSinceReport += read;
                    if (bytesSinceReport >= 256 * 1024)
                    {
                        bytesSinceReport = 0;
                        tracker.MaybeReport();
                    }
                }

                local.Flush();
                tracker.Complete();
            }

            token.ThrowIfCancellationRequested();
            File.Move(partPath, localPath, overwrite: true);
        }, token);
    }

    /// <summary>
    /// 下载到调用方提供的流（用于无法取得本地路径的保存对话框）。不支持续传与原子替换。
    /// </summary>
    public Task DownloadToStreamAsync(
        string remotePath,
        Stream destination,
        IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            var client = GetClient();
            token.ThrowIfCancellationRequested();
            using var remote = client.OpenRead(remotePath);
            var total = (ulong)Math.Max(remote.Length, 0);
            var tracker = new TransferTracker(TransferDirection.Download, Path.GetFileName(remotePath), total, progress, 0);
            var buffer = new byte[CopyBufferSize];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = remote.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                destination.Write(buffer, 0, read);
                tracker.Advance((ulong)read);
                tracker.MaybeReport();
            }

            destination.Flush();
            tracker.Complete();
        }, token);
    }

    public Task CreateDirectoryAsync(string path)
    {
        return Task.Run(() => GetClient().CreateDirectory(path));
    }

    public Task RenameAsync(string oldPath, string newPath)
    {
        return Task.Run(() => GetClient().RenameFile(oldPath, newPath));
    }

    public Task DeleteAsync(RemoteEntry entry)
    {
        return Task.Run(() =>
        {
            var client = GetClient();
            if (entry.IsDirectory && !entry.IsSymbolicLink)
            {
                DeleteDirectoryRecursive(client, entry.FullPath);
            }
            else
            {
                client.DeleteFile(entry.FullPath);
            }
        });
    }

    public Task<bool> ExistsAsync(string path)
    {
        return Task.Run(() => GetClient().Exists(path));
    }

    public string NormalizePath(string current, string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            input = current;
        }

        input = input.Trim();
        string combined;
        if (input == "~")
        {
            combined = HomePath;
        }
        else if (input.StartsWith("~/", StringComparison.Ordinal))
        {
            combined = JoinRemotePath(HomePath, input[2..]);
        }
        else if (input.StartsWith('/'))
        {
            combined = input;
        }
        else
        {
            combined = JoinRemotePath(current, input);
        }

        var stack = new List<string>();
        foreach (var segment in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                continue;
            }

            stack.Add(segment);
        }

        return "/" + string.Join('/', stack);
    }

    public static string JoinRemotePath(string directory, string name)
    {
        if (string.IsNullOrEmpty(directory) || directory == "/")
        {
            return "/" + name.TrimStart('/');
        }

        return directory.TrimEnd('/') + "/" + name.TrimStart('/');
    }

    /// <summary>为冲突文件生成 “name (1).ext” 形式的名字；点开头的隐藏文件不当作扩展名。</summary>
    public static string BuildConflictName(string fileName, int index)
    {
        var extension = Path.GetExtension(fileName);
        if (extension.Length == fileName.Length)
        {
            // ".bashrc" 这类隐藏文件整体视为名称。
            extension = string.Empty;
        }

        var stem = extension.Length == 0 ? fileName : fileName[..^extension.Length];
        return $"{stem} ({index}){extension}";
    }

    public void Disconnect()
    {
        SftpClient? client;
        lock (_gate)
        {
            client = _client;
            _client = null;
        }

        try
        {
            if (client is { IsConnected: true })
            {
                client.Disconnect();
            }

            client?.Dispose();
        }
        catch
        {
            // 忽略断开异常。
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Disconnect();
    }

    private SftpClient GetClient()
    {
        lock (_gate)
        {
            if (_client is { IsConnected: true })
            {
                return _client;
            }
        }

        throw new InvalidOperationException("SFTP 连接未就绪。");
    }

    /// <summary>检查远端临时文件是否可续传：返回起始偏移；不可续传时清理残留并返回 0。</summary>
    private static long ResolveResumeOffset(SftpClient client, string tempPath, long expectedLength, bool allowResume)
    {
        try
        {
            if (!client.Exists(tempPath))
            {
                return 0;
            }

            var attributes = client.GetAttributes(tempPath);
            var existing = attributes.Size;
            if (allowResume && existing > 0 && (expectedLength < 0 || existing < expectedLength))
            {
                return existing;
            }

            // 长度不小于目标文件（内容可能已变化）或未开启续传：清理后重新开始。
            if (attributes.IsRegularFile || !attributes.IsDirectory)
            {
                client.DeleteFile(tempPath);
            }

            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private static long ResolveLocalResumeOffset(string partPath, long expectedLength, bool allowResume)
    {
        try
        {
            var info = new FileInfo(partPath);
            if (!info.Exists)
            {
                return 0;
            }

            if (allowResume && info.Length > 0 && info.Length < expectedLength)
            {
                return info.Length;
            }

            info.Delete();
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private static void SkipStream(Stream stream, long offset, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        var remaining = offset;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0)
            {
                throw new EndOfStreamException("源文件比预期短，无法续传。");
            }

            remaining -= read;
        }
    }

    /// <summary>
    /// 把临时文件提交为目标文件：优先使用 POSIX 原子改名（可覆盖已存在目标）；
    /// 服务器不支持时退回到“旧文件改名备份 → 新文件改名 → 删除备份”，失败时尽量恢复旧文件。
    /// </summary>
    private static void CommitRemoteFile(SftpClient client, string tempPath, string remotePath)
    {
        try
        {
            client.RenameFile(tempPath, remotePath, isPosix: true);
            return;
        }
        catch (SshException)
        {
            // 服务器不支持 posix-rename@openssh.com，走回退路径。
        }
        catch (NotSupportedException)
        {
        }

        if (!client.Exists(remotePath))
        {
            client.RenameFile(tempPath, remotePath);
            return;
        }

        var backupPath = remotePath + ".kiteshell-old";
        var movedOld = false;
        try
        {
            if (client.Exists(backupPath))
            {
                client.DeleteFile(backupPath);
            }

            client.RenameFile(remotePath, backupPath);
            movedOld = true;
        }
        catch
        {
            // 无法改名备份（例如目录权限仅允许写文件），退而直接删除目标。
            client.DeleteFile(remotePath);
        }

        try
        {
            client.RenameFile(tempPath, remotePath);
        }
        catch
        {
            if (movedOld)
            {
                try
                {
                    client.RenameFile(backupPath, remotePath);
                }
                catch
                {
                    // 恢复失败：保留备份文件，避免旧版本彻底丢失。
                }
            }

            throw;
        }

        if (movedOld)
        {
            try
            {
                client.DeleteFile(backupPath);
            }
            catch
            {
                // 备份清理失败不影响结果。
            }
        }
    }

    private static void DeleteDirectoryRecursive(SftpClient client, string path)
    {
        foreach (var child in client.ListDirectory(path))
        {
            if (child.Name is "." or "..")
            {
                continue;
            }

            if (child.IsDirectory && !child.IsSymbolicLink)
            {
                DeleteDirectoryRecursive(client, child.FullName);
            }
            else
            {
                client.DeleteFile(child.FullName);
            }
        }

        client.DeleteDirectory(path);
    }

    private static string FormatPermissions(ISftpFile file)
    {
        try
        {
            var chars = new char[10];
            chars[0] = file.IsDirectory ? 'd' : file.IsSymbolicLink ? 'l' : '-';
            chars[1] = file.OwnerCanRead ? 'r' : '-';
            chars[2] = file.OwnerCanWrite ? 'w' : '-';
            chars[3] = file.OwnerCanExecute ? 'x' : '-';
            chars[4] = file.GroupCanRead ? 'r' : '-';
            chars[5] = file.GroupCanWrite ? 'w' : '-';
            chars[6] = file.GroupCanExecute ? 'x' : '-';
            chars[7] = file.OthersCanRead ? 'r' : '-';
            chars[8] = file.OthersCanWrite ? 'w' : '-';
            chars[9] = file.OthersCanExecute ? 'x' : '-';
            return new string(chars);
        }
        catch
        {
            return file.IsDirectory ? "d---------" : "----------";
        }
    }

    /// <summary>统计已传输字节并节流回报速度与剩余时间。</summary>
    private sealed class TransferTracker
    {
        private readonly TransferDirection _direction;
        private readonly string _fileName;
        private readonly ulong _total;
        private readonly IProgress<TransferProgress>? _progress;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly long _startOffset;
        private ulong _transferred;
        private long _lastReportMs = -1000;

        public TransferTracker(
            TransferDirection direction,
            string fileName,
            ulong total,
            IProgress<TransferProgress>? progress,
            ulong startOffset)
        {
            _direction = direction;
            _fileName = fileName;
            _total = total;
            _progress = progress;
            _transferred = startOffset;
            _startOffset = (long)startOffset;
        }

        public void Advance(ulong bytes)
        {
            _transferred += bytes;
        }

        public void MaybeReport()
        {
            var elapsed = _stopwatch.ElapsedMilliseconds;
            if (elapsed - _lastReportMs < ProgressInterval.TotalMilliseconds)
            {
                return;
            }

            _lastReportMs = elapsed;
            Publish(elapsed);
        }

        public void Complete()
        {
            Publish(_stopwatch.ElapsedMilliseconds);
        }

        private void Publish(long elapsedMs)
        {
            if (_progress is null)
            {
                return;
            }

            var sessionBytes = _transferred - (ulong)_startOffset;
            var seconds = Math.Max(elapsedMs, 1) / 1000.0;
            var speed = sessionBytes / seconds;
            TimeSpan? remaining = null;
            if (_total > _transferred && speed > 0)
            {
                remaining = TimeSpan.FromSeconds((_total - _transferred) / speed);
            }
            else if (_total > 0 && _transferred >= _total)
            {
                remaining = TimeSpan.Zero;
            }

            _progress.Report(new TransferProgress(_direction, _fileName, _transferred, _total, speed, remaining));
        }
    }
}
