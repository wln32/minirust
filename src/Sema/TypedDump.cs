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

    /// <summary>只走声明层：这些名字 span 是 LSP 的跳转 / 重命名要用的。</summary>
    private static IEnumerable<(string Kind, string Name, SourceSpan Span)> DeclNames(Program program)
    {
        foreach (var decl in program.Decls)
        {
            switch (decl)
            {
                case FnDecl fn:
                    yield return ("FnDecl", fn.Name, fn.NameSpan);
                    break;
                case StructDecl st:
                    yield return ("StructDecl", st.Name, st.NameSpan);
                    break;
                case TraitDecl tr:
                    yield return ("TraitDecl", tr.Name, tr.NameSpan);
                    foreach (var item in tr.Items)
                        yield return ("TraitItem", item.Name, item.NameSpan);
                    break;
                case ImplDecl im:
                    yield return ("ImplDecl", im.TraitName, im.TraitNameSpan);
                    foreach (var fn in im.Fns)
                        yield return ("ImplFn", fn.Name, fn.NameSpan);
                    break;
            }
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
