using System.Runtime.InteropServices;

namespace Hitch.Sessions;

/// <summary>Tracks only user-authored bytes that can leave text on a shell's command line.</summary>
internal sealed class UserInputTracker
{
    private enum State { Ground, Escape, Ss3, Csi, String, StringEscape }
    private State _state;
    private State _win32State;
    private readonly List<byte> _csi = [];
    private readonly List<byte> _win32Csi = [];
    private bool _paste;
    private bool _win32Paste;
    private bool _pending;
    private bool _escapeSplit;
    private bool _quoteNext;
    private readonly bool _windows;

    public UserInputTracker(bool? windows = null) => _windows = windows ?? OperatingSystem.IsWindows();
    public bool Pending => _pending;
    public void Clear()
    {
        _pending = false;
        _state = _win32State = State.Ground;
        _csi.Clear();
        _win32Csi.Clear();
        _paste = _win32Paste = _escapeSplit = false;
        _quoteNext = false;
    }

    /// <returns>True when this input submits a command line.</returns>
    public bool Process(ReadOnlySpan<byte> bytes, bool skipTracking)
    {
        if (skipTracking)
        {
            _state = State.Ground;
            _win32State = State.Ground;
            _csi.Clear();
            _win32Csi.Clear();
            _paste = _escapeSplit = false;
            _win32Paste = false;
            _quoteNext = false;
            return false;
        }
        var submitted = false;
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            var carriedEscape = i == 0 && _escapeSplit;
            if (carriedEscape && b is not (byte)'[' and not (byte)'O')
                _state = State.Ground;
            ProcessByte(b, true, ref submitted, ref _state, _csi, ref _paste,
                !carriedEscape && i + 1 < bytes.Length,
                i + 1 < bytes.Length ? bytes[i + 1] : (byte)0);
        }
        _escapeSplit = _state == State.Escape;
        return submitted;
    }

    private void ProcessByte(byte b, bool track, ref bool submitted, ref State state, List<byte> csi,
        ref bool paste, bool hasNext, byte next)
    {
        if (state == State.String)
        {
            if (b == 0x07) state = State.Ground;
            else if (b == 0x1b) state = State.StringEscape;
            else if (b < 0x20)
            {
                state = State.Ground;
                if (b is (byte)'\r' or (byte)'\n')
                {
                    if (track) _pending = true;
                }
                else TrackStringControl(b, track, ref submitted);
            }
            return;
        }
        if (state == State.StringEscape)
        {
            if (b == (byte)'\\' || b == 0x07) state = State.Ground;
            else if (b < 0x20)
            {
                state = State.Ground;
                if (b is (byte)'\r' or (byte)'\n')
                {
                    if (track) _pending = true;
                }
                else TrackStringControl(b, track, ref submitted);
            }
            else state = State.String;
            return;
        }
        if (state == State.Escape)
        {
            state = b switch
            {
                (byte)'[' => State.Csi,
                (byte)'O' => State.Ss3,
                (byte)']' when hasNext && (next is >= (byte)'0' and <= (byte)'9') => State.String,
                (byte)'P' when hasNext && (next is >= (byte)'0' and <= (byte)'9' or (byte)'>' or (byte)'!' or (byte)'$') => State.String,
                (byte)'_' => State.Ground,
                _ => State.Ground
            };
            csi.Clear();
            if (state == State.Ground && track && ConsumeQuoted()) return;
            if (state == State.Ground && !IsHarmlessAltKey(b))
            {
                if (track) _pending = true;
            }
            return;
        }
        if (state == State.Ss3)
        {
            if (track && ConsumeQuoted()) { state = State.Ground; return; }
            if (track && (b is (byte)'A' or (byte)'B' or (byte)'P' or (byte)'Q' or (byte)'R' or (byte)'S')) _pending = true;
            if (track && _windows && b == (byte)'C') _pending = true;
            state = State.Ground;
            return;
        }
        if (state == State.Csi)
        {
            if (b >= 0x40 && b <= 0x7e)
            {
                state = State.Ground;
                submitted |= ProcessCsi(csi, b, track, ref paste);
                csi.Clear();
            }
            else if (csi.Count < 128) csi.Add(b);
            else { state = State.Ground; csi.Clear(); }
            return;
        }
        if (b == 0x1b) { state = State.Escape; return; }
        if (paste)
        {
            if (track && ConsumeQuoted()) return;
            if (track && b is not (byte)'\r' and not (byte)'\n') _pending = true;
            return;
        }
        TrackCharacter(b, track, ref submitted);
    }

    private void TrackCharacter(int character, bool track, ref bool submitted)
    {
        if (track && ConsumeQuoted()) return;
        if (track && (character is 17 or 22))
        {
            _quoteNext = true;
            _pending = true;
            return;
        }
        if (character == 3) _pending = false; // Ctrl+C
        else if (track && character == 15)
        {
            _pending = true;
            submitted = true;
        } // Ctrl+O's binding is user-configurable, so keep protecting the line.
        else if (track && (character is 13 or 10))
        {
            _pending = false;
            submitted = true;
        }
        else if (character is 1 or 2 or 4 or 5 or 6 or 8 or 11 or 12 or 21 or 23 or 27 or 28 or 127) return;
        else if (track) _pending = true;
    }

    private void TrackStringControl(int character, bool track, ref bool submitted)
    {
        if (character == 3) _pending = false;
        else if (track && character == 15) { _pending = true; submitted = true; }
        else if (track && (character is 14 or 16 or 18 or 25)) _pending = true;
    }

    private bool ProcessCsi(List<byte> csi, byte final, bool track, ref bool paste)
    {
        var sequence = System.Text.Encoding.ASCII.GetString(CollectionsMarshal.AsSpan(csi));
        if (sequence == "200" && final == (byte)'~') { paste = true; return false; }
        if (paste)
        {
            if (sequence == "201" && final == (byte)'~') paste = false;
            return false;
        }
        if (final == (byte)'_' && TryWin32Key(sequence, out var down, out var character))
        {
            var parts = sequence.Split(';');
            if (!down) return false;
            if (track && _quoteNext && _win32State == State.Ground && !_win32Paste && character != 0x1b)
            {
                ConsumeQuoted();
                return false;
            }
            if (character != 0 && character != 0x1b && _win32State == State.Ground && !_win32Paste
                && int.TryParse(parts[4], out var controlState))
            {
                var modifiers = controlState & 0x1f;
                var alt = (modifiers & 0x3) != 0;
                var ctrl = (modifiers & 0xc) != 0;
                var shift = (modifiers & 0x10) != 0;
                if (alt && !ctrl && !shift && IsHarmlessAltKey(character)) return false;
                if (ctrl && !alt && !shift && character is not (10 or 13))
                {
                    var submitted = false;
                    TrackCharacter(character is >= 0x40 and <= 0x7f ? character & 0x1f : character, track, ref submitted);
                    return submitted;
                }
                if (modifiers != 0)
                {
                    if (track) _pending = true;
                    return false;
                }
            }
            if (character != 0) return ProcessDecodedCharacter(character, track);
            if (track && (parts[0] is "33" or "34" or "38" or "39" or "40"
                || int.TryParse(parts[0], out var virtualKey) && virtualKey is >= 112 and <= 123))
                _pending = true;
            return false;
        }
        var parameters = sequence.Split(';');
        if (final == (byte)'u' && parameters[0].Contains(':'))
        {
            if (track && ConsumeQuoted()) return false;
            if (track) _pending = true;
            return false;
        }
        if (final == (byte)'~' && int.TryParse(parameters[0], out var functionKey)
            && functionKey is >= 11 and <= 24)
        {
            if (track && ConsumeQuoted()) return false;
            if (track) _pending = true;
            return false;
        }
        if ((final is (byte)'~' or (byte)'u') && TryModifiedKey(parameters, final, out var code, out var modifier))
        {
            if (track && ConsumeQuoted()) return false;
            if (final == (byte)'u' && code is >= 57364 and <= 57387)
            {
                if (track) _pending = true;
                return false;
            }
            if (modifier > 0) modifier = ((modifier - 1) & ~(64 | 128)) + 1;
            if (track && (code is 5 or 6)) { _pending = true; return false; }
            if (modifier == 1) return TrackKeyCode(code, track);
            if (modifier == 5)
            {
                if (code is 10 or 13) { if (track) _pending = true; return false; }
                var submitted = false;
                TrackCharacter(code is >= 0x40 and <= 0x7f ? code & 0x1f : code, track, ref submitted);
                return submitted;
            }
            if (modifier == 3 && IsHarmlessAltKey(code)) return false;
            if (track) _pending = true;
            return false;
        }
        if (sequence.Length == 0 && (final is (byte)'P' or (byte)'Q' or (byte)'S'))
        {
            if (track && ConsumeQuoted()) return false;
            if (track) _pending = true;
            return false;
        }
        if (track && final == (byte)'~' && (sequence is "5" or "6"))
        {
            if (ConsumeQuoted()) return false;
            _pending = true;
            return false;
        }
        // Cursor reports, focus, DA, and pure cursor movement are terminal replies or navigation.
        if (final is (byte)'R' or (byte)'I' or (byte)'O' or (byte)'c') return false;
        if (final == (byte)'C')
        {
            if (track && !ConsumeQuoted() && _windows) _pending = true;
            return false;
        }
        if (final is (byte)'D' or (byte)'H' or (byte)'F')
        {
            if (track) ConsumeQuoted();
            return false;
        }
        if (final is (byte)'A' or (byte)'B')
        {
            if (track && !ConsumeQuoted()) _pending = true;
            return false;
        }
        return false;
    }

    private bool ProcessDecodedCharacter(int character, bool track)
    {
        var submitted = false;
        if (character is >= 0 and <= 0x7f)
        {
            ProcessByte((byte)character, track, ref submitted, ref _win32State, _win32Csi, ref _win32Paste, false, 0);
        }
        else if (track) _pending = true;
        return submitted;
    }

    private bool TrackKeyCode(int code, bool track)
    {
        if (code == 3) { _pending = false; return false; }
        if (code == 21) return false;
        if (code == 15) { if (track) _pending = true; return track; }
        if (code is 13 or 10)
        {
            if (!track) return false;
            _pending = false;
            return true;
        }
        var submitted = false;
        TrackCharacter(code, track, ref submitted);
        return submitted;
    }

    private static bool IsHarmlessAltKey(int code) => code is 8 or 127 or 98 or 100 or 102 or 57347;

    private bool ConsumeQuoted()
    {
        if (!_quoteNext) return false;
        _quoteNext = false;
        _pending = true;
        return true;
    }

    private static bool TryModifiedKey(string[] parameters, byte final, out int code, out int modifier)
    {
        code = modifier = 0;
        if (final == (byte)'u')
        {
            if (!int.TryParse(parameters[0], out code)) return false;
            modifier = parameters.Length > 1 && int.TryParse(parameters[1], out var kittyModifier) ? kittyModifier : 1;
            return true;
        }
        if (parameters.Length == 3 && parameters[0] == "27"
            && int.TryParse(parameters[1], out modifier) && int.TryParse(parameters[2], out code)) return true;
        return false;
    }

    private static bool TryWin32Key(string sequence, out bool down, out int character)
    {
        down = false; character = 0;
        var parts = sequence.Split(';');
        if (parts.Length != 6 || !int.TryParse(parts[2], out character) || !int.TryParse(parts[3], out var keyDown)) return false;
        down = keyDown == 1;
        return true;
    }
}
