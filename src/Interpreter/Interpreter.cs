using MiniRust.Diagnostics;
using MiniRust.Sema;
using MiniRust.Syntax;

namespace MiniRust.Interp;

/// <summary>
/// 解释器骨架 —— **实现留给你**。minirust run 只负责把这里调起来。
///
/// 约定（详见 docs/INTERP.md）：
///   · 进到这里时，词法 / 语法 / 语义（Pass 0-4）已经全部通过 —— 程序里没有错误，
///     所以 Resolved / Ty 一定有值，不用再做任何校验或推导
///   · 程序自己的输出写 <see cref="Stdout"/>，运行时错写 <see cref="Stderr"/>
///   · <see cref="RunMain"/> 返回**进程退出码**：
///         0   正常跑完
///         101 运行时 panic（D14 / Rust 语义；消息按 docs/INTERP.md §11.5 的格式自己打到 Stderr）
///   · 入口 main 的校验（存在 / 0 形参 / 无返回类型）由 run 命令做完了，
///     这里拿到的 Main 一定是合法入口
///   · 运行时语义细则：溢出 panic、越界 panic、as 不 panic（f64→整数饱和）、
///     string 切片要在字符边界上 —— 见 docs/INTERP.md §11
/// </summary>
public sealed class Interpreter
{
    public SemaTables Tables { get; }
    public Annotations Annotations { get; }
    public Program Program { get; }
    /// <summary>出 panic 时要报 file:line:col，用它把 offset 换算成行列。</summary>
    public SourceFile File { get; }
    public TextWriter Stdout { get; }
    public TextWriter Stderr { get; }
    /// <summary>已校验过的入口函数 main（0 形参、无返回类型）。</summary>
    public FnSymbol Main { get; }

    public Interpreter(SemaTables tables, Annotations annotations, Program program,
                       SourceFile file, FnSymbol main, TextWriter stdout, TextWriter stderr)
    {
        Tables = tables;
        Annotations = annotations;
        Program = program;
        File = file;
        Main = main;
        Stdout = stdout;
        Stderr = stderr;
    }

    /// <summary>TODO：实现执行（树遍历的 Invoke / Eval，或字节码 VM），返回进程退出码。</summary>
    public int RunMain()
        => throw new NotImplementedException("解释器还没实现：见 src/Interpreter/Interpreter.cs 与 docs/INTERP.md");
}
