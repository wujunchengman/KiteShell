using System;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KiteShell.Models;

namespace KiteShell.Views;

public partial class SettingsWindow : Window
{
    private bool _loading;

    public SettingsWindow()
    {
        InitializeComponent();
        FontPresetCombo.ItemsSource = AppSettings.FontPresets;
        Opened += (_, _) => FontFamilyBox.Focus();
    }

    public AppSettings? Result { get; private set; }

    public void Load(AppSettings settings)
    {
        _loading = true;
        try
        {
            FontFamilyBox.Text = settings.FontFamily;
            FontSizeBox.Value = (decimal)settings.FontSize;
            ScrollbackBox.Value = settings.Scrollback;
            AutoReconnectCheck.IsChecked = settings.AutoReconnect;
            EditorCommandBox.Text = settings.EditorCommand ?? string.Empty;
            FontPresetCombo.SelectedItem = AppSettings.FontPresets
                .FirstOrDefault(item => string.Equals(item, settings.FontFamily, StringComparison.Ordinal));
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnFontPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || FontPresetCombo.SelectedItem is not string preset)
        {
            return;
        }

        FontFamilyBox.Text = preset;
    }

    private void OnResetDefaultsClick(object? sender, RoutedEventArgs e)
    {
        Load(new AppSettings());
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        ErrorText.IsVisible = false;

        var fontFamily = FontFamilyBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            ShowError("字体不能为空，可填写一个或多个字体名称。");
            return;
        }

        var fontSize = FontSizeBox.Value is { } size ? (double)size : AppSettings.DefaultFontSize;
        var scrollback = ScrollbackBox.Value is { } lines ? (int)lines : AppSettings.DefaultScrollback;

        var settings = new AppSettings
        {
            FontFamily = fontFamily,
            FontSize = fontSize,
            Scrollback = scrollback,
            AutoReconnect = AutoReconnectCheck.IsChecked == true,
            EditorCommand = string.IsNullOrWhiteSpace(EditorCommandBox.Text) ? null : EditorCommandBox.Text.Trim(),
        };
        settings.Normalize();

        Result = settings;
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }
}
