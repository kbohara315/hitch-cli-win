using System.Runtime.InteropServices;

namespace Hitch.Sessions;

/// <summary>Tracks only user-authored bytes that can leave text on a shell's command line.</summary>
internal sealed class UserInputTracker
{
    private enum State { Ground, Escape, Ss3, Csi, String, StringEscape }
    private State _state;
    private readonly List<byte> _csi = [];
    private bool _paste;
    private bool _pending;

    public bool Pending => _pending;
    public void Clear() => _pending = false;

    /// <returns>True when this input submits a command line.</returns>
    public bool Process(ReadOnlySpan<byte> bytes, bool commandRunning)
    {
        var submitted = false;
        foreach (var b in bytes)
        {
            if (_state == State.String)
            {
                if (b == 0x07) _state = State.Ground;
                else if (b == 0x1b) _state = State.StringEscape;
                continue;
            }
            if (_state == State.StringEscape)
            {
                _state = b == (byte)'\\' ? State.Ground : State.String;
                continue;
            }
            if (_state == State.Escape)
            {
                _state = b switch
                {
                    (byte)'[' => State.Csi,
                    (byte)'O' => State.Ss3,
                    (byte)']' or (byte)'P' or (byte)'_' or (byte)'^' or (byte)'X' => State.String,
                    _ => State.Ground
                };
                _csi.Clear();
                if (_state == State.Ground) TrackCharacter(b, !commandRunning, ref submitted);
                continue;
            }
            if (_state == State.Ss3)
            {
                if (!commandRunning && b is (byte)'A' or (byte)'B') _pending = true;
                _state = State.Ground;
                continue;
            }
            if (_state == State.Csi)
            {
                if (b >= 0x40 && b <= 0x7e)
                {
                    submitted |= ProcessCsi(b, !commandRunning);
                    _state = State.Ground;
                    _csi.Clear();
                }
                else if (_csi.Count < 128) _csi.Add(b);
                else { _state = State.Ground; _csi.Clear(); }
                continue;
            }
            if (b == 0x1b) { _state = State.Escape; continue; }
            if (_paste)
            {
                if (b == 0x1b) _state = State.Escape;
                else if (!commandRunning) _pending = true;
                continue;
            }
            TrackCharacter(b, !commandRunning, ref submitted);
        }
        return submitted;
    }

    private void TrackCharacter(int character, bool track, ref bool submitted)
    {
        if (character is 3 or 21) _pending = false; // Ctrl+C, Ctrl+U
        else if (track && character is 13 or 10)
        {
            _pending = false;
            submitted = true;
        }
        else if (track && (character is 9 or 0x7f || character >= 0x20)) _pending = true;
    }

    private bool ProcessCsi(byte final, bool track)
    {
        var sequence = System.Text.Encoding.ASCII.GetString(CollectionsMarshal.AsSpan(_csi));
        if (sequence == "200" && final == (byte)'~') { _paste = true; return false; }
        if (_paste)
        {
            if (sequence == "201" && final == (byte)'~') _paste = false;
            return false;
        }
        if (final == (byte)'_' && TryWin32Key(sequence, out var down, out var character))
        {
            var parts = sequence.Split(';');
            if (down && character != 0)
            {
                var submitted = false;
                TrackCharacter(character, track, ref submitted);
                return submitted;
            }
            if (down && track && parts[0] is "38" or "40") _pending = true;
            return false;
        }
        // Cursor reports, focus, DA, and pure cursor movement are terminal replies or navigation.
        if (final is (byte)'R' or (byte)'I' or (byte)'O' or (byte)'c'
            || (final is (byte)'C' or (byte)'D' or (byte)'H' or (byte)'F')) return false;
        if (final is (byte)'A' or (byte)'B') { if (track) _pending = true; return false; }
        if (final == (byte)'Z') { if (track) _pending = true; } // Shift-Tab
        else if (final == (byte)'~' && track) _pending = true; // history/editing keys; paste start handled above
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
