using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace KiteShell.Views;

public enum TransferConflictAction
{
    Overwrite,
    Skip,
    Rename,
    Cancel,
}

public sealed record TransferConflictResult(TransferConflictAction Action, bool ApplyToAll);

/// <summary>
/// 上传/下载遇到同名文件时的冲突对话框：覆盖、跳过、重命名或取消，可选择对后续冲突沿用同一操作。
/// </summary>
public partial class TransferConflictWindow : Window
{
    private TransferConflictResult _result = new(TransferConflictAction.Cancel, false);

    public TransferConflictWindow()
    {
        InitializeComponent();
    }

    public static Task<TransferConflictResult?> AskAsync(
        Window owner,
        string title,
        string message,
        string detail)
    {
        var dialog = new TransferConflictWindow();
        dialog.Title = title;
        dialog.HeaderText.Text = title;
        dialog.MessageText.Text = message;
        dialog.DetailText.Text = detail;
        return dialog.ShowDialog<TransferConflictResult?>(owner);
    }

    private void OnOverwriteClick(object? sender, RoutedEventArgs e) =>
        Finish(TransferConflictAction.Overwrite);

    private void OnSkipClick(object? sender, RoutedEventArgs e) =>
        Finish(TransferConflictAction.Skip);

    private void OnRenameClick(object? sender, RoutedEventArgs e) =>
        Finish(TransferConflictAction.Rename);

    private void OnCancelClick(object? sender, RoutedEventArgs e) =>
        Finish(TransferConflictAction.Cancel);

    private void Finish(TransferConflictAction action)
    {
        _result = new TransferConflictResult(action, ApplyAllCheck.IsChecked == true);
        Close(_result);
    }
}
