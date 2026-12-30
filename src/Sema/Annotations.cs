using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>一个 AST 节点的语义标注。</summary>
public sealed class Annotation
{
    /// <summary>Pass 3 算出的类型（只有表达式节点有）。</summary>
    public Ty? Ty { get; set; }

    /// <summary>名字 / 调用 / 字段的解析结果：Resolution 的子类（LetStmt 上是 ResolvedLocal）。</summary>
    public object? Resolved { get; set; }
}

/// <summary>
/// AST 的语义标注旁表 —— **sema 的主要产出之一**。
///
/// 为什么放旁表而不是挂在 Node 上：
///   · 语法树保持纯粹（MiniRust.Syntax 不再依赖 MiniRust.Sema）
///   · 同一棵树可以配多份标注（LSP：同一份文档多个快照 / 多个视图）
///   · 将来做增量分析时，标注可以整份丢弃重算，不用动语法树
///
/// ⚠️ 字典键用**引用相等**：Node 是 record，它的 Equals/GetHashCode 会把 Span、属性全算进去，
/// 而 Span 是构造后由 parser 填的 —— 用值相等当键，Span 一变字典就坏了。
/// </summary>
public sealed class Annotations
{
    private readonly Dictionary<Node, Annotation> _map = new(ReferenceEqualityComparer.Instance);

    public int Count => _map.Count;

    public Annotation? Get(Node node) => _map.TryGetValue(node, out var a) ? a : null;

    public Ty? TyOf(Node node) => Get(node)?.Ty;

    public object? ResolvedOf(Node node) => Get(node)?.Resolved;

    public void SetTy(Node node, Ty? ty)
    {
        if (ty is null) return;
        Slot(node).Ty = ty;
    }

    public void SetResolved(Node node, object? resolved)
    {
        if (resolved is null) return;
        Slot(node).Resolved = resolved;
    }

    private Annotation Slot(Node node)
    {
        if (!_map.TryGetValue(node, out var a)) _map[node] = a = new Annotation();
        return a;
    }

    /// <summary>所有标注，按 Span 起点排序（dump / 调试用）。</summary>
    public IEnumerable<(Node Node, Annotation Annotation)> All
        => _map.OrderBy(kv => kv.Key.Span.Start)
               .ThenBy(kv => kv.Key.Span.End)
               .Select(kv => (kv.Key, kv.Value));
}
