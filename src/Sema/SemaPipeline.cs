using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// 语义阶段顺序：
///   Pass 0 声明收集（DeclCollector）
///   Pass 1 类型解析（TypeResolver）
///   Pass 2 签名与 trait 完备性（SignatureChecker）
///   Pass 3 函数体类型检查（TypeChecker，复用 Pass 1 的 resolver）
///   Pass 4 控制流检查（ControlFlowChecker：return 完备性、break/continue、label）
///
/// 前端的语义分析到这里就齐了；下一步是 M4 解释器。
/// </summary>
public static class SemaPipeline
{
    /// <summary>
    /// 跑完所有语义阶段，返回 AST 的**语义标注旁表**。
    /// sema 的三份产出：① 本方法返回的 Annotations（节点 → Ty / Resolved）
    /// ② 填好的 SemaTables（符号表 + 方法表 + 捕获记录）③ 写进 diags 的诊断。
    /// </summary>
    public static Annotations Run(SemaTables tables, Program program, DiagnosticBag diags)
    {
        new DeclCollector(tables, diags).Collect(program);

        var resolver = new TypeResolver(tables, diags);
        resolver.ResolveAll();

        new SignatureChecker(tables, diags).Check();

        var annotations = new Annotations();
        new TypeChecker(tables, diags, resolver, annotations).CheckBodies();

        new ControlFlowChecker(tables, diags).Check();
        return annotations;
    }
}
