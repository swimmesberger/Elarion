using System.Globalization;
using System.Text;

namespace Elarion.Generators;

/// <summary>
/// A reader of the schema snapshot's JSON (<c>elarion-sql-schema.json</c>): objects, arrays, strings, numbers, booleans
/// and null, nothing more. An object is a <c>Dictionary&lt;string, object?&gt;</c>, an array a <c>List&lt;object?&gt;</c>, a
/// number a <see cref="double"/>. Shared by the module read scan (ADR-0182) and the SQL generator.
/// </summary>
internal sealed class SnapshotJson {
    private readonly string _text;
    private int _position;

    private SnapshotJson(string text) {
        _text = text;
    }

    public static object? Parse(string text) {
        var reader = new SnapshotJson(text);
        var value = reader.Value();
        reader.Whitespace();
        if (reader._position != text.Length) throw reader.Error("text after the end of the document");

        return value;
    }

    private object? Value() {
        Whitespace();
        if (_position >= _text.Length) throw Error("the document ends early");

        var c = _text[_position];
        switch (c) {
            case '{':
                return Object();
            case '[':
                return Array();
            case '"':
                return String();
            case 't':
                Literal("true");
                return true;
            case 'f':
                Literal("false");
                return false;
            case 'n':
                Literal("null");
                return null;
            default:
                if (c == '-' || char.IsDigit(c)) return Number();

                throw Error("unexpected '" + c + "'");
        }
    }

    private Dictionary<string, object?> Object() {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        _position++;
        Whitespace();
        if (Peek() == '}') {
            _position++;
            return result;
        }

        while (true) {
            Whitespace();
            if (Peek() != '"') throw Error("expected a property name");

            var name = String();
            Whitespace();
            Expect(':');
            result[name] = Value();
            Whitespace();
            if (Peek() == ',') {
                _position++;
                continue;
            }

            Expect('}');
            return result;
        }
    }

    private List<object?> Array() {
        var result = new List<object?>();
        _position++;
        Whitespace();
        if (Peek() == ']') {
            _position++;
            return result;
        }

        while (true) {
            result.Add(Value());
            Whitespace();
            if (Peek() == ',') {
                _position++;
                continue;
            }

            Expect(']');
            return result;
        }
    }

    private string String() {
        _position++;
        var builder = new StringBuilder();
        while (true) {
            if (_position >= _text.Length) throw Error("a string does not end");

            var c = _text[_position++];
            if (c == '"') return builder.ToString();

            if (c != '\\') {
                builder.Append(c);
                continue;
            }

            if (_position >= _text.Length) throw Error("a string does not end");

            var escape = _text[_position++];
            switch (escape) {
                case '"': builder.Append('"'); break;
                case '\\': builder.Append('\\'); break;
                case '/': builder.Append('/'); break;
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'u':
                    if (_position + 4 > _text.Length
                        || !int.TryParse(_text.Substring(_position, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                        throw Error("a \\u escape is malformed");
                    builder.Append((char)code);
                    _position += 4;
                    break;
                default:
                    throw Error("unknown escape '\\" + escape + "'");
            }
        }
    }

    private double Number() {
        var start = _position;
        while (_position < _text.Length && "+-0123456789.eE".IndexOf(_text[_position]) >= 0) _position++;
        if (!double.TryParse(_text.Substring(start, _position - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            throw Error("a number is malformed");

        return value;
    }

    private void Literal(string literal) {
        if (string.CompareOrdinal(_text, _position, literal, 0, literal.Length) != 0) throw Error("unexpected text");

        _position += literal.Length;
    }

    private void Expect(char c) {
        if (Peek() != c) throw Error("expected '" + c + "'");

        _position++;
    }

    private char Peek() => _position < _text.Length ? _text[_position] : '\0';

    public void Whitespace() {
        while (_position < _text.Length && char.IsWhiteSpace(_text[_position])) _position++;
    }

    private FormatException Error(string reason) {
        var line = 1;
        for (var i = 0; i < _position && i < _text.Length; i++)
            if (_text[i] == '\n')
                line++;

        return new FormatException("invalid JSON at line " + line + ": " + reason);
    }
}
