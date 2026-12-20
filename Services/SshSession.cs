using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using KiteShell.Models;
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
    private readonly Dictionary<string, ForwardedPort> _forwards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _forwardErrors = new(StringComparer.Ordinal);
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

    /// <summary>端口转发状态变化（启动、停止或异步出错），参数为规则 Id，可能在后台线程触发。</summary>
    public event Action<string>? ForwardStateChanged;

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

    /// <summary>
    /// 在当前 SSH 连接上启动一条端口转发规则。成功返回 null，失败返回可展示的错误信息。
    /// </summary>
    public string? StartForward(PortForwardRule rule)
    {
        var validation = rule.Validate();
        if (validation is not null)
        {
            RecordForwardError(rule.Id, validation);
            return validation;
        }

        ForwardedPort port;
        SshClient? client;
        try
        {
            port = CreateForwardedPort(rule);
        }
        catch (Exception ex)
        {
            var message = DescribeForwardError(ex);
            RecordForwardError(rule.Id, message);
            return message;
        }

        var id = rule.Id;
        port.Exception += (_, e) =>
        {
            lock (_gate)
            {
                _forwardErrors[id] = e.Exception is { } error
                    ? DescribeForwardError(error)
                    : "端口转发出错。";
            }

            ForwardStateChanged?.Invoke(id);
        };

        lock (_gate)
        {
            client = _client;
            if (client is null || !client.IsConnected)
            {
                port.Dispose();
                _forwardErrors[id] = "SSH 会话尚未连接。";
                return _forwardErrors[id];
            }

            if (_forwards.ContainsKey(id))
            {
                port.Dispose();
                return null;
            }

            try
            {
                client.AddForwardedPort(port);
                port.Start();
                _forwards[id] = port;
                _forwardErrors.Remove(id);
            }
            catch (Exception ex)
            {
                try
                {
                    client.RemoveForwardedPort(port);
                }
                catch
                {
                    // 忽略清理异常。
                }

                port.Dispose();
                _forwardErrors[id] = DescribeForwardError(ex);
                return _forwardErrors[id];
            }
        }

        ForwardStateChanged?.Invoke(id);
        return null;
    }

    public void StopForward(string ruleId)
    {
        ForwardedPort? port;
        SshClient? client;
        lock (_gate)
        {
            _forwards.Remove(ruleId, out port);
            _forwardErrors.Remove(ruleId);
            client = _client;
        }

        if (port is null)
        {
            return;
        }

        DisposeForward(client, port);
        ForwardStateChanged?.Invoke(ruleId);
    }

    public bool IsForwardActive(string ruleId)
    {
        lock (_gate)
        {
            return _forwards.TryGetValue(ruleId, out var port) && port.IsStarted;
        }
    }

    public string? GetForwardError(string ruleId)
    {
        lock (_gate)
        {
            return _forwardErrors.TryGetValue(ruleId, out var error) ? error : null;
        }
    }

    public void Disconnect()
    {
        CancellationTokenSource? cts;
        ShellStream? stream;
        SshClient? client;
        List<KeyValuePair<string, ForwardedPort>> forwards;

        lock (_gate)
        {
            cts = _cts;
            stream = _stream;
            client = _client;
            forwards = new List<KeyValuePair<string, ForwardedPort>>(_forwards);
            _forwards.Clear();
            _forwardErrors.Clear();
            _outbox?.Writer.TryComplete();
            _outbox = null;
            _stream = null;
            _client = null;
            _cts = null;
        }

        foreach (var pair in forwards)
        {
            DisposeForward(client, pair.Value);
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

    private void RecordForwardError(string ruleId, string message)
    {
        lock (_gate)
        {
            _forwardErrors[ruleId] = message;
        }

        ForwardStateChanged?.Invoke(ruleId);
    }

    private static ForwardedPort CreateForwardedPort(PortForwardRule rule)
    {
        return rule.Type switch
        {
            PortForwardType.Local => new ForwardedPortLocal(
                rule.BindHost,
                (uint)rule.BindPort,
                rule.TargetHost,
                (uint)rule.TargetPort),
            PortForwardType.Remote => new ForwardedPortRemote(
                rule.BindHost,
                (uint)rule.BindPort,
                rule.TargetHost,
                (uint)rule.TargetPort),
            _ => new ForwardedPortDynamic(rule.BindHost, (uint)rule.BindPort),
        };
    }

    private static void DisposeForward(SshClient? client, ForwardedPort port)
    {
        try
        {
            client?.RemoveForwardedPort(port);
        }
        catch
        {
            // 连接可能已断开。
        }

        try
        {
            if (port.IsStarted)
            {
                port.Stop();
            }
        }
        catch
        {
            // 忽略停止异常。
        }

        try
        {
            port.Dispose();
        }
        catch
        {
            // 忽略释放异常。
        }
    }

    private static string DescribeForwardError(Exception ex)
    {
        var message = ex.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            return "端口转发启动失败。";
        }

        if (message.Contains("forward", StringComparison.OrdinalIgnoreCase)
            && message.Contains("disabled", StringComparison.OrdinalIgnoreCase))
        {
            return "服务器禁用了端口转发（AllowTcpForwarding）。";
        }

        return "端口转发启动失败：" + message;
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
