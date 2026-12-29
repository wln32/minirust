using System.Text;

namespace MiniRust.Syntax;

/// <summary>把 AST 打成缩进树，供 minirust ast 命令与黄金测试使用。输出是确定性的。</summary>
public static class AstPrinter
{
    public static string Print(Program program) => new Dumper().Run(program);

    /// <summary>TypeRef 的文本形式，与 TyDisplay 的格式保持一致（[i32]、[i32; 5]、fn(i32) -> i32）。</summary>
    public static string TypeText(TypeRef t) => t switch
    {
        PrimitiveTypeRef p => PrimitiveName(p.Kind),
        NamedTypeRef n => n.Name,
        SliceTypeRef s => $"[{TypeText(s.Element)}]",
        ArrayTypeRef a => $"[{TypeText(a.Element)}; {a.Length}]",
        FnTypeRef f => $"fn({string.Join(", ", f.Params.Select(TypeText))})"
                       + (f.ReturnType is null ? "" : $" -> {TypeText(f.ReturnType)}"),
        DynTypeRef d => "dyn " + d.TraitName,
        ErrorTypeRef => "<error-type>",
        _ => "?",
    };

    public static string PrimitiveName(TokenKind k) => k switch
    {
        TokenKind.KwU8 => "u8",
        TokenKind.KwI32 => "i32",
        TokenKind.KwI64 => "i64",
        TokenKind.KwF64 => "f64",
        TokenKind.KwString => "string",
        TokenKind.KwBool => "bool",
        _ => k.ToString(),
    };

    private sealed class Dumper
    {
        private readonly StringBuilder _sb = new();
        private int _indent;

        private void Line(string text) => _sb.Append(' ', _indent * 2).Append(text).Append('\n');
        private void Push() => _indent++;
        private void Pop() => _indent--;

        public string Run(Program program)
        {
            Line("Program");
            Push();
            foreach (var d in program.Decls) Decl(d);
            Pop();
            return _sb.ToString();
        }

        // ── 声明 ──────────────────────────────────────────────────────
        private void Decl(Decl d)
        {
            switch (d)
            {
                case FnDecl fn:
                    Line($"FnDecl {fn.Name}({Params(fn.Params)}){Ret(fn.ReturnType)}");
                    Push(); Block(fn.Body); Pop();
                    break;

                case StructDecl st:
                    Line($"StructDecl {st.Name}");
                    Push();
                    foreach (var f in st.Fields) Line($"Field {f.Name}: {Type(f.Type)}");
                    Pop();
                    break;

                case TraitDecl tr:
                    Line($"TraitDecl {tr.Name}");
                    Push();
                    foreach (var it in tr.Items)
                    {
                        Line($"Item {it.Name}({Params(it.Params)}){Ret(it.ReturnType)}" + (it.DefaultBody is null ? "" : " {default}"));
                        if (it.DefaultBody is not null) { Push(); Block(it.DefaultBody); Pop(); }
                    }
                    Pop();
                    break;

                case ImplDecl im:
                    Line($"ImplDecl {im.TraitName} for {Type(im.TargetType)}");
                    Push();
                    foreach (var fn in im.Fns) Decl(fn);
                    Pop();
                    break;
            }
        }

        // ── 语句 ──────────────────────────────────────────────────────
        private void Block(BlockStmt b)
        {
            Line("Block");
            Push();
            foreach (var s in b.Stmts) Stmt(s);
            Pop();
        }

        private void Stmt(Stmt s)
        {
            switch (s)
            {
                case BlockStmt b:
                    Block(b);
                    break;

                case LetStmt ls:
                    Line($"Let {ls.Name}" + (ls.AnnotatedType is null ? "" : $": {Type(ls.AnnotatedType)}"));
                    Push(); Expr(ls.Init); Pop();
                    break;

                case ExprStmt es:
                    Line("ExprStmt");
                    Push(); Expr(es.Expr); Pop();
                    break;

                case IfStmt ifs:
                    Line("If");
                    Push();
                    Line("cond:");
                    Push(); Expr(ifs.Cond); Pop();
                    Block(ifs.Then);
                    if (ifs.Else is not null)
                    {
                        Line("else:");
                        Push(); Stmt(ifs.Else); Pop();
                    }
                    Pop();
                    break;

                case ForStmt fs:
                    Line("For");
                    Push();
                    if (fs.Init is not null) { Line("init:"); Push(); Stmt(fs.Init); Pop(); }
                    if (fs.Cond is not null) { Line("cond:"); Push(); Expr(fs.Cond); Pop(); }
                    if (fs.Post is not null) { Line("post:"); Push(); Expr(fs.Post); Pop(); }
                    Block(fs.Body);
                    Pop();
                    break;

                case LabeledStmt lab:
                    Line($"Label {lab.Label}");
                    Push(); Stmt(lab.Inner); Pop();
                    break;

                case ReturnStmt rs:
                    Line("Return");
                    if (rs.Value is not null) { Push(); Expr(rs.Value); Pop(); }
                    break;

                case BreakStmt bs:
                    Line("Break" + (bs.Label is null ? "" : " " + bs.Label));
                    break;

                case ContinueStmt cs:
                    Line("Continue" + (cs.Label is null ? "" : " " + cs.Label));
                    break;

                case EmptyStmt:
                    Line("EmptyStmt");
                    break;
            }
        }

        // ── 表达式 ────────────────────────────────────────────────────
        private void Expr(Expr e)
        {
            switch (e)
            {
                case IntLitExpr i: Line($"IntLit {i.Raw}"); break;
                case FloatLitExpr f: Line($"FloatLit {f.Raw}"); break;
                case StringLitExpr s: Line($"StringLit {s.Raw}"); break;
                case BoolLitExpr b: Line($"BoolLit {b.Value}"); break;
                case IdentExpr id: Line($"Ident {id.Name}"); break;
                case SelfExpr: Line("Self"); break;
                case ParenExpr p:
                    Line("Paren");
                    Push(); Expr(p.Inner); Pop();
                    break;
                case UnaryExpr u:
                    Line($"Unary {OpName(u.Op)}");
                    Push(); Expr(u.Operand); Pop();
                    break;
                case BinaryExpr bn:
                    Line($"Binary {OpName(bn.Op)}");
                    Push(); Expr(bn.Left); Expr(bn.Right); Pop();
                    break;
                case AssignExpr a:
                    Line($"Assign {OpName(a.Op)}");
                    Push(); Expr(a.Target); Expr(a.Value); Pop();
                    break;
                case CallExpr c:
                    Line("Call");
                    Push();
                    Line("callee:");
                    Push(); Expr(c.Callee); Pop();
                    foreach (var arg in c.Args) { Line("arg:"); Push(); Expr(arg); Pop(); }
                    Pop();
                    break;
                case FieldExpr fe:
                    Line($"Field .{fe.Name}");
                    Push(); Expr(fe.Receiver); Pop();
                    break;
                case IndexExpr ix:
                    Line("Index");
                    Push(); Expr(ix.Receiver); Expr(ix.Index); Pop();
                    break;
                case SliceExpr sl:
                    Line($"Slice {(sl.Inclusive ? "..=" : "..")}");
                    Push();
                    Expr(sl.Receiver);
                    if (sl.Start is not null) { Line("start:"); Push(); Expr(sl.Start); Pop(); }
                    if (sl.End is not null) { Line("end:"); Push(); Expr(sl.End); Pop(); }
                    Pop();
                    break;
                case StructLitExpr st:
                    Line($"StructLit {st.TypeName}");
                    Push();
                    foreach (var fi in st.Inits)
                    {
                        Line($"{fi.Name}:");
                        Push(); Expr(fi.Value); Pop();
                    }
                    Pop();
                    break;
                case ArrayLitExpr al:
                    Line($"ArrayLit ({al.Elements.Count} elems)");
                    Push();
                    foreach (var el in al.Elements) Expr(el);
                    Pop();
                    break;
                case ArrayRepeatExpr ar:
                    Line($"ArrayRepeat x{ar.Count}");
                    Push(); Expr(ar.Value); Pop();
                    break;
                case ClosureExpr cl:
                    Line($"Closure fn({Params(cl.Params)}){Ret(cl.ReturnType)}");
                    Push(); Block(cl.Body); Pop();
                    break;
                case CastExpr cast:
                    Line($"Cast as {Type(cast.Target)}");
                    Push(); Expr(cast.Operand); Pop();
                    break;
                case IsExpr ise:
                    Line($"Is {Type(ise.Target)}");
                    Push(); Expr(ise.Operand); Pop();
                    break;
                case ErrorExpr:
                    Line("<error>");
                    break;
            }
        }

        // ── 辅助 ──────────────────────────────────────────────────────
        private string Params(IReadOnlyList<Param> ps)
            => string.Join(", ", ps.Select(p => p.Type is null ? p.Name : $"{p.Name}: {Type(p.Type)}"));

        private string Ret(TypeRef? r) => r is null ? "" : $" -> {Type(r)}";

        private static string Type(TypeRef t) => TypeText(t);

        public static string OpName(TokenKind k) => k switch
        {
            TokenKind.Assign => "=",
            TokenKind.Plus => "+",
            TokenKind.Minus => "-",
            TokenKind.Star => "*",
            TokenKind.Slash => "/",
            TokenKind.Percent => "%",
            TokenKind.PlusEq => "+=",
            TokenKind.MinusEq => "-=",
            TokenKind.StarEq => "*=",
            TokenKind.SlashEq => "/=",
            TokenKind.PercentEq => "%=",
            TokenKind.ShlEq => "<<=",
            TokenKind.ShrEq => ">>=",
            TokenKind.EqEq => "==",
            TokenKind.BangEq => "!=",
            TokenKind.Lt => "<",
            TokenKind.Gt => ">",
            TokenKind.LtEq => "<=",
            TokenKind.GtEq => ">=",
            TokenKind.AndAnd => "&&",
            TokenKind.OrOr => "||",
            TokenKind.Bang => "!",
            TokenKind.Amp => "&",
            TokenKind.Pipe => "|",
            TokenKind.Caret => "^",
            TokenKind.Shl => "<<",
            TokenKind.Shr => ">>",
            _ => k.ToString(),
        };
    }
}
