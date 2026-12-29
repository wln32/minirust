using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// Pass 1：类型解析（docs/SEMA.md §3）。
///
/// 两件事：
///   1. 对外提供 <see cref="Resolve"/>：TypeRef（语法层）→ Ty（语义层），Pass 3 检查函数体时也要用
///   2. <see cref="ResolveAll"/>：把 Pass 0 建好的符号骨架上的类型一次性回填
///      （字段、形参、返回类型）。回填失败的位置留 TyError，不再二次报错。
///
/// 不解析函数体里的 let 注解 / 闭包参数 / as-is 目标 —— 那些由 Pass 3 调 Resolve()。
/// </summary>
public sealed class TypeResolver
{
    private readonly SemaTables _tables;
    private readonly DiagnosticBag _diags;

    public TypeResolver(SemaTables tables, DiagnosticBag diags)
    {
        _tables = tables;
        _diags = diags;
    }

    // ── 单个类型引用 ──────────────────────────────────────────────────

    public Ty Resolve(TypeRef typeRef)
    {
        switch (typeRef)
        {
            case PrimitiveTypeRef p:
                return p.Kind switch
                {
                    TokenKind.KwU8 => new TyU8(),
                    TokenKind.KwI32 => new TyI32(),
                    TokenKind.KwI64 => new TyI64(),
                    TokenKind.KwF64 => new TyF64(),
                    TokenKind.KwString => new TyString(),
                    TokenKind.KwBool => new TyBool(),
                    _ => Error(DiagnosticCodes.UndefinedType, $"未知的基础类型 {p.Kind}", p.Span),
                };

            case NamedTypeRef n:
                if (_tables.Structs.TryGetValue(n.Name, out var st)) return new TyStruct(st);
                if (_tables.Traits.ContainsKey(n.Name))
                    return Error(DiagnosticCodes.UndefinedType,
                        $"'{n.Name}' 是 trait，不能直接当类型用", n.Span,
                        $"trait 作为类型必须写 dyn {n.Name}");
                return Error(DiagnosticCodes.UndefinedType, $"未定义的类型 '{n.Name}'", n.Span);

            case SliceTypeRef s:
                return new TySlice(Resolve(s.Element));

            case ArrayTypeRef a:
                return new TyArray(Resolve(a.Element), a.Length);

            case FnTypeRef f:
                return new TyFn(
                    f.Params.Select(Resolve).ToList(),
                    f.ReturnType is null ? null : Resolve(f.ReturnType));

            case DynTypeRef d:
                if (_tables.Traits.TryGetValue(d.TraitName, out var tr)) return new TyDyn(tr);
                if (_tables.Structs.ContainsKey(d.TraitName))
                    return Error(DiagnosticCodes.NotATrait,
                        $"dyn {d.TraitName}：'{d.TraitName}' 是 struct，不是 trait", d.Span);
                return Error(DiagnosticCodes.UndefinedType, $"未定义的类型 '{d.TraitName}'", d.Span);

            case ErrorTypeRef:
                return new TyError();       // parser 已经报过了，静默

            default:
                return new TyError();
        }
    }

    private Ty Error(string code, string message, SourceSpan span, string? hint = null)
    {
        _diags.Error(code, message, span, hint);
        return new TyError();
    }

    // ── 批量回填 ──────────────────────────────────────────────────────

    public void ResolveAll()
    {
        foreach (var st in _tables.Structs.Values) ResolveStruct(st);
        foreach (var fn in _tables.Functions.Values) ResolveFn(fn);
        foreach (var tr in _tables.Traits.Values) ResolveTrait(tr);
        foreach (var im in _tables.Impls) ResolveImpl(im);
    }

    private void ResolveStruct(StructSymbol st)
    {
        if (st.Ast is null) return;
        foreach (var field in st.Fields)
        {
            var decl = st.Ast.Fields.FirstOrDefault(d => d.Name == field.Name);
            if (decl is not null) field.Type = Resolve(decl.Type);
        }
    }

    private void ResolveFn(FnSymbol fn)
    {
        if (fn.Ast is null) return;
        FillParams(fn.Ast.Params, fn.Params);
        fn.ReturnType = fn.Ast.ReturnType is null ? null : Resolve(fn.Ast.ReturnType);
    }

    private void ResolveTrait(TraitSymbol tr)
    {
        if (tr.Ast is null) return;
        foreach (var m in tr.Methods)
        {
            var item = tr.Ast.Items.FirstOrDefault(i => i.Name == m.Name);
            if (item is null) continue;
            FillParams(item.Params, m.Params);
            m.ReturnType = item.ReturnType is null ? null : Resolve(item.ReturnType);
        }
    }

    private void ResolveImpl(ImplSymbol im)
    {
        if (im.Ast is null) return;
        foreach (var m in im.Methods)
        {
            var fn = im.Ast.Fns.FirstOrDefault(f => f.Name == m.Name);
            if (fn is null) continue;                 // 重复同名方法被 Pass 0 跳过的那些
            FillParams(fn.Params, m.Params);
            m.ReturnType = fn.ReturnType is null ? null : Resolve(fn.ReturnType);
        }
    }

    /// <summary>按非 self 参数逐个回填（与 DeclCollector.BuildParams 的取法保持一致）。</summary>
    private void FillParams(IReadOnlyList<Param> astParams, IReadOnlyList<ParamSymbol> symbols)
    {
        var i = 0;
        foreach (var p in astParams)
        {
            if (p.Type is null) continue;             // self 不是普通形参
            if (i < symbols.Count) symbols[i].Type = Resolve(p.Type);
            i++;
        }
    }
}
