using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using KiteShell.Models;
using Renci.SshNet;

namespace KiteShell.Services;

/// <summary>跳板链中的一跳：使用已保存会话的连接参数与已解析的凭据。</summary>
public sealed record JumpHop(SessionNode Profile, SessionSecrets Secrets);

/// <summary>
/// 基于跳板机的本地隧道。为每一跳建立 SSH 连接，并在上一跳上打开本地端口转发到下一跳，
/// 最终在客户端本机暴露一个指向目标主机 SSH 端口的本地端口。
/// 目标连接（终端 / SFTP）只需连接 <see cref="Host"/>:<see cref="Port"/>，
/// 主机指纹校验仍使用目标会话自己的 Host/Port。
/// </summary>
public sealed class SshTunnel : IDisposable
{
    public const string LoopbackHost = "127.0.0.1";

    private readonly List<ForwardedPort> _ports = new();
    private readonly List<SshClient> _clients = new();
    private bool _disposed;

    private SshTunnel(string host, int port, string description)
    {
        Host = host;
        Port = port;
        Description = description;
    }

    /// <summary>目标连接应使用的主机地址（本机回环）。</summary>
    public string Host { get; private set; }

    /// <summary>目标连接应使用的本地端口。</summary>
    public int Port { get; private set; }

    public string Description { get; private set; }

    /// <summary>
    /// 建立经过所有跳板机的隧道。<paramref name="hops"/> 按“离客户端由近到远”排序，至少包含一跳。
    /// 失败时已建立的连接会被清理并抛出异常。
    /// </summary>
    public static SshTunnel Create(
        SessionNode target,
        IReadOnlyList<JumpHop> hops,
        Func<SessionNode, SessionSecrets, SshInteraction> interactionFactory)
    {
        if (hops.Count == 0)
        {
            throw new ArgumentException("至少需要一跳跳板机。", nameof(hops));
        }

        // 复用同一个实例持有连接与转发，确保 Dispose 能真正释放所有资源。
        var tunnel = new SshTunnel(LoopbackHost, 0, string.Empty);
        try
        {
            var previousPort = 0;
            for (var i = 0; i < hops.Count; i++)
            {
                var hop = hops[i];
                var settings = ConnectionSettings.FromProfile(hop.Profile);
                if (i > 0)
                {
                    settings = settings.WithEndpoint(LoopbackHost, previousPort);
                }

                var interaction = interactionFactory(hop.Profile, hop.Secrets);
                var connectionInfo = SshConnectionFactory.Build(settings, interaction);
                var client = new SshClient(connectionInfo);
                SshConnectionFactory.AttachHostKeyVerification(client, interaction);
                client.KeepAliveInterval = TimeSpan.FromSeconds(20);
                client.Connect();
                tunnel._clients.Add(client);

                var nextHost = i + 1 < hops.Count ? hops[i + 1].Profile.Host : target.Host;
                var nextPort = i + 1 < hops.Count ? hops[i + 1].Profile.Port : target.Port;
                var localPort = AllocateLoopbackPort();

                var forward = new ForwardedPortLocal(
                    LoopbackHost,
                    (uint)localPort,
                    nextHost.Trim(),
                    (uint)nextPort);
                client.AddForwardedPort(forward);
                forward.Start();
                tunnel._ports.Add(forward);
                previousPort = localPort;
            }

            tunnel.Port = previousPort;
            tunnel.Description = BuildDescription(hops);
            return tunnel;
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
    }

    /// <summary>经跳板机链转发时，目标主机在套接字层面的实际地址；无跳板机时返回原始设置。</summary>
    public ConnectionSettings Apply(ConnectionSettings settings) => settings.WithEndpoint(Host, Port);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        for (var i = _ports.Count - 1; i >= 0; i--)
        {
            try
            {
                if (_ports[i].IsStarted)
                {
                    _ports[i].Stop();
                }

                _ports[i].Dispose();
            }
            catch
            {
                // 忽略停止转发时的异常。
            }
        }

        _ports.Clear();

        for (var i = _clients.Count - 1; i >= 0; i--)
        {
            try
            {
                if (_clients[i].IsConnected)
                {
                    _clients[i].Disconnect();
                }

                _clients[i].Dispose();
            }
            catch
            {
                // 忽略断开时的异常。
            }
        }

        _clients.Clear();
    }

    internal static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string BuildDescription(IReadOnlyList<JumpHop> hops)
    {
        var names = new List<string>(hops.Count);
        foreach (var hop in hops)
        {
            var profile = hop.Profile;
            names.Add(string.IsNullOrWhiteSpace(profile.Name)
                ? $"{profile.Username}@{profile.Host}"
                : profile.Name);
        }

        return string.Join(" → ", names);
    }
}
