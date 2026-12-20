using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace KiteShell.Services;

/// <summary>启动本地编辑器打开远端文件的临时副本。</summary>
public static class EditorLauncher
{
    /// <summary>
    /// 启动编辑器。<paramref name="editorCommand"/> 为空时使用系统默认关联程序；
    /// 否则按命令行解析（支持双引号包裹带空格的路径），并把本地文件路径作为最后一个参数追加。
    /// </summary>
    public static void Launch(string? editorCommand, string localPath)
    {
        if (string.IsNullOrWhiteSpace(editorCommand))
        {
            var shellInfo = new ProcessStartInfo(localPath)
            {
                UseShellExecute = true,
            };
            Process.Start(shellInfo);
            return;
        }

        var tokens = SplitCommandLine(editorCommand);
        if (tokens.Count == 0)
        {
            throw new InvalidOperationException("编辑器命令为空。");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = tokens[0],
            UseShellExecute = true,
        };

        var arguments = new List<string>(tokens.Count);
        for (var i = 1; i < tokens.Count; i++)
        {
            arguments.Add(QuoteArgument(tokens[i]));
        }

        arguments.Add(QuoteArgument(localPath));
        startInfo.Arguments = string.Join(' ', arguments);
        Process.Start(startInfo);
    }

    /// <summary>按空白拆分命令行，双引号内的空白保留；支持 \" 转义。</summary>
    public static IReadOnlyList<string> SplitCommandLine(string commandLine)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var hasToken = false;

        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (inQuotes && ch == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
            {
                current.Append('"');
                i++;
                hasToken = true;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            current.Append(ch);
            hasToken = true;
        }

        if (hasToken)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static string QuoteArgument(string argument)
    {
        if (argument.Length == 0)
        {
            return "\"\"";
        }

        return argument.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0
            ? "\"" + argument.Replace("\"", "\\\"") + "\""
            : argument;
    }
}

/// <summary>远端文件编辑副本的本地路径约定。</summary>
public static class RemoteEditPaths
{
    public static string GetLocalPath(string sessionId, string remotePath)
    {
        var hashInput = System.Text.Encoding.UTF8.GetBytes(remotePath);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(hashInput))[..10].ToLowerInvariant();
        var directory = Path.Combine(
            Path.GetTempPath(),
            "KiteShell",
            "edit",
            Sanitize(sessionId, "session"),
            hash);
        return Path.Combine(directory, Sanitize(Path.GetFileName(remotePath), "file.txt"));
    }

    public static string Sanitize(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
            {
                chars[i] = '_';
            }
        }

        var result = new string(chars).Trim('.', ' ');
        return result.Length == 0 || result is "." or ".." ? fallback : result;
    }
}
