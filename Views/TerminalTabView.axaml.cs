using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KiteShell.Models;
using KiteShell.Services;
using Renci.SshNet.Common;
using SvcSystems.UI.Terminal;
using XTerm.Events;

namespace KiteShell.Views;

public enum TerminalConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Failed,
}

public partial class TerminalTabView : UserControl
{
    private readonly SolidColorBrush _mutedBrush = NewBrush("#8B94A7");
    private readonly SolidColorBrush _warningBrush = NewBrush("#D29922");
    private readonly SolidColorBrush _successBrush = NewBrush("#3FB950");
    private readonly SolidColorBrush _dangerBrush = NewBrush("#F85149");
    private readonly object _rxGate = new();
    private readonly List<byte> _rxPending = new();
    private readonly SemaphoreSlim _sftpLoadLock = new(1, 1);

    private SessionNode _profile = new();
    private SessionSecrets _secrets = new();
    private MainWindow _owner = null!;
    private KnownHostsStore _knownHosts = null!;
    private SshSession? _session;
    private SftpService? _sftp;
    private CancellationTokenSource? _connectCts;
    private TerminalControlModel? _terminalModel;
    private InjectedEchoFilter? _echoFilter;
    private bool _shellIntegrationEnabled;
    private bool _sftpVisible;
    private bool _sftpBusy;
    private bool _sftpEnsuring;
    private bool _sftpListed;
    private bool _pendingFollow;
    private bool _followEnabled = true;
    private bool _closing;
    private bool _connecting;
    private string _sftpPath = "/";
    private string _terminalSize = "80 × 24";
    private string? _terminalCwd;
    private int _followVersion;
    private int _rxScheduled;
    private int _terminalColumns;
    private int _terminalRows;

    public TerminalTabView()
    {
        InitializeComponent();
        ResetTerminalModel();
        Terminal.AddHandler(InputElement.KeyDownEvent, OnTerminalPreviewKeyDown, RoutingStrategies.Tunnel);

        DragDrop.SetAllowDrop(SftpPanel, true);
        DragDrop.SetAllowDrop(SftpList, true);
        DragDrop.AddDragEnterHandler(SftpPanel, OnSftpDragEnter);
        DragDrop.AddDragOverHandler(SftpPanel, OnSftpDragOver);
        DragDrop.AddDragLeaveHandler(SftpPanel, OnSftpDragLeave);
        DragDrop.AddDropHandler(SftpPanel, OnSftpDrop);
    }

    public SessionNode Profile => _profile;

    public TerminalConnectionState State { get; private set; } = TerminalConnectionState.Disconnected;

    public string StateMessage { get; private set; } = "未连接";

    public string Target => _profile.Target;

    public string TerminalSizeText => _terminalSize;

    public IBrush StateBrush => State switch
    {
        TerminalConnectionState.Connected => _successBrush,
        TerminalConnectionState.Connecting => _warningBrush,
        TerminalConnectionState.Failed => _dangerBrush,
        _ => _mutedBrush,
    };

    public event EventHandler? StatusChanged;

    public event Action<TerminalTabView, string?>? TitleChanged;

    public void Configure(
        SessionNode profile,
        SessionSecrets secrets,
        MainWindow owner,
        KnownHostsStore knownHosts)
    {
        _profile = profile;
        _secrets = secrets;
        _owner = owner;
        _knownHosts = knownHosts;
        _sftpPath = "/";
        UpdateState(TerminalConnectionState.Disconnected, "未连接");
        SetSftpVisible(false);
    }

    private IStorageProvider StorageProvider =>
        TopLevel.GetTopLevel(this)?.StorageProvider
        ?? throw new InvalidOperationException("窗口尚未初始化。");

    public async Task ConnectAsync()
    {
        if (_connecting)
        {
            return;
        }

        _connecting = true;
        _closing = false;
        DisconnectSession(updateState: false);
        ResetTerminalModel();
        ResetSftpConnection();
        _terminalCwd = null;
        _shellIntegrationEnabled = false;
        _terminalColumns = 0;
        _terminalRows = 0;
        Interlocked.Increment(ref _followVersion);
        _pendingFollow = false;
        DisconnectedBanner.IsVisible = false;
        SetConnectingOverlay(true);
        UpdateState(TerminalConnectionState.Connecting, "连接中...");

        var cts = new CancellationTokenSource();
        _connectCts = cts;
        var session = new SshSession();
        session.BytesReceived += HandleSessionBytes;
        session.Closed += HandleSessionClosed;
        _session = session;

        try
        {
            var interaction = CreateInteraction();
            var settings = ConnectionSettings.FromProfile(_profile);
            var columns = (uint)Math.Max(2, _terminalModel?.Terminal.Cols ?? 80);
            var rows = (uint)Math.Max(2, _terminalModel?.Terminal.Rows ?? 24);
            await session.ConnectAsync(settings, interaction, columns, rows);

            if (cts.IsCancellationRequested || !ReferenceEquals(_session, session))
            {
                session.Dispose();
                return;
            }

            _secrets = interaction.Secrets;

            // 连接期间窗口可能已重排，若行列数变化则补发，避免 pty 与实际网格不一致导致换行错位。
            var latestColumns = (uint)Math.Max(2, _terminalModel?.Terminal.Cols ?? 80);
            var latestRows = (uint)Math.Max(2, _terminalModel?.Terminal.Rows ?? 24);
            if (latestColumns != columns || latestRows != rows)
            {
                session.Resize(latestColumns, latestRows);
            }

            // 在显示“已连接”之前完成 shell 集成注入，此时覆盖层仍在、用户无法输入，避免注入命令与用户输入串行。
            await TryEnableShellIntegrationAsync(session, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_session, session))
            {
                return;
            }

            UpdateState(TerminalConnectionState.Connected, "已连接");
            Terminal.Focus();
            _owner.NotifySessionConnected(_profile);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session))
            {
                _session = null;
            }

            session.BytesReceived -= HandleSessionBytes;
            session.Closed -= HandleSessionClosed;
            session.Dispose();

            if (cts.IsCancellationRequested)
            {
                return;
            }

            var message = DescribeError(ex);
            AppendLocalLine($"\u001B[31m连接失败：{message}\u001B[0m");
            UpdateState(TerminalConnectionState.Failed, "连接失败");
        }
        finally
        {
            if (ReferenceEquals(_connectCts, cts))
            {
                _connectCts = null;
                _connecting = false;
                SetConnectingOverlay(false);
                ReconnectButton.IsEnabled = State != TerminalConnectionState.Connecting;
            }

            cts.Dispose();
        }
    }

    public void CloseGracefully()
    {
        _closing = true;
        try
        {
            _connectCts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        DisconnectSession(updateState: false);
        ResetSftpConnection();
    }

    private void ResetSftpConnection()
    {
        _sftp?.Dispose();
        _sftp = null;
        _sftpListed = false;
    }

    public void SendSnippet(Snippet snippet)
    {
        if (_session is not { IsConnected: true })
        {
            return;
        }

        _session.Send(snippet.AppendEnter ? snippet.Command + "\r" : snippet.Command);
        Terminal.Focus();
    }

    public void FocusTerminal() => Terminal.Focus();

    private void ResetTerminalModel()
    {
        var old = _terminalModel;
        if (old is not null)
        {
            old.UserInput -= OnTerminalUserInput;
            old.SizeChanged -= OnTerminalSizeChanged;
            old.Terminal.TitleChanged -= OnTerminalTitleChanged;
            old.Terminal.Engine.DirectoryChanged -= OnTerminalDirectoryChanged;
        }

        var model = new TerminalControlModel(new TerminalOptions
        {
            Cols = 80,
            Rows = 24,
            Scrollback = 5000,
            ReflowOnResize = true,
            TermName = "xterm-256color",
        });
        model.UserInput += OnTerminalUserInput;
        model.SizeChanged += OnTerminalSizeChanged;
        model.Terminal.TitleChanged += OnTerminalTitleChanged;
        model.Terminal.Engine.DirectoryChanged += OnTerminalDirectoryChanged;
        _terminalModel = model;
        Terminal.Model = model;
        old?.Dispose();

        lock (_rxGate)
        {
            _rxPending.Clear();
        }

        _echoFilter = null;
    }

    private void AppendLocalLine(string text)
    {
        _terminalModel?.Feed(text + "\r\n");
    }

    private void OnTerminalUserInput(object? sender, TerminalUserInputEventArgs e)
    {
        if (!ReferenceEquals(sender, _terminalModel) || e.Data.IsEmpty)
        {
            return;
        }

        _session?.Send(e.Data.Span);
    }

    /// <summary>
    /// 终端控件本身不带应用级快捷键（复制粘贴、缩放字号、翻页），
    /// 在隧道阶段拦截，避免被当成普通按键发给远端。
    /// </summary>
    private void OnTerminalPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (control && !shift && e.Key == Key.Insert)
        {
            _ = Terminal.CopySelectionAsync();
            e.Handled = true;
            return;
        }

        if (control && shift)
        {
            switch (e.Key)
            {
                case Key.C:
                case Key.Insert:
                    _ = Terminal.CopySelectionAsync();
                    e.Handled = true;
                    return;
                case Key.V:
                    _ = Terminal.PasteFromClipboardAsync();
                    e.Handled = true;
                    return;
                case Key.OemPlus:
                case Key.Add:
                    AdjustTerminalFontSize(1);
                    e.Handled = true;
                    return;
                case Key.OemMinus:
                case Key.Subtract:
                    AdjustTerminalFontSize(-1);
                    e.Handled = true;
                    return;
                case Key.D0:
                case Key.NumPad0:
                    Terminal.FontSize = 14;
                    e.Handled = true;
                    return;
                case Key.Home:
                    _terminalModel?.ScrollToYDisp(0);
                    e.Handled = true;
                    return;
                case Key.End:
                    if (_terminalModel is { } model)
                    {
                        model.ScrollToYDisp(model.MaxScrollback);
                    }

                    e.Handled = true;
                    return;
            }
        }
        else if (!control && shift)
        {
            switch (e.Key)
            {
                case Key.Insert:
                    _ = Terminal.PasteFromClipboardAsync();
                    e.Handled = true;
                    return;
                case Key.PageUp:
                    _terminalModel?.PageUp();
                    e.Handled = true;
                    return;
                case Key.PageDown:
                    _terminalModel?.PageDown();
                    e.Handled = true;
                    return;
            }
        }
    }

    private void AdjustTerminalFontSize(double delta)
    {
        Terminal.FontSize = Math.Clamp(Terminal.FontSize + delta, 8, 40);
    }

    private void OnTerminalSizeChanged(object? sender, TerminalSizeChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _terminalModel))
        {
            return;
        }

        var columns = Math.Max(2, e.Cols);
        var rows = Math.Max(2, e.Rows);
        _terminalSize = $"{columns} × {rows}";
        SizeText.Text = _terminalSize;

        if (columns != _terminalColumns || rows != _terminalRows)
        {
            _terminalColumns = columns;
            _terminalRows = rows;
            _session?.Resize((uint)columns, (uint)rows);
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTerminalTitleChanged(object? sender, TitleChangedEventArgs e)
    {
        if (sender is not null && _terminalModel is not null && !ReferenceEquals(sender, _terminalModel.Terminal))
        {
            return;
        }

        TitleChanged?.Invoke(this, e.Title);
    }

    private void OnTerminalDirectoryChanged(object? sender, TerminalEvents.DirectoryChangeEventArgs e)
    {
        if (sender is XTerm.Terminal terminal && !ReferenceEquals(terminal, _terminalModel?.Terminal.Engine))
        {
            return;
        }

        HandleRemoteDirectoryChanged(e.Directory);
    }

    private async Task TryEnableShellIntegrationAsync(SshSession session, CancellationToken token)
    {
        string? shellPath;
        try
        {
            shellPath = await session.GetLoginShellAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        catch
        {
            // 查询 shell 失败不阻止连接，只是不启用目录跟随。
            return;
        }

        if (token.IsCancellationRequested || !ReferenceEquals(session, _session) || !session.IsConnected)
        {
            return;
        }

        var hook = ShellIntegration.BuildHook(shellPath);
        if (hook is null)
        {
            return;
        }

        // 注入命令会先被 PTY 回显；过滤器在输出进终端前把回显剥掉。
        _echoFilter = new InjectedEchoFilter(hook);
        _shellIntegrationEnabled = true;
        session.Send(hook + "\r");
    }

    /// <summary>
    /// SSH 读取线程回调：只做入队与合并调度，真正的终端解析全部在 UI 线程执行。
    /// </summary>
    private void HandleSessionBytes(byte[] data)
    {
        if (data.Length == 0)
        {
            return;
        }

        lock (_rxGate)
        {
            _rxPending.AddRange(data);
        }

        if (Interlocked.Exchange(ref _rxScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(DrainSessionBytes);
        }
    }

    private void DrainSessionBytes()
    {
        Interlocked.Exchange(ref _rxScheduled, 0);
        byte[] batch;
        lock (_rxGate)
        {
            if (_rxPending.Count == 0)
            {
                return;
            }

            batch = _rxPending.ToArray();
            _rxPending.Clear();
        }

        var model = _terminalModel;
        if (_closing || model is null)
        {
            return;
        }

        if (_echoFilter is { } filter)
        {
            var filtered = filter.Process(batch);
            if (filtered.Length > 0)
            {
                model.Feed(filtered, filtered.Length);
            }
        }
        else
        {
            model.Feed(batch, batch.Length);
        }
    }

    private void HandleSessionClosed(object? sender, string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || !ReferenceEquals(sender, _session))
            {
                return;
            }

            DisconnectSession(updateState: false);
            AppendLocalLine($"\r\n\u001B[38;5;244m{reason}\u001B[0m");
            UpdateState(TerminalConnectionState.Disconnected, "连接已断开");
            DisconnectedText.Text = reason;
            DisconnectedBanner.IsVisible = true;
        });
    }

    private void DisconnectSession(bool updateState)
    {
        var session = _session;
        _session = null;
        if (session is not null)
        {
            session.BytesReceived -= HandleSessionBytes;
            session.Closed -= HandleSessionClosed;
            session.Dispose();
        }

        Interlocked.Increment(ref _followVersion);
        _pendingFollow = false;
        _echoFilter = null;
        lock (_rxGate)
        {
            _rxPending.Clear();
        }

        if (updateState)
        {
            UpdateState(TerminalConnectionState.Disconnected, "已断开");
        }
    }

    private SshInteraction CreateInteraction()
    {
        return new SshInteraction
        {
            Profile = _profile,
            Secrets = _secrets,
            KnownHosts = _knownHosts,
            VerifyHostKey = info => RunOnUi(() => _owner.ShowHostKeyDialogAsync(info)),
            Prompt = info => RunOnUi(() => _owner.ShowAuthPromptAsync(info)),
        };
    }

    private static T RunOnUi<T>(Func<Task<T>> action)
    {
        var completion = new TaskCompletionSource<T>();
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.SetResult(await action());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });

        return completion.Task.GetAwaiter().GetResult();
    }

    private void UpdateState(TerminalConnectionState state, string message)
    {
        State = state;
        StateMessage = message;
        StateDot.Fill = StateBrush;
        StateText.Text = message;
        StateText.Foreground = StateBrush;
        ReconnectButton.IsEnabled = state != TerminalConnectionState.Connecting;
        SftpButton.IsEnabled = state == TerminalConnectionState.Connected || _sftpVisible;
        StatusChanged?.Invoke(this, EventArgs.Empty);

        if (state == TerminalConnectionState.Connected && _sftpVisible)
        {
            _ = EnsureSftpAsync();
        }
        else if (state != TerminalConnectionState.Connected)
        {
            HideSftpDropOverlay();
        }
    }

    private void SetConnectingOverlay(bool visible)
    {
        ConnectingOverlay.IsVisible = visible;
        ConnectingText.Text = State == TerminalConnectionState.Connecting
            ? "正在建立 SSH 连接..."
            : "正在连接...";
    }

    private void OnCancelConnectClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var cts = _connectCts;
        _connectCts = null;
        _connecting = false;
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        SetConnectingOverlay(false);
        DisconnectSession(updateState: false);
        AppendLocalLine("\u001B[38;5;244m已取消连接。\u001B[0m");
        UpdateState(TerminalConnectionState.Disconnected, "已取消连接");
        ReconnectButton.IsEnabled = true;
    }

    private async void OnReconnectClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await ConnectAsync();
    }

    private void OnClearClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ResetTerminalModel();
        Terminal.Focus();
    }

    private void OnToggleSftpClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        SetSftpVisible(!_sftpVisible);
    }

    private void OnSftpCloseClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        SetSftpVisible(false);
    }

    private void SetSftpVisible(bool visible)
    {
        _sftpVisible = visible;
        SftpPanel.IsVisible = visible;
        SftpSplitter.IsVisible = visible;
        RootGrid.ColumnDefinitions[1].Width = visible ? new GridLength(4) : new GridLength(0);
        RootGrid.ColumnDefinitions[2].Width = visible ? new GridLength(420) : new GridLength(0);
        SftpButton.Content = visible ? "关闭 SFTP" : "SFTP";
        SftpButton.IsEnabled = State == TerminalConnectionState.Connected || visible;

        if (!visible)
        {
            HideSftpDropOverlay();
            return;
        }

        if (string.IsNullOrEmpty(SftpPathBox.Text))
        {
            SftpPathBox.Text = _sftpPath;
            SftpPathHint.Text = _sftpPath;
        }

        _ = EnsureSftpAsync();
    }

    private void OnSftpFollowClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _followEnabled = SftpFollowButton.IsChecked == true;
        if (!_followEnabled)
        {
            _pendingFollow = false;
            Interlocked.Increment(ref _followVersion);
            SftpStatusText.Text = "已关闭目录跟随";
            return;
        }

        if (_terminalCwd is null)
        {
            SftpStatusText.Text = _shellIntegrationEnabled
                ? "已开启目录跟随，等待终端上报目录"
                : "当前远端 shell 不支持自动跟随（支持 bash / zsh / fish）";
            return;
        }

        RequestFollow();
    }

    /// <summary>
    /// 终端通过 OSC 7 上报新的工作目录。XTerm.NET 在 Feed 所在的 UI 线程触发该回调。
    /// </summary>
    private void HandleRemoteDirectoryChanged(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        directory = directory.Trim();
        if (directory[0] != '/')
        {
            return;
        }

        if (directory.Length > 1)
        {
            directory = directory.TrimEnd('/');
        }

        _terminalCwd = directory;
        RequestFollow();
    }

    private void RequestFollow()
    {
        if (!_followEnabled || !_sftpVisible || _closing)
        {
            return;
        }

        if (State != TerminalConnectionState.Connected || string.IsNullOrEmpty(_terminalCwd))
        {
            return;
        }

        var version = Interlocked.Increment(ref _followVersion);
        _ = FollowRemoteDirectoryAsync(version);
    }

    private async Task FollowRemoteDirectoryAsync(int version)
    {
        if (_closing || !_followEnabled || !_sftpVisible)
        {
            return;
        }

        if (State != TerminalConnectionState.Connected || _session is not { IsConnected: true })
        {
            return;
        }

        if (version != Volatile.Read(ref _followVersion))
        {
            return;
        }

        var target = _terminalCwd;
        if (string.IsNullOrEmpty(target))
        {
            return;
        }

        if (_sftp is not { IsConnected: true })
        {
            await EnsureSftpAsync();
            return;
        }

        if (_sftpBusy || _sftpEnsuring)
        {
            // 正在上传/删除或连接 SFTP，等它结束后再跟随到最新的终端目录。
            _pendingFollow = true;
            return;
        }

        await LoadSftpPathAsync(target, followVersion: version);
    }

    private async Task EnsureSftpAsync()
    {
        if (_session is not { IsConnected: true })
        {
            SftpStatusText.Text = "请先连接 SSH 会话";
            return;
        }

        if (_sftpEnsuring)
        {
            return;
        }

        if (_sftp is not { IsConnected: true })
        {
            _sftpEnsuring = true;
            SftpStatusText.Text = "正在连接 SFTP...";
            SetSftpBusy(true);
            var connected = false;
            try
            {
                _sftp ??= new SftpService();
                var interaction = CreateInteraction();
                await _sftp.ConnectAsync(ConnectionSettings.FromProfile(_profile), interaction);
                _secrets = interaction.Secrets;
                _sftpPath = _sftp.HomePath;
                _sftpListed = false;
                connected = true;
            }
            catch (Exception ex)
            {
                SftpStatusText.Text = "SFTP 连接失败：" + DescribeError(ex);
            }
            finally
            {
                _sftpEnsuring = false;
                _pendingFollow = false;
                SetSftpBusy(false);
            }

            if (!connected)
            {
                return;
            }
        }

        var followTarget = _followEnabled && !string.IsNullOrEmpty(_terminalCwd) ? _terminalCwd : null;
        if (followTarget is not null)
        {
            var version = Interlocked.Increment(ref _followVersion);
            var loaded = await LoadSftpPathAsync(followTarget, followVersion: version);
            if (!loaded
                && version == Volatile.Read(ref _followVersion)
                && !string.Equals(followTarget, _sftpPath, StringComparison.Ordinal))
            {
                // 终端目录不可列出（无权限/已删除/是软链等）时退回当前目录，保持面板可用。
                await LoadSftpPathAsync(_sftpPath);
            }
        }
        else
        {
            await LoadSftpPathAsync(_sftpPath);
        }
    }

    /// <summary>
    /// 读取并展示远端目录。<paramref name="followVersion"/> 非 0 表示“跟随终端目录”请求：
    /// 过期版本会被丢弃，避免慢请求把面板拉回旧目录；目录未变化时不重复拉取。
    /// </summary>
    private async Task<bool> LoadSftpPathAsync(string input, bool manageBusy = true, int followVersion = 0)
    {
        var sftp = _sftp;
        if (sftp is not { IsConnected: true })
        {
            return false;
        }

        var normalized = sftp.NormalizePath(_sftpPath, input);
        if (followVersion != 0 && _sftpListed && string.Equals(normalized, _sftpPath, StringComparison.Ordinal))
        {
            return true;
        }

        if (manageBusy)
        {
            SetSftpBusy(true);
        }

        try
        {
            await _sftpLoadLock.WaitAsync();
            try
            {
                if (followVersion != 0 && followVersion != Volatile.Read(ref _followVersion))
                {
                    return false;
                }

                if (!sftp.IsConnected)
                {
                    return false;
                }

                var entries = await sftp.ListAsync(normalized);
                if (followVersion != 0 && followVersion != Volatile.Read(ref _followVersion))
                {
                    return false;
                }

                _sftpPath = normalized;
                _sftpListed = true;
                SftpPathBox.Text = normalized;
                SftpPathHint.Text = normalized;
                SftpList.ItemsSource = entries;
                SftpStatusText.Text = $"可拖拽上传 · {entries.Count} 项";
                return true;
            }
            catch (Exception ex)
            {
                if (followVersion == 0 || followVersion == Volatile.Read(ref _followVersion))
                {
                    SftpStatusText.Text = (followVersion != 0 ? "无法跟随终端目录：" : "读取目录失败：") + DescribeError(ex);
                }

                return false;
            }
            finally
            {
                _sftpLoadLock.Release();
            }
        }
        finally
        {
            if (manageBusy)
            {
                SetSftpBusy(false);
            }
        }
    }

    private void SetSftpBusy(bool busy)
    {
        var wasBusy = _sftpBusy;
        _sftpBusy = busy;
        SftpProgress.IsVisible = busy;
        SftpProgress.IsIndeterminate = busy;

        if (wasBusy && !busy && _pendingFollow)
        {
            _pendingFollow = false;
            RequestFollow();
        }
    }

    private void OnSftpDragEnter(object? sender, DragEventArgs e) => UpdateSftpDragState(e);

    private void OnSftpDragOver(object? sender, DragEventArgs e) => UpdateSftpDragState(e);

    private void OnSftpDragLeave(object? sender, DragEventArgs e) => HideSftpDropOverlay();

    private async void OnSftpDrop(object? sender, DragEventArgs e)
    {
        HideSftpDropOverlay();
        e.Handled = true;

        if (!_sftpVisible || _sftpBusy || _sftp is not { IsConnected: true })
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var items = await ResolveDraggedItemsAsync(e.DataTransfer);
        if (items.Count == 0)
        {
            SftpStatusText.Text = "未识别到可上传的本地文件";
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        await UploadStorageItemsAsync(items);
    }

    private async Task<List<IStorageItem>> ResolveDraggedItemsAsync(IDataTransfer data)
    {
        var result = new List<IStorageItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var files = data.TryGetFiles();
            if (files is not null)
            {
                foreach (var file in files)
                {
                    if (seen.Add(file.Path.AbsoluteUri))
                    {
                        result.Add(file);
                    }
                }
            }
        }
        catch
        {
            // 某些平台不支持文件格式，继续尝试 URI 文本。
        }

        if (result.Count > 0)
        {
            return result;
        }

        string? text = null;
        try
        {
            text = data.TryGetText();
        }
        catch
        {
            // 忽略。
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0
                || line[0] == '#'
                || !Uri.TryCreate(line, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeFile)
            {
                continue;
            }

            if (!seen.Add(uri.AbsoluteUri))
            {
                continue;
            }

            try
            {
                var localPath = uri.LocalPath;
                IStorageItem? item = Directory.Exists(localPath)
                    ? await StorageProvider.TryGetFolderFromPathAsync(uri)
                    : await StorageProvider.TryGetFileFromPathAsync(uri);
                if (item is not null)
                {
                    result.Add(item);
                }
            }
            catch
            {
                // 跳过无法访问的路径。
            }
        }

        return result;
    }

    private void UpdateSftpDragState(DragEventArgs e)
    {
        var accepted = _sftpVisible
                       && !_sftpBusy
                       && _sftp is { IsConnected: true }
                       && HasLocalFiles(e.DataTransfer);

        e.DragEffects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        if (accepted)
        {
            e.Handled = true;
            ShowSftpDropOverlay();
        }
        else
        {
            HideSftpDropOverlay();
        }
    }

    private static bool HasLocalFiles(IDataTransfer data)
    {
        try
        {
            var files = data.TryGetFiles();
            if (files is { Length: > 0 })
            {
                return true;
            }

            var text = data.TryGetText();
            return text is not null
                   && text.Contains("file://", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void ShowSftpDropOverlay()
    {
        SftpDropText.Text = "目标目录：" + _sftpPath;
        SftpDropOverlay.IsVisible = true;
    }

    private void HideSftpDropOverlay()
    {
        SftpDropOverlay.IsVisible = false;
    }

    private List<RemoteEntry> GetSelectedEntries()
    {
        return SftpList.SelectedItems?.OfType<RemoteEntry>().ToList() ?? new List<RemoteEntry>();
    }

    private async void OnSftpRefreshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await LoadSftpPathAsync(_sftpPath);
    }

    private async void OnSftpUpClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await LoadSftpPathAsync("..");
    }

    private async void OnSftpGoClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await LoadSftpPathAsync(SftpPathBox.Text ?? _sftpPath);
    }

    private async void OnSftpPathKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await LoadSftpPathAsync(SftpPathBox.Text ?? _sftpPath);
    }

    private async void OnSftpListDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        var entry = GetSelectedEntries().FirstOrDefault();
        if (entry is null)
        {
            return;
        }

        if (entry.IsDirectory)
        {
            await LoadSftpPathAsync(entry.FullPath);
        }
        else
        {
            await DownloadSingleAsync(entry);
        }
    }

    private async void OnSftpUploadClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_sftp is not { IsConnected: true } || _sftpBusy)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "上传文件到 " + _sftpPath,
            AllowMultiple = true,
        });

        if (files.Count == 0)
        {
            return;
        }

        await UploadStorageItemsAsync(files);
    }

    private async Task UploadStorageItemsAsync(IReadOnlyList<IStorageItem> items)
    {
        if (_sftp is not { IsConnected: true })
        {
            return;
        }

        var targetDirectory = _sftpPath;
        SetSftpBusy(true);
        var uploaded = 0;
        var failed = 0;
        try
        {
            SftpStatusText.Text = $"正在上传 {items.Count} 项到 {targetDirectory} ...";
            foreach (var item in items)
            {
                try
                {
                    uploaded += await UploadStorageItemAsync(item, targetDirectory, 0);
                }
                catch (Exception ex)
                {
                    failed++;
                    SftpStatusText.Text = $"上传 {item.Name} 失败：{DescribeError(ex)}";
                }
            }

            await LoadSftpPathAsync(_sftpPath, manageBusy: false);
            SftpStatusText.Text = failed == 0
                ? $"已上传 {uploaded} 个文件"
                : $"已上传 {uploaded} 个文件，{failed} 项失败";
        }
        finally
        {
            SetSftpBusy(false);
        }
    }

    private async Task<int> UploadStorageItemAsync(IStorageItem item, string remoteDirectory, int depth)
    {
        if (_sftp is null || depth > 32)
        {
            return 0;
        }

        if (item is IStorageFolder folder)
        {
            var folderName = SanitizeRemoteName(folder.Name, "新目录");
            var remoteFolder = SftpService.JoinRemotePath(remoteDirectory, folderName);
            if (!await _sftp.ExistsAsync(remoteFolder))
            {
                await _sftp.CreateDirectoryAsync(remoteFolder);
            }

            SftpStatusText.Text = "正在上传目录 " + folderName + " ...";
            var count = 0;
            await foreach (var child in folder.GetItemsAsync())
            {
                count += await UploadStorageItemAsync(child, remoteFolder, depth + 1);
            }

            return count;
        }

        if (item is IStorageFile file)
        {
            var fileName = SanitizeRemoteName(file.Name, "upload.bin");
            SftpStatusText.Text = "正在上传 " + fileName + " ...";
            await using var stream = await file.OpenReadAsync();
            await _sftp.UploadAsync(stream, SftpService.JoinRemotePath(remoteDirectory, fileName));
            return 1;
        }

        return 0;
    }

    private static string SanitizeRemoteName(string? name, string fallback)
    {
        var value = (name ?? string.Empty).Trim().Replace('/', '_').Replace('\\', '_');
        return value.Length == 0 || value is "." or ".." ? fallback : value;
    }

    private async void OnSftpDownloadClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_sftp is not { IsConnected: true })
        {
            return;
        }

        var selected = GetSelectedEntries();
        if (selected.Count == 0)
        {
            SftpStatusText.Text = "请选择要下载的文件";
            return;
        }

        if (selected.Count == 1 && !selected[0].IsDirectory)
        {
            await DownloadSingleAsync(selected[0]);
            return;
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择下载目录",
            AllowMultiple = false,
        });

        var localFolder = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(localFolder))
        {
            SftpStatusText.Text = "无法访问所选本地目录";
            return;
        }

        SetSftpBusy(true);
        var count = 0;
        try
        {
            foreach (var entry in selected)
            {
                count += await DownloadRecursiveAsync(entry, localFolder);
            }

            SftpStatusText.Text = $"已下载 {count} 个文件到 {localFolder}";
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "下载失败：" + DescribeError(ex);
        }
        finally
        {
            SetSftpBusy(false);
        }
    }

    private async Task DownloadSingleAsync(RemoteEntry entry)
    {
        if (_sftp is not { IsConnected: true })
        {
            return;
        }

        var target = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存 " + entry.Name,
            SuggestedFileName = entry.Name,
        });

        if (target is null)
        {
            return;
        }

        SetSftpBusy(true);
        try
        {
            await using var stream = await target.OpenWriteAsync();
            await _sftp.DownloadAsync(entry.FullPath, stream);
            SftpStatusText.Text = $"已下载 {entry.Name}";
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "下载失败：" + DescribeError(ex);
        }
        finally
        {
            SetSftpBusy(false);
        }
    }

    private async Task<int> DownloadRecursiveAsync(RemoteEntry entry, string localDirectory)
    {
        if (_sftp is null)
        {
            return 0;
        }

        var localPath = Path.Combine(localDirectory, entry.Name);
        if (entry.IsDirectory && !entry.IsSymbolicLink)
        {
            Directory.CreateDirectory(localPath);
            var count = 0;
            foreach (var child in await _sftp.ListAsync(entry.FullPath))
            {
                count += await DownloadRecursiveAsync(child, localPath);
            }

            return count;
        }

        await using var stream = File.Create(localPath);
        await _sftp.DownloadAsync(entry.FullPath, stream);
        return 1;
    }

    private async void OnSftpNewFolderClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_sftp is not { IsConnected: true })
        {
            return;
        }

        var name = await _owner.PromptTextAsync("新建目录", "请输入目录名称", "新建目录");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        SetSftpBusy(true);
        try
        {
            await _sftp.CreateDirectoryAsync(SftpService.JoinRemotePath(_sftpPath, name.Trim()));
            await LoadSftpPathAsync(_sftpPath);
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "创建目录失败：" + DescribeError(ex);
        }
        finally
        {
            SetSftpBusy(false);
        }
    }

    private async void OnSftpRenameClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_sftp is not { IsConnected: true })
        {
            return;
        }

        var entry = GetSelectedEntries().FirstOrDefault();
        if (entry is null)
        {
            SftpStatusText.Text = "请选择要重命名的项目";
            return;
        }

        var name = await _owner.PromptTextAsync("重命名", $"为 “{entry.Name}” 输入新名称", entry.Name);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == entry.Name)
        {
            return;
        }

        SetSftpBusy(true);
        try
        {
            var parent = GetRemoteParent(entry.FullPath);
            await _sftp.RenameAsync(entry.FullPath, SftpService.JoinRemotePath(parent, name.Trim()));
            await LoadSftpPathAsync(_sftpPath);
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "重命名失败：" + DescribeError(ex);
        }
        finally
        {
            SetSftpBusy(false);
        }
    }

    private async void OnSftpDeleteClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_sftp is not { IsConnected: true })
        {
            return;
        }

        var selected = GetSelectedEntries();
        if (selected.Count == 0)
        {
            SftpStatusText.Text = "请选择要删除的项目";
            return;
        }

        var message = selected.Count == 1
            ? $"确定要删除 “{selected[0].Name}” 吗？"
            : $"确定要删除选中的 {selected.Count} 个项目吗？";
        if (selected.Any(item => item.IsDirectory && !item.IsSymbolicLink))
        {
            message += "\n目录及其内容会被递归删除，此操作不可撤销。";
        }

        if (!await _owner.ConfirmAsync("删除远端文件", message, "删除", danger: true))
        {
            return;
        }

        SetSftpBusy(true);
        try
        {
            foreach (var entry in selected)
            {
                await _sftp.DeleteAsync(entry);
            }

            await LoadSftpPathAsync(_sftpPath);
            SftpStatusText.Text = $"已删除 {selected.Count} 项";
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "删除失败：" + DescribeError(ex);
        }
        finally
        {
            SetSftpBusy(false);
        }
    }

    private static string GetRemoteParent(string path)
    {
        var trimmed = path.TrimEnd('/');
        var index = trimmed.LastIndexOf('/');
        return index <= 0 ? "/" : trimmed[..index];
    }

    private static string DescribeError(Exception ex)
    {
        if (ex is AggregateException aggregate && aggregate.InnerException is not null)
        {
            ex = aggregate.InnerException;
        }

        if (ex is SshAuthenticationException)
        {
            return "身份验证失败：请检查用户名、密码或私钥。";
        }

        if (ex is SocketException socket)
        {
            return socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "连接被拒绝：请确认主机和端口正确，且 SSH 服务已启动。",
                SocketError.HostNotFound or SocketError.NoData => "无法解析主机名。",
                SocketError.TimedOut => "连接超时。",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => "网络不可达。",
                _ => socket.Message,
            };
        }

        var message = ex.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            return ex.GetType().Name;
        }

        if (message.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
        {
            return "连接被拒绝：请确认主机和端口正确，且 SSH 服务已启动。";
        }

        if (message.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase))
        {
            return "无法解析主机名。";
        }

        if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return "连接超时。";
        }

        if (message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return "身份验证被拒绝。";
        }

        return message;
    }

    private static SolidColorBrush NewBrush(string color) =>
        new(Color.Parse(color));
}
