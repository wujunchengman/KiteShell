using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace KiteShell.Models;

public sealed class AppSettings
{
    public const string DefaultFontFamily =
        "JetBrains Mono, Cascadia Mono, Consolas, DejaVu Sans Mono, Noto Sans Mono CJK SC, monospace";

    public const double DefaultFontSize = 14;

    public const int DefaultScrollback = 5000;

    public string FontFamily { get; set; } = DefaultFontFamily;

    public double FontSize { get; set; } = DefaultFontSize;

    public int Scrollback { get; set; } = DefaultScrollback;

    public bool AutoReconnect { get; set; } = true;

    /// <summary>
    /// 编辑远端文件时使用的本地编辑器命令（可带参数，文件路径会作为最后一个参数追加）。
    /// 留空时使用系统默认关联程序打开。
    /// </summary>
    public string? EditorCommand { get; set; }

    [JsonIgnore]
    public bool IsDefaultFontFamily =>
        string.Equals(FontFamily, DefaultFontFamily, StringComparison.Ordinal);

    public AppSettings Clone() => new()
    {
        FontFamily = FontFamily,
        FontSize = FontSize,
        Scrollback = Scrollback,
        AutoReconnect = AutoReconnect,
        EditorCommand = EditorCommand,
    };

    public void Normalize()
    {
        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? DefaultFontFamily : FontFamily.Trim();
        FontSize = double.IsFinite(FontSize) ? Math.Clamp(Math.Round(FontSize), 8, 40) : DefaultFontSize;
        Scrollback = Math.Clamp(Scrollback, 0, 100_000);

        var editor = EditorCommand?.Trim();
        EditorCommand = string.IsNullOrEmpty(editor) ? null : editor;
    }

    public static IReadOnlyList<string> FontPresets { get; } = new[]
    {
        DefaultFontFamily,
        "JetBrains Mono",
        "Cascadia Mono",
        "Consolas",
        "DejaVu Sans Mono",
        "Noto Sans Mono CJK SC",
        "Menlo",
        "Monaco",
    };
}
