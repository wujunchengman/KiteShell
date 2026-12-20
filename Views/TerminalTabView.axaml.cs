using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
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
    private const int MaxAutoReconnectAttempts = 5;

    private readonly SolidColorBrush _mutedBrush = NewBrush("#8B94A7");
    private readonly SolidColorBrush _warningBrush = NewBrush("#D29922");
    private readonly SolidColorBrush _successBrush = NewBrush("#3FB950");
    private readonly SolidColorBrush _dangerBrush = NewBrush("#F85149");
    private readonly object _rxGate = new();
    private readonly List<byte> _rxPending = new();
    private readonly SemaphoreSlim _sftpLoadLock = new(1, 1);
    private readonly List<RemoteEditSession> _remoteEdits = new();

    private SessionNode _profile = new();
    private SessionSecrets _secrets = new();
    private MainWindow _owner = null!;
    private KnownHostsStore _knownHosts = null!;
    private AppSettingsStore? _settingsStore;
    private SshSession? _session;
    private SftpService? _sftp;
    private SshTunnel? _tunnel;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _transferCts;
    private CancellationTokenSource? _autoReconnectCts;
    private PortForwardWindow? _forwardWindow;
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
    private string? _lastSearchText;
    private string _autoReconnectReason = string.Empty;
    private int _autoReconnectAttempt;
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

    public bool IsConnected => State == TerminalConnectionState.Connected;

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

    /// <summary>用户向终端提交了输入（键盘、粘贴或快捷命令），用于多会话同步输入。</summary>
    public event Action<TerminalTabView, byte[]>? InputSubmitted;

    /// <summary>端口转发规则或运行状态发生变化。</summary>
    public event Action? ForwardsChanged;

    public void Configure(
        SessionNode profile,
        SessionSecrets secrets,
        MainWindow owner,
        KnownHostsStore knownHosts,
        AppSettingsStore settingsStore)
    {
        _profile = profile;
        _secrets = secrets;
        _owner = owner;
        _knownHosts = knownHosts;
        _settingsStore = settingsStore;
        _settingsStore.Changed += OnSettingsChanged;
        _sftpPath = "/";
        ApplySettings();
        UpdateState(TerminalConnectionState.Disconnected, "未连接");
        SetSftpVisible(false);
    }

    private IStorageProvider StorageProvider =>
        TopLevel.GetTopLevel(this)?.StorageProvider
        ?? throw new InvalidOperationException("窗口尚未初始化。");

    public Task ConnectAsync() => ConnectCoreAsync(preserveScrollback: false, autoAttempt: false);

    private async Task ConnectCoreAsync(bool preserveScrollback, bool autoAttempt)
    {
        if (_connecting)
        {
            return;
        }

        _connecting = true;
        _closing = false;

        if (!autoAttempt)
        {
            CancelAutoReconnect();
        }

        DisconnectSession(updateState: false);
        DisposeTunnel();
        if (!preserveScrollback)
        {
            ResetTerminalModel();
            _terminalCwd = null;
        }
        else
        {
            AppendLocalLine("\u001B[38;5;244m── 正在重新连接… ──\u001B[0m");
        }

        _shellIntegrationEnabled = false;
        ResetSftpConnection();
        _terminalColumns = 0;
        _terminalRows = 0;
        Interlocked.Increment(ref _followVersion);
        _pendingFollow = false;
        DisconnectedBanner.IsVisible = false;
        StopAutoReconnectButton.IsVisible = false;
        SetConnectingOverlay(true);
        ConnectingText.Text = autoAttempt
            ? $"自动重连中（第 {_autoReconnectAttempt}/{MaxAutoReconnectAttempts} 次）..."
            : "正在建立 SSH 连接...";
        UpdateState(
            TerminalConnectionState.Connecting,
            autoAttempt ? $"自动重连中（{_autoReconnectAttempt}/{MaxAutoReconnectAttempts}）..." : "连接中...");

        var cts = new CancellationTokenSource();
        _connectCts = cts;
        var session = new SshSession();
        session.BytesReceived += HandleSessionBytes;
        session.Closed += HandleSessionClosed;
        session.ForwardStateChanged += OnSessionForwardStateChanged;
        _session = session;

        try
        {
            var interaction = CreateInteraction(_profile, _secrets);
            var settings = ConnectionSettings.FromProfile(_profile);

            // 有跳板机时先建立本地隧道，目标连接随后连接到隧道暴露的回环端口。
            if (!string.IsNullOrEmpty(_profile.JumpHostId))
            {
                ConnectingText.Text = "正在连接跳板机...";
                var hops = await _owner.ResolveJumpChainAsync(_profile, cts.Token);
                if (cts.IsCancellationRequested || !ReferenceEquals(_session, session))
                {
                    session.Dispose();
                    return;
                }

                var tunnel = await Task.Run(
                    () => SshTunnel.Create(_profile, hops, (profile, secrets) => CreateInteraction(profile, secrets)),
                    cts.Token);
                if (cts.IsCancellationRequested || !ReferenceEquals(_session, session))
                {
                    tunnel.Dispose();
                    session.Dispose();
                    return;
                }

                _tunnel = tunnel;
                settings = tunnel.Apply(settings);
                ConnectingText.Text = "正在通过跳板机连接...";
            }

            var columns = (uint)Math.Max(2, _terminalModel?.Terminal.Cols ?? 80);
            var rows = (uint)Math.Max(2, _terminalModel?.Terminal.Rows ?? 24);
            await session.ConnectAsync(settings, interaction, columns, rows);

            if (cts.IsCancellationRequested || !ReferenceEquals(_session, session))
            {
                session.Dispose();
                DisposeTunnel();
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

            _autoReconnectAttempt = 0;
            ApplyAutoStartForwards();
            UpdateState(TerminalConnectionState.Connected, "已连接");
            Terminal.Focus();
            _owner.NotifySessionConnected(_profile);
            UpdateForwardButton();
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            // 跳板机 / 隧道建立被取消，状态已在取消逻辑中更新。
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session))
            {
                _session = null;
            }

            session.BytesReceived -= HandleSessionBytes;
            session.Closed -= HandleSessionClosed;
            session.ForwardStateChanged -= OnSessionForwardStateChanged;
            session.Dispose();
            DisposeTunnel();

            if (cts.IsCancellationRequested)
            {
                return;
            }

            var message = DescribeError(ex);
            if (autoAttempt)
            {
                ScheduleAutoReconnect(message);
            }
            else
            {
                AppendLocalLine($"\u001B[31m连接失败：{message}\u001B[0m");
                UpdateState(TerminalConnectionState.Failed, "连接失败");
            }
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
        CancelAutoReconnect();
        CancelUserTransfer();
        try
        {
            _connectCts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        if (_settingsStore is not null)
        {
            _settingsStore.Changed -= OnSettingsChanged;
        }

        DisposeRemoteEdits();
        DisconnectSession(updateState: false);
        DisposeTunnel();
        ResetSftpConnection();

        try
        {
            _forwardWindow?.Close();
        }
        catch
        {
            // 忽略。
        }

        _forwardWindow = null;
    }

    private void ResetSftpConnection()
    {
        _sftp?.Dispose();
        _sftp = null;
        _sftpListed = false;
    }

    private void DisposeTunnel()
    {
        var tunnel = Interlocked.Exchange(ref _tunnel, null);
        tunnel?.Dispose();
    }

    public void SendSnippet(Snippet snippet)
    {
        if (_session is not { IsConnected: true })
        {
            return;
        }

        var text = snippet.AppendEnter ? snippet.Command + "\r" : snippet.Command;
        _session.Send(text);
        InputSubmitted?.Invoke(this, Encoding.UTF8.GetBytes(text));
        Terminal.Focus();
    }

    /// <summary>把字节直接写入当前会话（用于多会话同步输入），不触发广播。</summary>
    public bool SendRawInput(byte[] data)
    {
        if (_session is not { IsConnected: true } || data.Length == 0)
        {
            return false;
        }

        return _session.Send(data.AsSpan());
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

        var settings = _settingsStore?.Settings ?? new AppSettings();
        var model = new TerminalControlModel(new TerminalOptions
        {
            Cols = 80,
            Rows = 24,
            Scrollback = Math.Max(settings.Scrollback, 0),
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
        _lastSearchText = null;
        if (SearchBar.IsVisible)
        {
            CloseSearch();
        }

        ApplySettings();
    }

    private void ApplySettings()
    {
        var settings = _settingsStore?.Settings ?? new AppSettings();
        try
        {
            Terminal.FontFamily = new FontFamily(settings.FontFamily);
        }
        catch
        {
            Terminal.FontFamily = new FontFamily(AppSettings.DefaultFontFamily);
        }

        Terminal.FontSize = Math.Clamp(settings.FontSize, 8, 40);
    }

    private void OnSettingsChanged()
    {
        Dispatcher.UIThread.Post(ApplySettings);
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
        InputSubmitted?.Invoke(this, e.Data.ToArray());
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
                    Terminal.FontSize = Math.Clamp(
                        _settingsStore?.Settings.FontSize ?? AppSettings.DefaultFontSize,
                        8,
                        40);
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

    // ───────────────────────────── 终端内查找 ─────────────────────────────

    /// <summary>打开查找条并把焦点移到输入框（Ctrl+Shift+F）。</summary>
    public void OpenSearch()
    {
        SearchBar.IsVisible = true;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CloseSearch()
    {
        SearchBar.IsVisible = false;
        SearchBox.Text = string.Empty;
        SearchCountText.Text = string.Empty;
        _lastSearchText = null;
        _terminalModel?.ClearSelection();
        Terminal.Focus();
    }

    private void ExecuteSearch(string text, bool forward)
    {
        var model = _terminalModel;
        if (model is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(text))
        {
            _lastSearchText = null;
            model.ClearSelection();
            SearchCountText.Text = string.Empty;
            return;
        }

        // 新输出会让搜索快照失效；此时重新搜索一次，避免“无结果”。
        var total = model.SearchResultCount;
        if (!string.Equals(_lastSearchText, text, StringComparison.Ordinal) || total <= 0)
        {
            _lastSearchText = text;
            total = model.Search(text);
            if (total <= 0)
            {
                SearchCountText.Text = "无结果";
                return;
            }

            SearchCountText.Text = $"{model.CurrentSearchResultIndex + 1}/{total}";
            return;
        }

        var index = forward ? model.SelectNextSearchResult() : model.SelectPreviousSearchResult();
        if (index < 0)
        {
            total = model.Search(text);
            if (total <= 0)
            {
                SearchCountText.Text = "无结果";
                return;
            }

            index = model.CurrentSearchResultIndex;
        }

        SearchCountText.Text = $"{index + 1}/{total}";
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _lastSearchText = null;
        ExecuteSearch(SearchBox.Text ?? string.Empty, forward: true);
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSearch();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var forward = !e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            ExecuteSearch(SearchBox.Text ?? string.Empty, forward);
        }
    }

    private void OnSearchNextClick(object? sender, RoutedEventArgs e)
    {
        ExecuteSearch(SearchBox.Text ?? string.Empty, forward: true);
    }

    private void OnSearchPreviousClick(object? sender, RoutedEventArgs e)
    {
        ExecuteSearch(SearchBox.Text ?? string.Empty, forward: false);
    }

    private void OnSearchCloseClick(object? sender, RoutedEventArgs e)
    {
        CloseSearch();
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

            if (_settingsStore?.Settings.AutoReconnect == true)
            {
                _autoReconnectAttempt = 0;
                _autoReconnectReason = reason;
                ScheduleAutoReconnect(reason);
            }
            else
            {
                UpdateState(TerminalConnectionState.Disconnected, "连接已断开");
                ShowDisconnectedBanner(reason, allowStop: false);
            }
        });
    }

    private void ShowDisconnectedBanner(string text, bool allowStop)
    {
        DisconnectedText.Text = text;
        DisconnectedBanner.IsVisible = true;
        StopAutoReconnectButton.IsVisible = allowStop;
    }

    private void CancelAutoReconnect()
    {
        _autoReconnectAttempt = 0;
        var cts = Interlocked.Exchange(ref _autoReconnectCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // 忽略。
            }
        }

        StopAutoReconnectButton.IsVisible = false;
    }

    /// <summary>
    /// 安排下一次自动重连：指数退避（2/4/8/16/30 秒），最多 <see cref="MaxAutoReconnectAttempts"/> 次。
    /// 每次失败后由失败分支再次调用，直到成功或达到上限。
    /// </summary>
    private void ScheduleAutoReconnect(string reason)
    {
        if (_closing || _settingsStore?.Settings.AutoReconnect != true)
        {
            UpdateState(TerminalConnectionState.Disconnected, "连接已断开");
            ShowDisconnectedBanner(reason, allowStop: false);
            return;
        }

        if (_autoReconnectAttempt >= MaxAutoReconnectAttempts)
        {
            _autoReconnectAttempt = 0;
            UpdateState(TerminalConnectionState.Disconnected, "自动重连失败");
            ShowDisconnectedBanner($"自动重连失败（已尝试 {MaxAutoReconnectAttempts} 次）：{reason}", allowStop: false);
            return;
        }

        var attemptNumber = _autoReconnectAttempt + 1;
        var delaySeconds = Math.Min(2 * (int)Math.Pow(2, _autoReconnectAttempt), 30);
        _autoReconnectAttempt = attemptNumber;

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _autoReconnectCts, cts);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch
            {
                // 忽略。
            }
        }

        ShowDisconnectedBanner(
            $"连接已断开（{reason}）。{delaySeconds} 秒后自动重连（第 {attemptNumber}/{MaxAutoReconnectAttempts} 次）…",
            allowStop: true);
        UpdateState(TerminalConnectionState.Disconnected, $"等待自动重连（{attemptNumber}/{MaxAutoReconnectAttempts}）...");
        _ = RunAutoReconnectAsync(reason, delaySeconds, attemptNumber, cts);

        async Task RunAutoReconnectAsync(string reasonText, int delay, int number, CancellationTokenSource source)
        {
            try
            {
                for (var remaining = delay; remaining > 0; remaining--)
                {
                    await Task.Delay(1000, source.Token);
                    if (remaining - 1 > 0)
                    {
                        DisconnectedText.Text =
                            $"连接已断开（{reasonText}）。{remaining - 1} 秒后自动重连（第 {number}/{MaxAutoReconnectAttempts} 次）…";
                    }
                }

                // 如果等待期间用户点了“重新连接”或关闭了标签，则本次定时器已被取消/替换。
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _autoReconnectCts, null, source), source))
                {
                    return;
                }

                source.Dispose();
                if (_closing)
                {
                    return;
                }

                await ConnectCoreAsync(preserveScrollback: true, autoAttempt: true);
            }
            catch (OperationCanceledException)
            {
                // 用户停止自动重连或关闭标签。
            }
        }
    }

    private void DisconnectSession(bool updateState)
    {
        var session = _session;
        _session = null;
        if (session is not null)
        {
            session.BytesReceived -= HandleSessionBytes;
            session.Closed -= HandleSessionClosed;
            session.ForwardStateChanged -= OnSessionForwardStateChanged;
            session.Dispose();
        }

        Interlocked.Increment(ref _followVersion);
        _pendingFollow = false;
        _echoFilter = null;
        lock (_rxGate)
        {
            _rxPending.Clear();
        }

        UpdateForwardButton();
        ForwardsChanged?.Invoke();

        if (updateState)
        {
            UpdateState(TerminalConnectionState.Disconnected, "已断开");
        }
    }

    private SshInteraction CreateInteraction(SessionNode profile, SessionSecrets secrets)
    {
        return new SshInteraction
        {
            Profile = profile,
            Secrets = secrets,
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
        CancelAutoReconnect();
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
        DisposeTunnel();
        AppendLocalLine("\u001B[38;5;244m已取消连接。\u001B[0m");
        UpdateState(TerminalConnectionState.Disconnected, "已取消连接");
        ReconnectButton.IsEnabled = true;
    }

    private async void OnReconnectClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // 手动重连保留已有输出历史。
        await ConnectCoreAsync(preserveScrollback: true, autoAttempt: false);
    }

    private void OnStopAutoReconnectClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        CancelAutoReconnect();
        UpdateState(TerminalConnectionState.Disconnected, "已停止自动重连");
        ShowDisconnectedBanner($"连接已断开（{_autoReconnectReason}）。", allowStop: false);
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
                var interaction = CreateInteraction(_profile, _secrets);
                var sftpSettings = ConnectionSettings.FromProfile(_profile);
                if (_tunnel is { } tunnel)
                {
                    sftpSettings = tunnel.Apply(sftpSettings);
                }

                await _sftp.ConnectAsync(sftpSettings, interaction);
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

    // ───────────────────────────── 端口转发 ─────────────────────────────

    public IReadOnlyList<PortForwardRule> GetForwardRules()
    {
        return _profile.Forwards.Select(rule => rule.Clone()).ToList();
    }

    public Task SaveForwardRulesAsync(IReadOnlyList<PortForwardRule> rules)
    {
        _profile.Forwards = rules.Select(rule =>
        {
            var copy = rule.Clone();
            copy.Normalize();
            return copy;
        }).ToList();
        _owner.SaveProfile(_profile);
        UpdateForwardButton();
        ForwardsChanged?.Invoke();
        return Task.CompletedTask;
    }

    public string? StartForward(PortForwardRule rule)
    {
        var session = _session;
        if (session is not { IsConnected: true })
        {
            return "SSH 会话尚未连接。";
        }

        var error = session.StartForward(rule);
        UpdateForwardButton();
        ForwardsChanged?.Invoke();
        return error;
    }

    public void StopForward(string ruleId)
    {
        _session?.StopForward(ruleId);
        UpdateForwardButton();
        ForwardsChanged?.Invoke();
    }

    public bool IsForwardActive(string ruleId) => _session?.IsForwardActive(ruleId) == true;

    public string? GetForwardError(string ruleId) => _session?.GetForwardError(ruleId);

    private void OnSessionForwardStateChanged(string ruleId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            UpdateForwardButton();
            ForwardsChanged?.Invoke();
        });
    }

    private void ApplyAutoStartForwards()
    {
        if (_session is not { IsConnected: true } || _profile.Forwards.Count == 0)
        {
            return;
        }

        foreach (var rule in _profile.Forwards)
        {
            if (rule.AutoStart)
            {
                _session.StartForward(rule);
            }
        }

        UpdateForwardButton();
        ForwardsChanged?.Invoke();
    }

    private void UpdateForwardButton()
    {
        var active = 0;
        if (_session is { } session)
        {
            foreach (var rule in _profile.Forwards)
            {
                if (session.IsForwardActive(rule.Id))
                {
                    active++;
                }
            }
        }

        ForwardButton.Content = active > 0 ? $"转发 ({active})" : "转发";
    }

    private void OnOpenForwardClick(object? sender, RoutedEventArgs e)
    {
        if (_forwardWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new PortForwardWindow(this);
        _forwardWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_forwardWindow, window))
            {
                _forwardWindow = null;
            }
        };
        window.Show(_owner);
    }

    // ───────────────────────────── 远端文件编辑 ─────────────────────────────

    private async void OnSftpEditClick(object? sender, RoutedEventArgs e)
    {
        if (_sftp is not { IsConnected: true } || _sftpBusy)
        {
            return;
        }

        var entry = GetSelectedEntries().FirstOrDefault();
        if (entry is null)
        {
            SftpStatusText.Text = "请选择要编辑的远端文件";
            return;
        }

        if (entry.IsDirectory && !entry.IsSymbolicLink)
        {
            SftpStatusText.Text = "只能编辑文件，不能直接编辑目录";
            return;
        }

        await StartRemoteEditAsync(entry);
    }

    private async void OnSftpCopyPathClick(object? sender, RoutedEventArgs e)
    {
        var selected = GetSelectedEntries();
        if (selected.Count == 0)
        {
            SftpStatusText.Text = "请选择要复制路径的项目";
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            SftpStatusText.Text = "无法访问剪贴板";
            return;
        }

        try
        {
            var text = string.Join(Environment.NewLine, selected.Select(entry => entry.FullPath));
            await clipboard.SetTextAsync(text);
            SftpStatusText.Text = selected.Count == 1
                ? "已复制路径：" + selected[0].FullPath
                : $"已复制 {selected.Count} 个路径";
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private async Task StartRemoteEditAsync(RemoteEntry entry)
    {
        var existing = _remoteEdits.FirstOrDefault(item =>
            string.Equals(item.RemotePath, entry.FullPath, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (File.Exists(existing.LocalPath))
            {
                if (LaunchEditor(existing.LocalPath))
                {
                    SftpStatusText.Text = $"已重新打开 {entry.Name}，保存后自动回传";
                }
                else
                {
                    SftpStatusText.Text = $"无法启动本地编辑器，文件位于：{existing.LocalPath}";
                }

                return;
            }

            existing.Dispose();
            _remoteEdits.Remove(existing);
        }

        var localPath = RemoteEditPaths.GetLocalPath(_profile.Id, entry.FullPath);
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);

        var progress = new Progress<TransferProgress>(ReportTransferProgress);
        var cts = new CancellationTokenSource();
        SetSftpBusy(true);
        BeginTransferUi("正在下载 " + entry.Name + " 以编辑...", cts);
        try
        {
            await _sftp!.DownloadAsync(entry.FullPath, localPath, allowResume: false, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            SftpStatusText.Text = "已取消编辑下载";
            return;
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "下载失败，无法编辑：" + DescribeError(ex);
            return;
        }
        finally
        {
            EndTransferUi();
            SetSftpBusy(false);
        }

        var fileName = Path.GetFileName(entry.FullPath);
        var editSession = new RemoteEditSession(
            entry.FullPath,
            localPath,
            async (path, ct) =>
            {
                var sftp = _sftp;
                if (sftp is not { IsConnected: true })
                {
                    throw new InvalidOperationException("SFTP 连接未就绪");
                }

                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                await sftp.UploadAsync(
                    stream,
                    stream.Length,
                    entry.FullPath,
                    allowResume: false,
                    progress: null,
                    ct);
            },
            (message, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!_closing)
                {
                    SftpStatusText.Text = message;
                }
            }));

        if (!LaunchEditor(localPath))
        {
            editSession.Dispose();
            SftpStatusText.Text = $"无法启动本地编辑器，文件已下载到：{localPath}";
            return;
        }

        _remoteEdits.RemoveAll(item => string.Equals(item.RemotePath, entry.FullPath, StringComparison.Ordinal));
        _remoteEdits.Add(editSession);
        SftpStatusText.Text = $"已打开 {fileName}，保存后自动上传回远端";
    }

    private bool LaunchEditor(string localPath)
    {
        try
        {
            EditorLauncher.Launch(_settingsStore?.Settings.EditorCommand, localPath);
            return true;
        }
        catch
        {
            try
            {
                EditorLauncher.Launch(null, localPath);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private void DisposeRemoteEdits()
    {
        foreach (var edit in _remoteEdits)
        {
            edit.Dispose();
        }

        _remoteEdits.Clear();
    }

    // ───────────────────────────── 传输进度与冲突 ─────────────────────────────

    private sealed class ConflictState
    {
        public TransferConflictAction? FixedAction;
    }

    private void BeginTransferUi(string title, CancellationTokenSource cts)
    {
        _transferCts = cts;
        TransferPanel.IsVisible = true;
        TransferTitleText.Text = title;
        TransferDetailText.Text = string.Empty;
        TransferProgressBar.IsIndeterminate = true;
        TransferProgressBar.Value = 0;
        TransferCancelButton.IsEnabled = true;
    }

    private void EndTransferUi()
    {
        TransferPanel.IsVisible = false;
        TransferCancelButton.IsEnabled = true;
        _transferCts = null;
    }

    private void CancelUserTransfer()
    {
        try
        {
            _transferCts?.Cancel();
        }
        catch
        {
            // 忽略。
        }

        TransferCancelButton.IsEnabled = false;
        TransferTitleText.Text = "正在取消…";
        TransferDetailText.Text = string.Empty;
    }

    private void OnTransferCancelClick(object? sender, RoutedEventArgs e)
    {
        CancelUserTransfer();
    }

    private void ReportTransferProgress(TransferProgress progress)
    {
        if (!TransferPanel.IsVisible)
        {
            return;
        }

        TransferTitleText.Text = (progress.Direction == TransferDirection.Upload ? "正在上传 " : "正在下载 ")
                                 + progress.FileName;
        if (progress.Total > 0)
        {
            TransferProgressBar.IsIndeterminate = false;
            TransferProgressBar.Value = Math.Clamp((double)progress.Transferred / progress.Total, 0, 1);
        }
        else
        {
            TransferProgressBar.IsIndeterminate = true;
        }

        TransferDetailText.Text = TransferFormat.Describe(progress);
    }

    private async Task<TransferConflictAction> ResolveConflictAsync(
        ConflictState state,
        string title,
        string message,
        string detail)
    {
        if (state.FixedAction is { } fixedAction)
        {
            return fixedAction;
        }

        var result = await TransferConflictWindow.AskAsync(_owner, title, message, detail);
        if (result is null)
        {
            return TransferConflictAction.Cancel;
        }

        if (result.ApplyToAll)
        {
            state.FixedAction = result.Action;
        }

        return result.Action;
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
            await DownloadSingleAsync(entry, new ConflictState());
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
        var conflicts = new ConflictState();
        var progress = new Progress<TransferProgress>(ReportTransferProgress);
        var cts = new CancellationTokenSource();
        var uploaded = 0;
        var skipped = 0;
        var failed = 0;
        SetSftpBusy(true);
        BeginTransferUi("准备上传...", cts);
        try
        {
            SftpStatusText.Text = $"正在上传 {items.Count} 项到 {targetDirectory} ...";
            foreach (var item in items)
            {
                cts.Token.ThrowIfCancellationRequested();
                try
                {
                    var (count, skip) = await UploadStorageItemAsync(
                        item,
                        targetDirectory,
                        0,
                        conflicts,
                        progress,
                        cts.Token);
                    uploaded += count;
                    skipped += skip;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    SftpStatusText.Text = $"上传 {item.Name} 失败：{DescribeError(ex)}";
                }
            }

            SftpStatusText.Text = BuildTransferSummary("已上传", uploaded, skipped, failed);
        }
        catch (OperationCanceledException)
        {
            SftpStatusText.Text = "已取消上传；未完成的部分已保留，下次上传同一文件会自动续传";
        }
        finally
        {
            EndTransferUi();
            try
            {
                await LoadSftpPathAsync(_sftpPath, manageBusy: false);
            }
            catch
            {
                // 刷新列表失败不影响传输结果提示。
            }

            SetSftpBusy(false);
        }
    }

    private static string BuildTransferSummary(string prefix, int done, int skipped, int failed)
    {
        var text = $"{prefix} {done} 个文件";
        if (skipped > 0)
        {
            text += $"，跳过 {skipped} 个";
        }

        if (failed > 0)
        {
            text += $"，{failed} 项失败";
        }

        return text;
    }

    private async Task<(int Uploaded, int Skipped)> UploadStorageItemAsync(
        IStorageItem item,
        string remoteDirectory,
        int depth,
        ConflictState conflicts,
        IProgress<TransferProgress> progress,
        CancellationToken token)
    {
        if (_sftp is null || depth > 32)
        {
            return (0, 0);
        }

        token.ThrowIfCancellationRequested();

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
                var (uploaded, _) = await UploadStorageItemAsync(
                    child,
                    remoteFolder,
                    depth + 1,
                    conflicts,
                    progress,
                    token);
                count += uploaded;
            }

            return (count, 0);
        }

        if (item is IStorageFile file)
        {
            var fileName = SanitizeRemoteName(file.Name, "upload.bin");
            await using var stream = await file.OpenReadAsync();
            var length = stream.CanSeek ? stream.Length : -1;
            var remotePath = SftpService.JoinRemotePath(remoteDirectory, fileName);
            var allowResume = true;

            // 上次传输中断留下的临时文件可以直接续传：不再询问覆盖，直接从断点继续。
            var resumable = false;
            var partAttrs = await _sftp.GetAttributesAsync(remotePath + SftpService.PartSuffix);
            if (partAttrs is { IsDirectory: false } && partAttrs.Size > 0 && (length < 0 || partAttrs.Size < length))
            {
                resumable = true;
            }

            if (!resumable)
            {
                var remoteAttrs = await _sftp.GetAttributesAsync(remotePath);
                if (remoteAttrs is not null)
                {
                    if (remoteAttrs.IsDirectory)
                    {
                        throw new IOException($"远端存在同名目录：{remotePath}");
                    }

                    var localSize = length >= 0 ? TransferFormat.Bytes(length) : "大小未知";
                    var action = await ResolveConflictAsync(
                        conflicts,
                        "上传冲突",
                        $"远端已存在 {remotePath}",
                        $"远端文件 {TransferFormat.Bytes(remoteAttrs.Size)}，修改于 {remoteAttrs.LastWriteTimeUtc:yyyy-MM-dd HH:mm}；本地文件 {localSize}");
                    switch (action)
                    {
                        case TransferConflictAction.Cancel:
                            throw new OperationCanceledException();
                        case TransferConflictAction.Skip:
                            return (0, 1);
                        case TransferConflictAction.Rename:
                            fileName = await _sftp.FindAvailableNameAsync(remoteDirectory, fileName);
                            remotePath = SftpService.JoinRemotePath(remoteDirectory, fileName);
                            allowResume = false;
                            break;
                        default:
                            // 覆盖：重新从头写入，不沿用旧临时文件。
                            allowResume = false;
                            break;
                    }
                }
            }

            SftpStatusText.Text = "正在上传 " + fileName + " ...";
            await _sftp.UploadAsync(stream, length, remotePath, allowResume, progress, token);
            return (1, 0);
        }

        return (0, 0);
    }

    private static string SanitizeRemoteName(string? name, string fallback)
    {
        var value = (name ?? string.Empty).Trim().Replace('/', '_').Replace('\\', '_');
        return value.Length == 0 || value is "." or ".." ? fallback : value;
    }

    private async void OnSftpDownloadClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_sftp is not { IsConnected: true } || _sftpBusy)
        {
            return;
        }

        var selected = GetSelectedEntries();
        if (selected.Count == 0)
        {
            SftpStatusText.Text = "请选择要下载的文件";
            return;
        }

        var conflicts = new ConflictState();
        if (selected.Count == 1 && !selected[0].IsDirectory)
        {
            await DownloadSingleAsync(selected[0], conflicts);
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

        var progress = new Progress<TransferProgress>(ReportTransferProgress);
        var cts = new CancellationTokenSource();
        SetSftpBusy(true);
        BeginTransferUi("准备下载...", cts);
        var count = 0;
        var skipped = 0;
        try
        {
            foreach (var entry in selected)
            {
                cts.Token.ThrowIfCancellationRequested();
                var (downloaded, skip) = await DownloadRecursiveAsync(
                    entry,
                    localFolder,
                    conflicts,
                    progress,
                    cts.Token);
                count += downloaded;
                skipped += skip;
            }

            SftpStatusText.Text = skipped > 0
                ? $"已下载 {count} 个文件到 {localFolder}，跳过 {skipped} 个"
                : $"已下载 {count} 个文件到 {localFolder}";
        }
        catch (OperationCanceledException)
        {
            SftpStatusText.Text = "已取消下载；未完成的部分已保留，下次下载会自动续传";
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "下载失败：" + DescribeError(ex);
        }
        finally
        {
            EndTransferUi();
            SetSftpBusy(false);
        }
    }

    private async Task DownloadSingleAsync(RemoteEntry entry, ConflictState conflicts)
    {
        if (_sftp is not { IsConnected: true } || _sftpBusy)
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

        // 保存对话框已经确认过覆盖，单文件下载不再重复弹出冲突询问。
        conflicts.FixedAction ??= TransferConflictAction.Overwrite;
        var localPath = target.TryGetLocalPath();
        var progress = new Progress<TransferProgress>(ReportTransferProgress);
        var cts = new CancellationTokenSource();
        SetSftpBusy(true);
        BeginTransferUi("准备下载...", cts);
        try
        {
            if (!string.IsNullOrEmpty(localPath))
            {
                var downloaded = await DownloadFileToPathAsync(entry, localPath, conflicts, progress, cts.Token);
                SftpStatusText.Text = downloaded ? $"已下载 {entry.Name}" : $"已跳过 {entry.Name}";
            }
            else
            {
                // 个别平台无法取得本地路径，退回到流式写入（不支持续传与原子替换）。
                await using var stream = await target.OpenWriteAsync();
                await _sftp.DownloadToStreamAsync(entry.FullPath, stream, progress, cts.Token);
                SftpStatusText.Text = $"已下载 {entry.Name}";
            }
        }
        catch (OperationCanceledException)
        {
            SftpStatusText.Text = "已取消下载";
        }
        catch (Exception ex)
        {
            SftpStatusText.Text = "下载失败：" + DescribeError(ex);
        }
        finally
        {
            EndTransferUi();
            SetSftpBusy(false);
        }
    }

    /// <summary>下载单个文件到指定本地路径，处理同名冲突、续传与原子替换；返回是否实际下载。</summary>
    private async Task<bool> DownloadFileToPathAsync(
        RemoteEntry entry,
        string localPath,
        ConflictState conflicts,
        IProgress<TransferProgress> progress,
        CancellationToken token)
    {
        if (_sftp is null)
        {
            return false;
        }

        token.ThrowIfCancellationRequested();
        var allowResume = true;

        var partInfo = new FileInfo(localPath + SftpService.PartSuffix);
        var resumable = partInfo.Exists && partInfo.Length > 0 && partInfo.Length < entry.Size;
        if (!resumable)
        {
            var localInfo = new FileInfo(localPath);
            if (localInfo.Exists)
            {
                var action = await ResolveConflictAsync(
                    conflicts,
                    "下载冲突",
                    $"本地已存在 {localPath}",
                    $"本地文件 {TransferFormat.Bytes(localInfo.Length)}，修改于 {localInfo.LastWriteTime:yyyy-MM-dd HH:mm}；远端文件 {TransferFormat.Bytes(entry.Size)}，{entry.Modified:yyyy-MM-dd HH:mm}");
                switch (action)
                {
                    case TransferConflictAction.Cancel:
                        throw new OperationCanceledException();
                    case TransferConflictAction.Skip:
                        return false;
                    case TransferConflictAction.Rename:
                        var directory = Path.GetDirectoryName(localPath) ?? ".";
                        var name = Path.GetFileName(localPath);
                        var index = 1;
                        string candidate;
                        do
                        {
                            candidate = Path.Combine(directory, SftpService.BuildConflictName(name, index++));
                        }
                        while (File.Exists(candidate));

                        localPath = candidate;
                        allowResume = false;
                        break;
                    default:
                        allowResume = false;
                        break;
                }
            }
        }

        SftpStatusText.Text = "正在下载 " + entry.Name + " ...";
        await _sftp.DownloadAsync(entry.FullPath, localPath, allowResume, progress, token);
        return true;
    }

    private async Task<(int Downloaded, int Skipped)> DownloadRecursiveAsync(
        RemoteEntry entry,
        string localDirectory,
        ConflictState conflicts,
        IProgress<TransferProgress> progress,
        CancellationToken token)
    {
        if (_sftp is null)
        {
            return (0, 0);
        }

        token.ThrowIfCancellationRequested();
        var localPath = Path.Combine(localDirectory, RemoteEditPaths.Sanitize(entry.Name, "file"));
        if (entry.IsDirectory && !entry.IsSymbolicLink)
        {
            Directory.CreateDirectory(localPath);
            var downloaded = 0;
            var skipped = 0;
            foreach (var child in await _sftp.ListAsync(entry.FullPath))
            {
                var (count, skip) = await DownloadRecursiveAsync(child, localPath, conflicts, progress, token);
                downloaded += count;
                skipped += skip;
            }

            return (downloaded, skipped);
        }

        return await DownloadFileToPathAsync(entry, localPath, conflicts, progress, token)
            ? (1, 0)
            : (0, 1);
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
