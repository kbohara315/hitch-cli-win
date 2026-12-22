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

    public bool Pending => _pending;
    public void Clear()
    {
        _pending = false;
        _state = _win32State = State.Ground;
        _csi.Clear();
        _win32Csi.Clear();
        _paste = _win32Paste = _escapeSplit = false;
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
                else TrackCharacter(b, track, ref submitted);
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
                else TrackCharacter(b, track, ref submitted);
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
            if (state == State.Ground && (b is (byte)'_' or (byte)'.')) TrackCharacter(b, track, ref submitted);
            else if (state == State.Ground && (b is (byte)'\r' or (byte)'\n'))
            {
                if (track) _pending = true;
            }
            else if (state == State.Ground && b < 0x20) TrackCharacter(b, track, ref submitted);
            return;
        }
        if (state == State.Ss3)
        {
            if (track && (b is (byte)'A' or (byte)'B')) _pending = true;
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
            if (track && b is not (byte)'\r' and not (byte)'\n') _pending = true;
            return;
        }
        TrackCharacter(b, track, ref submitted);
    }

    private void TrackCharacter(int character, bool track, ref bool submitted)
    {
        if (character == 3) _pending = false; // Ctrl+C
        else if (track && (character is 14 or 16 or 18 or 25)) _pending = true; // history/restore: Ctrl+N/P/R/Y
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
        else if (track && character != 0x7f && (character == 9 || character >= 0x20)) _pending = true;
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
            if ((character is 10 or 13) && int.TryParse(parts[4], out var controlState)
                && (controlState & 0x1f) != 0)
            {
                if (track) _pending = true;
                return false;
            }
            if (character != 0) return ProcessDecodedCharacter(character, track);
            if (track && (parts[0] is "33" or "34" or "38" or "40")) _pending = true;
            return false;
        }
        var parameters = sequence.Split(';');
        if ((final is (byte)'~' or (byte)'u') && TryModifiedKey(parameters, final, out var code, out var modifier))
        {
            if (modifier > 0) modifier = ((modifier - 1) & ~(64 | 128)) + 1;
            if (track && (code is 5 or 6)) { _pending = true; return false; }
            if (modifier == 5 && (code is 21 or 117)) return false; // Ctrl+U does not prove the line was cleared.
            if (modifier == 5 && (code is 3 or 99)) { _pending = false; return false; } // Ctrl+C in modifyOtherKeys or kitty form
            if (modifier == 5 && (code is 15 or 111)) { if (track) _pending = true; return track; }
            if ((code is 10 or 13) && modifier != 1) { if (track) _pending = true; return false; }
            if (modifier == 5 && (code is 14 or 16 or 18 or 25 or 110 or 112 or 114 or 121))
            { if (track) _pending = true; return false; }
            if (modifier == 3 && (code is 46 or 95)) { if (track) _pending = true; return false; } // Alt+. and Alt+_
            if (modifier == 1) return TrackKeyCode(code, track);
            return false;
        }
        if (track && final == (byte)'~' && (sequence is "5" or "6")) { _pending = true; return false; }
        // Cursor reports, focus, DA, and pure cursor movement are terminal replies or navigation.
        if (final is (byte)'R' or (byte)'I' or (byte)'O' or (byte)'c'
            || (final is (byte)'C' or (byte)'D' or (byte)'H' or (byte)'F')) return false;
        if (final is (byte)'A' or (byte)'B') { if (track) _pending = true; return false; }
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
        if (code is 14 or 16 or 18 or 25 or 110 or 112 or 114 or 121)
        { if (track) _pending = true; return false; }
        if (code is 13 or 10)
        {
            if (!track) return false;
            _pending = false;
            return true;
        }
        if (track && (code == 9 || code >= 0x20 && code != 27 && code != 127)) _pending = true;
        return false;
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
