using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// Pass 3：函数体类型检查。规则见 docs/TYPECHECK.md，这里逐节对应。
///
/// 三条铁律：
///   1. 没有隐式数值转换（唯二允许：具体类型 → dyn Trait、闭包 → fn 类型）
///   2. TyError 抑制级联：出错返回 TyError，Ty.Same 视它为"都相等"，不再重复报错
///   3. 双向信息流：Check(expr, expected)，自顶向下传期望、自底向上算类型
///
/// 无返回值（省略 -> 的函数 / 闭包）用 null 表示，一旦出现在值位置就报 E0310。
/// return 完备性、break/continue/label 合法性归 Pass 4，这里只压循环栈占位。
/// </summary>
public sealed class TypeChecker
{
    private readonly SemaTables _tables;
    private readonly DiagnosticBag _diags;
    private readonly TypeResolver _resolver;
    private readonly Annotations _ann;

    // ── 作用域 ────────────────────────────────────────────────────────
    private sealed class Scope
    {
        public Dictionary<string, LocalSymbol> Locals { get; } = new();
        /// <summary>这个作用域是在第几层闭包里创建的（用来判"捕获"）。</summary>
        public int ClosureDepth { get; init; }
    }

    private readonly List<Scope> _scopes = new();
    private int _nextSlot;
    private int _closureDepth;

    /// <summary>第 i 项 = 第 (i+1) 层闭包捕获到的局部变量（下标与闭包层级对应）。</summary>
    private readonly List<HashSet<LocalSymbol>> _closureCaptures = new();

    /// <summary>当前函数体里遇到的所有闭包，收尾时统一补上 FrameSize。</summary>
    private readonly List<(ClosureExpr Node, IReadOnlyList<LocalSymbol> Captures)> _bodyClosures = new();

    // ── 当前函数上下文 ────────────────────────────────────────────────
    private Ty? _returnType;                 // null = 无返回值
    private string _currentName = "";        // 报错时显示（闭包里会临时改成"闭包"）
    private string _funcLabel = "";          // 所属函数标签，闭包不覆盖（捕获记录用）

    public TypeChecker(SemaTables tables, DiagnosticBag diags, TypeResolver resolver, Annotations annotations)
    {
        _tables = tables;
        _diags = diags;
        _resolver = resolver;
        _ann = annotations;
    }

    // ── 入口 ──────────────────────────────────────────────────────────

    public void CheckBodies()
    {
        foreach (var fn in _tables.Functions.Values)
        {
            if (fn.Ast is null) continue;
            Begin($"函数 '{fn.Name}'", fn.ReturnType);
            PushScope();
            foreach (var p in fn.Params) DeclareLocal(p.Name, p.Type, p.DeclSpan);
            CheckBlock(fn.Ast.Body);
            PopScope();
            fn.SlotCount = FinishBody();
        }

        foreach (var tr in _tables.Traits.Values)
        {
            if (tr.Ast is null) continue;    // 内建 trait 没有 Ast
            foreach (var item in tr.Ast.Items)
            {
                if (item.DefaultBody is null) continue;
                var m = tr.Method(item.Name);
                if (m is null) continue;

                // trait 的默认实现里，self 的类型是 dyn Trait（只能调 trait 方法，不能摸字段）
                Begin($"trait '{tr.Name}' 的方法 '{item.Name}'", m.ReturnType);
                PushScope();
                if (m.HasSelf) DeclareLocal("self", new TyDyn(tr), item.Span);
                foreach (var p in m.Params) DeclareLocal(p.Name, p.Type, p.DeclSpan);
                CheckBlock(item.DefaultBody);
                PopScope();
                m.SlotCount = FinishBody();
            }
        }

        foreach (var im in _tables.Impls)
        {
            foreach (var m in im.Methods)
            {
                if (m.ImplFn is null) continue;   // 用 trait 默认实现，body 在 trait 那边
                Begin($"impl {im.Trait.Name} for {TyDisplay.Print(im.TargetType)} 的方法 '{m.Name}'", m.ReturnType);
                PushScope();
                if (m.HasSelf) DeclareLocal("self", im.TargetType, m.DeclSpan);
                foreach (var p in m.Params) DeclareLocal(p.Name, p.Type, p.DeclSpan);
                CheckBlock(m.ImplFn.Body);
                PopScope();
                m.SlotCount = FinishBody();
            }
        }
    }

    /// <summary>
    /// 一个函数体检查完：返回槽位总数，并把它补给体内所有闭包
    /// （闭包用同一套槽位空间，所以它的帧大小 = 所在函数的槽位总数）。
    /// </summary>
    private int FinishBody()
    {
        foreach (var closure in _bodyClosures)
            _ann.SetClosureInfo(closure.Node, closure.Captures, _nextSlot);
        _bodyClosures.Clear();
        return _nextSlot;
    }

    private void Begin(string name, Ty? returnType)
    {
        _currentName = name;
        _funcLabel = name;
        _returnType = returnType;
        _nextSlot = 0;
        _closureDepth = 0;
        _scopes.Clear();
        _closureCaptures.Clear();
        _bodyClosures.Clear();
    }

    // ── 作用域与局部变量 ──────────────────────────────────────────────

    private void PushScope() => _scopes.Add(new Scope { ClosureDepth = _closureDepth });

    private void PopScope() => _scopes.RemoveAt(_scopes.Count - 1);

    private LocalSymbol DeclareLocal(string name, Ty type, SourceSpan span)
    {
        var slot = _nextSlot++;
        var local = new LocalSymbol(name, span, slot) { Type = type };
        var current = _scopes[^1];

        if (current.Locals.ContainsKey(name))
        {
            // D3：同块内重名报错，嵌套块里允许遮蔽
            _diags.Error(DiagnosticCodes.DuplicateLocal,
                $"变量 '{name}' 在同一代码块里重复声明", span,
                "嵌套的代码块里可以重名（遮蔽）");
        }
        else
        {
            current.Locals[name] = local;
        }
        return local;
    }

    private LocalSymbol? LookupLocal(string name)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (!_scopes[i].Locals.TryGetValue(name, out var local)) continue;

            // 变量声明在更外层（闭包之外）⇒ 被捕获
            var declaredDepth = _scopes[i].ClosureDepth;
            if (declaredDepth < _closureDepth)
            {
                if (!local.Captured)
                {
                    local.Captured = true;
                    _tables.CapturedLocals.Add(new CapturedLocal(_funcLabel, local));
                }

                // 跨过的每一层闭包都要记上（传递捕获）：槽位是共用的，
                // 内层闭包要拿到的那个 Cell，必须一层层传下来。
                for (var level = declaredDepth; level < _closureDepth; level++)
                    _closureCaptures[level].Add(local);
            }
            return local;
        }
        return null;
    }

    // ── 报错助手 ──────────────────────────────────────────────────────

    private Ty Error(string code, string message, SourceSpan span, string? hint = null)
    {
        _diags.Error(code, message, span, hint);
        return new TyError();
    }

    // ── 语句 ──────────────────────────────────────────────────────────

    private void CheckBlock(BlockStmt block)
    {
        PushScope();
        foreach (var s in block.Stmts) CheckStmt(s);
        PopScope();
    }

    private void CheckStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case LetStmt ls: CheckLet(ls); break;
            case ExprStmt es: CheckExprStmt(es); break;
            case IfStmt ifs: CheckIf(ifs); break;
            case ForStmt fs: CheckFor(fs); break;
            case BlockStmt b: CheckBlock(b); break;
            case ReturnStmt rs: CheckReturn(rs); break;
            case LabeledStmt lab: CheckStmt(lab.Inner); break;
            // break / continue / 空语句：合法性与 label 归 Pass 4
            case BreakStmt or ContinueStmt or EmptyStmt: break;
        }
    }

    private void CheckLet(LetStmt ls)
    {
        Ty type;
        if (ls.AnnotatedType is not null)
        {
            var declared = _resolver.Resolve(ls.AnnotatedType);
            Value(ls.Init, declared);
            type = declared;
        }
        else
        {
            type = Value(ls.Init) ?? new TyError();
        }
        _ann.SetResolved(ls, new ResolvedLocal(DeclareLocal(ls.Name, type, ls.Span)));
    }

    private void CheckExprStmt(ExprStmt es)
    {
        // D7：语句位置只允许赋值与调用
        if (es.Expr is not (AssignExpr or CallExpr))
        {
            Error(DiagnosticCodes.StatementNotAllowed,
                "语句位置只允许赋值或函数/方法调用", es.Expr.Span,
                es.Expr is BinaryExpr or UnaryExpr or IdentExpr or IntLitExpr
                    ? "这个表达式的值被丢掉了；是不是想写 let？"
                    : "把结果赋给某个变量，或者改成调用");
            Check(es.Expr);      // 仍然检查内部，报出里面的问题
            return;
        }
        Check(es.Expr);
    }

    private void CheckIf(IfStmt ifs)
    {
        CheckCondition(ifs.Cond);
        CheckBlock(ifs.Then);
        if (ifs.Else is not null) CheckStmt(ifs.Else);
    }

    private void CheckCondition(Expr cond)
    {
        var t = Value(cond);
        if (t is TyError) return;
        if (t is not TyBool)
            Error(DiagnosticCodes.ConditionMustBeBool, $"条件必须是 bool，这里是 {t}", cond.Span, "本语言没有 truthy 规则");
    }

    private void CheckFor(ForStmt fs)
    {
        PushScope();
        if (fs.Init is not null) CheckStmt(fs.Init);            // let 声明或赋值
        if (fs.Cond is not null) CheckCondition(fs.Cond);
        if (fs.Post is not null) Check(fs.Post);
        CheckBlock(fs.Body);
        PopScope();
    }

    private void CheckReturn(ReturnStmt rs)
    {
        if (_returnType is null)
        {
            if (rs.Value is not null)
            {
                Value(rs.Value);
                Error(DiagnosticCodes.ReturnTypeMismatch,
                    $"没有返回值，return 不能带值（{_currentName}）", rs.Span);
            }
            return;
        }

        if (rs.Value is null)
        {
            Error(DiagnosticCodes.ReturnTypeMismatch,
                $"return 需要一个 {_returnType} 类型的值", rs.Span);
            return;
        }
        Value(rs.Value, _returnType);
    }

    // ── 表达式 ────────────────────────────────────────────────────────

    /// <summary>检查表达式，要求它必须有值（无返回值调用在这里报 E0310）。</summary>
    private Ty Value(Expr expr, Ty? expected = null)
    {
        var t = Check(expr, expected);
        if (t is not null) return t;
        return Error(DiagnosticCodes.VoidCallInValuePosition,
            "这里需要一个值，但该调用没有返回值", expr.Span,
            "没有 -> 的函数只能当语句用");
    }

    private Ty? Check(Expr expr, Ty? expected = null)
    {
        Ty? actual = expr switch
        {
            IntLitExpr i => CheckIntLit(i, expected),
            FloatLitExpr f => CheckFloatLit(f, expected),
            StringLitExpr => new TyString(),
            BoolLitExpr => new TyBool(),
            IdentExpr id => CheckIdent(id),
            SelfExpr => CheckSelf(expr),
            ParenExpr p => Check(p.Inner, expected),
            UnaryExpr u => CheckUnary(u, expected),
            BinaryExpr b => CheckBinary(b, expected),
            AssignExpr a => CheckAssign(a),
            CallExpr c => CheckCall(c),
            FieldExpr fe => CheckField(fe),
            IndexExpr ix => CheckIndex(ix),
            SliceExpr sl => CheckSlice(sl),
            StructLitExpr sl => CheckStructLit(sl),
            ArrayLitExpr al => CheckArrayLit(al, expected),
            ArrayRepeatExpr ar => CheckArrayRepeat(ar, expected),
            ClosureExpr cl => CheckClosure(cl),
            CastExpr cast => CheckCast(cast),
            IsExpr ise => CheckIs(ise),
            ErrorExpr => new TyError(),
            _ => Error(DiagnosticCodes.TypeMismatch, "无法检查的表达式节点", expr.Span),
        };

        _ann.SetTy(expr, actual);

        // 自底向上的对齐：有期望类型、且算出了实际类型，就要求完全一致
        if (actual is null || expected is null || Ty.Same(actual, expected)) return actual;

        // 唯一允许的隐式转换之一：具体类型 → dyn Trait（要求该类型确实 impl 了它）
        if (expected is TyDyn d && actual is TyStruct s)
        {
            if (_tables.Implements(s.Sym, d.Sym)) return actual;
            return Error(DiagnosticCodes.TypeMismatch,
                $"{s.Sym.Name} 没有实现 {d.Sym.Name}，不能当 dyn {d.Sym.Name} 用", expr.Span,
                $"先写 impl {d.Sym.Name} for {s.Sym.Name}");
        }

        return Error(DiagnosticCodes.TypeMismatch,
            $"类型不匹配：期望 {expected}，实际 {actual}", expr.Span,
            "本语言没有隐式数值转换，需要显式 as");
    }

    // ── 字面量（§4）──────────────────────────────────────────────────

    private Ty CheckIntLit(IntLitExpr lit, Ty? expected)
    {
        switch (expected)
        {
            case TyU8:
                return lit.Value is >= 0 and <= byte.MaxValue
                    ? new TyU8()
                    : OutOfRange(lit, "u8", "0..255");

            case TyI32:
                return lit.Value is >= int.MinValue and <= int.MaxValue
                    ? new TyI32()
                    : OutOfRange(lit, "i32", "-2147483648..2147483647");

            case TyI64:
                return new TyI64();

            case TyF64:
                return Error(DiagnosticCodes.NeedsExplicitCast,
                    $"整数字面量 {lit.Raw} 不能当 f64 用", lit.Span,
                    "写 1.0，或者 1 as f64");

            case null:
                return lit.Value is >= int.MinValue and <= int.MaxValue
                    ? new TyI32()
                    : Error(DiagnosticCodes.LiteralOutOfRange,
                        $"整数字面量 {lit.Raw} 超出默认类型 i32 的范围", lit.Span,
                        "显式标注类型：let x: i64 = ...");

            default:
                return new TyI32();     // 其他期望类型 → 交给外层比较报 E0301
        }
    }

    private Ty OutOfRange(Expr lit, string typeName, string range)
    {
        var detail = lit switch
        {
            IntLitExpr i when i.Raw.StartsWith('\'') => $"{i.Raw} 的码点 {i.Value} ",
            IntLitExpr i => $"{i.Raw} ",
            _ => "",
        };
        return Error(DiagnosticCodes.LiteralOutOfRange,
            $"字面量 {detail}超出 {typeName} 的范围（{range}）", lit.Span);
    }

    private Ty CheckFloatLit(FloatLitExpr lit, Ty? expected)
    {
        if (expected is TyU8 or TyI32 or TyI64)
            return Error(DiagnosticCodes.NeedsExplicitCast,
                $"浮点字面量 {lit.Raw} 不能用于整数类型 {expected}", lit.Span,
                "去掉小数点，或者 as 整数类型");
        return new TyF64();
    }

    // ── 名字 ──────────────────────────────────────────────────────────

    private Ty CheckIdent(IdentExpr id)
    {
        var local = LookupLocal(id.Name);
        if (local is not null)
        {
            _ann.SetResolved(id, new ResolvedLocal(local));
            return local.Type;
        }

        if (_tables.Functions.TryGetValue(id.Name, out var fn))
        {
            _ann.SetResolved(id, new ResolvedFunction(fn));
            return FnTypeOf(fn);
        }

        return Error(DiagnosticCodes.UndefinedIdent,
            $"未定义的标识符 '{id.Name}'", id.Span,
            SuggestionFor(id.Name));
    }

    private static TyFn FnTypeOf(FnSymbol fn)
        => new(fn.Params.Select(p => p.Type).ToList(), fn.ReturnType);

    /// <summary>拼一个"你是不是想写 xxx"的提示。</summary>
    private string? SuggestionFor(string name)
    {
        foreach (var fn in _tables.Functions.Keys)
            if (Math.Abs(fn.Length - name.Length) <= 1 && fn.StartsWith(name[..1], StringComparison.Ordinal))
                return $"是不是想写函数 '{fn}'？";
        if (Prelude.Find(name) is not null) return "这是内建函数，但名字不对";
        return null;
    }

    private Ty CheckSelf(Expr expr)
    {
        var self = LookupLocal("self");
        if (self is null)
            return Error(DiagnosticCodes.UndefinedIdent, "self 只能出现在 trait / impl 的方法里", expr.Span);
        _ann.SetResolved(expr, new ResolvedSelf());
        return self.Type;
    }

    // ── 一元 ──────────────────────────────────────────────────────────

    private Ty CheckUnary(UnaryExpr u, Ty? expected)
    {
        if (u.Op == TokenKind.Bang)
        {
            var t = Value(u.Operand);
            if (t is TyError) return t;
            if (t is not TyBool)
                return Error(DiagnosticCodes.OperatorNotApplicable, $"! 只能用于 bool，这里是 {t}", u.Span);
            return new TyBool();
        }

        // 一元负号：字面量要按目标类型做范围检查（-1 在 u8 下越界）
        if (u.Operand is IntLitExpr lit)
        {
            if (expected is TyU8)
                return Error(DiagnosticCodes.LiteralOutOfRange, "u8 不能取负（范围 0..255）", u.Span);

            var neg = -lit.Value;
            if (expected is TyI32)
                return neg is >= int.MinValue and <= int.MaxValue
                    ? new TyI32()
                    : OutOfRange(u, "i32", "-2147483648..2147483647");
            if (expected is TyI64) return new TyI64();

            return neg is >= int.MinValue and <= int.MaxValue
                ? new TyI32()
                : Error(DiagnosticCodes.LiteralOutOfRange,
                    $"整数字面量 -{lit.Raw} 超出默认类型 i32 的范围", u.Span, "显式标注 i64");
        }

        var operand = Value(u.Operand);
        switch (operand)
        {
            case TyError: return operand;
            case TyU8:
                return Error(DiagnosticCodes.OperatorNotApplicable,
                    "u8 没有一元负号", u.Span, "写 0 - x，或者先 as i32");
            case TyI32 or TyI64 or TyF64: return operand;
            default:
                return Error(DiagnosticCodes.OperatorNotApplicable, $"- 不能用于 {operand}", u.Span);
        }
    }

    // ── 二元（§6 两条定型规则 + §7 运算符表）──────────────────────────

    private static bool IsNumLit(Expr e) => e is IntLitExpr or FloatLitExpr;

    private Ty CheckBinary(BinaryExpr b, Ty? expected)
    {
        // 移位：右操作数不走 R1，只要任意整数类型
        if (b.Op is TokenKind.Shl or TokenKind.Shr)
        {
            var l = Value(b.Left);
            var r = Value(b.Right);
            if (l is TyError) return l;
            if (r is TyError) return r;
            if (!l.IsInteger)
                return Error(DiagnosticCodes.OperatorNotApplicable,
                    $"{OpText(b.Op)} 只能用于整数，左边是 {l}", b.Left.Span);
            if (!r.IsInteger)
                return Error(DiagnosticCodes.OperatorNotApplicable,
                    $"{OpText(b.Op)} 的右操作数必须是整数类型，这里是 {r}", b.Right.Span);
            return l;
        }

        Ty? lt, rt;
        var leftLit = IsNumLit(b.Left);
        var rightLit = IsNumLit(b.Right);

        if (leftLit && !rightLit)
        {
            rt = Value(b.Right);            // R1：先算非字面量那侧
            lt = Value(b.Left, rt);
        }
        else if (!leftLit && rightLit)
        {
            lt = Value(b.Left);
            rt = Value(b.Right, lt);
        }
        else
        {
            // R2：两侧都是字面量 → 用外层期望；两侧都不是 → 各自不带期望
            lt = Value(b.Left, expected);
            rt = Value(b.Right, expected);
        }

        var left = lt ?? Value(b.Left);
        var right = rt ?? Value(b.Right);
        if (left is TyError) return left;
        if (right is TyError) return right;

        if (!Ty.Same(left, right))
            return Error(DiagnosticCodes.TypeMismatch,
                $"{OpText(b.Op)} 两侧类型必须相同：{left} 和 {right}", b.Span,
                "本语言没有隐式提升，用 as 显式转换");

        return ApplyBinaryOp(b.Op, left, b.Span);
    }

    private Ty ApplyBinaryOp(TokenKind op, Ty t, SourceSpan span)
    {
        switch (op)
        {
            case TokenKind.Plus:
                if (t is TyString) return new TyString();      // 拼接
                if (t.IsNumeric) return t;
                return Error(DiagnosticCodes.OperatorNotApplicable, $"+ 不能用于 {t}", span);

            case TokenKind.Minus or TokenKind.Star or TokenKind.Slash or TokenKind.Percent:
                if (t.IsNumeric) return t;
                return Error(DiagnosticCodes.OperatorNotApplicable, $"{OpText(op)} 不能用于 {t}", span);

            case TokenKind.Lt or TokenKind.Gt or TokenKind.LtEq or TokenKind.GtEq:
                if (t.IsNumeric) return new TyBool();
                return Error(DiagnosticCodes.OperatorNotApplicable,
                    $"{OpText(op)} 只能比较数值，这里是 {t}", span);

            case TokenKind.EqEq or TokenKind.BangEq:
                // D9：整数 / f64 / bool / string（内容）/ struct 与 dyn（引用身份）
                if (t is TyU8 or TyI32 or TyI64 or TyF64 or TyBool or TyString or TyStruct or TyDyn)
                    return new TyBool();
                return Error(DiagnosticCodes.OperatorNotApplicable,
                    $"{t} 不可比较", span,
                    "数组请用循环逐元素比；切片先比 len；函数不可比较");

            case TokenKind.Amp or TokenKind.Pipe or TokenKind.Caret:
                if (t.IsInteger) return t;
                return Error(DiagnosticCodes.OperatorNotApplicable, $"{OpText(op)} 只能用于整数，这里是 {t}", span);

            case TokenKind.AndAnd or TokenKind.OrOr:
                if (t is TyBool) return new TyBool();
                return Error(DiagnosticCodes.OperatorNotApplicable, $"{OpText(op)} 只能用于 bool，这里是 {t}", span);

            default:
                return Error(DiagnosticCodes.OperatorNotApplicable, $"不支持的运算符 {OpText(op)}", span);
        }
    }

    private static string OpText(TokenKind k) => k switch
    {
        TokenKind.Plus => "+",
        TokenKind.Minus => "-",
        TokenKind.Star => "*",
        TokenKind.Slash => "/",
        TokenKind.Percent => "%",
        TokenKind.Lt => "<",
        TokenKind.Gt => ">",
        TokenKind.LtEq => "<=",
        TokenKind.GtEq => ">=",
        TokenKind.EqEq => "==",
        TokenKind.BangEq => "!=",
        TokenKind.Amp => "&",
        TokenKind.Pipe => "|",
        TokenKind.Caret => "^",
        TokenKind.Shl => "<<",
        TokenKind.Shr => ">>",
        TokenKind.AndAnd => "&&",
        TokenKind.OrOr => "||",
        _ => k.ToString(),
    };

    // ── 赋值（§14）────────────────────────────────────────────────────

    private Ty? CheckAssign(AssignExpr a)
    {
        var targetType = CheckLValue(a.Target);
        if (targetType is TyError)
        {
            Value(a.Value);
            return new TyError();
        }

        if (a.Op == TokenKind.Assign)
        {
            Value(a.Value, targetType);
            return null;                       // 赋值没有值
        }

        // 复合赋值：两侧同类型，且该类型支持对应运算
        Value(a.Value, targetType);
        var binOp = a.Op switch
        {
            TokenKind.PlusEq => TokenKind.Plus,
            TokenKind.MinusEq => TokenKind.Minus,
            TokenKind.StarEq => TokenKind.Star,
            TokenKind.SlashEq => TokenKind.Slash,
            TokenKind.PercentEq => TokenKind.Percent,
            TokenKind.ShlEq => TokenKind.Shl,
            TokenKind.ShrEq => TokenKind.Shr,
            _ => TokenKind.Assign,
        };

        if (binOp == TokenKind.Shl || binOp == TokenKind.Shr)
        {
            if (!targetType.IsInteger)
                Error(DiagnosticCodes.OperatorNotApplicable,
                    $"{OpText(a.Op)} 只能用于整数，这里是 {targetType}", a.Span);
        }
        else if (!IsOpApplicable(binOp, targetType))
        {
            Error(DiagnosticCodes.OperatorNotApplicable,
                $"{OpText(a.Op)} 不能用于 {targetType}", a.Span);
        }

        return null;
    }

    private static bool IsOpApplicable(TokenKind op, Ty t) => op switch
    {
        TokenKind.Plus => t.IsNumeric || t is TyString,
        TokenKind.Minus or TokenKind.Star or TokenKind.Slash or TokenKind.Percent => t.IsNumeric,
        TokenKind.Amp or TokenKind.Pipe or TokenKind.Caret => t.IsInteger,
        _ => false,
    };

    /// <summary>赋值目标必须是 lvalue：变量 / 字段 / 下标。</summary>
    private Ty CheckLValue(Expr target)
    {
        switch (target)
        {
            case SelfExpr:
                // 注意：self 在语法层是 SelfExpr，不是 IdentExpr（所以别在这里查名字）
                return Error(DiagnosticCodes.NotAnLValue,
                    "不能给 self 赋值", target.Span, "self 是方法的接收者，只读");

            case IdentExpr id:
            {
                var local = LookupLocal(id.Name);
                if (local is null)
                    return Error(DiagnosticCodes.UndefinedIdent, $"未定义的标识符 '{id.Name}'", id.Span);
                _ann.SetResolved(id, new ResolvedLocal(local));
                _ann.SetTy(id, local.Type);
                return local.Type;
            }
            case FieldExpr fe:
                return CheckField(fe) ?? new TyError();
            case IndexExpr ix:
            {
                var elemType = CheckIndex(ix) ?? new TyError();

                // string 是不可变引用：s[i] 只能读，不能当赋值目标
                if (elemType is not TyError && _ann.TyOf(ix.Receiver) is TyString)
                {
                    return Error(DiagnosticCodes.NotAnLValue,
                        "string 是不可变的，不能给 s[i] 赋值", ix.Span,
                        "要改内容请用数组 / 切片，或者拼出一个新字符串");
                }

                return elemType;
            }
            default:
                return Error(DiagnosticCodes.NotAnLValue,
                    "赋值目标必须是变量、字段或下标", target.Span,
                    "不能给表达式的结果赋值；加括号的 (x) 也不算 lvalue");
        }
    }

    // ── 成员访问（§9）────────────────────────────────────────────────

    private Ty CheckField(FieldExpr fe)
    {
        var recv = Value(fe.Receiver);
        if (recv is TyError) return recv;

        // 1) struct 字段优先于同名方法
        if (recv is TyStruct s)
        {
            var field = s.Sym.Field(fe.Name);
            if (field is not null)
            {
                _ann.SetResolved(fe, new ResolvedField(field));
                return field.Type;
            }
        }

        // 2) 方法：这里没被调用 → E0312
        var method = FindMethod(recv, fe.Name);
        if (method is not null)
            return Error(DiagnosticCodes.MethodUsedAsValue,
                $"'{fe.Name}' 是方法，不能当值使用", fe.Span,
                $"写 {recv}.{fe.Name}(...) 来调用");

        return Error(DiagnosticCodes.NoSuchMethod,
            $"{recv} 没有字段或方法 '{fe.Name}'", fe.Span, MemberHint(recv));
    }

    private string? MemberHint(Ty recv)
    {
        if (recv is TyStruct s && s.Sym.Fields.Count > 0)
            return $"字段: {string.Join(", ", s.Sym.Fields.Select(f => f.Name))}";
        return null;
    }

    /// <summary>§9 的四步优先级里"方法"那三支：MethodsByType → dyn 虚表 → 内建。</summary>
    private MethodSymbol? FindMethod(Ty recv, string name)
    {
        if (_tables.MethodsByType.TryGetValue(recv, out var map) && map.TryGetValue(name, out var m))
            return m;
        if (recv is TyDyn d)
            return d.Sym.Method(name);
        return Prelude.TryBuiltinMethod(_tables, recv, name);
    }

    // ── 调用（§10）────────────────────────────────────────────────────

    private static Expr Unparen(Expr e)
    {
        while (e is ParenExpr p) e = p.Inner;
        return e;
    }

    private Ty? CheckCall(CallExpr c)
    {
        var callee = Unparen(c.Callee);

        Ty? result;
        if (callee is IdentExpr id) result = CheckNamedCall(c, id);
        else if (callee is FieldExpr fe) result = CheckMethodCall(c, fe);
        else result = CheckIndirectCall(c, Value(c.Callee), c.Callee.Span);   // 其他：必须是 fn 类型的值

        // Unparen 跳过了括号节点，但 ParenExpr 也是 Node：把 Ty / Resolved 从内层补上去
        for (var node = c.Callee; node is ParenExpr p; node = p.Inner)
        {
            _ann.SetTy(p, _ann.TyOf(callee));
            _ann.SetResolved(p, _ann.ResolvedOf(callee));
        }

        return result;
    }

    private Ty? CheckNamedCall(CallExpr c, IdentExpr id)
    {
        // ① 局部变量（同名时会遮蔽函数）
        var local = LookupLocal(id.Name);
        if (local is not null)
        {
            var r = new ResolvedLocal(local);
            _ann.SetResolved(id, r);
            _ann.SetResolved(c, r);
            _ann.SetTy(id, local.Type);
            return CheckIndirectCall(c, local.Type, id.Span);
        }

        // ② 顶层函数
        if (_tables.Functions.TryGetValue(id.Name, out var fn))
        {
            var r = new ResolvedFunction(fn);
            _ann.SetResolved(id, r);
            _ann.SetResolved(c, r);
            _ann.SetTy(id, FnTypeOf(fn));
            CheckArgs(c, fn.Params.Select(p => p.Type).ToList(), $"函数 '{fn.Name}'");
            return fn.ReturnType;            // 可能是 null（无返回值）
        }

        // ③ 内建函数
        var builtin = Prelude.Find(id.Name);
        if (builtin is not null)
        {
            var r = new ResolvedBuiltin(builtin.Id);
            _ann.SetResolved(id, r);
            _ann.SetResolved(c, r);

            // print / println：参数接受**任意类型** —— 只查个数，不查类型
            // （实参不带期望类型，所以 println(1) 里的 1 走默认 i32；println('中') 也一样）
            if (builtin.AnyArg)
            {
                var arity = builtin.ParamTypes.Count;      // print / println 都是 1 个
                if (c.Args.Count != arity)
                    return Error(DiagnosticCodes.ArgCountMismatch,
                        $"内建函数 '{builtin.Name}' 需要 {arity} 个参数，实际给了 {c.Args.Count} 个", c.Span);
                Value(c.Args[0]);
                return null;                 // 无返回值
            }

            CheckArgs(c, builtin.ParamTypes, $"内建函数 '{builtin.Name}'");
            return builtin.ReturnType;       // null
        }

        // ④ 都没有
        return Error(DiagnosticCodes.UndefinedFunction, $"未定义的函数 '{id.Name}'", id.Span, SuggestionFor(id.Name));
    }

    private Ty? CheckMethodCall(CallExpr c, FieldExpr fe)
    {
        var recv = Value(fe.Receiver);
        if (recv is TyError)
        {
            foreach (var arg in c.Args) Value(arg);
            return recv;
        }

        // struct 上同名字段（且字段是 fn 类型）→ 间接调用
        if (recv is TyStruct s && s.Sym.Field(fe.Name) is { } field)
        {
            _ann.SetResolved(fe, new ResolvedField(field));
            _ann.SetTy(fe, field.Type);
            var r = new ResolvedField(field);
            _ann.SetResolved(c, r);
            if (field.Type is TyFn ff)
                return CheckIndirectFn(c, ff);
            return Error(DiagnosticCodes.OperatorNotApplicable,
                $"字段 '{fe.Name}' 的类型是 {field.Type}，不是函数，不能调用", fe.Span);
        }

        var method = FindMethod(recv, fe.Name);
        if (method is null)
        {
            foreach (var arg in c.Args) Value(arg);
            return Error(DiagnosticCodes.NoSuchMethod,
                $"{recv} 没有方法 '{fe.Name}'", fe.Span, MemberHint(recv));
        }

        Resolution res = recv is TyDyn d
            ? new ResolvedVirtualCall(d.Sym, method.Slot)
            : new ResolvedMethod(method);
        _ann.SetResolved(fe, res);
        _ann.SetTy(fe, new TyFn(method.Params.Select(p => p.Type).ToList(), method.ReturnType));   // 方法的签名类型
        _ann.SetResolved(c, res);

        CheckArgs(c, method.Params.Select(p => p.Type).ToList(), $"方法 '{method.Name}'");
        return method.ReturnType;
    }

    private Ty? CheckIndirectCall(CallExpr c, Ty calleeType, SourceSpan span)
    {
        if (calleeType is TyError) return calleeType;
        if (calleeType is not TyFn fn)
            return Error(DiagnosticCodes.OperatorNotApplicable,
                $"只有 fn 类型的值才能调用，这里是 {calleeType}", span);
        return CheckIndirectFn(c, fn);
    }

    private Ty? CheckIndirectFn(CallExpr c, TyFn fn)
    {
        if (_ann.ResolvedOf(c) is null) _ann.SetResolved(c, new ResolvedIndirect());
        CheckArgs(c, fn.Params, "函数值");
        return fn.Return;
    }

    private void CheckArgs(CallExpr c, IReadOnlyList<Ty> paramTypes, string what)
    {
        if (c.Args.Count != paramTypes.Count)
            Error(DiagnosticCodes.ArgCountMismatch,
                $"{what} 需要 {paramTypes.Count} 个参数，实际给了 {c.Args.Count} 个", c.Span);

        for (var i = 0; i < c.Args.Count; i++)
            Value(c.Args[i], i < paramTypes.Count ? paramTypes[i] : null);   // 实参随形参定型
    }

    // ── 下标与切片（§8）──────────────────────────────────────────────

    private Ty? CheckIndex(IndexExpr ix)
    {
        var recv = Value(ix.Receiver);
        var idx = Value(ix.Index);

        if (idx is not TyError && !idx.IsInteger)
            Error(DiagnosticCodes.BadIndexType, $"下标必须是整数类型（u8 / i32 / i64），这里是 {idx}", ix.Index.Span);

        if (recv is TyError) return recv;

        return recv switch
        {
            TyArray a => a.Element,
            TySlice s => s.Element,
            TyString => new TyU8(),    // D2（临时）：取 UTF-8 第 i 个字节
            _ => Error(DiagnosticCodes.OperatorNotApplicable,
                $"{recv} 不能用下标访问", ix.Span, "只有数组、切片、string 可以"),
        };
    }

    private Ty? CheckSlice(SliceExpr sl)
    {
        var recv = Value(sl.Receiver);
        if (sl.Start is not null) CheckEndpoint(sl.Start);
        if (sl.End is not null) CheckEndpoint(sl.End);
        if (recv is TyError) return recv;

        return recv switch
        {
            TyArray a => new TySlice(a.Element),
            TySlice s => s,
            TyString => new TyString(),
            _ => Error(DiagnosticCodes.OperatorNotApplicable,
                $"{recv} 不能切片", sl.Span, "只有数组、切片、string 可以"),
        };
    }

    private void CheckEndpoint(Expr e)
    {
        var t = Value(e);
        if (t is not TyError && !t.IsInteger)
            Error(DiagnosticCodes.BadIndexType, $"切片端点必须是整数类型，这里是 {t}", e.Span);
    }

    // ── 字面量构造（§11）─────────────────────────────────────────────

    private Ty CheckStructLit(StructLitExpr sl)
    {
        if (!_tables.Structs.TryGetValue(sl.TypeName, out var st))
        {
            foreach (var init in sl.Inits) Value(init.Value);
            if (_tables.Traits.ContainsKey(sl.TypeName))
                return Error(DiagnosticCodes.UndefinedType,
                    $"'{sl.TypeName}' 是 trait，没有字面量语法", sl.Span);
            return Error(DiagnosticCodes.UndefinedType, $"未定义的类型 '{sl.TypeName}'", sl.Span);
        }

        _ann.SetResolved(sl, new ResolvedStructLiteral(st));
        var seen = new HashSet<string>();

        foreach (var init in sl.Inits)
        {
            if (!seen.Add(init.Name))
                Error(DiagnosticCodes.StructLitDuplicateField,
                    $"字段 '{init.Name}' 在字面量里写了两遍", init.Span);

            var field = st.Field(init.Name);
            if (field is null)
            {
                Error(DiagnosticCodes.NoSuchField,
                    $"struct '{st.Name}' 没有字段 '{init.Name}'", init.Span, MemberHint(new TyStruct(st)));
                Value(init.Value);
                continue;
            }
            Value(init.Value, field.Type);
        }

        foreach (var f in st.Fields)
        {
            if (seen.Contains(f.Name)) continue;
            Error(DiagnosticCodes.StructLitMissingField,
                $"struct '{st.Name}' 的字面量缺少字段 '{f.Name}'", sl.Span);
        }

        return new TyStruct(st);
    }

    private Ty CheckArrayLit(ArrayLitExpr al, Ty? expected)
    {
        var expectedElem = expected is TyArray ea ? ea.Element : null;
        var expectedLen = expected is TyArray el2 ? el2.Length : (long?)null;

        if (al.Elements.Count == 0)
        {
            if (expected is TyArray zero && zero.Length == 0) return zero;
            return Error(DiagnosticCodes.TypeMismatch,
                "空数组字面量 [] 只能用在 [T; 0] 的位置", al.Span,
                "本语言没有动态数组；非空数组请写出元素");
        }

        Ty? elemType = expectedElem;
        foreach (var e in al.Elements)
        {
            if (elemType is not null)
            {
                Value(e, elemType);       // 不匹配时由 Value 内部报 E0301
            }
            else
            {
                var t = Value(e);
                if (t is not null && t is not TyError) elemType = t;   // 第一个元素定出元素类型
            }
        }

        // 长度不匹配就到此为止：返回 TyError，外层比较不会再补一条"类型不匹配"（铁律 2）
        if (expectedLen is not null && al.Elements.Count != expectedLen)
            return Error(DiagnosticCodes.TypeMismatch,
                $"数组长度不匹配：期望 {expectedLen} 个元素，实际写了 {al.Elements.Count} 个", al.Span);

        return new TyArray(elemType ?? new TyError(), al.Elements.Count);
    }

    private Ty CheckArrayRepeat(ArrayRepeatExpr ar, Ty? expected)
    {
        var elemExpected = expected is TyArray ea ? ea.Element : null;
        var t = Value(ar.Value, elemExpected);
        return new TyArray(t ?? new TyError(), ar.Count);
    }

    // ── is / as（§12）────────────────────────────────────────────────

    private Ty CheckCast(CastExpr cast)
    {
        var src = Value(cast.Operand);
        var target = _resolver.Resolve(cast.Target);
        if (src is TyError) return target;
        if (target is TyError) return target;

        if (src.IsNumeric && target.IsNumeric) return target;      // 数值互转，16 种全允许

        // 显式装箱：具体类型 → dyn Trait（平时是隐式的，写出来也允许）
        if (src is TyStruct up && target is TyDyn dt)
        {
            if (_tables.Implements(up.Sym, dt.Sym)) return target;
            return Error(DiagnosticCodes.TypeMismatch,
                $"{up.Sym.Name} 没有实现 {dt.Sym.Name}，不能转成 dyn {dt.Sym.Name}", cast.Span);
        }

        if (src is TyDyn d && target is TyStruct s)
        {
            if (_tables.Implements(s.Sym, d.Sym)) return target;
            return Error(DiagnosticCodes.TypeMismatch,
                $"{s.Sym.Name} 没有实现 {d.Sym.Name}，不能向下转型", cast.Span,
                "只能转到确实实现了该 trait 的 struct");
        }

        return Error(DiagnosticCodes.TypeMismatch,
            $"{src} 不能用 as 转成 {target}", cast.Span,
            "只有数值之间、以及 dyn Trait → struct 允许 as");
    }

    private Ty CheckIs(IsExpr ise)
    {
        var src = Value(ise.Operand);
        var target = _resolver.Resolve(ise.Target);

        if (src is not TyError && !src.IsReferenceType)
            Error(DiagnosticCodes.NotAReferenceType,
                $"is 的左边必须是引用类型（struct / dyn / string / 数组 / 切片），这里是 {src}", ise.Operand.Span);
        else if (target is not (TyError or TyStruct or TyDyn))
            Error(DiagnosticCodes.TypeMismatch,
                $"is 的右边只能是 struct 名或 dyn Trait，这里是 {target}", ise.Target.Span);

        return new TyBool();
    }

    // ── 闭包（§13）────────────────────────────────────────────────────

    private Ty CheckClosure(ClosureExpr cl)
    {
        var paramTypes = cl.Params.Select(p => _resolver.Resolve(p.Type!)).ToList();
        var ret = cl.ReturnType is null ? null : _resolver.Resolve(cl.ReturnType);

        var savedReturn = _returnType;
        var savedName = _currentName;
        _returnType = ret;
        _currentName = "闭包";

        _closureDepth++;                    // 之后查到的外层局部变量会被标记 Captured
        _closureCaptures.Add(new HashSet<LocalSymbol>());   // 这一层闭包抓了谁

        PushScope();
        for (var i = 0; i < cl.Params.Count; i++)
            DeclareLocal(cl.Params[i].Name, paramTypes[i], cl.Params[i].Span);
        CheckBlock(cl.Body);
        PopScope();

        var captures = _closureCaptures[^1].OrderBy(l => l.Slot).ToList();
        _closureCaptures.RemoveAt(_closureCaptures.Count - 1);
        _closureDepth--;

        // 捕获表先记下，FrameSize 等所在的函数体检查完再补（那时才知道槽位总数）
        _bodyClosures.Add((cl, captures));
        _ann.SetClosureInfo(cl, captures, 0);

        _returnType = savedReturn;
        _currentName = savedName;

        return new TyFn(paramTypes, ret);
    }
}
