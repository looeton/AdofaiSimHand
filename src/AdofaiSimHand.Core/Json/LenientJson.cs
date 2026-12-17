using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AdofaiSimHand.Core.Json
{
    /// <summary>
    /// Minimal zero-dependency JSON parser tolerant of UTF-8 BOM, trailing commas, and single-line comments,
    /// designed for real-world .adofai chart files and community mod JSON configs.
    /// </summary>
    public static class LenientJson
    {
        public static object Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new FormatException("Empty JSON content.");
            var parser = new Parser(text);
            object value = parser.ParseValue();
            return value;
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _pos;

            public Parser(string s)
            {
                _s = s;
                _pos = 0;
                if (_s.Length > 0 && _s[0] == '\uFEFF')
                    _pos = 1;
            }

            private void SkipWhitespaceAndComments()
            {
                while (_pos < _s.Length)
                {
                    char c = _s[_pos];
                    if (char.IsWhiteSpace(c))
                    {
                        _pos++;
                        continue;
                    }
                    if (c == '/' && _pos + 1 < _s.Length && _s[_pos + 1] == '/')
                    {
                        _pos += 2;
                        while (_pos < _s.Length && _s[_pos] != '\n' && _s[_pos] != '\r')
                            _pos++;
                        continue;
                    }
                    if (c == '/' && _pos + 1 < _s.Length && _s[_pos + 1] == '*')
                    {
                        _pos += 2;
                        while (_pos + 1 < _s.Length && !(_s[_pos] == '*' && _s[_pos + 1] == '/'))
                            _pos++;
                        if (_pos + 1 < _s.Length) _pos += 2;
                        continue;
                    }
                    break;
                }
            }

            public object ParseValue()
            {
                SkipWhitespaceAndComments();
                if (_pos >= _s.Length)
                    return null;

                char c = _s[_pos];
                if (c == '{') return ParseObject();
                if (c == '[') return ParseArray();
                if (c == '"') return ParseString();
                if (c == 't' && MatchKeyword("true")) return true;
                if (c == 'f' && MatchKeyword("false")) return false;
                if (c == 'n' && MatchKeyword("null")) return null;
                if (c == '-' || (c >= '0' && c <= '9') || c == '+') return ParseNumber();

                throw new FormatException($"Unexpected character '{c}' at index {_pos}.");
            }

            private bool MatchKeyword(string kw)
            {
                if (_pos + kw.Length > _s.Length) return false;
                for (int i = 0; i < kw.Length; i++)
                {
                    if (_s[_pos + i] != kw[i]) return false;
                }
                _pos += kw.Length;
                return true;
            }

            private Dictionary<string, object> ParseObject()
            {
                var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                _pos++; // '{'
                while (true)
                {
                    SkipWhitespaceAndComments();
                    if (_pos >= _s.Length) break;
                    if (_s[_pos] == '}')
                    {
                        _pos++;
                        break;
                    }
                    if (_s[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    string key = _s[_pos] == '"' ? ParseString() : ParseBareKey();
                    SkipWhitespaceAndComments();
                    if (_pos < _s.Length && _s[_pos] == ':')
                        _pos++;
                    object val = ParseValue();
                    dict[key] = val;
                    SkipWhitespaceAndComments();
                    if (_pos < _s.Length && _s[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    if (_pos < _s.Length && _s[_pos] == '}')
                    {
                        _pos++;
                        break;
                    }
                }
                return dict;
            }

            private List<object> ParseArray()
            {
                var list = new List<object>();
                _pos++; // '['
                while (true)
                {
                    SkipWhitespaceAndComments();
                    if (_pos >= _s.Length) break;
                    if (_s[_pos] == ']')
                    {
                        _pos++;
                        break;
                    }
                    if (_s[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    list.Add(ParseValue());
                    SkipWhitespaceAndComments();
                    if (_pos < _s.Length && _s[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    if (_pos < _s.Length && _s[_pos] == ']')
                    {
                        _pos++;
                        break;
                    }
                }
                return list;
            }

            private string ParseBareKey()
            {
                int start = _pos;
                while (_pos < _s.Length && _s[_pos] != ':' && !char.IsWhiteSpace(_s[_pos]))
                    _pos++;
                return _s.Substring(start, _pos - start);
            }

            private string ParseString()
            {
                _pos++; // '"'
                var sb = new StringBuilder();
                while (_pos < _s.Length)
                {
                    char c = _s[_pos++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\' && _pos < _s.Length)
                    {
                        char esc = _s[_pos++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_pos + 4 <= _s.Length)
                                {
                                    string hex = _s.Substring(_pos, 4);
                                    if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                        sb.Append((char)code);
                                    _pos += 4;
                                }
                                break;
                            default:
                                sb.Append(esc);
                                break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }

            private double ParseNumber()
            {
                int start = _pos;
                if (_s[_pos] == '-' || _s[_pos] == '+') _pos++;
                while (_pos < _s.Length)
                {
                    char c = _s[_pos];
                    if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-')
                        _pos++;
                    else
                        break;
                }
                string token = _s.Substring(start, _pos - start);
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    return d;
                throw new FormatException($"Invalid number '{token}' at index {start}.");
            }
        }
    }
}
