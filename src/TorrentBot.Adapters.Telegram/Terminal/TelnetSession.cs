using System.Globalization;
using System.Text;

namespace TorrentBot.Adapters.Telegram.Terminal;

/// <summary>
/// One telnet or netcat connection. Telnet clients get server-side line editing: typed text is echoed,
/// arrows recall earlier lines, and messages arriving meanwhile are printed above the unfinished line.
/// Netcat never answers the negotiation and stays a plain line stream.
/// </summary>
/// <param name="localize">Adapts a message to this connection, such as the address used in links.</param>
public sealed class TelnetSession(Stream input, Stream output, Func<string, string>? localize = null)
{
    private const int MaxLineBytes = 16 * 1024;
    private const byte Escape = 27;
    private const byte SubEnd = 240, SubBegin = 250, Will = 251, Do = 253, Dont = 254, Iac = 255;
    private const byte EchoOption = 1, SuppressGoAhead = 3, TerminalType = 24, WindowSize = 31;
    private static readonly Encoding WindowsConsole = CodePagesEncodingProvider.Instance.GetEncoding(852)!;

    private readonly byte[] _buffer = new byte[4096];
    private int _position;
    private int _length;
    private bool _afterCarriageReturn;

    // _state guards the fields below; _writing keeps what is sent in the order it was composed.
    private readonly object _state = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly List<byte> _pending = [];
    private readonly List<byte> _line = [];
    private readonly List<byte[]> _history = [];
    private int _historyIndex;
    private string _prompt = string.Empty;
    private bool _reading;
    private bool _masked;
    private bool _echo;
    private bool _asciiOnly;
    private int _width = 80;

    /// <summary>Offers to echo input and asks for the terminal's type and size.</summary>
    public void Negotiate()
    {
        lock (_state)
            _pending.AddRange([Iac, Will, EchoOption, Iac, Will, SuppressGoAhead, Iac, Do, TerminalType, Iac, Do, WindowSize]);
    }

    /// <summary>Returns the next line, or null when the client disconnects.</summary>
    public async Task<string?> ReadLineAsync(string prompt, bool masked, CancellationToken ct)
    {
        lock (_state)
        {
            _prompt = prompt;
            _masked = masked;
            _reading = true;
            _historyIndex = _history.Count;
            if (_echo || masked) _pending.AddRange(Encoding.ASCII.GetBytes(prompt));
        }

        while (true)
        {
            if (await ReadByteAsync(ct).ConfigureAwait(false) is not { } value) return null;
            if (value == Iac)
            {
                if (!await ReadCommandAsync(ct).ConfigureAwait(false)) return null;
                continue;
            }

            // Telnet ends a line with CR LF or CR NUL, netcat with LF.
            var endsPrevious = _afterCarriageReturn && value is (byte)'\n' or 0;
            _afterCarriageReturn = value == '\r';
            if (endsPrevious) continue;

            if (value == Escape)
            {
                if (!await ReadEscapeAsync(ct).ConfigureAwait(false)) return null;
                continue;
            }

            string? completed = null;
            lock (_state)
            {
                switch (value)
                {
                    case (byte)'\r' or (byte)'\n':
                        completed = FinishLine();
                        break;
                    case 4 when _line.Count == 0:
                        return null;
                    case 3 or 21:
                        ReplaceLine([]);
                        break;
                    case 8 or 127:
                        DeleteLast();
                        break;
                    case (byte)'\t' or >= 32:
                        if (_line.Count == MaxLineBytes) return null;
                        var typed = value == '\t' ? (byte)' ' : value;
                        _line.Add(typed);
                        if (!_masked) Echo([typed]);
                        else if ((typed & 0xC0) != 0x80) Echo("*"u8);
                        break;
                }
            }

            if (completed is not null)
            {
                await FlushAsync(ct).ConfigureAwait(false);
                return completed;
            }
        }
    }

    public async Task WriteAsync(string text, CancellationToken ct)
    {
        lock (_state)
        {
            var redraw = _reading && _echo;
            if (redraw) EraseLine();
            _pending.AddRange(Encode(localize?.Invoke(text) ?? text));
            _pending.AddRange("\r\n"u8);
            if (redraw) DrawLine();
        }
        await FlushAsync(ct).ConfigureAwait(false);
    }

    private string FinishLine()
    {
        var text = string.Concat(Decode(_line).Select(c => c.Text));
        if (!_masked && _line.Count > 0 && (_history.Count == 0 || !_history[^1].SequenceEqual(_line)))
        {
            _history.Add([.. _line]);
            if (_history.Count > 100) _history.RemoveAt(0);
        }
        _line.Clear();
        _reading = false;
        Echo("\r\n"u8);
        return text;
    }

    private void DeleteLast()
    {
        if (_line.Count == 0) return;
        var last = Decode(_line)[^1].Bytes;
        // Backspace cannot cross to the previous row, so a wrapped line is redrawn.
        if (VisibleLength() % _width <= 1)
        {
            ReplaceLine(_line.GetRange(0, _line.Count - last));
            return;
        }
        _line.RemoveRange(_line.Count - last, last);
        Echo("\b \b"u8);
    }

    private void ReplaceLine(IReadOnlyCollection<byte> line)
    {
        if (_echo) EraseLine();
        var copy = line.ToArray();
        _line.Clear();
        _line.AddRange(copy);
        if (_echo) DrawLine();
    }

    private void EraseLine()
    {
        _pending.Add((byte)'\r');
        for (var row = (VisibleLength() - 1) / _width; row > 0; row--) _pending.AddRange("\x1b[A"u8);
        _pending.AddRange("\x1b[J"u8);
    }

    private void DrawLine()
    {
        _pending.AddRange(Encoding.ASCII.GetBytes(_prompt));
        // The client's own bytes come back unchanged, whatever its encoding is.
        _pending.AddRange(_masked ? Enumerable.Repeat((byte)'*', Decode(_line).Count) : _line);
    }

    private int VisibleLength() => _prompt.Length + Decode(_line).Count;

    private void Echo(ReadOnlySpan<byte> bytes)
    {
        if (_echo) _pending.AddRange(bytes);
    }

    /// <summary>Reads UTF-8; a byte that is not valid UTF-8 comes from a Windows console.</summary>
    private static List<(string Text, int Bytes)> Decode(List<byte> line)
    {
        var characters = new List<(string, int)>();
        ReadOnlySpan<byte> rest = line.ToArray();
        while (!rest.IsEmpty)
        {
            var valid = Rune.DecodeFromUtf8(rest, out var rune, out var used) == System.Buffers.OperationStatus.Done;
            if (!valid) used = 1;
            characters.Add((valid ? rune.ToString() : WindowsConsole.GetString(rest[..1]), used));
            rest = rest[used..];
        }
        return characters;
    }

    private byte[] Encode(string text)
    {
        // Titles come from the internet: control characters could otherwise drive the terminal.
        var safe = string.Concat(text.Where(c => c is '\n' or '\t' || !char.IsControl(c)));
        var bell = text.StartsWith(TerminalNotifications.Bell, StringComparison.Ordinal) ? TerminalNotifications.Bell : string.Empty;
        return Encoding.UTF8.GetBytes(bell + (_asciiOnly ? ToAscii(safe) : safe).Replace("\n", "\r\n"));
    }

    public static string ToAscii(string text)
    {
        var result = new StringBuilder(text.Length);
        var skipSpace = false;
        foreach (var rune in text.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (rune.IsAscii)
            {
                if (!(skipSpace && rune.Value == ' ')) result.Append((char)rune.Value);
                skipSpace = false;
                continue;
            }

            skipSpace = false;
            var replacement = rune.Value switch
            {
                'ł' => "l",
                'Ł' => "L",
                '…' => "...",
                '•' or '·' => "*",
                '→' => "->",
                '„' or '”' or '“' or '«' or '»' => "\"",
                '’' or '‘' => "'",
                '✅' or '✓' => "[OK]",
                '❌' or '✗' => "[X]",
                '⚠' => "[!]",
                _ => null
            };
            if (replacement is not null)
            {
                result.Append(replacement);
                continue;
            }

            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.NonSpacingMark or UnicodeCategory.Format:
                    break;
                case UnicodeCategory.DashPunctuation:
                    result.Append('-');
                    break;
                case UnicodeCategory.SpaceSeparator:
                    result.Append(' ');
                    break;
                case UnicodeCategory.OtherSymbol when rune.Value is >= 0x2500 and < 0x2580:
                    result.Append('-');
                    break;
                case UnicodeCategory.OtherSymbol:
                    skipSpace = true;
                    break;
                default:
                    result.Append('?');
                    break;
            }
        }
        return result.ToString();
    }

    /// <summary>Handles a cursor key; other escape sequences are ignored.</summary>
    private async Task<bool> ReadEscapeAsync(CancellationToken ct)
    {
        var value = await ReadByteAsync(ct).ConfigureAwait(false);
        if (value is (byte)'[' or (byte)'O')
        {
            do value = await ReadByteAsync(ct).ConfigureAwait(false);
            while (value is >= 0x20 and < 0x40);
            lock (_state)
            {
                var index = _historyIndex + (value == 'A' ? -1 : value == 'B' ? 1 : 0);
                if (!_masked && index != _historyIndex && index >= 0 && index <= _history.Count)
                {
                    _historyIndex = index;
                    ReplaceLine(index == _history.Count ? [] : _history[index]);
                }
            }
        }
        return value is not null;
    }

    private async Task<bool> ReadCommandAsync(CancellationToken ct)
    {
        var command = await ReadByteAsync(ct).ConfigureAwait(false);
        if (command is >= Will and <= Dont)
        {
            var option = await ReadByteAsync(ct).ConfigureAwait(false);
            lock (_state)
            {
                if (option == EchoOption && command is (Do or Dont)) _echo = command == Do;
                if (option == TerminalType && command == Will)
                    _pending.AddRange([Iac, SubBegin, TerminalType, 1, Iac, SubEnd]);
            }
            return option is not null;
        }
        if (command != SubBegin) return command is not null;

        var data = new List<byte>();
        while (await ReadByteAsync(ct).ConfigureAwait(false) is { } value)
        {
            if (value == Iac)
            {
                if (await ReadByteAsync(ct).ConfigureAwait(false) is not { } next) return false;
                if (next == SubEnd)
                {
                    lock (_state) Apply(data);
                    return true;
                }
            }
            if (data.Count < 256) data.Add(value);
        }
        return false;
    }

    private void Apply(List<byte> data)
    {
        if (data is [WindowSize, var high, var low, ..] && (high << 8 | low) is var width and >= 20) _width = width;
        if (data is [TerminalType, 0, ..])
        {
            // The Windows client names itself like this and shows UTF-8 as garbage in most code pages.
            var name = Encoding.ASCII.GetString([.. data.Skip(2)]).ToUpperInvariant();
            _asciiOnly = name is "ANSI" or "VTNT" or "VT100" or "VT52";
        }
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        await _writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            byte[] bytes;
            lock (_state)
            {
                bytes = [.. _pending];
                _pending.Clear();
            }
            if (bytes.Length > 0) await output.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _writing.Release();
        }
    }

    private async ValueTask<byte?> ReadByteAsync(CancellationToken ct)
    {
        if (_position == _length)
        {
            await FlushAsync(ct).ConfigureAwait(false);
            _length = await input.ReadAsync(_buffer, ct).ConfigureAwait(false);
            _position = 0;
            if (_length == 0) return null;
        }
        return _buffer[_position++];
    }
}
