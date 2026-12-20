using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using KiteShell.Models;

namespace KiteShell.Views;

public sealed class PortForwardRow
{
    public required PortForwardRule Rule { get; init; }

    public bool IsActive { get; init; }

    public string Title => Rule.TypeText + (Rule.AutoStart ? "  ·  连接后自动启动" : string.Empty);

    public string Detail => Rule.DisplayText;

    public string StatusText { get; init; } = string.Empty;

    public IBrush StatusBrush { get; init; } = Brushes.Gray;

    public override string ToString() => $"{Title} {Detail} {StatusText}";
}

/// <summary>
/// 当前会话的端口转发管理窗口：列出规则、启动/停止、添加/编辑/删除；规则随会话持久化。
/// </summary>
public partial class PortForwardWindow : Window
{
    private static readonly IBrush ActiveBrush = new SolidColorBrush(Color.Parse("#3FB950"));
    private static readonly IBrush IdleBrush = new SolidColorBrush(Color.Parse("#8B94A7"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#F85149"));

    private TerminalTabView? _tab;
    private List<PortForwardRule> _rules = new();
    private bool _busy;

    public PortForwardWindow()
    {
        InitializeComponent();
        RulesList.SelectionChanged += (_, _) => UpdateButtons();
    }

    public PortForwardWindow(TerminalTabView tab)
        : this()
    {
        _tab = tab;
        HeaderText.Text = "端口转发 — " + (string.IsNullOrWhiteSpace(tab.Profile.Name) ? tab.Target : tab.Profile.Name);
        SubtitleText.Text = tab.IsConnected
            ? "会话已连接：已勾选“自动启动”的规则会在连接建立时启动。"
            : "会话未连接：规则会保存到该会话，连接后自动生效。";
        _tab.ForwardsChanged += OnForwardsChanged;
        Closed += (_, _) => _tab.ForwardsChanged -= OnForwardsChanged;
        _rules = _tab.GetForwardRules().ToList();
        Refresh();
    }

    private PortForwardRule? SelectedRule =>
        (RulesList.SelectedItem as PortForwardRow)?.Rule;

    private void OnForwardsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_tab is null || !IsVisible)
            {
                return;
            }

            var selectedId = SelectedRule?.Id;
            _rules = _tab.GetForwardRules().ToList();
            Refresh(selectedId);
        });
    }

    private void Refresh(string? selectId = null)
    {
        if (_tab is null)
        {
            return;
        }

        var rows = new List<PortForwardRow>(_rules.Count);
        foreach (var rule in _rules)
        {
            var active = _tab.IsForwardActive(rule.Id);
            var error = _tab.GetForwardError(rule.Id);
            string status;
            IBrush brush;
            if (active)
            {
                status = "监听中";
                brush = ActiveBrush;
            }
            else if (!string.IsNullOrEmpty(error))
            {
                status = "出错";
                brush = ErrorBrush;
            }
            else if (!_tab.IsConnected && rule.AutoStart)
            {
                status = "等待连接";
                brush = IdleBrush;
            }
            else
            {
                status = "未启动";
                brush = IdleBrush;
            }

            rows.Add(new PortForwardRow
            {
                Rule = rule.Clone(),
                IsActive = active,
                StatusText = status,
                StatusBrush = brush,
            });
        }

        RulesList.ItemsSource = rows;
        if (selectId is not null)
        {
            var match = rows.FirstOrDefault(row => row.Rule.Id == selectId);
            RulesList.SelectedItem = match;
        }
        else if (rows.Count > 0 && RulesList.SelectedIndex < 0)
        {
            RulesList.SelectedIndex = 0;
        }

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var rule = SelectedRule;
        var hasSelection = rule is not null && _tab is not null;
        EditButton.IsEnabled = hasSelection && !_busy;
        DeleteButton.IsEnabled = hasSelection && !_busy;
        ToggleButton.IsEnabled = hasSelection && !_busy;
        ToggleButton.Content = rule is not null && _tab is not null && _tab.IsForwardActive(rule.Id) ? "停止" : "启动";
    }

    private void ShowMessage(string? message)
    {
        MessageText.Text = message ?? string.Empty;
        MessageText.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private async void OnAddClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _tab is null)
        {
            return;
        }

        var dialog = new PortForwardEditWindow();
        dialog.Load(null, isNew: true);
        _busy = true;
        UpdateButtons();
        try
        {
            if (await dialog.ShowDialog<bool>(this) && dialog.Result is { } rule)
            {
                _rules.Add(rule);
                await PersistAsync(rule.Id);
            }
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async void OnEditClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _tab is null || SelectedRule is not { } existing)
        {
            return;
        }

        var wasActive = _tab.IsForwardActive(existing.Id);
        var dialog = new PortForwardEditWindow();
        dialog.Load(existing.Clone(), isNew: false);
        _busy = true;
        UpdateButtons();
        try
        {
            if (await dialog.ShowDialog<bool>(this) && dialog.Result is { } updated)
            {
                if (wasActive)
                {
                    _tab.StopForward(existing.Id);
                }

                var index = _rules.FindIndex(item => item.Id == existing.Id);
                if (index >= 0)
                {
                    _rules[index] = updated;
                }

                await PersistAsync(updated.Id);

                if (wasActive && _tab.IsConnected)
                {
                    var error = _tab.StartForward(updated);
                    if (error is not null)
                    {
                        ShowMessage(error);
                    }
                }
            }
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _tab is null || SelectedRule is not { } rule)
        {
            return;
        }

        _busy = true;
        UpdateButtons();
        try
        {
            var confirmed = await PromptWindow.ConfirmAsync(
                this,
                "删除转发规则",
                $"确定要删除 “{rule.DisplayText.Trim()}” 吗？",
                "删除",
                danger: true);
            if (!confirmed)
            {
                return;
            }

            _tab.StopForward(rule.Id);
            _rules.RemoveAll(item => item.Id == rule.Id);
            await PersistAsync(null);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void OnToggleClick(object? sender, RoutedEventArgs e)
    {
        ToggleSelected();
    }

    private void OnRulesDoubleTapped(object? sender, TappedEventArgs e)
    {
        ToggleSelected();
    }

    private void ToggleSelected()
    {
        if (_busy || _tab is null || SelectedRule is not { } rule)
        {
            return;
        }

        ShowMessage(null);
        if (_tab.IsForwardActive(rule.Id))
        {
            _tab.StopForward(rule.Id);
        }
        else
        {
            var error = _tab.StartForward(rule);
            if (error is not null)
            {
                ShowMessage(error);
            }
        }

        Refresh(rule.Id);
    }

    private async Task PersistAsync(string? selectId)
    {
        if (_tab is null)
        {
            return;
        }

        try
        {
            await _tab.SaveForwardRulesAsync(_rules);
        }
        catch (Exception ex)
        {
            ShowMessage("保存转发规则失败：" + ex.Message);
        }

        Refresh(selectId);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
