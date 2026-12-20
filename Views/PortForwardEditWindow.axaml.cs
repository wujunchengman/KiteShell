using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KiteShell.Models;

namespace KiteShell.Views;

public partial class PortForwardEditWindow : Window
{
    private string _ruleId = Guid.NewGuid().ToString("N");
    private bool _loading;

    public PortForwardEditWindow()
    {
        InitializeComponent();
        Opened += (_, _) => BindPortBox.Focus();
    }

    public PortForwardRule? Result { get; private set; }

    public void Load(PortForwardRule? rule, bool isNew)
    {
        _loading = true;
        try
        {
            HeaderText.Text = isNew ? "添加端口转发" : "编辑端口转发";
            Title = HeaderText.Text;
            if (rule is not null)
            {
                _ruleId = rule.Id;
                TypeCombo.SelectedIndex = (int)rule.Type;
                BindHostBox.Text = rule.BindHost;
                BindPortBox.Text = rule.BindPort > 0 ? rule.BindPort.ToString() : string.Empty;
                TargetHostBox.Text = rule.TargetHost;
                TargetPortBox.Text = rule.TargetPort > 0 ? rule.TargetPort.ToString() : string.Empty;
                AutoStartCheck.IsChecked = rule.AutoStart;
            }
            else
            {
                TypeCombo.SelectedIndex = 0;
                BindHostBox.Text = "127.0.0.1";
                TargetHostBox.Text = "127.0.0.1";
                AutoStartCheck.IsChecked = true;
            }
        }
        finally
        {
            _loading = false;
        }

        UpdateTypeUi();
    }

    private void OnTypeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            UpdateTypeUi();
        }
    }

    private PortForwardType CurrentType => TypeCombo.SelectedIndex switch
    {
        1 => PortForwardType.Remote,
        2 => PortForwardType.Dynamic,
        _ => PortForwardType.Local,
    };

    private void UpdateTypeUi()
    {
        var type = CurrentType;
        var isDynamic = type == PortForwardType.Dynamic;
        TargetGrid.IsVisible = !isDynamic;

        switch (type)
        {
            case PortForwardType.Local:
                BindHostLabel.Text = "本机监听地址";
                BindPortLabel.Text = "本机监听端口";
                TargetHostLabel.Text = "目标主机（由服务器访问）";
                TargetPortLabel.Text = "目标端口";
                HintText.Text = "例如：本机 127.0.0.1:13306 → 10.0.0.5:3306，随后用本机客户端连接 127.0.0.1:13306。";
                BindHostBox.PlaceholderText = "127.0.0.1";
                break;
            case PortForwardType.Remote:
                BindHostLabel.Text = "服务器监听地址";
                BindPortLabel.Text = "服务器监听端口";
                TargetHostLabel.Text = "目标主机（由本机访问）";
                TargetPortLabel.Text = "目标端口";
                HintText.Text = "例如：服务器 127.0.0.1:8080 → 本机 127.0.0.1:3000；需要服务器 sshd 允许 GatewayPorts / AllowTcpForwarding。";
                BindHostBox.PlaceholderText = "127.0.0.1";
                break;
            default:
                BindHostLabel.Text = "本机监听地址";
                BindPortLabel.Text = "本机监听端口";
                HintText.Text = "在本机监听一个 SOCKS5 代理端口，例如 127.0.0.1:1080，经服务器访问任意目标。";
                BindHostBox.PlaceholderText = "127.0.0.1";
                break;
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        ErrorText.IsVisible = false;
        var type = CurrentType;

        if (string.IsNullOrWhiteSpace(BindHostBox.Text))
        {
            ShowError("请填写监听地址。");
            return;
        }

        if (!int.TryParse(BindPortBox.Text?.Trim(), out var bindPort) || bindPort is < 1 or > 65535)
        {
            ShowError("监听端口必须是 1 到 65535 之间的数字。");
            return;
        }

        var targetHost = TargetHostBox.Text?.Trim() ?? string.Empty;
        var targetPort = 0;
        if (type != PortForwardType.Dynamic)
        {
            if (string.IsNullOrWhiteSpace(targetHost))
            {
                ShowError("请填写目标主机。");
                return;
            }

            if (!int.TryParse(TargetPortBox.Text?.Trim(), out targetPort) || targetPort is < 1 or > 65535)
            {
                ShowError("目标端口必须是 1 到 65535 之间的数字。");
                return;
            }
        }

        var rule = new PortForwardRule
        {
            Id = _ruleId,
            Type = type,
            BindHost = BindHostBox.Text!.Trim(),
            BindPort = bindPort,
            TargetHost = type == PortForwardType.Dynamic ? string.Empty : targetHost,
            TargetPort = type == PortForwardType.Dynamic ? 0 : targetPort,
            AutoStart = AutoStartCheck.IsChecked == true,
        };

        var error = rule.Validate();
        if (error is not null)
        {
            ShowError(error);
            return;
        }

        Result = rule;
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }
}
