using System.Text;

namespace CWGamingServ;

/// <summary>
/// Optional Worldgroup word wrap, the behaviour MajorMUD and MegaMud were built on:
/// output is wrapped on word boundaries so no line runs past column 79 of an 80-column screen. A word is held until
/// its end is seen; if it would cross the edge, the spaces before it become a CRLF instead.
///  - ANSI colour escapes are zero width and travel with their word; cursor moves (H f A B C D J s u) settle the line
///    first and update the column.
///  - The engine's exit spelling "s \bouth" (space + backspace) is zero width and kept inside the word.
///  - Chat lines are never wrapped: MegaMud's conversation window collects a line by its
///    "Name gossips:" / 'Name says "' shape, so a wrapped gossip lost its second half there.
///  - A single word wider than the screen goes out whole (the terminal wraps it).
/// Off unless CWGAMING_WORD_WRAP=1 (a door that wraps its own output may not want it). Full-screen art
/// (SendAnsiArtAsync) never comes here.
/// One instance per connection; not thread-safe (TelnetClient calls it under its write lock).
/// </summary>
public sealed class WordWrap
{
    public static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("CWGAMING_WORD_WRAP"), "1", StringComparison.Ordinal);

    private static readonly string[] ChatMarks =
    [
        " gossips: ", " auctions: ", " telepaths: ", " gangpaths: ", " broadcasts: ",
        " says \"", " says (to ", " yells \"", "Someone yells ",
    ];

    private const int LineProbe = 63;   // a chat marker is looked for in the first 63 columns

    private readonly int _screen;
    private int _col, _sp, _wvis;
    private readonly StringBuilder _word = new();
    private readonly StringBuilder _esc = new();
    private int _escState;              // 0 none, 1 after ESC, 2 inside CSI
    private readonly StringBuilder _line = new();
    private int _chat;                  // 0 unknown, 1 chat (never wrap), -1 not chat

    public WordWrap(int screenWidth = 80) => _screen = screenWidth is < 20 or > 255 ? 80 : screenWidth;

    /// <summary>The cursor is at the start of a line (another path wrote a newline): column 0, a new line.</summary>
    public void AtLineStart()
    {
        if (_word.Length > 0 || _sp > 0) return;   // a held word belongs to the line being built
        _col = 0;
        ResetLine();
    }

    /// <summary>Wraps <paramref name="text"/>, returning what to send now (held words are always flushed at the end,
    /// so nothing is held back once a write goes on the wire).</summary>
    public string Process(string text)
    {
        var o = new StringBuilder(text.Length + 8);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (_escState != 0)
            {
                _esc.Append(ch);
                if (_escState == 1)
                {
                    if (ch == '[') { _escState = 2; continue; }
                    _escState = 0;                          // two-byte escape: zero width, keeps with the word
                }
                else if (ch < '\x40' || ch > '\x7e')
                {
                    if (_esc.Length < 32) continue;
                    _escState = 0;                          // runaway sequence: stop parsing it
                }
                else _escState = 0;
                if (_escState != 0) continue;

                string seq = _esc.ToString();
                char fin = seq[^1];
                if (seq.Length >= 3 && "HfABCDJsu".IndexOf(fin) >= 0)
                {
                    Release(o);
                    o.Append(seq);
                    if (fin is 'H' or 'f') _col = Param(seq, 1, 1) - 1;
                    else if (fin == 'C') _col += Param(seq, 0, 1);
                    else if (fin == 'D') _col -= Param(seq, 0, 1);
                    else if (fin == 'J') _col = 0;
                    _col = Math.Clamp(_col, 0, _screen - 1);
                }
                else _word.Append(seq);                     // colour etc.: zero width, travels with the word
                continue;
            }

            switch (ch)
            {
                case '\x1b':
                    _escState = 1; _esc.Clear(); _esc.Append(ch);
                    continue;
                case ' ' when i + 1 < text.Length && text[i + 1] == '\b':
                    _word.Append(" \b"); i++;               // "s \bouth": zero width, glued in the word
                    continue;
                case ' ':
                    if (_word.Length > 0) Release(o);
                    _sp++;
                    continue;
                case '\r' or '\n':
                    Release(o); o.Append(ch);
                    if (ch == '\r') _col = 0;
                    ResetLine();
                    continue;
                case '\b':
                    Release(o); o.Append(ch);
                    if (_col > 0) _col--;
                    continue;
                case '\t':
                    Release(o); o.Append(ch);
                    _col = (_col / 8 + 1) * 8;
                    if (_col >= _screen) _col = 0;
                    continue;
                case '\f':
                    Release(o); o.Append(ch); _col = 0; ResetLine();
                    continue;
            }

            _word.Append(ch);
            if (ch >= ' ' && ch != '\x7f') _wvis++;         // bell and friends are zero width
        }
        if (_escState == 0) Release(o);                     // settle; a split escape waits for its end
        return o.ToString();
    }

    private void Release(StringBuilder o)
    {
        int lim = _screen - 1;
        string w = _word.ToString();
        // The chat test sees this word (and the spaces before it) BEFORE the wrap decision: the marker " gossips: "
        // ends in the space after the colon, and 'says "' in the quote that leads the first word. Testing after the
        // decision wrapped a long gossip's first word onto a new line before the line counted as chat, and MegaMud's
        // conversation window then logged "Name gossips:" with no text.
        if (_sp > 0) NoteLine(new string(' ', Math.Min(_sp, 7)));
        if (w.Length > 0) NoteLine(w);
        if (_chat != 1 && _wvis > 0 && _col > 0 && _col + _sp + _wvis > lim)
        {
            o.Append("\r\n"); _col = 0; _sp = 0;
        }
        for (; _sp > 0; _sp--) { o.Append(' '); _col++; }
        if (w.Length > 0) o.Append(w);
        _col += _wvis;
        if (_col >= _screen) _col %= _screen;               // the terminal wrapped it for us
        _word.Clear(); _wvis = 0;
    }

    private void ResetLine() { _line.Clear(); _chat = 0; }

    // The visible text of the line so far (escapes and backspaces folded), for the chat-marker test.
    private void NoteLine(string s)
    {
        if (_chat != 0) return;
        for (int i = 0; i < s.Length && _line.Length < LineProbe; i++)
        {
            char ch = s[i];
            if (ch == '\x1b')
            {
                if (i + 1 < s.Length && s[i + 1] == '[') { i += 2; while (i < s.Length && (s[i] < '\x40' || s[i] > '\x7e')) i++; }
                else i++;
                continue;
            }
            if (ch == '\b') { if (_line.Length > 0) _line.Length--; continue; }
            if (ch >= ' ' && ch != '\x7f') _line.Append(ch);
        }
        string seen = _line.ToString();
        foreach (var m in ChatMarks)
            if (seen.Contains(m, StringComparison.Ordinal)) { _chat = 1; return; }
        if (_line.Length >= LineProbe) _chat = -1;
    }

    private static int Param(string seq, int idx, int dflt)
    {
        int k = 0, v = 0; bool have = false;
        for (int i = 2; i < seq.Length - 1; i++)
        {
            char c = seq[i];
            if (c == ';') { if (k == idx) return have ? v : dflt; k++; v = 0; have = false; continue; }
            if (c is >= '0' and <= '9') { v = v * 10 + (c - '0'); have = true; }
        }
        return k == idx && have ? v : dflt;
    }
}
