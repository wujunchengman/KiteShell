using System;
using System.IO;

namespace KiteShell.Services;

/// <summary>
/// 远端 shell 的当前目录上报集成。脚本使用 OSC 7（file://host/path）在每次提示符前
/// 输出当前目录，XTerm.NET 解析后会触发 <c>Terminal.DirectoryChanged</c>。
/// 只发送一行会话级命令，不修改远端任何文件，断开后自动失效。
/// </summary>
public static class ShellIntegration
{
    internal const string FunctionName = "__kiteshell_osc7";

    // bash / zsh 通用的单行脚本，靠环境变量区分：zsh 走 precmd_functions，bash 走 PROMPT_COMMAND。
    private const string BashZshHook =
        "__kiteshell_osc7(){ printf '\\033]7;file://localhost%s\\007' \"$PWD\"; }; " +
        "if [ -n \"${ZSH_VERSION:-}\" ]; then precmd_functions+=(__kiteshell_osc7); " +
        "elif [ -n \"${BASH_VERSION:-}\" ]; then " +
        "PROMPT_COMMAND=\"__kiteshell_osc7${PROMPT_COMMAND:+;${PROMPT_COMMAND%;}}\"; fi";

    // fish 用变量监视事件；定义后立即调用一次，让首个提示符前也有目录上报。
    private const string FishHook =
        "function __kiteshell_osc7 --on-variable PWD; " +
        "printf '\\033]7;file://localhost%s\\007' \"$PWD\"; end; __kiteshell_osc7";

    /// <summary>
    /// 根据远端登录 shell 路径生成注入脚本；不支持的 shell（dash、csh、PowerShell、cmd 等）返回 null。
    /// </summary>
    public static string? BuildHook(string? shellPath)
    {
        if (string.IsNullOrWhiteSpace(shellPath))
        {
            return null;
        }

        var name = Path.GetFileName(shellPath.Trim()).TrimStart('-').ToLowerInvariant();
        return name switch
        {
            "bash" or "bash.exe" or "zsh" or "zsh.exe" => BashZshHook,
            "fish" or "fish.exe" => FishHook,
            _ => null,
        };
    }
}
