using System.Text;

namespace Benson.Core.Networking;

/// <summary>
/// Incremental JSON state-machine scanner that streams decoded text deltas strictly from a top-level
/// <c>"say": "..."</c> string property (brace depth 1, outside arrays and nested objects).
/// Ignores nested <c>"say"</c> keys, string values equal to <c>"say"</c>, and properly decodes
/// chunk-split JSON escape sequences and UTF-16 surrogate pairs without emitting lone surrogates.
/// </summary>
public sealed class StreamingSayScanner
{
    public const int MaxSayChars = 256 * 1024;

    private enum Phase
    {
        Scanning,
        ReadingTopLevelKey,
        AwaitingColon,
        AwaitingValue,
        ReadingSayString,
        ReadingSayEscape,
        ReadingSayUnicode,
        Finished
    }

    private Phase _phase = Phase.Scanning;
    private int _braceDepth;
    private int _bracketDepth;
    private bool _expectingTopLevelKey;
    private bool _inString;
    private bool _escaped;
    private readonly StringBuilder _keyBuf = new(8);
    private int _unicodeDigitsRead;
    private int _unicodeValue;
    private char? _pendingHighSurrogate;
    private int _emittedChars;

    public bool IsFinished => _phase == Phase.Finished;
    public int EmittedChars => _emittedChars;

    public void Reset()
    {
        _phase = Phase.Scanning;
        _braceDepth = 0;
        _bracketDepth = 0;
        _expectingTopLevelKey = false;
        _inString = false;
        _escaped = false;
        _keyBuf.Clear();
        _unicodeDigitsRead = 0;
        _unicodeValue = 0;
        _pendingHighSurrogate = null;
        _emittedChars = 0;
    }

    /// <summary>
    /// Feeds the next partial JSON delta and returns any newly decoded characters from the top-level <c>"say"</c> string.
    /// </summary>
    public string Feed(string? delta)
    {
        if (string.IsNullOrEmpty(delta) || _phase == Phase.Finished)
            return string.Empty;

        StringBuilder? output = null;

        void EmitChar(char c)
        {
            if (_emittedChars >= MaxSayChars)
            {
                _pendingHighSurrogate = null;
                _phase = Phase.Finished;
                return;
            }

            if (_pendingHighSurrogate is { } hi)
            {
                _pendingHighSurrogate = null;
                if (char.IsLowSurrogate(c))
                {
                    if (_emittedChars + 2 > MaxSayChars)
                    {
                        _phase = Phase.Finished;
                        return;
                    }
                    output ??= new StringBuilder(delta.Length);
                    output.Append(hi);
                    output.Append(c);
                    _emittedChars += 2;
                    return;
                }

                // Unpaired high surrogate -> emit replacement char, then process current char.
                output ??= new StringBuilder(delta.Length);
                output.Append('\uFFFD');
                _emittedChars++;
                if (_emittedChars >= MaxSayChars)
                {
                    _phase = Phase.Finished;
                    return;
                }
            }

            if (char.IsHighSurrogate(c))
            {
                _pendingHighSurrogate = c;
                return;
            }

            output ??= new StringBuilder(delta.Length);
            output.Append(char.IsLowSurrogate(c) ? '\uFFFD' : c);
            _emittedChars++;
        }

        void FlushPendingSurrogate()
        {
            if (_pendingHighSurrogate is not null && _emittedChars < MaxSayChars)
            {
                output ??= new StringBuilder(4);
                output.Append('\uFFFD');
                _emittedChars++;
            }
            _pendingHighSurrogate = null;
        }

        for (int i = 0; i < delta.Length; i++)
        {
            if (_phase == Phase.Finished)
                break;

            char ch = delta[i];
            switch (_phase)
            {
                case Phase.Scanning:
                    ProcessScanning(ch);
                    break;

                case Phase.ReadingTopLevelKey:
                    if (_escaped)
                    {
                        if (_keyBuf.Length <= 4)
                            _keyBuf.Append(ch);
                        _escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        _escaped = true;
                    }
                    else if (ch == '"')
                    {
                        bool isSay = _keyBuf.Length == 3 &&
                                     _keyBuf[0] == 's' &&
                                     _keyBuf[1] == 'a' &&
                                     _keyBuf[2] == 'y';
                        _expectingTopLevelKey = false;
                        _phase = isSay ? Phase.AwaitingColon : Phase.Scanning;
                    }
                    else if (_keyBuf.Length <= 4)
                    {
                        _keyBuf.Append(ch);
                    }
                    break;

                case Phase.AwaitingColon:
                    if (char.IsWhiteSpace(ch))
                        break;
                    if (ch == ':')
                    {
                        _phase = Phase.AwaitingValue;
                    }
                    else
                    {
                        _phase = Phase.Scanning;
                        ProcessScanning(ch);
                    }
                    break;

                case Phase.AwaitingValue:
                    if (char.IsWhiteSpace(ch))
                        break;
                    if (ch == '"')
                    {
                        _phase = Phase.ReadingSayString;
                    }
                    else
                    {
                        // Top-level "say" is null or non-string -> stop scanning for it.
                        _phase = Phase.Finished;
                    }
                    break;

                case Phase.ReadingSayString:
                    if (ch == '\\')
                    {
                        _phase = Phase.ReadingSayEscape;
                    }
                    else if (ch == '"')
                    {
                        FlushPendingSurrogate();
                        _phase = Phase.Finished;
                    }
                    else
                    {
                        EmitChar(ch);
                    }
                    break;

                case Phase.ReadingSayEscape:
                    if (ch == 'u')
                    {
                        _unicodeDigitsRead = 0;
                        _unicodeValue = 0;
                        _phase = Phase.ReadingSayUnicode;
                    }
                    else
                    {
                        char decoded = ch switch
                        {
                            '"' => '"',
                            '\\' => '\\',
                            '/' => '/',
                            'b' => '\b',
                            'f' => '\f',
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            _ => ch
                        };
                        _phase = Phase.ReadingSayString;
                        EmitChar(decoded);
                    }
                    break;

                case Phase.ReadingSayUnicode:
                {
                    int hex = HexValue(ch);
                    if (hex < 0)
                    {
                        // Malformed \u escape -> abort streaming cleanly.
                        FlushPendingSurrogate();
                        _phase = Phase.Finished;
                        break;
                    }
                    _unicodeValue = (_unicodeValue << 4) | hex;
                    _unicodeDigitsRead++;
                    if (_unicodeDigitsRead == 4)
                    {
                        char unit = (char)_unicodeValue;
                        _phase = Phase.ReadingSayString;
                        EmitChar(unit);
                    }
                    break;
                }
            }
        }

        return output is { Length: > 0 } ? output.ToString() : string.Empty;
    }

    private void ProcessScanning(char ch)
    {
        if (_inString)
        {
            if (_escaped)
                _escaped = false;
            else if (ch == '\\')
                _escaped = true;
            else if (ch == '"')
                _inString = false;
            return;
        }

        switch (ch)
        {
            case '{':
                _braceDepth++;
                if (_braceDepth == 1 && _bracketDepth == 0)
                    _expectingTopLevelKey = true;
                break;
            case '}':
                if (_braceDepth > 0)
                    _braceDepth--;
                if (_braceDepth == 0 && _bracketDepth == 0)
                    _expectingTopLevelKey = false;
                break;
            case '[':
                _bracketDepth++;
                break;
            case ']':
                if (_bracketDepth > 0)
                    _bracketDepth--;
                break;
            case ',':
                if (_braceDepth == 1 && _bracketDepth == 0)
                    _expectingTopLevelKey = true;
                break;
            case ':':
                if (_braceDepth == 1 && _bracketDepth == 0)
                    _expectingTopLevelKey = false;
                break;
            case '"':
                if (_braceDepth == 1 && _bracketDepth == 0 && _expectingTopLevelKey)
                {
                    _keyBuf.Clear();
                    _escaped = false;
                    _phase = Phase.ReadingTopLevelKey;
                }
                else
                {
                    _inString = true;
                    _escaped = false;
                }
                break;
        }
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };
}
