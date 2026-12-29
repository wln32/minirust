using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// Pass 4：控制流检查（docs/SEMA.md §6）。
///
/// 只做三件事，全部是**结构判断**、不做常量折叠：
///   1. return 完备性：有返回类型的函数，所有路径必须以 return 结束（E0501）
///   2. break / continue 必须在 for 循环内（E0502 / E0503）
///   3. 带标签的跳转必须指向外层的 for 循环（E0504 / E0208）—— D4：不能跳 labeled 块
/// 外加一条 warning：不可达语句（E0505）。
///
/// 不检查闭包体（v1 约定）：闭包里的 break/continue 不能跳外层循环，所以干脆不进去走。
/// </summary>
public sealed class ControlFlowChecker
{
    private readonly SemaTables _tables;
    private readonly DiagnosticBag _diags;

    /// <summary>外层的循环 / 标签栈：(标签, 是不是 for 循环)。</summary>
    private readonly List<(string? Label, bool IsLoop)> _loops = new();

    public ControlFlowChecker(SemaTables tables, DiagnosticBag diags)
    {
        _tables = tables;
        _diags = diags;
    }

    public void Check()
    {
        foreach (var fn in _tables.Functions.Values)
        {
            if (fn.Ast is null) continue;
            CheckBody(fn.Ast.Body, fn.ReturnType, $"函数 '{fn.Name}'");
        }

        foreach (var tr in _tables.Traits.Values)
        {
            if (tr.Ast is null) continue;              // 内建 trait 没有 Ast
            foreach (var item in tr.Ast.Items)
            {
                if (item.DefaultBody is null) continue;
                CheckBody(item.DefaultBody, tr.Method(item.Name)?.ReturnType,
                    $"trait '{tr.Name}' 的方法 '{item.Name}'");
            }
        }

        foreach (var im in _tables.Impls)
        {
            foreach (var m in im.Methods)
            {
                if (m.ImplFn is null) continue;        // 用 trait 的默认实现，body 在 trait 那边查过了
                CheckBody(m.ImplFn.Body, m.ReturnType,
                    $"impl {im.Trait.Name} for {TyDisplay.Print(im.TargetType)} 的方法 '{m.Name}'");
            }
        }
    }

    private void CheckBody(BlockStmt body, Ty? returnType, string label)
    {
        _loops.Clear();
        WalkBlock(body);

        if (returnType is null) return;               // 无返回值的函数不要求 return
        if (!CanFallThrough(body)) return;

        _diags.Error(DiagnosticCodes.MissingReturn,
            $"{label} 的返回类型是 {returnType}，但存在没有 return 的路径", CloseBraceOf(body),
            "所有路径都要以 return 结束（这里只看结构，不做常量判断）");
    }

    /// <summary>指向代码块的收尾 '}' —— 比指着整个函数更好定位。</summary>
    private static SourceSpan CloseBraceOf(BlockStmt body)
        => body.Span.End > body.Span.Start ? new SourceSpan(body.Span.End - 1, body.Span.End) : body.Span;

    // ── 遍历语句（只关心控制流结构，不进表达式）───────────────────────

    private void WalkBlock(BlockStmt block)
    {
        var reachable = true;
        var warned = false;

        foreach (var s in block.Stmts)
        {
            if (!reachable)
            {
                if (!warned)
                {
                    _diags.Warning(DiagnosticCodes.UnreachableCode,
                        "这条语句永远不会执行：前面的 return / break / continue 已经离开", s.Span);
                    warned = true;
                }
                WalkStmt(s);        // 仍然走一遍，检查里面的 break/continue 是否合法
                continue;
            }
            WalkStmt(s);
            if (!CanFallThrough(s)) reachable = false;
        }
    }

    private void WalkStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case BlockStmt b:
                WalkBlock(b);
                break;

            case IfStmt ifs:
                WalkStmt(ifs.Then);
                if (ifs.Else is not null) WalkStmt(ifs.Else);
                break;

            case ForStmt fs:
            {
                if (fs.Init is not null) WalkStmt(fs.Init);
                _loops.Add((null, true));
                WalkStmt(fs.Body);
                _loops.RemoveAt(_loops.Count - 1);
                break;
            }

            case LabeledStmt lab:
            {
                if (lab.Inner is ForStmt forWithLabel)
                {
                    // 'label: for ...' —— 标签绑在这个循环上
                    if (forWithLabel.Init is not null) WalkStmt(forWithLabel.Init);
                    _loops.Add((lab.Label, true));
                    WalkStmt(forWithLabel.Body);
                    _loops.RemoveAt(_loops.Count - 1);
                }
                else
                {
                    // 'label: { ... }' —— 标签指向的不是循环（D4：break/continue 用不了它）
                    _loops.Add((lab.Label, false));
                    WalkStmt(lab.Inner);
                    _loops.RemoveAt(_loops.Count - 1);
                }
                break;
            }

            case BreakStmt bs:
                CheckJump(bs.Label, bs.Span, isBreak: true);
                break;

            case ContinueStmt cs:
                CheckJump(cs.Label, cs.Span, isBreak: false);
                break;

            case LetStmt ls:
                // 初始化表达式里可能有闭包，但闭包体不查（见类注释）
                _ = ls;
                break;

            default:
                break;
        }
    }

    // ── break / continue ─────────────────────────────────────────────

    private void CheckJump(string? label, SourceSpan span, bool isBreak)
    {
        var word = isBreak ? "break" : "continue";
        var code = isBreak ? DiagnosticCodes.BreakOutsideLoop : DiagnosticCodes.ContinueOutsideLoop;

        if (label is null)
        {
            foreach (var l in _loops)
                if (l.IsLoop) return;

            _diags.Error(code, $"{word} 只能出现在 for 循环里", span,
                isBreak
                    ? "没有循环可跳；要跳出函数请用 return"
                    : "continue 只能用于 for 循环，不能用在 labeled 块里");
            return;
        }

        for (var i = _loops.Count - 1; i >= 0; i--)
        {
            if (_loops[i].Label != label) continue;

            if (_loops[i].IsLoop) return;

            _diags.Error(DiagnosticCodes.LabelIsNotALoop,
                $"标签 '{label}' 指向的不是 for 循环，{word} 不能用它", span,
                "D4：带标签的 break / continue 必须指向外层的 for 循环");
            return;
        }

        _diags.Error(DiagnosticCodes.UnknownLabel,
            $"未知的标签 '{label}'", span,
            "标签写在外层的循环前面：'名字: for ...'");
    }

    // ── 是否能"落到末尾"（结构判断）──────────────────────────────────

    private static bool CanFallThrough(Stmt stmt) => stmt switch
    {
        ReturnStmt => false,
        BreakStmt => false,
        ContinueStmt => false,
        BlockStmt b => BlockFallsThrough(b),
        IfStmt ifs => ifs.Else is null || CanFallThrough(ifs.Then) || CanFallThrough(ifs.Else),
        LabeledStmt lab => lab.Inner is ForStmt labeled ? ForFallsThrough(labeled, lab.Label)
                                                        : CanFallThrough(lab.Inner),
        ForStmt f => ForFallsThrough(f, null),
        _ => true,
    };

    /// <summary>
    /// 循环会不会"落到末尾"：
    ///   · 有条件（for cond { } / 三段式）⇒ 可能一次都不执行 ⇒ 会落到末尾
    ///   · 无条件（for { } 死循环）⇒ **只有体内存在指向本层的 break 时**才落到末尾
    ///     （回到循环头是同一次迭代的延续，不是"落到末尾"；return 是离开函数，也不是落到末尾）
    /// </summary>
    private static bool ForFallsThrough(ForStmt f, string? label)
        => f.Cond is not null || HasBreakForThisLoop(f.Body, label, ownLevel: true);

    /// <summary>
    /// 循环体里有没有一个 break 指向**我们这个**循环。
    ///   ownLevel：当前是不是"我们这个循环的直接体"——
    ///   进了内层循环之后，裸 break 就属于内层了，只有 'break 我们的标签' 还算数。
    /// </summary>
    private static bool HasBreakForThisLoop(Stmt stmt, string? ourLabel, bool ownLevel) => stmt switch
    {
        BreakStmt b => b.Label is null ? ownLevel : b.Label == ourLabel,
        BlockStmt bl => bl.Stmts.Any(x => HasBreakForThisLoop(x, ourLabel, ownLevel)),
        IfStmt ifs => HasBreakForThisLoop(ifs.Then, ourLabel, ownLevel)
                      || (ifs.Else is not null && HasBreakForThisLoop(ifs.Else, ourLabel, ownLevel)),
        ForStmt inner => HasBreakForThisLoop(inner.Body, ourLabel, ownLevel: false),
        LabeledStmt lab => HasBreakForThisLoop(lab.Inner, ourLabel, ownLevel),
        _ => false,
    };

    private static bool BlockFallsThrough(BlockStmt block)
    {
        foreach (var s in block.Stmts)
            if (!CanFallThrough(s)) return false;
        return true;
    }
}
