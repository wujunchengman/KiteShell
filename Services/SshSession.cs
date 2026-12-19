using System;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace KiteShell.Services;

/// <summary>
/// 一条交互式 SSH Shell 通道。输出在后台线程读取并按原始字节块抛出，
/// 写入与窗口调整通过单消费者队列串行化，保证顺序。
/// </summary>
public sealed class SshSession : IDisposable
{
    private readonly object _gate = new();
    private SshClient? _client;
    private ShellStream? _stream;
    private Channel<OutboundMessage>? _outbox;
    private CancellationTokenSource? _cts;
    private bool _disposed;
    private uint _columns = 80;
    private uint _rows = 24;

    /// <summary>
    /// 后台读取线程上触发，每次携带一块独立拷贝的 UTF-8 字节（终端控制序列可能跨块）。
    /// </summary>
    public event Action<byte[]>? BytesReceived;

    public event EventHandler<string>? Closed;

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

    public uint Columns => _columns;

    public uint Rows => _rows;

    public async Task ConnectAsync(
        ConnectionSettings settings,
        SshInteraction interaction,
        uint columns,
        uint rows)
    {
        await Task.Run(() => ConnectCore(settings, interaction, columns, rows)).ConfigureAwait(false);
    }

    public bool Send(string text)
    {
        return SendBytes(Encoding.UTF8.GetBytes(text));
    }

    public bool Send(ReadOnlySpan<byte> data)
    {
        return SendBytes(data.ToArray());
    }

    private bool SendBytes(byte[] payload)
    {
        lock (_gate)
        {
            if (_outbox is null || _cts?.IsCancellationRequested != false)
            {
                return false;
            }

            return _outbox.Writer.TryWrite(OutboundMessage.FromData(payload));
        }
    }

    /// <summary>
    /// 通过独立 exec 通道查询远端登录 shell 的路径（不污染交互终端的屏幕）。
    /// 查询失败、超时或不是 POSIX shell 时返回 null。
    /// </summary>
    public Task<string?> GetLoginShellAsync()
    {
        SshClient? client;
        lock (_gate)
        {
            client = _client;
        }

        if (client is null || !client.IsConnected)
        {
            return Task.FromResult<string?>(null);
        }

        return Task.Run(() =>
        {
            try
            {
                using var command = client.RunCommand(
                    "sh -c 's=$(echo \"$SHELL\"); [ -n \"$s\" ] || s=$(getent passwd \"$(id -un)\" 2>/dev/null | cut -d: -f7); printf \"%s\" \"$s\"'");
                command.CommandTimeout = TimeSpan.FromSeconds(5);
                var output = command.Execute()?.Trim();
                return command.ExitStatus == 0 && !string.IsNullOrEmpty(output) ? output : null;
            }
            catch
            {
                return null;
            }
        });
    }

    public void Resize(uint columns, uint rows)
    {
        columns = Math.Clamp(columns, 2, 1000);
        rows = Math.Clamp(rows, 2, 1000);

        lock (_gate)
        {
            _columns = columns;
            _rows = rows;
            if (_outbox is not null && _cts?.IsCancellationRequested == false)
            {
                _outbox.Writer.TryWrite(OutboundMessage.FromSize(columns, rows));
            }
        }
    }

    public void Disconnect()
    {
        CancellationTokenSource? cts;
        ShellStream? stream;
        SshClient? client;

        lock (_gate)
        {
            cts = _cts;
            stream = _stream;
            client = _client;
            _outbox?.Writer.TryComplete();
            _outbox = null;
            _stream = null;
            _client = null;
            _cts = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            stream?.Dispose();
        }
        catch
        {
            // 忽略。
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
            // 忽略。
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

    private void ConnectCore(
        ConnectionSettings settings,
        SshInteraction interaction,
        uint columns,
        uint rows)
    {
        if (string.IsNullOrWhiteSpace(settings.Host))
        {
            throw new InvalidOperationException("主机地址不能为空。");
        }

        if (string.IsNullOrWhiteSpace(settings.Username))
        {
            throw new InvalidOperationException("用户名不能为空。");
        }

        Disconnect();

        var cts = new CancellationTokenSource();
        var connectionInfo = SshConnectionFactory.Build(settings, interaction);
        var client = new SshClient(connectionInfo);
        SshConnectionFactory.AttachHostKeyVerification(client, interaction);
        client.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ShellStream? stream = null;

        try
        {
            client.Connect();

            stream = client.CreateShellStream("xterm-256color", columns, rows, 0, 0, 16 * 1024);
            var outbox = Channel.CreateUnbounded<OutboundMessage>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });

            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(SshSession));
                }

                _client = client;
                _stream = stream;
                _outbox = outbox;
                _cts = cts;
                _columns = columns;
                _rows = rows;
            }

            if (!string.IsNullOrWhiteSpace(settings.StartupCommand))
            {
                outbox.Writer.TryWrite(OutboundMessage.FromData(Encoding.UTF8.GetBytes(settings.StartupCommand + "\r")));
            }

            _ = Task.Run(() => ReadLoop(stream, cts.Token));
            _ = Task.Run(() => WriteLoop(stream, outbox.Reader, cts.Token));
        }
        catch
        {
            try
            {
                stream?.Dispose();
            }
            catch
            {
                // 忽略。
            }

            client.Dispose();
            cts.Dispose();
            throw;
        }
    }

    private void ReadLoop(ShellStream stream, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        string? closeReason = null;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    closeReason = "服务器关闭了连接。";
                    break;
                }

                BytesReceived?.Invoke(buffer.AsSpan(0, read).ToArray());
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                closeReason = ex is SshException
                    ? $"连接中断：{ex.Message}"
                    : "连接已中断。";
            }
        }

        if (!token.IsCancellationRequested)
        {
            Closed?.Invoke(this, closeReason ?? "会话已结束。");
        }
    }

    private static async Task WriteLoop(
        ShellStream stream,
        ChannelReader<OutboundMessage> reader,
        CancellationToken token)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (message.Kind == OutboundKind.Data)
                {
                    var data = message.Data ?? Array.Empty<byte>();
                    stream.Write(data, 0, data.Length);
                    stream.Flush();
                }
                else
                {
                    stream.ChangeWindowSize(message.Columns, message.Rows, 0, 0);
                }
            }
        }
        catch
        {
            // 连接关闭或通道完成。
        }
    }

    private enum OutboundKind
    {
        Data,
        WindowSize,
    }

    private readonly record struct OutboundMessage(
        OutboundKind Kind,
        byte[]? Data,
        uint Columns,
        uint Rows)
    {
        public static OutboundMessage FromData(byte[] data) => new(OutboundKind.Data, data, 0, 0);

        public static OutboundMessage FromSize(uint columns, uint rows) =>
            new(OutboundKind.WindowSize, null, columns, rows);
    }
}
