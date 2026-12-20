using System;

namespace KiteShell.Services;

/// <summary>传输进度文案格式化（供界面与测试共用）。</summary>
public static class TransferFormat
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public static string Bytes(double bytes)
    {
        if (double.IsNaN(bytes) || double.IsInfinity(bytes) || bytes < 0)
        {
            return "0 B";
        }

        var value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{(long)Math.Round(value)} B" : $"{value:0.##} {Units[unit]}";
    }

    public static string Speed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return "0 B/s";
        }

        return Bytes(bytesPerSecond) + "/s";
    }

    public static string Duration(TimeSpan? duration)
    {
        if (duration is not { } value || value < TimeSpan.Zero)
        {
            return "未知";
        }

        // 剩余时间按秒向上取整，避免快完成时一直显示 00:00。
        var totalSeconds = (long)Math.Ceiling(value.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        var seconds = totalSeconds % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes:00}:{seconds:00}";
    }

    public static string Percent(ulong transferred, ulong total)
    {
        if (total == 0)
        {
            return "—";
        }

        var percent = Math.Clamp((double)transferred / total * 100.0, 0, 100);
        return percent >= 100 ? "100%" : $"{percent:0.0}%";
    }

    /// <summary>生成进度条下方的说明文字。</summary>
    public static string Describe(TransferProgress progress)
    {
        var sb = new System.Text.StringBuilder();
        if (progress.Total > 0)
        {
            sb.Append(Percent(progress.Transferred, progress.Total));
            sb.Append(" · ");
            sb.Append(Bytes(progress.Transferred));
            sb.Append(" / ");
            sb.Append(Bytes(progress.Total));
        }
        else
        {
            sb.Append("已传输 ");
            sb.Append(Bytes(progress.Transferred));
        }

        if (progress.BytesPerSecond > 0)
        {
            sb.Append(" · ");
            sb.Append(Speed(progress.BytesPerSecond));
        }

        if (progress.Total > progress.Transferred)
        {
            sb.Append(" · 剩余 ");
            sb.Append(Duration(progress.Remaining));
        }

        return sb.ToString();
    }
}
