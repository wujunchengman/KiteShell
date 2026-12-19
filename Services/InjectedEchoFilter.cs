using System;
using System.Collections.Generic;

namespace KiteShell.Services;

/// <summary>
/// 从终端输出流里剥掉连接时注入脚本造成的 PTY 回显。
/// 只处理首个完整匹配：丢弃脚本文本和紧随的换行（终端光标因此停在原提示行末尾），
/// 再输出“回车到行首并清行”，让 shell 随后的提示符直接画回原位置，用户看不到注入痕迹。
/// 匹配不上时原样透传，不影响正常显示。
/// </summary>
public sealed class InjectedEchoFilter
{
    // CR 回到行首，ESC[2K 清空整行。
    private static readonly byte[] EraseEchoedLine = "\r\u001b[2K"u8.ToArray();

    private enum State
    {
        Searching,
        AfterMatch,
        Passthrough,
    }

    private readonly byte[] _pattern;
    private readonly List<byte> _pending = new();
    private State _state = State.Searching;
    private bool _sawCarriageReturn;

    public InjectedEchoFilter(string injectedCommand)
    {
        _pattern = System.Text.Encoding.UTF8.GetBytes(injectedCommand);
        if (_pattern.Length == 0)
        {
            _state = State.Passthrough;
        }
    }

    public byte[] Process(ReadOnlySpan<byte> input)
    {
        if (_state == State.Passthrough)
        {
            return input.ToArray();
        }

        var output = new List<byte>(input.Length + EraseEchoedLine.Length);
        var index = 0;

        if (_state == State.AfterMatch)
        {
            // 回显的命令后面通常跟着 \r\n（PTY 的 ONLCR），吞掉它，再清掉原提示行。
            while (index < input.Length)
            {
                var current = input[index];
                if (!_sawCarriageReturn && current == (byte)'\r')
                {
                    _sawCarriageReturn = true;
                    index++;
                    continue;
                }

                if (current == (byte)'\n')
                {
                    index++;
                    output.AddRange(EraseEchoedLine);
                    _state = State.Passthrough;
                    output.AddRange(input[index..]);
                    return output.ToArray();
                }

                // 没等到换行符就来了别的输出：先清行，再把它按普通内容放过去。
                output.AddRange(EraseEchoedLine);
                _state = State.Passthrough;
                output.AddRange(input[index..]);
                return output.ToArray();
            }

            return output.ToArray();
        }

        // Searching：把上次保留的“模式前缀尾巴”和新数据拼起来找完整模式。
        var combined = new byte[_pending.Count + input.Length];
        _pending.CopyTo(combined, 0);
        input.CopyTo(combined.AsSpan(_pending.Count));
        _pending.Clear();

        var match = combined.AsSpan().IndexOf(_pattern);
        if (match < 0)
        {
            var keep = LongestSuffixMatchingPrefix(combined, _pattern);
            output.AddRange(combined.AsSpan(0, combined.Length - keep));
            if (keep > 0)
            {
                _pending.AddRange(combined.AsSpan(combined.Length - keep));
            }

            return output.ToArray();
        }

        output.AddRange(combined.AsSpan(0, match));
        var position = match + _pattern.Length;

        if (position < combined.Length && combined[position] == (byte)'\r')
        {
            _sawCarriageReturn = true;
            position++;
        }

        if (position < combined.Length)
        {
            if (combined[position] == (byte)'\n')
            {
                position++;
                output.AddRange(EraseEchoedLine);
                _state = State.Passthrough;
                output.AddRange(combined.AsSpan(position));
                return output.ToArray();
            }

            output.AddRange(EraseEchoedLine);
            _state = State.Passthrough;
            output.AddRange(combined.AsSpan(position));
            return output.ToArray();
        }

        // 模式已匹配，但换行可能还在下一个数据块里。
        _state = State.AfterMatch;
        return output.ToArray();
    }

    private static int LongestSuffixMatchingPrefix(byte[] data, byte[] pattern)
    {
        var max = Math.Min(data.Length, pattern.Length - 1);
        for (var length = max; length > 0; length--)
        {
            if (data.AsSpan(data.Length - length).SequenceEqual(pattern.AsSpan(0, length)))
            {
                return length;
            }
        }

        return 0;
    }
}
