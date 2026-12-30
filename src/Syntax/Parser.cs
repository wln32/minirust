using MiniRust.Diagnostics;

namespace MiniRust.Syntax;

/// <summary>
/// 递归下降 + Pratt 表达式解析。文法见 docs/DESIGN.md §3，优先级见 §4。
/// 所有恢复路径都保证至少前进一个 token，不会死循环。
/// </summary>
public sealed class Parser
{
    private readonly List<Token> _toks;
    private readonly DiagnosticBag _diags;
    private int _p;

    // 条件位置禁止把 "IDENT {" 解析成 struct 字面量（'{' 归代码块）。见 DESIGN.md §3.1
    private bool _allowStructLit = true;

    public Parser(List<Token> tokens, DiagnosticBag diags)
    {
        _toks = tokens;
        _diags = diags;
    }

    // ── 游标 ──────────────────────────────────────────────────────────
    private Token Cur => _toks[_p];

    private Token Peek(int n = 1) => _toks[Math.Min(_p + n, _toks.Count - 1)];

    private bool At(TokenKind k) => Cur.Kind == k;

    private Token Advance()
    {
        var t = _toks[_p];
        if (_p < _toks.Count - 1) _p++;
        return t;
    }

    private bool Match(TokenKind k)
    {
        if (!At(k)) return false;
        Advance();
        return true;
    }

    private Token Expect(TokenKind k, string what)
    {
        if (At(k)) return Advance();
        Error("E0100", $"期望{what}，实际是 {Cur.Describe()}", Cur.Span, AsiHint(Cur));
        return Cur;
    }

    /// <summary>当"意外 token"其实是 ASI 插入的虚拟分号时，给出针对性提示。</summary>
    private static string? AsiHint(Token t) => t.Kind == TokenKind.Semi && t.IsInjected
        ? "上一行行尾触发了自动分号插入（ASI）：'{' 之类的符号必须写在上一行末尾，例如 'if x > 0 {'、'} else {'"
        : null;

    /// <summary>语句位置出现这些关键字，说明当前块已经越界，应退回外层同步。</summary>
    private bool AtDeclarationStart() => Cur.Kind switch
    {
        TokenKind.KwStruct or TokenKind.KwTrait or TokenKind.KwImpl => true,
        TokenKind.KwFn => Peek().Kind == TokenKind.Ident,   // fn + 名字 = 声明；fn( = 闭包
        _ => false,
    };

    private void Error(string code, string message, SourceSpan span, string? hint = null)
        => _diags.Error(code, message, span, hint);

    /// <summary>从上一次消费的 token 结尾取 span 终点。</summary>
    private SourceSpan From(int start) => new(start, _toks[Math.Max(0, _p - 1)].Span.End);

    private T Sp<T>(T node, int start) where T : Node
    {
        node.Span = From(start);
        return node;
    }

    private void SkipSemis()
    {
        while (At(TokenKind.Semi)) Advance();
    }

    // ── 顶层 ──────────────────────────────────────────────────────────
    public Program ParseProgram()
    {
        var start = Cur.Span.Start;
        var decls = new List<Decl>();
        SkipSemis();
        while (!At(TokenKind.Eof))
        {
            var before = _p;
            switch (Cur.Kind)
            {
                case TokenKind.KwFn: decls.Add(ParseFnDecl()); break;
                case TokenKind.KwStruct: decls.Add(ParseStructDecl()); break;
                case TokenKind.KwTrait: decls.Add(ParseTraitDecl()); break;
                case TokenKind.KwImpl: decls.Add(ParseImplDecl()); break;
                default:
                    Error("E0101", $"顶层只能是 fn / struct / trait / impl，实际是 {Cur.Describe()}", Cur.Span);
                    Advance();
                    // 跳过这一段垃圾，直到下一个顶层关键字或文件结尾
                    while (!At(TokenKind.Eof) && !At(TokenKind.KwFn) && !At(TokenKind.KwStruct)
                           && !At(TokenKind.KwTrait) && !At(TokenKind.KwImpl)) Advance();
                    break;
            }
            SkipSemis();
            if (_p == before) Advance();
        }
        return Sp(new Program(decls), start);
    }

    private FnDecl ParseFnDecl()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'fn'
        var nameTok = Expect(TokenKind.Ident, "函数名");
        var parameters = ParseParamList();
        var ret = At(TokenKind.ThinArrow) ? ParseReturnType() : null;
        var body = ParseBlock();
        return Sp(new FnDecl(nameTok.Text, parameters, ret, body) { NameSpan = nameTok.Span }, start);
    }

    private TypeRef ParseReturnType()
    {
        Expect(TokenKind.ThinArrow, " '->'");
        return ParseType();
    }

    private List<Param> ParseParamList()
    {
        var list = new List<Param>();
        Expect(TokenKind.LParen, " '('");
        while (!At(TokenKind.RParen) && !At(TokenKind.Eof))
        {
            var before = _p;
            if (At(TokenKind.KwSelf))
            {
                var selfTok = Advance();
                list.Add(Sp(new Param("self", null), selfTok.Span.Start));
            }
            else
            {
                var nameTok = Expect(TokenKind.Ident, "参数名");
                Expect(TokenKind.Colon, " ':'");
                var ty = ParseType();
                list.Add(Sp(new Param(nameTok.Text, ty), nameTok.Span.Start));
            }
            if (!Match(TokenKind.Comma)) break;
            if (_p == before) Advance();
        }
        Expect(TokenKind.RParen, " ')'");
        return list;
    }

    private StructDecl ParseStructDecl()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'struct'
        var structNameTok = Expect(TokenKind.Ident, "结构体名");
        Expect(TokenKind.LBrace, " '{'");
        var fields = new List<FieldDecl>();
        SkipSemis();
        while (!At(TokenKind.RBrace) && !At(TokenKind.Eof))
        {
            var before = _p;
            var nameTok = Expect(TokenKind.Ident, "字段名");
            Expect(TokenKind.Colon, " ':'");
            var ty = ParseType();
            fields.Add(Sp(new FieldDecl(nameTok.Text, ty), nameTok.Span.Start));
            // 字段分隔符只有 ';'：显式写，或由 ASI 在换行处补
            if (!At(TokenKind.RBrace) && !At(TokenKind.Eof) && !Match(TokenKind.Semi))
                Error("E0102", $"字段之间需要 ';'（换行可自动补），实际是 {Cur.Describe()}", Cur.Span);
            SkipSemis();
            if (_p == before) Advance();
        }
        Expect(TokenKind.RBrace, " '}'");
        return Sp(new StructDecl(structNameTok.Text, fields) { NameSpan = structNameTok.Span }, start);
    }

    private TraitDecl ParseTraitDecl()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'trait'
        var traitNameTok = Expect(TokenKind.Ident, "trait 名");
        Expect(TokenKind.LBrace, " '{'");
        var items = new List<TraitItem>();
        SkipSemis();
        while (!At(TokenKind.RBrace) && !At(TokenKind.Eof))
        {
            var before = _p;
            if (!At(TokenKind.KwFn))
            {
                Error("E0103", $"trait 体内只能写 fn，实际是 {Cur.Describe()}", Cur.Span);
                Advance();
                continue;
            }
            var itemStart = Cur.Span.Start;
            Advance();                                 // 'fn'
            var itemNameTok = Expect(TokenKind.Ident, "方法名");
            var parameters = ParseParamList();
            var ret = At(TokenKind.ThinArrow) ? ParseReturnType() : null;
            var body = At(TokenKind.LBrace) ? ParseBlock() : null;
            items.Add(Sp(new TraitItem(itemNameTok.Text, parameters, ret, body) { NameSpan = itemNameTok.Span }, itemStart));
            SkipSemis();
            if (_p == before) Advance();
        }
        Expect(TokenKind.RBrace, " '}'");
        return Sp(new TraitDecl(traitNameTok.Text, items) { NameSpan = traitNameTok.Span }, start);
    }

    private ImplDecl ParseImplDecl()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'impl'
        var traitNameTok = Expect(TokenKind.Ident, "trait 名");
        Expect(TokenKind.KwFor, " 'for'");
        var targetType = ParseType();                  // 完整类型：i32 / Point / [i32] / [i32; 5] / …
        Expect(TokenKind.LBrace, " '{'");
        var fns = new List<FnDecl>();
        SkipSemis();
        while (!At(TokenKind.RBrace) && !At(TokenKind.Eof))
        {
            var before = _p;
            if (At(TokenKind.KwFn)) fns.Add(ParseFnDecl());
            else { Error("E0104", $"impl 体内只能写 fn，实际是 {Cur.Describe()}", Cur.Span); Advance(); }
            SkipSemis();
            if (_p == before) Advance();
        }
        Expect(TokenKind.RBrace, " '}'");
        return Sp(new ImplDecl(traitNameTok.Text, targetType, fns) { TraitNameSpan = traitNameTok.Span }, start);
    }

    // ── 类型 ──────────────────────────────────────────────────────────
    private TypeRef ParseType()
    {
        var start = Cur.Span.Start;
        switch (Cur.Kind)
        {
            case TokenKind.KwU8 or TokenKind.KwI32 or TokenKind.KwI64
                 or TokenKind.KwF64 or TokenKind.KwString or TokenKind.KwBool:
            {
                var tok = Advance();
                return Sp(new PrimitiveTypeRef(tok.Kind), start);
            }
            case TokenKind.LBracket:
            {
                Advance();                             // '['
                var element = ParseType();             // [T] 切片 / [T; N] 定长数组
                if (Match(TokenKind.Semi))
                {
                    var lenTok = Expect(TokenKind.IntLit, "数组长度（整数字面量）");
                    var len = 0L;
                    if (lenTok.Kind == TokenKind.IntLit && !Lexer.TryParseIntLiteral(lenTok.Text, out len))
                        Error("E0105", $"数组长度不是合法整数: '{lenTok.Text}'", lenTok.Span);
                    Expect(TokenKind.RBracket, " ']'");
                    return Sp(new ArrayTypeRef(len, element), start);
                }
                Expect(TokenKind.RBracket, " ']'");
                return Sp(new SliceTypeRef(element), start);
            }
            case TokenKind.KwFn:
            {
                Advance();                             // 'fn'
                Expect(TokenKind.LParen, " '('");
                var ps = new List<TypeRef>();
                while (!At(TokenKind.RParen) && !At(TokenKind.Eof))
                {
                    var before = _p;
                    ps.Add(ParseType());
                    if (!Match(TokenKind.Comma)) break;
                    if (_p == before) Advance();
                }
                Expect(TokenKind.RParen, " ')'");
                var ret = At(TokenKind.ThinArrow) ? ParseReturnType() : null;
                return Sp(new FnTypeRef(ps, ret), start);
            }
            case TokenKind.KwDyn:
            {
                Advance();                             // 'dyn'
                var dynNameTok = Expect(TokenKind.Ident, "trait 名");
                return Sp(new DynTypeRef(dynNameTok.Text) { TraitNameSpan = dynNameTok.Span }, start);
            }
            case TokenKind.Ident:
                return Sp(new NamedTypeRef(Advance().Text), start);
            default:
                Error("E0106", $"此处需要一个类型，实际是 {Cur.Describe()}", Cur.Span);
                return Sp(new ErrorTypeRef(), start);
        }
    }

    // ── 语句 ──────────────────────────────────────────────────────────
    private BlockStmt ParseBlock()
    {
        var start = Cur.Span.Start;
        Expect(TokenKind.LBrace, " '{'");
        var stmts = new List<Stmt>();
        SkipSemis();
        while (!At(TokenKind.RBrace) && !At(TokenKind.Eof))
        {
            // 块里冒出顶层声明 ⇒ 说明这个块没闭合，退回上一层去同步
            if (AtDeclarationStart()) break;

            // 孤立的 else：必然是上一行的 '}' 触发了 ASI
            if (At(TokenKind.KwElse))
            {
                Error("E0117", "孤立的 'else'：它前面的 '}' 触发了自动分号插入", Cur.Span,
                    "把 else 写在同一行：} else {");
                Advance();
                continue;
            }

            var before = _p;
            stmts.Add(ParseStmt());
            SkipSemis();
            if (_p == before) Advance();
        }
        Expect(TokenKind.RBrace, " '}'");
        return Sp(new BlockStmt(stmts), start);
    }

    private Stmt ParseStmt()
    {
        switch (Cur.Kind)
        {
            case TokenKind.KwLet: return ParseLetStmt();
            case TokenKind.KwIf: return ParseIfStmt();
            case TokenKind.KwFor: return ParseForStmt();
            case TokenKind.KwReturn: return ParseReturnStmt();
            case TokenKind.KwBreak: return ParseBreakStmt();
            case TokenKind.KwContinue: return ParseContinueStmt();
            case TokenKind.LBrace: return ParseBlock();
            case TokenKind.Semi:
            {
                var s = Advance();
                return Sp(new EmptyStmt(), s.Span.Start);
            }
            case TokenKind.Ident when Peek().Kind == TokenKind.Colon:
                return ParseLabeledStmt();
            default:
                return ParseExprStmt();
        }
    }

    private Stmt ParseLabeledStmt()
    {
        var start = Cur.Span.Start;
        var label = Advance().Text;
        Advance();                                     // ':'
        Stmt inner;
        if (At(TokenKind.KwFor)) inner = ParseForStmt();
        else if (At(TokenKind.LBrace)) inner = ParseBlock();
        else if (At(TokenKind.Ident) && Peek().Kind == TokenKind.Colon) inner = ParseLabeledStmt();
        else
        {
            Error("E0107", $"标签后面只能跟 for 或代码块，实际是 {Cur.Describe()}", Cur.Span);
            inner = Sp(new EmptyStmt(), Cur.Span.Start);
        }
        return Sp(new LabeledStmt(label, inner), start);
    }

    private Stmt ParseExprStmt()
    {
        var start = Cur.Span.Start;
        var e = ParseExpr();
        ExpectStmtSemi();
        return Sp(new ExprStmt(e), start);
    }

    /// <summary>语句结束：'/' 或 块尾（'}' / 文件结尾）允许省略分号。</summary>
    private void ExpectStmtSemi()
    {
        if (At(TokenKind.Semi)) { Advance(); return; }
        if (At(TokenKind.RBrace) || At(TokenKind.Eof)) return;
        Error("E0108", $"语句末尾需要 ';'（换行会自动插入），实际是 {Cur.Describe()}", Cur.Span, AsiHint(Cur));
    }

    private LetStmt ParseLetStmt(bool consumeSemi = true)
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'let'
        var nameTok = Expect(TokenKind.Ident, "变量名");
        TypeRef? ty = null;
        if (Match(TokenKind.Colon)) ty = ParseType();
        if (!Match(TokenKind.Assign))
            Error("E0109", "let 必须写 '= 初值'（本语言没有默认值）", Cur.Span);
        var init = ParseExpr();
        if (consumeSemi) ExpectStmtSemi();
        return Sp(new LetStmt(nameTok.Text, ty, init) { NameSpan = nameTok.Span }, start);
    }

    private IfStmt ParseIfStmt()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'if'
        var cond = ParseCondition();
        var then = ParseBlock();
        Stmt? @else = null;
        if (Match(TokenKind.KwElse))
            @else = At(TokenKind.KwIf) ? ParseIfStmt() : ParseBlock();
        return Sp(new IfStmt(cond, then, @else), start);
    }

    /// <summary>条件位置禁止把 "IDENT {" 当成 struct 字面量（'{' 归代码块）。</summary>
    private Expr ParseCondition()
    {
        var saved = _allowStructLit;
        _allowStructLit = false;
        var e = ParseExpr();
        _allowStructLit = saved;
        return e;
    }

    private ForStmt ParseForStmt()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'for'
        Stmt? init = null;
        Expr? cond = null;
        Expr? post = null;

        var saved = _allowStructLit;
        _allowStructLit = false;

        if (At(TokenKind.LBrace))
        {
            // for { }  —— 三段全空
        }
        else if (Match(TokenKind.Semi))
        {
            cond = At(TokenKind.Semi) ? null : ParseExpr();
            Expect(TokenKind.Semi, " ';'");
            post = At(TokenKind.LBrace) ? null : ParseForPost();
        }
        else if (At(TokenKind.KwLet))
        {
            init = ParseLetStmt(consumeSemi: false);
            Expect(TokenKind.Semi, " ';'");
            cond = At(TokenKind.Semi) ? null : ParseExpr();
            Expect(TokenKind.Semi, " ';'");
            post = At(TokenKind.LBrace) ? null : ParseForPost();
        }
        else
        {
            var first = ParseExpr();
            if (At(TokenKind.LBrace))
            {
                cond = first;                          // for cond { } —— 当 while 用
            }
            else
            {
                if (first is not AssignExpr)
                    Error("E0110", "for 的第一段只能是 let 声明或赋值语句", first.Span);
                init = Sp(new ExprStmt(first), first.Span.Start);
                Expect(TokenKind.Semi, " ';'");
                cond = At(TokenKind.Semi) ? null : ParseExpr();
                Expect(TokenKind.Semi, " ';'");
                post = At(TokenKind.LBrace) ? null : ParseForPost();
            }
        }

        _allowStructLit = saved;
        var body = ParseBlock();
        return Sp(new ForStmt(init, cond, post, body), start);
    }

    private Expr ParseForPost()
    {
        var e = ParseExpr();
        if (e is not AssignExpr)
            Error("E0111", "for 的第三段只能是赋值语句", e.Span);
        return e;
    }

    private Stmt ParseReturnStmt()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'return'
        Expr? value = At(TokenKind.Semi) || At(TokenKind.RBrace) || At(TokenKind.Eof) ? null : ParseExpr();
        ExpectStmtSemi();
        return Sp(new ReturnStmt(value), start);
    }

    private Stmt ParseBreakStmt()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'break'
        var labelTok = At(TokenKind.Ident) ? Advance() : null;
        ExpectStmtSemi();
        return Sp(new BreakStmt(labelTok?.Text) { LabelSpan = labelTok?.Span ?? default }, start);
    }

    private Stmt ParseContinueStmt()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'continue'
        var labelTok = At(TokenKind.Ident) ? Advance() : null;
        ExpectStmtSemi();
        return Sp(new ContinueStmt(labelTok?.Text) { LabelSpan = labelTok?.Span ?? default }, start);
    }

    // ── 表达式（Pratt）────────────────────────────────────────────────
    // 左侧结合：rbp = lbp；右侧结合（赋值）：rbp = lbp - 1
    private static (int Lbp, int Rbp) Power(TokenKind k) => k switch
    {
        TokenKind.OrOr => (2, 2),
        TokenKind.AndAnd => (3, 3),
        TokenKind.EqEq or TokenKind.BangEq => (4, 4),
        TokenKind.Lt or TokenKind.Gt or TokenKind.LtEq or TokenKind.GtEq or TokenKind.KwIs => (5, 5),
        TokenKind.Pipe => (6, 6),
        TokenKind.Caret => (7, 7),
        TokenKind.Amp => (8, 8),
        TokenKind.Shl or TokenKind.Shr => (9, 9),
        TokenKind.Plus or TokenKind.Minus => (10, 10),
        TokenKind.Star or TokenKind.Slash or TokenKind.Percent => (11, 11),
        TokenKind.KwAs => (12, 12),
        TokenKind.Assign or TokenKind.PlusEq or TokenKind.MinusEq or TokenKind.StarEq
            or TokenKind.SlashEq or TokenKind.PercentEq or TokenKind.ShlEq or TokenKind.ShrEq => (1, 0),
        _ => (0, 0),
    };

    private static bool IsAssignOp(TokenKind k) => k is TokenKind.Assign or TokenKind.PlusEq
        or TokenKind.MinusEq or TokenKind.StarEq or TokenKind.SlashEq or TokenKind.PercentEq
        or TokenKind.ShlEq or TokenKind.ShrEq;

    private Expr ParseExpr(int minBp = 0)
    {
        var left = ParseUnary();
        while (true)
        {
            var (lbp, rbp) = Power(Cur.Kind);
            if (lbp == 0 || lbp <= minBp) break;
            var op = Advance().Kind;

            if (op == TokenKind.KwAs)
            {
                var target = ParseType();
                left = Sp(new CastExpr(left, target), left.Span.Start);
                continue;
            }
            if (op == TokenKind.KwIs)
            {
                var target = ParseType();
                left = Sp(new IsExpr(left, target), left.Span.Start);
                continue;
            }

            var right = ParseExpr(rbp);
            left = IsAssignOp(op)
                ? Sp(new AssignExpr(left, op, right), left.Span.Start)
                : Sp(new BinaryExpr(left, op, right), left.Span.Start);
        }
        return left;
    }

    private Expr ParseUnary()
    {
        if (At(TokenKind.Minus) || At(TokenKind.Bang))
        {
            var start = Cur.Span.Start;
            var op = Advance().Kind;

            // -9223372036854775808 是 i64 的最小值，而 9223372036854775808 单独放不进 long。
            // 所以"负号 + 字面量"要一起看（C / Rust 也是这么处理的），否则 i64 最小值根本写不出来。
            if (op == TokenKind.Minus && At(TokenKind.IntLit)
                && Cur.Text.Replace("_", "") == "9223372036854775808")
            {
                var litTok = Advance();
                return Sp(new IntLitExpr(long.MinValue, "-" + litTok.Text), start);
            }

            var operand = ParseUnary();
            return Sp(new UnaryExpr(op, operand), start);
        }
        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        var left = ParsePrimary();
        while (true)
        {
            if (At(TokenKind.Dot))
            {
                Advance();                             // '.'
                var memberTok = Expect(TokenKind.Ident, "字段名或方法名");
                left = Sp(new FieldExpr(left, memberTok.Text) { NameSpan = memberTok.Span }, left.Span.Start);
            }
            else if (At(TokenKind.LParen))
            {
                var args = ParseArgList();
                left = Sp(new CallExpr(left, args), left.Span.Start);
            }
            else if (At(TokenKind.LBracket))
            {
                left = ParseIndexOrSlice(left);
            }
            else break;
        }
        return left;
    }

    private Expr ParseIndexOrSlice(Expr receiver)
    {
        Advance();                                     // '['
        var saved = _allowStructLit;
        _allowStructLit = true;

        // a[] —— 下标为空：单独给一条明确诊断，而不是让 ParseExpr 去报"需要表达式"
        if (At(TokenKind.RBracket))
        {
            Error("E0116", "下标不能为空", Cur.Span, "要取整个元素直接写 a；要切片请写 a[..]");
            Expect(TokenKind.RBracket, " ']'");
            _allowStructLit = saved;
            return Sp(new IndexExpr(receiver, Sp(new ErrorExpr(), Cur.Span.Start)), receiver.Span.Start);
        }

        Expr? startExpr = null;
        if (!At(TokenKind.DotDot) && !At(TokenKind.DotDotEq))
            startExpr = ParseExpr();

        if (At(TokenKind.DotDot) || At(TokenKind.DotDotEq))
        {
            var inclusive = At(TokenKind.DotDotEq);
            Advance();
            var endExpr = At(TokenKind.RBracket) ? null : ParseExpr();
            if (inclusive && endExpr is null)
                Error("E0112", "'..=' 需要写右端点；切到末尾请用 '..'", Cur.Span);
            Expect(TokenKind.RBracket, " ']'");
            _allowStructLit = saved;
            return Sp(new SliceExpr(receiver, startExpr, endExpr, inclusive), receiver.Span.Start);
        }

        Expect(TokenKind.RBracket, " ']'");
        _allowStructLit = saved;
        return Sp(new IndexExpr(receiver, startExpr!), receiver.Span.Start);
    }

    private List<Expr> ParseArgList()
    {
        var args = new List<Expr>();
        Expect(TokenKind.LParen, " '('");
        var saved = _allowStructLit;
        _allowStructLit = true;
        while (!At(TokenKind.RParen) && !At(TokenKind.Eof))
        {
            var before = _p;
            args.Add(ParseExpr());
            if (!Match(TokenKind.Comma)) break;
            if (_p == before) Advance();
        }
        _allowStructLit = saved;
        Expect(TokenKind.RParen, " ')'");
        return args;
    }

    private Expr ParsePrimary()
    {
        var start = Cur.Span.Start;
        switch (Cur.Kind)
        {
            case TokenKind.IntLit:
            {
                var tok = Advance();
                var v = 0L;
                if (!Lexer.TryParseIntLiteral(tok.Text, out v))
                {
                    // 之前这里静默变成 0，会让类型检查的分"范围检查"形同虚设
                    Error("E0118", $"整数字面量 {tok.Text} 超出 i64 范围", tok.Span);
                    v = 0L;
                }
                return Sp(new IntLitExpr(v, tok.Text), start);
            }
            case TokenKind.CharLit:
            {
                // 没有 char 类型：字符字面量就是整数字面量，值是码点。
                // AST 用 IntLitExpr 表示，所以定型 / 范围检查 / 运算全部复用现成逻辑。
                var tok = Advance();
                return Sp(new IntLitExpr(Lexer.DecodeCharLiteral(tok.Text), tok.Text), start);
            }
            case TokenKind.FloatLit:
            {
                var tok = Advance();
                Lexer.TryParseFloatLiteral(tok.Text, out var v);
                return Sp(new FloatLitExpr(v, tok.Text), start);
            }
            case TokenKind.StringLit:
            {
                var tok = Advance();
                return Sp(new StringLitExpr(Lexer.DecodeStringLiteral(tok.Text), tok.Text), start);
            }
            case TokenKind.KwTrue:
                Advance();
                return Sp(new BoolLitExpr(true), start);
            case TokenKind.KwFalse:
                Advance();
                return Sp(new BoolLitExpr(false), start);
            case TokenKind.KwSelf:
                Advance();
                return Sp(new SelfExpr(), start);
            case TokenKind.LParen:
            {
                Advance();                             // '('
                var saved = _allowStructLit;
                _allowStructLit = true;                // 括号内允许 struct 字面量
                var inner = ParseExpr();
                _allowStructLit = saved;
                Expect(TokenKind.RParen, " ')'");
                return Sp(new ParenExpr(inner), start);
            }
            case TokenKind.LBracket:
                return ParseArrayLit();
            case TokenKind.KwFn:
                return ParseClosure();
            case TokenKind.Ident:
            {
                var name = Advance().Text;
                if (_allowStructLit && At(TokenKind.LBrace)) return ParseStructLit(name, start);
                return Sp(new IdentExpr(name), start);
            }
            default:
            {
                string? hint = At(TokenKind.Dot)
                    ? "上一行行尾触发了自动分号插入（ASI）：把 '.字段' / '.方法()' 接到上一行"
                    : !_allowStructLit && At(TokenKind.Ident) && Peek().Kind == TokenKind.LBrace
                        ? "条件位置里的 struct 字面量需要加括号：if (Point { x: 1.0, y: 2.0 }.x > 0.0) { ... }"
                        : AsiHint(Cur);
                Error("E0113", $"此处需要一个表达式，实际是 {Cur.Describe()}", Cur.Span, hint);
                return Sp(new ErrorExpr(), start);
            }
        }
    }

    private Expr ParseStructLit(string typeName, int start)
    {
        Expect(TokenKind.LBrace, " '{'");
        var inits = new List<FieldInit>();
        var saved = _allowStructLit;
        _allowStructLit = true;
        while (!At(TokenKind.RBrace) && !At(TokenKind.Eof))
        {
            var before = _p;
            var nameTok = Expect(TokenKind.Ident, "字段名");
            Expect(TokenKind.Colon, " ':'");
            var value = ParseExpr();
            inits.Add(Sp(new FieldInit(nameTok.Text, value), nameTok.Span.Start));
            if (At(TokenKind.RBrace)) break;
            if (!Match(TokenKind.Comma))
            {
                Error("E0114", $"字段之间需要 ','（多行字面量的最后一个字段后也要写 ','），实际是 {Cur.Describe()}", Cur.Span);
                SkipSemis();                           // 吞掉 ASI 产物，避免连锁报错
                if (_p == before) break;
            }
        }
        _allowStructLit = saved;
        Expect(TokenKind.RBrace, " '}'");
        return Sp(new StructLitExpr(typeName, inits), start);
    }

    private Expr ParseArrayLit()
    {
        var start = Cur.Span.Start;
        Advance();                                     // '['
        var saved = _allowStructLit;
        _allowStructLit = true;

        if (Match(TokenKind.RBracket))
        {
            _allowStructLit = saved;
            return Sp(new ArrayLitExpr([]), start);    // 空数组字面量：合法性交给语义检查
        }

        var first = ParseExpr();

        if (Match(TokenKind.Semi))                     // [0; 8] —— 重复字面量
        {
            var cntTok = Expect(TokenKind.IntLit, "重复次数（整数字面量）");
            var count = 0L;
            if (cntTok.Kind == TokenKind.IntLit && !Lexer.TryParseIntLiteral(cntTok.Text, out count))
                Error("E0105", $"数组长度不是合法整数: '{cntTok.Text}'", cntTok.Span);
            Expect(TokenKind.RBracket, " ']'");
            _allowStructLit = saved;
            return Sp(new ArrayRepeatExpr(first, count), start);
        }

        var elements = new List<Expr> { first };
        while (!At(TokenKind.RBracket) && !At(TokenKind.Eof))
        {
            var before = _p;
            if (!Match(TokenKind.Comma))
            {
                Error("E0115", $"数组元素之间需要 ','（多行字面量的最后一个元素后也要写 ','），实际是 {Cur.Describe()}", Cur.Span);
                SkipSemis();
                if (_p == before) break;
                continue;
            }
            if (At(TokenKind.RBracket)) break;         // 尾逗号
            elements.Add(ParseExpr());
            if (_p == before) Advance();
        }
        _allowStructLit = saved;
        Expect(TokenKind.RBracket, " ']'");
        return Sp(new ArrayLitExpr(elements), start);
    }

    private Expr ParseClosure()
    {
        var start = Cur.Span.Start;
        Advance();                                     // 'fn'
        var parameters = ParseParamList();
        var ret = At(TokenKind.ThinArrow) ? ParseReturnType() : null;
        var body = ParseBlock();
        return Sp(new ClosureExpr(parameters, ret, body), start);
    }
}
