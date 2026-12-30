using System.Globalization;
using System.Text;
using MiniRust.Diagnostics;

namespace MiniRust.Syntax;

/// <summary>
/// 词法分析器。含 Go 风格自动分号插入（ASI）：
/// 换行处若"上一行的最后一个真实 token"属于 EndsStatement 集合，则插入虚拟 ';'（Kind=Semi, IsInjected=true）。
/// 详见 docs/DESIGN.md §2.6。
/// </summary>
public sealed class Lexer
{
    private readonly string _src;
    private readonly DiagnosticBag _diags;
    private int _pos;

    public Lexer(string src, DiagnosticBag diags)
    {
        _src = src;
        _diags = diags;
    }

    /// <summary>
    /// 扫到的注释区间（行注释 + 块注释）。语法树里不留注释，这张表给 LSP 的
    /// hover / 折叠 / 将来的格式化器用。
    /// </summary>
    public List<SourceSpan> Comments { get; } = new();

    // ── 自动分号插入规则 ──────────────────────────────────────────────
    // 行尾是这些 token 时，换行处补一个 ';'
    public static bool EndsStatement(TokenKind k) => k switch
    {
        TokenKind.IntLit or TokenKind.FloatLit or TokenKind.StringLit or TokenKind.CharLit => true,
        TokenKind.Ident => true,
        TokenKind.KwTrue or TokenKind.KwFalse or TokenKind.KwSelf => true,
        TokenKind.KwBreak or TokenKind.KwContinue or TokenKind.KwReturn => true,
        TokenKind.KwU8 or TokenKind.KwI32 or TokenKind.KwI64
            or TokenKind.KwF64 or TokenKind.KwString or TokenKind.KwBool => true,
        TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace => true,
        _ => false,
    };

    public List<Token> Lex()
    {
        var tokens = new List<Token>();
        var last = TokenKind.Eof;   // 上一个真实 token 的种类

        while (true)
        {
            var sawNewline = SkipTrivia();

            if (AtEnd)
            {
                // 文件结尾等价于行尾：最后一个 token 若需要终止符，就在这里补分号（Go 同款）
                if (EndsStatement(last))
                    tokens.Add(new Token(TokenKind.Semi, ";", new SourceSpan(_src.Length, _src.Length), true));
                tokens.Add(new Token(TokenKind.Eof, "", new SourceSpan(_src.Length, _src.Length)));
                return tokens;
            }

            // 换行处插入虚拟分号；若紧跟手写的 ';' 则不插，避免重复
            if (sawNewline && EndsStatement(last) && Peek() != ';')
            {
                tokens.Add(new Token(TokenKind.Semi, ";", new SourceSpan(_pos, _pos), true));
                last = TokenKind.Semi;   // 连续空行不再重复插
            }

            var start = _pos;
            var kind = ScanToken();
            if (kind is null) continue;   // 无法识别的字符已被报告，跳过
            if (kind == TokenKind.Semi)
            {
                last = TokenKind.Semi;
            }
            else
            {
                last = kind.Value;
            }
            tokens.Add(new Token(kind.Value, _src[start.._pos], new SourceSpan(start, _pos)));
        }
    }

    // ── 字符游标 ──────────────────────────────────────────────────────
    private bool AtEnd => _pos >= _src.Length;

    private char Peek(int n = 0) => _pos + n < _src.Length ? _src[_pos + n] : '\0';

    private char Advance() => _src[_pos++];

    private bool Match(char c)
    {
        if (AtEnd || _src[_pos] != c) return false;
        _pos++;
        return true;
    }

    // ── 空白与注释 ────────────────────────────────────────────────────
    private bool SkipTrivia()
    {
        var sawNewline = false;
        while (!AtEnd)
        {
            var c = Peek();
            if (c == '\n') { sawNewline = true; _pos++; }
            else if (c == ' ' || c == '\t' || c == '\r') { _pos++; }
            else if (c == '/' && Peek(1) == '/')
            {
                var commentStart = _pos;
                while (!AtEnd && Peek() != '\n') _pos++;
                Comments.Add(new SourceSpan(commentStart, _pos));
            }
            else if (c == '/' && Peek(1) == '*')
            {
                var start = _pos;
                _pos += 2;
                var closed = false;
                while (!AtEnd)
                {
                    if (Peek() == '*' && Peek(1) == '/') { _pos += 2; closed = true; break; }
                    if (Peek() == '\n') sawNewline = true;   // 注释里的换行同样结束一行（Go 行为）
                    _pos++;
                }
                Comments.Add(new SourceSpan(start, _pos));
                if (!closed) _diags.Error("E0002", "块注释缺少结束的 '*/'", new SourceSpan(start, _src.Length));
            }
            else break;
        }
        return sawNewline;
    }

    // ── 单 token 扫描 ─────────────────────────────────────────────────
    private TokenKind? ScanToken()
    {
        var c = Advance();
        switch (c)
        {
            case '(': return TokenKind.LParen;
            case ')': return TokenKind.RParen;
            case '[': return TokenKind.LBracket;
            case ']': return TokenKind.RBracket;
            case '{': return TokenKind.LBrace;
            case '}': return TokenKind.RBrace;
            case ',': return TokenKind.Comma;
            case ';': return TokenKind.Semi;
            case ':': return TokenKind.Colon;
            case '.': return Match('.') ? (Match('=') ? TokenKind.DotDotEq : TokenKind.DotDot) : TokenKind.Dot;
            case '+': return Match('=') ? TokenKind.PlusEq : TokenKind.Plus;
            case '-': return Match('>') ? TokenKind.ThinArrow : Match('=') ? TokenKind.MinusEq : TokenKind.Minus;
            case '*': return Match('=') ? TokenKind.StarEq : TokenKind.Star;
            case '/': return Match('=') ? TokenKind.SlashEq : TokenKind.Slash;
            case '%': return Match('=') ? TokenKind.PercentEq : TokenKind.Percent;
            case '=': return Match('=') ? TokenKind.EqEq : Match('>') ? TokenKind.FatArrow : TokenKind.Assign;
            case '!': return Match('=') ? TokenKind.BangEq : TokenKind.Bang;
            case '<':
                if (Match('<')) return Match('=') ? TokenKind.ShlEq : TokenKind.Shl;
                return Match('=') ? TokenKind.LtEq : TokenKind.Lt;
            case '>':
                if (Match('>')) return Match('=') ? TokenKind.ShrEq : TokenKind.Shr;
                return Match('=') ? TokenKind.GtEq : TokenKind.Gt;
            case '&': return Match('&') ? TokenKind.AndAnd : TokenKind.Amp;
            case '|': return Match('|') ? TokenKind.OrOr : TokenKind.Pipe;
            case '^': return TokenKind.Caret;
            case '"': return ScanString();
            case '\'': return ScanChar();
            default:
                if (char.IsAsciiDigit(c)) return ScanNumber();
                if (IsIdentStart(c)) return ScanIdent();
                _diags.Error("E0001", $"无法识别的字符 '{c}'", new SourceSpan(_pos - 1, _pos));
                return null;
        }
    }

    private static bool IsIdentStart(char c) => c == '_' || char.IsAsciiLetter(c);
    private static bool IsIdentPart(char c) => c == '_' || char.IsAsciiLetterOrDigit(c);
    private static bool IsHexDigit(char c) => char.IsAsciiHexDigit(c);

    private TokenKind ScanIdent()
    {
        var start = _pos - 1;   // 首个标识符字符已被 Advance 消费
        while (!AtEnd && IsIdentPart(Peek())) _pos++;
        var word = _src[start.._pos];
        return Keywords.TryGetValue(word, out var kind) ? kind : TokenKind.Ident;
    }

    private TokenKind ScanNumber()
    {
        // 首位数字已被 Advance 消费
        var first = _src[_pos - 1];
        if (first == '0' && !AtEnd && "xXbBoO".Contains(Peek()))
        {
            var prefix = char.ToLowerInvariant(Advance());
            var digits = 0;
            while (!AtEnd && (IsHexDigit(Peek()) || Peek() == '_'))
            {
                var c = Peek();
                if (c != '_')
                {
                    var ok = prefix switch
                    {
                        'b' => c is '0' or '1',
                        'o' => c is >= '0' and <= '7',
                        _ => true,
                    };
                    if (!ok)
                    {
                        _diags.Error("E0003", $"0{prefix} 字面量中出现非法数字 '{c}'", new SourceSpan(_pos, _pos + 1));
                        while (!AtEnd && (IsHexDigit(Peek()) || Peek() == '_')) _pos++;
                        return TokenKind.IntLit;
                    }
                    digits++;
                }
                _pos++;
            }
            if (digits == 0)
                _diags.Error("E0004", $"0{prefix} 字面量缺少数字", new SourceSpan(_pos - 2, _pos));
            return TokenKind.IntLit;
        }

        ScanDigits();

        // 只有 "数字 . 数字" 才是浮点：所以 1..2 仍是 INT DOTDOT INT，1.foo 仍是 INT DOT IDENT
        if (!AtEnd && Peek() == '.' && char.IsAsciiDigit(Peek(1)))
        {
            _pos++;                       // '.'
            ScanDigits();
            ScanExponent();
            return TokenKind.FloatLit;
        }
        if (!AtEnd && (Peek() == 'e' || Peek() == 'E'))
        {
            var save = _pos;
            if (ScanExponent()) return TokenKind.FloatLit;
            _pos = save;                  // '1e' 这种退化成 整数 + 标识符
        }
        return TokenKind.IntLit;
    }

    private void ScanDigits()
    {
        while (!AtEnd && (char.IsAsciiDigit(Peek()) || Peek() == '_')) _pos++;
    }

    private bool ScanExponent()
    {
        if (AtEnd || (Peek() != 'e' && Peek() != 'E')) return false;
        var save = _pos;
        _pos++;
        if (!AtEnd && (Peek() == '+' || Peek() == '-')) _pos++;
        if (!AtEnd && char.IsAsciiDigit(Peek())) { ScanDigits(); return true; }
        _pos = save;
        return false;
    }

    // ── 字符字面量（'a' / '\n' / '\x41' / '\u{4E2D}' / '中'）──────────
    // 语言里**没有 char 类型**：字符字面量就是整数字面量，值是它的码点。
    // 所以 'a'（97）能放进 u8 / i32 / i64，'中'（20013）只能放进 i32 / i64。

    private TokenKind ScanChar()
    {
        var start = _pos - 1;   // 开头的单引号

        if (AtEnd || Peek() == '\n')
        {
            _diags.Error("E0008", "字符字面量没有结束的单引号", new SourceSpan(start, _pos));
            return TokenKind.CharLit;
        }

        if (Peek() == '\'')
        {
            _pos++;
            _diags.Error("E0008", "字符字面量不能为空", new SourceSpan(start, _pos),
                "空字符请写 '\\0'");
            return TokenKind.CharLit;
        }

        ReadCharCodePoint(start);

        if (!AtEnd && Peek() == '\'')
        {
            _pos++;
            return TokenKind.CharLit;
        }

        if (AtEnd || Peek() == '\n')
        {
            _diags.Error("E0008", "字符字面量没有结束的单引号", new SourceSpan(start, _pos));
            return TokenKind.CharLit;
        }

        // 多余内容：吃掉直到下一个单引号或行尾，报一条
        while (!AtEnd && Peek() != '\'' && Peek() != '\n') _pos++;
        if (!AtEnd && Peek() == '\'') _pos++;
        _diags.Error("E0008", "字符字面量只能包含一个字符", new SourceSpan(start, _pos));
        return TokenKind.CharLit;
    }

    /// <summary>读一个字符（或一个转义序列）。返回码点；出错时已报诊断。</summary>
    private long ReadCharCodePoint(int start)
    {
        var c = Advance();

        if (c == '\\') return ReadCharEscape(start);

        // 补充平面（如 '😀' = U+1F600）在 .NET 字符串里是两个 char，要一起吃掉
        if (char.IsHighSurrogate(c) && !AtEnd && char.IsLowSurrogate(Peek()))
            return char.ConvertToUtf32(c, Advance());

        if (char.IsSurrogate(c))
        {
            _diags.Error("E0009", "字符字面量里是孤立的代理项，不是合法字符",
                new SourceSpan(start, _pos));
            return 0;
        }

        return c;
    }

    private long ReadCharEscape(int start)
    {
        if (AtEnd)
        {
            _diags.Error("E0008", "字符字面量没有结束的单引号", new SourceSpan(start, _pos));
            return 0;
        }

        var e = Advance();
        switch (e)
        {
            case 'n': return '\n';
            case 'r': return '\r';
            case 't': return '\t';
            case '\\': return '\\';
            case '\'': return '\'';
            case '"': return '"';
            case '0': return '\0';
            case 'x':
            {
                var v = 0L;
                for (var i = 0; i < 2; i++)
                {
                    if (AtEnd || !IsHexDigit(Peek()))
                    {
                        _diags.Error("E0005", "\\x 后必须跟两位十六进制数字",
                            new SourceSpan(Math.Max(start, _pos - 2), _pos));
                        return 0;
                    }
                    v = v * 16 + HexValue(Advance());
                }
                return v;
            }
            case 'u':
            {
                if (AtEnd || Peek() != '{')
                {
                    _diags.Error("E0009", "\\u 之后要写 {XXXX}，例如 '\\u{4E2D}'",
                        new SourceSpan(Math.Max(start, _pos - 2), _pos));
                    return 0;
                }
                _pos++;                                  // '{'
                var v = 0L;
                var digits = 0;
                while (!AtEnd && IsHexDigit(Peek())) { v = v * 16 + HexValue(Advance()); digits++; }

                if (AtEnd || Peek() != '}')
                {
                    _diags.Error("E0009", "\\u{...} 缺少右花括号", new SourceSpan(start, _pos));
                    return 0;
                }
                _pos++;                                  // '}'

                if (digits == 0 || digits > 6)
                    _diags.Error("E0009", "\\u{...} 里要写 1 到 6 位十六进制数字", new SourceSpan(start, _pos));
                else if (v > 0x10FFFF || (v >= 0xD800 && v <= 0xDFFF))
                    _diags.Error("E0009", $"U+{v:X} 不是合法的 Unicode 码点", new SourceSpan(start, _pos));
                return v;
            }
            default:
                _diags.Error("E0006", $"未知的转义序列 '\\{e}'",
                    new SourceSpan(Math.Max(start, _pos - 2), _pos));
                return 0;
        }
    }

    private static int HexValue(char c)
        => c is >= '0' and <= '9' ? c - '0' : (char.ToLowerInvariant(c) - 'a' + 10);

    private TokenKind ScanString()
    {
        var start = _pos - 1;   // 开头的引号
        while (!AtEnd)
        {
            var c = Advance();
            if (c == '"') return TokenKind.StringLit;
            if (c == '\n') break;
            if (c != '\\') continue;
            if (AtEnd) break;
            var e = Advance();
            switch (e)
            {
                case 'n': case 'r': case 't': case '\\': case '"': case '\'': case '0':
                    break;
                case 'x':
                    for (var i = 0; i < 2; i++)
                    {
                        if (!AtEnd && IsHexDigit(Peek())) _pos++;
                        else
                        {
                            _diags.Error("E0005", "\\x 后必须跟两位十六进制数字", new SourceSpan(Math.Max(start, _pos - 2), _pos));
                            break;
                        }
                    }
                    break;
                default:
                    _diags.Error("E0006", $"未知的转义序列 '\\{e}'", new SourceSpan(Math.Max(start, _pos - 2), _pos));
                    break;
            }
        }
        _diags.Error("E0007", "字符串缺少结束的 '\"'", new SourceSpan(start, Math.Max(start + 1, _pos)));
        return TokenKind.StringLit;
    }

    // ── 字面量解码（供 parser / 后续阶段使用）──────────────────────────
    /// <summary>把字符字面量的原始文本（含单引号）解成码点。格式错误时返回 0（lexer 已经报过了）。</summary>
    public static long DecodeCharLiteral(string raw)
    {
        if (raw.Length < 3 || raw[0] != '\'' || raw[^1] != '\'') return 0;

        var body = raw[1..^1];
        if (body.Length == 0) return 0;

        if (body[0] != '\\')
        {
            // 普通字符：可能是代理对（补充平面）
            if (body.Length == 1) return char.IsSurrogate(body[0]) ? 0 : body[0];
            if (body.Length == 2 && char.IsHighSurrogate(body[0]) && char.IsLowSurrogate(body[1]))
                return char.ConvertToUtf32(body[0], body[1]);
            return 0;
        }

        if (body.Length < 2) return 0;

        switch (body[1])
        {
            case 'n': return '\n';
            case 'r': return '\r';
            case 't': return '\t';
            case '\\': return '\\';
            case '\'': return '\'';
            case '"': return '"';
            case '0': return '\0';
            case 'x':
                return body.Length == 4
                    ? Convert.ToInt64(body[2..4], 16)
                    : 0;
            case 'u':
            {
                if (body.Length < 5 || body[2] != '{' || body[^1] != '}') return 0;
                var hex = body[3..^1];
                return hex.Length is >= 1 and <= 6 && long.TryParse(hex,
                    System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : 0;
            }
            default: return 0;
        }
    }

    public static string DecodeStringLiteral(string raw)
    {
        if (raw.Length < 2) return "";
        var end = raw.Length - 1;
        if (raw[^1] != '"') end = raw.Length;   // 未正确结束的字符串
        var sb = new StringBuilder();
        for (var i = 1; i < end; i++)
        {
            var c = raw[i];
            if (c != '\\' || i + 1 >= end) { sb.Append(c); continue; }
            var e = raw[++i];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case '\\': sb.Append('\\'); break;
                case '"': sb.Append('"'); break;
                case '\'': sb.Append('\''); break;
                case '0': sb.Append('\0'); break;
                case 'x':
                    if (i + 2 < end && IsHexDigit(raw[i + 1]) && IsHexDigit(raw[i + 2]))
                    {
                        sb.Append((char)Convert.ToInt32(raw.Substring(i + 1, 2), 16));
                        i += 2;
                    }
                    break;
                default: sb.Append('\\').Append(e); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>解析整数字面量（支持 _ 分隔与 0x/0b/0o 前缀）。</summary>
    public static bool TryParseIntLiteral(string text, out long value)
    {
        var clean = text.Replace("_", "");
        if (clean.Length > 2 && clean[0] == '0')
        {
            var prefix = char.ToLowerInvariant(clean[1]);
            if (prefix is 'x' or 'b' or 'o')
            {
                var radix = prefix switch { 'x' => 16, 'b' => 2, _ => 8 };
                try
                {
                    value = Convert.ToInt64(clean[2..], radix);
                    return true;
                }
                catch (Exception)
                {
                    value = 0;
                    return false;
                }
            }
        }
        return long.TryParse(clean, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseFloatLiteral(string text, out double value)
    {
        var clean = text.Replace("_", "");
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    // ── 关键字表 ──────────────────────────────────────────────────────
    private static readonly Dictionary<string, TokenKind> Keywords = new()
    {
        ["fn"] = TokenKind.KwFn,
        ["let"] = TokenKind.KwLet,
        ["struct"] = TokenKind.KwStruct,
        ["trait"] = TokenKind.KwTrait,
        ["impl"] = TokenKind.KwImpl,
        ["for"] = TokenKind.KwFor,
        ["if"] = TokenKind.KwIf,
        ["else"] = TokenKind.KwElse,
        ["return"] = TokenKind.KwReturn,
        ["break"] = TokenKind.KwBreak,
        ["continue"] = TokenKind.KwContinue,
        ["self"] = TokenKind.KwSelf,
        ["true"] = TokenKind.KwTrue,
        ["false"] = TokenKind.KwFalse,
        ["is"] = TokenKind.KwIs,
        ["as"] = TokenKind.KwAs,
        ["dyn"] = TokenKind.KwDyn,
        ["u8"] = TokenKind.KwU8,
        ["i32"] = TokenKind.KwI32,
        ["i64"] = TokenKind.KwI64,
        ["f64"] = TokenKind.KwF64,
        ["string"] = TokenKind.KwString,
        ["bool"] = TokenKind.KwBool,
    };
}
