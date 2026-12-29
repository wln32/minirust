using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// 目前实现的语义阶段顺序：
///   Pass 0 声明收集（DeclCollector）→ Pass 1 类型解析（TypeResolver）→ Pass 2 签名与 trait 完备性（SignatureChecker）
///
/// Pass 3（函数体类型检查）、Pass 4（控制流检查）还没写；写好之后在这里追加一行即可。
/// </summary>
public static class SemaPipeline
{
    public static void Run(SemaTables tables, Program program, DiagnosticBag diags)
    {
        new DeclCollector(tables, diags).Collect(program);
        new TypeResolver(tables, diags).ResolveAll();
        new SignatureChecker(tables, diags).Check();
    }
}
