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
    public static void Run(SemaTables tables, Program program, DiagnosticBag diags)
    {
        new DeclCollector(tables, diags).Collect(program);

        var resolver = new TypeResolver(tables, diags);
        resolver.ResolveAll();

        new SignatureChecker(tables, diags).Check();
        new TypeChecker(tables, diags, resolver).CheckBodies();
        new ControlFlowChecker(tables, diags).Check();
    }
}
