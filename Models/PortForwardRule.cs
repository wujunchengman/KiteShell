using System;
using System.Text.Json.Serialization;

namespace KiteShell.Models;

public enum PortForwardType
{
    /// <summary>本地转发（ssh -L）：本机监听，经服务器转发到目标主机。</summary>
    Local,

    /// <summary>远程转发（ssh -R）：服务器监听，转发回本机可达的目标主机。</summary>
    Remote,

    /// <summary>动态转发（ssh -D）：本机 SOCKS5 代理，经服务器访问任意目标。</summary>
    Dynamic,
}

public sealed class PortForwardRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public PortForwardType Type { get; set; } = PortForwardType.Local;

    public string BindHost { get; set; } = "127.0.0.1";

    public int BindPort { get; set; }

    public string TargetHost { get; set; } = "127.0.0.1";

    public int TargetPort { get; set; }

    public bool AutoStart { get; set; } = true;

    [JsonIgnore]
    public string TypeText => Type switch
    {
        PortForwardType.Local => "本地转发",
        PortForwardType.Remote => "远程转发",
        _ => "动态 SOCKS5",
    };

    [JsonIgnore]
    public string DisplayText => Type switch
    {
        PortForwardType.Local =>
            $"本地   {FormatHost(BindHost)}:{BindPort}  →  {TargetHost}:{TargetPort}",
        PortForwardType.Remote =>
            $"远程   {FormatHost(BindHost)}:{BindPort}  →  {TargetHost}:{TargetPort}",
        _ => $"动态   {FormatHost(BindHost)}:{BindPort}  (SOCKS5)",
    };

    public PortForwardRule Clone() => new()
    {
        Id = Id,
        Type = Type,
        BindHost = BindHost,
        BindPort = BindPort,
        TargetHost = TargetHost,
        TargetPort = TargetPort,
        AutoStart = AutoStart,
    };

    public string? Validate()
    {
        if (BindPort is < 1 or > 65535)
        {
            return "监听端口必须在 1 到 65535 之间。";
        }

        if (string.IsNullOrWhiteSpace(BindHost))
        {
            return "监听地址不能为空。";
        }

        if (Type != PortForwardType.Dynamic)
        {
            if (string.IsNullOrWhiteSpace(TargetHost))
            {
                return "目标主机不能为空。";
            }

            if (TargetPort is < 1 or > 65535)
            {
                return "目标端口必须在 1 到 65535 之间。";
            }
        }

        return null;
    }

    public void Normalize()
    {
        BindHost = string.IsNullOrWhiteSpace(BindHost) ? "127.0.0.1" : BindHost.Trim();
        if (Type == PortForwardType.Dynamic)
        {
            TargetHost = string.Empty;
            TargetPort = 0;
        }
        else
        {
            TargetHost = TargetHost.Trim();
        }
    }

    private static string FormatHost(string host) =>
        string.IsNullOrEmpty(host) || host is "0.0.0.0" or "::" ? "0.0.0.0" : host;
}
