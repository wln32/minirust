using System.Text;
using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// 语义标注的 dump：名字 span + 每个节点的 Ty / Resolved。
/// 这是 sema 产出里"标注"那一份的可视化，解释器 / LSP 调试也用它。
/// </summary>
public static class TypedDump
{
    public static string Print(Program program, Annotations annotations)
    {
        var sb = new StringBuilder();

        // ① 声明的名字 span（这些节点没有语义标注，只有语法 + 自己的 NameSpan）
        sb.Append("== names ==\n");
        foreach (var (kind, name, span) in DeclNames(program))
            sb.Append($"  {kind,-14} {name,-12} [{span.Start}..{span.End}]\n");

        // ② 语义标注：节点 → Ty / Resolved（按 Span 排序，输出稳定）
        sb.Append($"== annotations ({annotations.Count}) ==\n");
        foreach (var (node, ann) in annotations.All)
        {
            var ty = ann.Ty is null ? "-" : TyDisplay.Print(ann.Ty);
            var name = NameSpanOf(node) is { } ns ? $" name=[{ns.Start}..{ns.End}]" : "";
            var closure = ann.Captures is { } caps
                ? $" captures=[{string.Join(", ", caps.Select(l => $"{l.Name}@{l.Slot}"))}] frame={ann.FrameSize}"
                : "";
            sb.Append($"  [{node.Span.Start,5}..{node.Span.End,5}] {KindOf(node),-14} ty={ty,-16} {Describe(ann.Resolved)}{name}{closure}\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 走一遍整棵树，收集所有"名字 token 有自己的 span"的节点。
    /// 声明层（FnDecl/StructDecl/…）+ 语句（LetStmt 的名字、break/continue 的标签）
    /// + 类型（dyn Trait 的 trait 名）。表达式里的字段名在 annotations 段已经印了。
    /// </summary>
    private static IEnumerable<(string Kind, string Name, SourceSpan Span)> DeclNames(Program program)
    {
        foreach (var decl in program.Decls)
        {
            switch (decl)
            {
                case FnDecl fn:
                    yield return ("FnDecl", fn.Name, fn.NameSpan);
                    foreach (var x in TypeNames(fn.Params, fn.ReturnType)) yield return x;
                    foreach (var x in StmtNames(fn.Body)) yield return x;
                    break;

                case StructDecl st:
                    yield return ("StructDecl", st.Name, st.NameSpan);
                    foreach (var f in st.Fields)
                        foreach (var x in TypeRefNames(f.Type)) yield return x;
                    break;

                case TraitDecl tr:
                    yield return ("TraitDecl", tr.Name, tr.NameSpan);
                    foreach (var item in tr.Items)
                    {
                        yield return ("TraitItem", item.Name, item.NameSpan);
                        foreach (var x in TypeNames(item.Params, item.ReturnType)) yield return x;
                        if (item.DefaultBody is not null)
                            foreach (var x in StmtNames(item.DefaultBody)) yield return x;
                    }
                    break;

                case ImplDecl im:
                    yield return ("ImplDecl", im.TraitName, im.TraitNameSpan);
                    foreach (var x in TypeRefNames(im.TargetType)) yield return x;
                    foreach (var fn in im.Fns)
                    {
                        yield return ("ImplFn", fn.Name, fn.NameSpan);
                        foreach (var x in TypeNames(fn.Params, fn.ReturnType)) yield return x;
                        foreach (var x in StmtNames(fn.Body)) yield return x;
                    }
                    break;
            }
        }
    }

    private static IEnumerable<(string, string, SourceSpan)> TypeNames(IReadOnlyList<Param> @params, TypeRef? ret)
    {
        foreach (var p in @params)
            if (p.Type is not null)
                foreach (var x in TypeRefNames(p.Type)) yield return x;
        if (ret is not null)
            foreach (var x in TypeRefNames(ret)) yield return x;
    }

    private static IEnumerable<(string, string, SourceSpan)> TypeRefNames(TypeRef t)
    {
        switch (t)
        {
            case DynTypeRef d:
                yield return ("DynTypeRef", d.TraitName, d.TraitNameSpan);
                break;
            case SliceTypeRef s:
                foreach (var x in TypeRefNames(s.Element)) yield return x;
                break;
            case ArrayTypeRef a:
                foreach (var x in TypeRefNames(a.Element)) yield return x;
                break;
            case FnTypeRef f:
                foreach (var p in f.Params)
                    foreach (var x in TypeRefNames(p)) yield return x;
                if (f.ReturnType is not null)
                    foreach (var x in TypeRefNames(f.ReturnType)) yield return x;
                break;
        }
    }

    private static IEnumerable<(string, string, SourceSpan)> StmtNames(Stmt s)
    {
        switch (s)
        {
            case BlockStmt b:
                foreach (var st in b.Stmts)
                    foreach (var x in StmtNames(st)) yield return x;
                break;

            case LetStmt ls:
                yield return ("LetStmt", ls.Name, ls.NameSpan);
                if (ls.AnnotatedType is not null)
                    foreach (var x in TypeRefNames(ls.AnnotatedType)) yield return x;
                foreach (var x in ExprNames(ls.Init)) yield return x;
                break;

            case ExprStmt es:
                foreach (var x in ExprNames(es.Expr)) yield return x;
                break;

            case IfStmt ifs:
                foreach (var x in ExprNames(ifs.Cond)) yield return x;
                foreach (var x in StmtNames(ifs.Then)) yield return x;
                if (ifs.Else is not null)
                    foreach (var x in StmtNames(ifs.Else)) yield return x;
                break;

            case ForStmt fs:
                if (fs.Init is not null) foreach (var x in StmtNames(fs.Init)) yield return x;
                if (fs.Cond is not null) foreach (var x in ExprNames(fs.Cond)) yield return x;
                if (fs.Post is not null) foreach (var x in ExprNames(fs.Post)) yield return x;
                foreach (var x in StmtNames(fs.Body)) yield return x;
                break;

            case LabeledStmt lab:
                foreach (var x in StmtNames(lab.Inner)) yield return x;
                break;

            case ReturnStmt rs:
                if (rs.Value is not null)
                    foreach (var x in ExprNames(rs.Value)) yield return x;
                break;

            case BreakStmt bs:
                yield return ("BreakLabel", bs.Label ?? "-", bs.LabelSpan);
                break;

            case ContinueStmt cs:
                yield return ("ContinueLabel", cs.Label ?? "-", cs.LabelSpan);
                break;
        }
    }

    /// <summary>只是为了走到 as / is / 闭包参数里的类型引用（FieldExpr 的 span 已在 annotations 段）。</summary>
    private static IEnumerable<(string, string, SourceSpan)> ExprNames(Expr e)
    {
        switch (e)
        {
            case CastExpr c:
                foreach (var x in TypeRefNames(c.Target)) yield return x;
                foreach (var x in ExprNames(c.Operand)) yield return x;
                break;
            case IsExpr i:
                foreach (var x in TypeRefNames(i.Target)) yield return x;
                foreach (var x in ExprNames(i.Operand)) yield return x;
                break;
            case ParenExpr pe:
                foreach (var x in ExprNames(pe.Inner)) yield return x;
                break;
            case UnaryExpr u:
                foreach (var x in ExprNames(u.Operand)) yield return x;
                break;
            case BinaryExpr b:
                foreach (var x in ExprNames(b.Left)) yield return x;
                foreach (var x in ExprNames(b.Right)) yield return x;
                break;
            case AssignExpr a:
                foreach (var x in ExprNames(a.Target)) yield return x;
                foreach (var x in ExprNames(a.Value)) yield return x;
                break;
            case CallExpr c:
                foreach (var x in ExprNames(c.Callee)) yield return x;
                foreach (var arg in c.Args)
                    foreach (var x in ExprNames(arg)) yield return x;
                break;
            case FieldExpr fe:
                foreach (var x in ExprNames(fe.Receiver)) yield return x;
                break;
            case IndexExpr ix:
                foreach (var x in ExprNames(ix.Receiver)) yield return x;
                foreach (var x in ExprNames(ix.Index)) yield return x;
                break;
            case SliceExpr sl:
                foreach (var x in ExprNames(sl.Receiver)) yield return x;
                if (sl.Start is not null) foreach (var x in ExprNames(sl.Start)) yield return x;
                if (sl.End is not null) foreach (var x in ExprNames(sl.End)) yield return x;
                break;
            case StructLitExpr st:
                foreach (var init in st.Inits)
                    foreach (var x in ExprNames(init.Value)) yield return x;
                break;
            case ArrayLitExpr al:
                foreach (var el in al.Elements)
                    foreach (var x in ExprNames(el)) yield return x;
                break;
            case ArrayRepeatExpr ar:
                foreach (var x in ExprNames(ar.Value)) yield return x;
                break;
            case ClosureExpr cl:
                foreach (var x in TypeNames(cl.Params, cl.ReturnType)) yield return x;
                foreach (var x in StmtNames(cl.Body)) yield return x;
                break;
        }
    }

    private static SourceSpan? NameSpanOf(Node node) => node switch
    {
        LetStmt ls => ls.NameSpan,
        FieldExpr fe => fe.NameSpan,
        _ => null,
    };

    private static string KindOf(Node node)
        => node.GetType().Name.Replace("Expr", "").Replace("Stmt", "").Replace("Decl", "");

    private static string Describe(object? resolved) => resolved switch
    {
        null => "",
        ResolvedLocal l => $"local {l.Local.Name}@slot{l.Local.Slot}{(l.Local.Captured ? " (captured)" : "")}",
        ResolvedSelf => "self",
        ResolvedFunction fn => $"fn {fn.Fn.Name}",
        ResolvedBuiltin b => $"builtin {b.Id}",
        ResolvedField f => $"field {f.Field.Name}#{f.Field.Index}",
        ResolvedMethod m => $"method {m.Method.Name}{(m.Method.IsBuiltin ? " (builtin)" : "")}",
        ResolvedVirtualCall v => $"virtual {v.Trait.Name}@{v.Slot}",
        ResolvedIndirect => "indirect",
        ResolvedStructLiteral s => $"struct-lit {s.Struct.Name}",
        _ => resolved.ToString() ?? "",
    };
}
