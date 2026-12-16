using System.Text;

namespace FuFuCode.Fui;

internal enum TerminalGraphicsProtocol
{
    None,
    HalfBlock,
    Sixel,
    Kitty
}

// Decode win32-input-mode records and bracketed paste before converting VT function keys; native ConsoleKey events
// retain host modifiers. A pasted CR, LF, escape sequence or function key is never handed to the command dispatcher.
internal sealed class PasteKeys(Func<char, string, bool>? terminalReply = null, Action<string>? colorReply = null,
    Action<string>? apcReply = null, Action? onFocusGained = null)
{
    private const string Begin = "\x1b[200~", End = "\x1b[201~";
    private const int VkBack = 8, VkTab = 9, VkReturn = 13, VkEscape = 27, VkSpace = 32, VkPacket = 231;
    private const int RightAlt = 0x01, LeftAlt = 0x02, RightCtrl = 0x04, LeftCtrl = 0x08, ShiftMask = 0x10;
    private readonly List<ConsoleKeyInfo> _win32Raw = new(24);
    private readonly StringBuilder _win32Text = new(24);
    private long _win32Since;
    private char _highSurrogate;
    private readonly List<ConsoleKeyInfo> _candidate = new(6);
    private readonly Queue<(ConsoleKeyInfo Key, string? Text)> _ready = new();
    private readonly Queue<MouseEvent> _mouse = new();
    private readonly StringBuilder _vt = new();
    private readonly StringBuilder _osc = new();
    private readonly StringBuilder _apc = new();
    private bool _inOsc, _oscEscape, _oscTooLong;
    private bool _inApc, _apcEscape, _apcTooLong;
    private long _vtSince;
    private int _matched;
    private long _since;
    private StringBuilder? _paste;
    private string _literal = "";
    private int _offset;
    private bool _suppressImmediateEnter;
    private long _lastPasteEndMs;
    private double? _preciseNowMs;

    internal void Feed(ConsoleKeyInfo key, long now, double? preciseNowMs = null)
    {
        _preciseNowMs = preciseNowMs;
        if (TryBufferWin32(key, now)) return;
        FeedBracketed(key, now);
    }

    private bool TryBufferWin32(ConsoleKeyInfo key, long now)
    {
        var c = key.Key == ConsoleKey.Escape ? '\x1b' : key.KeyChar;
        var altBracket = c == '[' && key.Modifiers == ConsoleModifiers.Alt;
        if (_win32Raw.Count == 0)
        {
            if (c == '\x1b' && key.Modifiers == 0)
            {
                _win32Raw.Add(key);
                _win32Text.Clear().Append('\x1b');
                _win32Since = now;
                return true;
            }
            if (altBracket)
            {
                _win32Raw.Add(key);
                _win32Text.Clear().Append("\x1b[");
                _win32Since = now;
                return true;
            }
            return false;
        }

        if (_win32Text.Length == 1)
        {
            if (c == '[')
            {
                _win32Raw.Add(key);
                _win32Text.Append('[');
                _win32Since = now;
                return true;
            }
            FlushWin32Raw(now);
            return TryBufferWin32(key, now);
        }

        if ((c is >= '0' and <= '9' or ';') && _win32Text.Length < 48)
        {
            _win32Raw.Add(key);
            _win32Text.Append(c);
            _win32Since = now;
            return true;
        }

        if (c == '_' && TryParseWin32Record(_win32Text.ToString(), out var vk, out var uc, out var down, out var state, out var repeat))
        {
            _win32Raw.Clear();
            _win32Text.Clear();
            DispatchWin32Record(vk, uc, down, state, repeat, now);
            return true;
        }

        FlushWin32Raw(now);
        return TryBufferWin32(key, now);
    }

    private void FlushWin32Raw(long now)
    {
        if (_win32Raw.Count == 0) return;
        var items = _win32Raw.ToArray();
        _win32Raw.Clear();
        _win32Text.Clear();
        foreach (var item in items) FeedBracketed(item, now);
    }

    private static bool TryParseWin32Record(string prefix, out int vk, out int uc, out bool down, out int state, out int repeat)
    {
        vk = uc = state = 0;
        repeat = 1;
        down = false;
        // Official win32-input-mode grammar: CSI Vk ; Sc ; Uc ; Kd ; Cs ; Rc _
        // Omitted or empty parameters default to 0 (Rc defaults to 1).
        if (prefix.Length < 3 || !prefix.StartsWith("\x1b[", StringComparison.Ordinal)) return false;
        var parts = prefix[2..].Split(';');
        if (parts.Length is < 1 or > 6) return false;
        static bool ParseOrDefault(string[] items, int index, int fallback, out int value)
        {
            if (index >= items.Length || items[index].Length == 0) { value = fallback; return true; }
            return int.TryParse(items[index], out value);
        }
        if (!ParseOrDefault(parts, 0, 0, out vk) ||
            !ParseOrDefault(parts, 1, 0, out _) ||
            !ParseOrDefault(parts, 2, 0, out uc) ||
            !ParseOrDefault(parts, 3, 0, out var kd) ||
            !ParseOrDefault(parts, 4, 0, out state) ||
            !ParseOrDefault(parts, 5, 1, out repeat))
            return false;
        down = kd != 0;
        return true;
    }

    private void DispatchWin32Record(int vk, int uc, bool down, int state, int repeat, long now)
    {
        var count = Math.Clamp(repeat, 1, 256);
        if (!down)
        {
            // Alt+Numpad composition arrives on Alt release.
            if (vk == 18 && uc > 0 && uc <= 0xFFFF)
                EmitWin32Char((char)uc, relayToParser: true, now);
            return;
        }

        if (vk == 0 || vk == VkPacket)
        {
            if (uc > 0 && uc <= 0xFFFF)
                for (var i = 0; i < count; i++) EmitWin32Char((char)uc, relayToParser: true, now);
            return;
        }

        if (IsModifierVirtualKey(vk) && uc == 0) return;

        var shift = (state & ShiftMask) != 0;
        var alt = (state & (LeftAlt | RightAlt)) != 0;
        var ctrl = (state & (LeftCtrl | RightCtrl)) != 0;

        // AltGr arrives specifically as Right Alt + Left Ctrl with a composed printable Unicode character.
        // Ordinary LeftCtrl+LeftAlt shortcuts (e.g. Ctrl+Alt+L/R) must continue to MapWin32Key.
        if ((state & RightAlt) != 0 && (state & LeftCtrl) != 0 && uc >= 0x20 && uc <= 0xFFFF)
        {
            for (var i = 0; i < count; i++) EmitWin32Char((char)uc, relayToParser: false, now);
            return;
        }

        if (_paste is not null)
        {
            if (vk == VkReturn)
                for (var i = 0; i < count; i++) _paste.Append('\r');
            else if (vk == VkTab)
                for (var i = 0; i < count; i++) _paste.Append('\t');
            else if (uc > 0 && uc <= 0xFFFF)
                for (var i = 0; i < count; i++) EmitWin32Char((char)uc, relayToParser: true, now);
            return;
        }

        var decoded = MapWin32Key(vk, uc, shift, alt, ctrl);
        if (decoded is { } key)
        {
            for (var i = 0; i < count; i++) EnqueueKey(key, now);
            return;
        }

        if (uc > 0 && uc <= 0xFFFF)
        {
            var ch = (char)uc;
            if (char.IsHighSurrogate(ch))
            {
                _highSurrogate = ch;
                return;
            }
            if (_highSurrogate != '\0' && char.IsLowSurrogate(ch))
            {
                var pair = new string([_highSurrogate, ch]);
                _highSurrogate = '\0';
                for (var i = 0; i < count; i++) _ready.Enqueue((default, pair));
                return;
            }
            _highSurrogate = '\0';
            for (var i = 0; i < count; i++)
            {
                var k = alt && !ctrl
                    ? CharacterKey(ch, alt: true)
                    : new ConsoleKeyInfo(ch, (ConsoleKey)0, shift, alt, ctrl);
                EnqueueKey(k, now);
            }
        }
    }

    private void EmitWin32Char(char ch, bool relayToParser, long now)
    {
        if (char.IsHighSurrogate(ch))
        {
            _highSurrogate = ch;
            return;
        }
        if (_highSurrogate != '\0' && char.IsLowSurrogate(ch))
        {
            var pair = new string([_highSurrogate, ch]);
            _highSurrogate = '\0';
            if (_paste is not null) _paste.Append(pair);
            else _ready.Enqueue((default, pair));
            return;
        }
        _highSurrogate = '\0';
        if (relayToParser)
        {
            var key = ch == '\x1b'
                ? new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false)
                : new ConsoleKeyInfo(ch, (ConsoleKey)0, false, false, false);
            FeedBracketed(key, now);
            return;
        }
        if (_paste is not null) _paste.Append(ch);
        else EnqueueKey(new(ch, (ConsoleKey)0, false, false, false), now);
    }

    private static bool IsModifierVirtualKey(int vk) =>
        vk is 16 or 17 or 18 or 20 or 91 or 92 or 93 or 144 or 145 or 160 or 161 or 162 or 163 or 164 or 165;

    private static ConsoleKeyInfo? MapWin32Key(int vk, int uc, bool shift, bool alt, bool ctrl)
    {
        switch (vk)
        {
            case VkReturn:
                if (uc is not (0 or 10 or 13) && uc >= 0x20 && uc <= 0xFFFF)
                    return new((char)uc, (ConsoleKey)0, shift, alt, ctrl);
                return new('\r', ConsoleKey.Enter, shift, alt, ctrl);
            case VkTab:
                if (uc is not (0 or 9) && uc >= 0x20 && uc <= 0xFFFF)
                    return new((char)uc, (ConsoleKey)0, shift, alt, ctrl);
                return new('\t', ConsoleKey.Tab, shift, alt, ctrl);
            case VkBack:
                return new('\b', ConsoleKey.Backspace, shift, alt, ctrl);
            case VkEscape:
                return new('\x1b', ConsoleKey.Escape, shift, alt, ctrl);
            case VkSpace:
                if (uc is not (0 or 32) && uc >= 0x20 && uc <= 0xFFFF)
                    return new((char)uc, (ConsoleKey)0, shift, alt, ctrl);
                return new(ctrl ? '\0' : ' ', ConsoleKey.Spacebar, shift, alt, ctrl);
            case 33: return new('\0', ConsoleKey.PageUp, shift, alt, ctrl);
            case 34: return new('\0', ConsoleKey.PageDown, shift, alt, ctrl);
            case 35: return new('\0', ConsoleKey.End, shift, alt, ctrl);
            case 36: return new('\0', ConsoleKey.Home, shift, alt, ctrl);
            case 37: return new('\0', ConsoleKey.LeftArrow, shift, alt, ctrl);
            case 38: return new('\0', ConsoleKey.UpArrow, shift, alt, ctrl);
            case 39: return new('\0', ConsoleKey.RightArrow, shift, alt, ctrl);
            case 40: return new('\0', ConsoleKey.DownArrow, shift, alt, ctrl);
            case 45: return new('\0', ConsoleKey.Insert, shift, alt, ctrl);
            case 46: return new('\0', ConsoleKey.Delete, shift, alt, ctrl);
            case >= 112 and <= 123:
                return new('\0', ConsoleKey.F1 + (vk - 112), shift, alt, ctrl);
        }

        if ((ctrl || alt) && vk is >= 65 and <= 90)
        {
            var c = uc is > 0 and <= 0xFFFF ? (char)uc : (char)(shift ? vk : vk + 32);
            return new(c, ConsoleKey.A + (vk - 65), shift, alt, ctrl);
        }
        if ((ctrl || alt) && vk is >= 48 and <= 57)
        {
            var c = uc is > 0 and <= 0xFFFF ? (char)uc : (char)vk;
            return new(c, ConsoleKey.D0 + (vk - 48), shift, alt, ctrl);
        }
        return null;
    }

    private void FeedBracketed(ConsoleKeyInfo key, long now)
    {
        _vtSince = now;
        var expected = _paste is null ? Begin : End;
        var c = key.Key == ConsoleKey.Escape ? '\x1b' : key.KeyChar;
        // Some Unix Console implementations return the initial ESC [ as one Alt+[ event.
        var altCsi = c == '[' && key.Modifiers == ConsoleModifiers.Alt;
        var count = altCsi ? 2 : 1;
        var match = altCsi ? _matched == 0 : c == expected[_matched];
        if (match)
        {
            _candidate.Add(key);
            _since = now;
            _matched += count;
            if (_matched < expected.Length) return;
            _matched = 0;
            _candidate.Clear();
            if (_paste is null) _paste = new();
            else
            {
                var rawPaste = _paste.ToString();
                var text = TerminalText.Clean(rawPaste, 0, out _, expandTabs: false);
                if (text.Length != 0) _ready.Enqueue((default, text));
                else if (rawPaste.Length == 0) _ready.Enqueue((default, ""));
                _paste = null;
                _suppressImmediateEnter = true;
                _lastPasteEndMs = now;
            }
            return;
        }

        if (_matched > 0) { FlushCandidate(now); FeedBracketed(key, now); }
        else Release(key, now);
    }

    internal bool HasReadyInput => _ready.Count > 0 || _mouse.Count > 0;

    internal int NextFlushDelayMs(long now)
    {
        var delay = int.MaxValue;
        if (_win32Raw.Count > 0) delay = Math.Min(delay, (int)Math.Max(1, 50 - (now - _win32Since)));
        if (_matched > 0 && _paste is null) delay = Math.Min(delay, (int)Math.Max(1, 50 - (now - _since)));
        if (_inOsc || _inApc) delay = Math.Min(delay, (int)Math.Max(1, 500 - (now - _vtSince)));
        if (_vt.Length > 0) delay = Math.Min(delay, (int)Math.Max(1, 50 - (now - _vtSince)));
        return delay;
    }

    internal void FlushExpired(long now)
    {
        _preciseNowMs = null;
        if (_win32Raw.Count > 0 && now - _win32Since >= 50) FlushWin32Raw(_win32Since);
        if (_matched > 0 && _paste is null && now - _since >= 50) FlushCandidate(_since);
        if (_inOsc && now - _vtSince >= 500) { _inOsc = false; _oscEscape = false; }
        if (_inApc && now - _vtSince >= 500) { _inApc = false; _apcEscape = false; }
        if (_vt.Length > 0 && now - _vtSince >= 50)
        {
            if (_vt.Length == 1) _ready.Enqueue((new('\x1b', ConsoleKey.Escape, false, false, false), null));
            _vt.Clear();
        }
    }

    private void FlushCandidate(long now)
    {
        // Linux .NET Console.ReadKey folds ESC [ into one Alt+[ event.
        // Regardless of how many subsequent bytes matched (e.g. ESC [ 27u or ESC [ 27;2;13~ matching
        // ESC [ 200~ up to index 2+), we must always reconstruct ESC + '[' so CSI decoding succeeds.
        if (_paste is null && _candidate.Count >= 1 && _candidate[0].KeyChar == '[' &&
            _candidate[0].Modifiers == ConsoleModifiers.Alt)
        {
            Release(new('\x1b', ConsoleKey.Escape, false, false, false), now);
            Release(new('[', (ConsoleKey)0, false, false, false), now);
            for (var i = 1; i < _candidate.Count; i++) Release(_candidate[i], now);
        }
        else
        {
            foreach (var key in _candidate) Release(key, now);
        }
        _candidate.Clear();
        _matched = 0;
    }

    private void Release(ConsoleKeyInfo key, long now)
    {
        if (_paste is null) DecodeKey(key, now);
        else if (key.KeyChar != '\0') _paste.Append(key.KeyChar);
        else if (key.Key == ConsoleKey.Enter) _paste.Append('\r');
        else if (key.Key == ConsoleKey.Tab) _paste.Append('\t');
    }

    private void DecodeKey(ConsoleKeyInfo key, long now)
    {
        var c = key.KeyChar;
        if (_inApc)
        {
            var esc = c == '\x1b' || key.Key == ConsoleKey.Escape;
            var altSt = c == '\\' && key.Modifiers == ConsoleModifiers.Alt;
            if (c is '\a' or '\u009c' || (_apcEscape && c == '\\') || altSt)
            {
                _inApc = false;
                _apcEscape = false;
                if (!_apcTooLong) apcReply?.Invoke(_apc.ToString());
            }
            else if (esc) _apcEscape = true;
            else
            {
                _apcEscape = false;
                if (_apc.Length < 512) _apc.Append(c); else _apcTooLong = true;
            }
            return;
        }
        if (_inOsc)
        {
            var altSt = c == '\\' && key.Modifiers == ConsoleModifiers.Alt;
            if (c is '\a' or '\u009c' || (_oscEscape && c == '\\') || altSt)
            {
                _inOsc = false;
                _oscEscape = false;
                if (!_oscTooLong) colorReply?.Invoke(_osc.ToString());
            }
            else if (c == '\x1b' || key.Key == ConsoleKey.Escape) _oscEscape = true;
            else
            {
                _oscEscape = false;
                if (_osc.Length < 72) _osc.Append(c); else _oscTooLong = true;
            }
            return;
        }
        if (c == ']' && (_vt.Length == 1 || key.Modifiers == ConsoleModifiers.Alt))
        {
            _vt.Clear(); _osc.Clear(); _oscEscape = false; _oscTooLong = false; _inOsc = true; return;
        }
        if (c == '_' && (_vt.Length == 1 || key.Modifiers == ConsoleModifiers.Alt))
        {
            _vt.Clear(); _apc.Clear(); _apcEscape = false; _apcTooLong = false; _inApc = true; return;
        }
        // Start a VT sequence before considering the key identity. ESC[ can
        // arrive as key records for Escape and '[' on some console hosts.
        if (c == '\x1b') { _vt.Clear().Append(c); return; }
        // VT reports can arrive as ordinary key records (letters have a ConsoleKey);
        // once a CSI introducer is buffered, append its payload instead of losing it.
        if (key.Key != 0 && (_vt.Length == 0 || c == '\0'))
        {
            _vt.Clear();
            EnqueueKey(key, now);
            return;
        }
        if (_vt.Length == 0) { EnqueueKey(CharacterKey(c, alt: false), now); return; }
        if (_vt.Length == 1)
        {
            if (c is '[' or 'O') { _vt.Append(c); return; }
            _vt.Clear();
            EnqueueKey(CharacterKey(c, alt: true), now);
            return;
        }
        if (c is >= ' ' and <= '?') { if (_vt.Length < 128) _vt.Append(c); return; }
        var prefix = _vt.ToString();
        var parameters = prefix[2..];
        var sequence = prefix + c;
        _vt.Clear();
        if (MouseInput.TryParse(sequence, out var mouse))
        {
            _mouse.Enqueue(_preciseNowMs is { } ts ? mouse with { TimestampMs = ts } : mouse);
            return;
        }
        if (parameters.Length == 0 && c is 'I' or 'O')
        {
            if (c == 'I') onFocusGained?.Invoke();
            return;
        }
        if (terminalReply?.Invoke(c, parameters) == true) return;
        if (TryDecodeEnhancedKey(c, parameters, out var enhancedKey))
        {
            EnqueueKey(enhancedKey, now);
            return;
        }
        // A terminal response or an unknown CSI is not a shortcut (especially not approval).
        var args = parameters.Split(';');
        if (args.Length is 0 or > 3 || (args[0].Length != 0 && !int.TryParse(args[0], out _))) return;
        if (args.Length > 2) return;
        var modifier = 1;
        var eventType = 1;
        if (args.Length > 1 && args[1].Length != 0 && !TryModifier(args[1], out modifier, out eventType)) return;
        if (eventType == 3) return;
        var number = args[0].Length == 0 ? 0 : int.Parse(args[0]);
        ConsoleKey? code = c switch
        {
            'A' => ConsoleKey.UpArrow, 'B' => ConsoleKey.DownArrow, 'C' => ConsoleKey.RightArrow, 'D' => ConsoleKey.LeftArrow,
            'Z' => ConsoleKey.Tab,
            'H' => ConsoleKey.Home, 'F' => ConsoleKey.End,
            'P' => ConsoleKey.F1, 'Q' => ConsoleKey.F2, 'R' => ConsoleKey.F3, 'S' => ConsoleKey.F4,
            '~' => number switch
            {
                1 or 7 => ConsoleKey.Home,
                2 => ConsoleKey.Insert,
                3 => ConsoleKey.Delete,
                4 or 8 => ConsoleKey.End,
                5 => ConsoleKey.PageUp,
                6 => ConsoleKey.PageDown,
                11 => ConsoleKey.F1,
                12 => ConsoleKey.F2,
                13 => ConsoleKey.F3,
                14 => ConsoleKey.F4,
                15 => ConsoleKey.F5,
                17 => ConsoleKey.F6,
                18 => ConsoleKey.F7,
                19 => ConsoleKey.F8,
                20 => ConsoleKey.F9,
                21 => ConsoleKey.F10,
                23 => ConsoleKey.F11,
                24 => ConsoleKey.F12,
                _ => null
            },
            _ => null
        };
        if (code is null || (c != '~' && number > 1)) return;
        var bits = modifier - 1;
        if ((bits & ~(1 | 2 | 4 | 64 | 128)) != 0) return;
        var shift = c == 'Z' || (bits & 1) != 0;
        var decoded = new ConsoleKeyInfo('\0', code.Value, shift, (bits & 2) != 0, (bits & 4) != 0);
        _ready.Enqueue((decoded, null));
    }

    private static bool TryDecodeEnhancedKey(char final, string parameters, out ConsoleKeyInfo key)
    {
        key = default;
        var args = parameters.Split(';');
        int code, modifier;
        var shiftedCode = 0;
        var baseCode = 0;
        if (final == 'u')
        {
            if (args.Length is < 1 or > 3) return false;
            var codeParts = args[0].Split(':', 3);
            var hasShifted = codeParts.Length >= 2 && int.TryParse(codeParts[1], out shiftedCode);
            var hasBase = codeParts.Length >= 3 && int.TryParse(codeParts[2], out baseCode);
            if (codeParts[0].Length != 0)
            {
                if (!int.TryParse(codeParts[0], out code)) return false;
            }
            else if (hasBase)
            {
                code = baseCode;
            }
            else return false;

            modifier = 1;
            if (args.Length > 1 && args[1].Length != 0)
            {
                if (!TryModifier(args[1], out modifier, out var eventType) || eventType == 3) return false;
            }
            if (!hasShifted) shiftedCode = 0;
            if (!hasBase) baseCode = 0;
        }
        else if (final == '~')
        {
            if (args.Length != 3 || args[0] != "27" ||
                !int.TryParse(args[1], out modifier) || !int.TryParse(args[2], out code)) return false;
        }
        else return false;

        if (modifier is < 1 or > 256) return false;
        var bits = modifier - 1;
        // Tolerate CapsLock (64) and NumLock (128); ignore Super/Hyper/Meta chords so OS shortcuts never fire edits.
        if ((bits & ~(1 | 2 | 4 | 64 | 128)) != 0) return false;
        var shift = (bits & 1) != 0;
        var alt = (bits & 2) != 0;
        var control = (bits & 4) != 0;
        if (code is >= 57344 and <= 63743)
            return TryDecodeKittyFunctionalKey(code, shift, alt, control, out key);
        if (code > 126 && (alt || control) && baseCode is >= 33 and <= 126)
            code = baseCode;
        switch (code)
        {
            case 8 or 127:
                key = new('\b', ConsoleKey.Backspace, shift, alt, control);
                return true;
            case 9:
                key = new('\t', ConsoleKey.Tab, shift, alt, control);
                return true;
            case 13:
                key = new('\r', ConsoleKey.Enter, shift, alt, control);
                return true;
            case 27:
                key = new('\x1b', ConsoleKey.Escape, shift, alt, control);
                return true;
            case 32:
                key = new(alt || control ? '\0' : ' ', ConsoleKey.Spacebar, shift, alt, control);
                return true;
        }
        if (code is < 33 or > 126) return false;
        var effectiveCode = shift && !alt && !control && shiftedCode is >= 33 and <= 126
            ? shiftedCode
            : code;
        var character = (char)effectiveCode;
        var identity = CharacterKey(character, alt);
        key = new(identity.KeyChar, identity.Key, shift, alt, control);
        return true;
    }

    private static bool TryDecodeKittyFunctionalKey(int code, bool shift, bool alt, bool control, out ConsoleKeyInfo key)
    {
        if (code is >= 57376 and <= 57387)
        {
            key = new('\0', ConsoleKey.F13 + (code - 57376), shift, alt, control);
            return true;
        }
        if (code is >= 57399 and <= 57408)
        {
            var digit = (char)('0' + (code - 57399));
            key = new(alt || control ? '\0' : digit, ConsoleKey.NumPad0 + (code - 57399), shift, alt, control);
            return true;
        }
        ConsoleKeyInfo? mapped = code switch
        {
            57361 => new('\0', ConsoleKey.PrintScreen, shift, alt, control),
            57362 => new('\0', ConsoleKey.Pause, shift, alt, control),
            57363 => new('\0', ConsoleKey.Applications, shift, alt, control),
            57409 => new(alt || control ? '\0' : '.', ConsoleKey.Decimal, shift, alt, control),
            57410 => new(alt || control ? '\0' : '/', ConsoleKey.Divide, shift, alt, control),
            57411 => new(alt || control ? '\0' : '*', ConsoleKey.Multiply, shift, alt, control),
            57412 => new(alt || control ? '\0' : '-', ConsoleKey.Subtract, shift, alt, control),
            57413 => new(alt || control ? '\0' : '+', ConsoleKey.Add, shift, alt, control),
            57414 => new('\r', ConsoleKey.Enter, shift, alt, control),
            57415 => new(alt || control ? '\0' : '=', ConsoleKey.OemPlus, shift, alt, control),
            57417 => new('\0', ConsoleKey.LeftArrow, shift, alt, control),
            57418 => new('\0', ConsoleKey.RightArrow, shift, alt, control),
            57419 => new('\0', ConsoleKey.UpArrow, shift, alt, control),
            57420 => new('\0', ConsoleKey.DownArrow, shift, alt, control),
            57421 => new('\0', ConsoleKey.PageUp, shift, alt, control),
            57422 => new('\0', ConsoleKey.PageDown, shift, alt, control),
            57423 => new('\0', ConsoleKey.Home, shift, alt, control),
            57424 => new('\0', ConsoleKey.End, shift, alt, control),
            57425 => new('\0', ConsoleKey.Insert, shift, alt, control),
            57426 => new('\0', ConsoleKey.Delete, shift, alt, control),
            _ => null
        };
        if (mapped is not { } result)
        {
            key = default;
            return false;
        }
        key = result;
        return true;
    }

    private static bool TryModifier(string text, out int modifier, out int eventType)
    {
        var parts = text.Split(':', 2);
        modifier = 1;
        eventType = 1;
        return int.TryParse(parts[0], out modifier) && modifier is >= 1 and <= 256 &&
            (parts.Length == 1 || int.TryParse(parts[1], out eventType)) &&
            eventType is >= 1 and <= 3;
    }

    private static ConsoleKeyInfo CharacterKey(char c, bool alt)
    {
        if (c == '\0') return new(c, ConsoleKey.Spacebar, false, alt, true);
        var key = c switch { '\r' => ConsoleKey.Enter, '\t' => ConsoleKey.Tab, '\b' or '\x7f' => ConsoleKey.Backspace,
            >= '\u0001' and <= '\u001a' => ConsoleKey.A + (c - 1), >= 'a' and <= 'z' => ConsoleKey.A + (c - 'a'),
            >= 'A' and <= 'Z' => ConsoleKey.A + (c - 'A'), _ => (ConsoleKey)0 };
        return new(c, key, c is >= 'A' and <= 'Z', alt, c is >= '\u0001' and <= '\u001a' && c is not ('\r' or '\t' or '\b'));
    }

    internal ConsoleKeyInfo? Read()
    {
        if (_offset < _literal.Length) return Literal(_literal[_offset++]);
        while (_ready.TryDequeue(out var item))
        {
            if (item.Text is null) return item.Key;
            if (item.Text.Length == 0) continue;
            _literal = item.Text;
            _offset = 1;
            return Literal(_literal[0]);
        }
        _literal = "";
        _offset = 0;
        return null;
    }

    internal bool TryTakePasteBlock(out string text)
    {
        if (_offset >= _literal.Length && _ready.TryPeek(out var item) && item.Text is not null)
        {
            text = _ready.Dequeue().Text!;
            return true;
        }
        text = "";
        return false;
    }

    private void EnqueueKey(ConsoleKeyInfo key, long now)
    {
        if (_suppressImmediateEnter)
        {
            _suppressImmediateEnter = false;
            if (key.Key == ConsoleKey.Enter && key.Modifiers == 0 && now - _lastPasteEndMs <= 20)
                return;
        }
        _ready.Enqueue((key, null));
    }

    internal bool TryReadMouse(out MouseEvent mouse)
    {
        if (_mouse.TryDequeue(out mouse)) return true;
        mouse = default;
        return false;
    }

    private static ConsoleKeyInfo Literal(char c) => new(c, (ConsoleKey)0, false, false, false);
}
