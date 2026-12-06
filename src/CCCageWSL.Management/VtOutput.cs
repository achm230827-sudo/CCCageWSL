using System.Text;

namespace CCCageWSL.Management;

public sealed class VtOutput
{
    private enum State { Text, Escape, Intermediate, ControlString, StringEscape, Csi, InvalidCsi }
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder parameters = new();
    private State state;

    public string Filter(byte[] bytes, bool flush = false)
    {
        var characters = new char[bytes.Length + 2];
        int length = decoder.GetChars(bytes, characters, flush);
        var output = new StringBuilder(length);
        foreach (char value in characters.AsSpan(0, length))
        {
            switch (state)
            {
                case State.Text:
                    if (value == '\u001b') state = State.Escape;
                    else if (value is '\u0090' or '\u0098' or '\u009d' or '\u009e' or '\u009f') state = State.ControlString;
                    else if (!char.IsControl(value) || value is '\b' or '\t' or '\n' or '\r') output.Append(value);
                    break;
                case State.Escape:
                    state = State.Text;
                    if (value == '[')
                    {
                        parameters.Clear();
                        state = State.Csi;
                    }
                    else if (value is ']' or 'P' or 'X' or '^' or '_') state = State.ControlString;
                    else if (value is >= '\u0020' and <= '\u002f') state = State.Intermediate;
                    else if (value == '\u001b') state = State.Escape;
                    else if (value is '7' or '8' or 'D' or 'E' or 'H' or 'M') output.Append('\u001b').Append(value);
                    break;
                case State.Intermediate:
                    if (value is not (>= '\u0020' and <= '\u002f'))
                        state = value == '\u001b' ? State.Escape : State.Text;
                    break;
                case State.ControlString:
                    if (value is '\a' or '\u009c') state = State.Text;
                    else if (value == '\u001b') state = State.StringEscape;
                    break;
                case State.StringEscape:
                    state = value is '\\' or '\a' or '\u009c' ? State.Text
                        : value == '\u001b' ? State.StringEscape : State.ControlString;
                    break;
                case State.Csi:
                    if (value is >= '\u0040' and <= '\u007e')
                    {
                        string arguments = parameters.ToString();
                        if (IsDisplayCommand(value, arguments)) output.Append("\u001b[").Append(arguments).Append(value);
                        state = State.Text;
                    }
                    else if (value == '\u001b') state = State.Escape;
                    else if (value is >= '\u0030' and <= '\u003f' && parameters.Length < 96) parameters.Append(value);
                    else state = State.InvalidCsi;
                    break;
                case State.InvalidCsi:
                    if (value == '\u001b') state = State.Escape;
                    else if (value is >= '\u0040' and <= '\u007e') state = State.Text;
                    break;
            }
        }
        return output.ToString();
    }

    private static bool IsDisplayCommand(char command, string arguments)
    {
        if (command is 'h' or 'l')
        {
            return arguments.StartsWith('?') && arguments[1..].Split(';').All(mode =>
                mode is "1" or "7" or "12" or "25" or "47" or "1047" or "1048" or "1049" or "2004");
        }
        return "ABCDEFGHJKLMPSTXZadefgmnrsu".Contains(command)
            && arguments.All(character => char.IsAsciiDigit(character) || character is ';' or ':');
    }
}
