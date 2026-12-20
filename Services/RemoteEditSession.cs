using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace KiteShell.Services;

/// <summary>
/// 监听本地编辑副本的保存动作（防抖 + 串行回传），把变更自动上传回远端原路径。
/// 适用于“下载到临时目录 → 本地编辑器打开 → 保存后回传”的流程。
/// </summary>
public sealed class RemoteEditSession : IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(450);

    private readonly FileSystemWatcher _watcher;
    private readonly Func<string, CancellationToken, Task> _uploadAsync;
    private readonly Action<string, bool> _status;
    private readonly SemaphoreSlim _uploadLock = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _debounceCts;
    private bool _disposed;

    public RemoteEditSession(
        string remotePath,
        string localPath,
        Func<string, CancellationToken, Task> uploadAsync,
        Action<string, bool> status)
    {
        RemotePath = remotePath;
        LocalPath = localPath;
        _uploadAsync = uploadAsync;
        _status = status;

        var directory = Path.GetDirectoryName(localPath)
                        ?? throw new ArgumentException("本地路径缺少目录。", nameof(localPath));
        Directory.CreateDirectory(directory);

        _watcher = new FileSystemWatcher(directory, Path.GetFileName(localPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };
        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Renamed += OnFileEvent;
    }

    public string RemotePath { get; }

    public string LocalPath { get; }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => Schedule();

    private void Schedule()
    {
        CancellationTokenSource source;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            source = new CancellationTokenSource();
            _debounceCts = source;
        }

        _ = DebouncedUploadAsync(source);
    }

    private async Task DebouncedUploadAsync(CancellationTokenSource source)
    {
        try
        {
            await Task.Delay(DebounceDelay, source.Token).ConfigureAwait(false);
            await UploadWithRetryAsync(source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 被后续保存事件取代或会话已释放。
        }
    }

    private async Task UploadWithRetryAsync(CancellationToken token)
    {
        await _uploadLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // 编辑器可能刚写完还没释放文件句柄，短暂重试。
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!File.Exists(LocalPath))
                    {
                        return;
                    }

                    await _uploadAsync(LocalPath, token).ConfigureAwait(false);
                    _status($"已回传 {Path.GetFileName(RemotePath)}（{DateTime.Now:HH:mm:ss}）", false);
                    return;
                }
                catch (IOException) when (attempt < 6)
                {
                    await Task.Delay(150, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _status($"回传 {Path.GetFileName(RemotePath)} 失败：{ex.Message}", true);
                    return;
                }
            }
        }
        finally
        {
            _uploadLock.Release();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }

        _watcher.EnableRaisingEvents = false;
        _watcher.Changed -= OnFileEvent;
        _watcher.Created -= OnFileEvent;
        _watcher.Renamed -= OnFileEvent;
        _watcher.Dispose();
        // 不释放 _uploadLock：可能仍有后台回传任务在 finally 中归还信号量。
    }
}
