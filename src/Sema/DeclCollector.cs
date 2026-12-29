using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// Pass 0：顶层收集（docs/SEMA.md §2）。
///
/// 职责只有两件：
///   1. 填满 SemaTables 的四张表（Functions / Structs / Traits / Impls）
///   2. 重复定义检查（函数 / struct / trait / 字段 / trait 方法 / impl / impl 方法）
///
/// **不解析类型**：ParamSymbol.Type、FieldSymbol.Type、ReturnType 都还是 TyError，
/// 由 Pass 1（TypeResolver）回填。所以这里对外只保证"名字齐全、符号骨架建好"。
///
/// 参数名重复、self 出现位置、impl 是否覆盖了 trait 方法 —— 这些都是 Pass 2 的事，这里不碰。
/// </summary>
public sealed class DeclCollector
{
    private readonly SemaTables _tables;
    private readonly DiagnosticBag _diags;
    private readonly List<ImplDecl> _pendingImpls = new();

    public DeclCollector(SemaTables tables, DiagnosticBag diags)
    {
        _tables = tables;
        _diags = diags;
    }

    public void Collect(Program program)
    {
        // 先把内建的 Show / Len 注册进表：否则 impl Show for Point 会报"未定义的类型 Show"
        Prelude.RegisterTraits(_tables);

        // 第一遍：把 fn / struct / trait 的名字全部登记完。
        // 这样声明顺序无关 —— impl 可以引用写在它后面的 trait 或 struct。
        foreach (var decl in program.Decls)
        {
            switch (decl)
            {
                case FnDecl fn: CollectFn(fn); break;
                case StructDecl st: CollectStruct(st); break;
                case TraitDecl tr: CollectTrait(tr); break;
                case ImplDecl im: _pendingImpls.Add(im); break;   // 名字还没齐，第二遍再处理
            }
        }

        // 第二遍：名字齐了，把 impl 挂到 trait / 类型上。
        foreach (var im in _pendingImpls) CollectImpl(im);
    }

    // ── 函数 ──────────────────────────────────────────────────────────

    private void CollectFn(FnDecl fn)
    {
        if (_tables.Functions.ContainsKey(fn.Name))
        {
            _diags.Error(DiagnosticCodes.DuplicateDefinition,
                $"重复定义函数 '{fn.Name}'", fn.Span,
                "同一个名字只能有一个顶层函数声明；先声明的那个生效");
            return;
        }

        // 自由函数里出现 self 由 Pass 2 报错；这里只是把它从形参表里剔掉
        var @params = BuildParams(fn.Params);
        var sym = new FnSymbol(_tables.AllocFnId(), fn.Name, fn.Span, @params) { Ast = fn };
        _tables.Functions.Add(fn.Name, sym);
    }

    // ── struct ────────────────────────────────────────────────────────

    private void CollectStruct(StructDecl st)
    {
        if (NameTaken(st.Name, st.Span, "struct")) return;

        var fields = new List<FieldSymbol>();
        var seen = new HashSet<string>();

        foreach (var f in st.Fields)
        {
            if (!seen.Add(f.Name))
            {
                _diags.Error(DiagnosticCodes.DuplicateDefinition,
                    $"struct '{st.Name}' 的字段 '{f.Name}' 重复定义", f.Span,
                    "字段名在同一个 struct 内必须唯一；重复的那个被忽略，字段下标以先声明的为准");
                continue;   // 跳过重复字段，保证后续字段下标连续
            }
            fields.Add(new FieldSymbol(f.Name, fields.Count, f.Span));
        }

        var sym = new StructSymbol(st.Name, st.Span, fields) { Ast = st };
        _tables.Structs.Add(st.Name, sym);
    }

    // ── trait ─────────────────────────────────────────────────────────

    private void CollectTrait(TraitDecl tr)
    {
        if (NameTaken(tr.Name, tr.Span, "trait")) return;

        var methods = new List<MethodSymbol>();
        var seen = new HashSet<string>();

        foreach (var item in tr.Items)
        {
            if (!seen.Add(item.Name))
            {
                _diags.Error(DiagnosticCodes.DuplicateDefinition,
                    $"trait '{tr.Name}' 的方法 '{item.Name}' 重复定义", item.Span,
                    "方法名在同一个 trait 内必须唯一");
                continue;
            }

            var hasSelf = HasSelfParam(item.Params);
            var m = new MethodSymbol(
                _tables.AllocMethodId(), item.Name, item.Span,
                trait: null,                                  // trait 符号建好后回填
                hasSelf: hasSelf,
                @params: BuildParams(item.Params),
                hasDefaultBody: item.DefaultBody is not null)
            {
                Slot = methods.Count,                          // 声明顺序 = dyn 虚表槽位号
            };
            methods.Add(m);
        }

        var sym = new TraitSymbol(tr.Name, tr.Span, methods) { Ast = tr };
        foreach (var m in methods) m.Trait = sym;              // 回填反向引用
        _tables.Traits.Add(tr.Name, sym);
    }

    // ── impl ──────────────────────────────────────────────────────────

    private void CollectImpl(ImplDecl im)
    {
        if (!_tables.Traits.TryGetValue(im.TraitName, out var trait))
        {
            if (_tables.Structs.ContainsKey(im.TraitName))
            {
                _diags.Error(DiagnosticCodes.NotATrait,
                    $"'{im.TraitName}' 是 struct，不是 trait", im.Span,
                    "impl 的第一个名字必须是 trait；写法是 impl Trait for 类型");
            }
            else
            {
                _diags.Error(DiagnosticCodes.UndefinedType,
                    $"未定义的类型 '{im.TraitName}'", im.Span,
                    "impl 的第一个名字必须是已声明的 trait");
            }
            return;
        }

        var type = ResolveImplTarget(im);
        if (type is null) return;

        foreach (var existing in _tables.Impls)
        {
            if (ReferenceEquals(existing.Trait, trait) && existing.TargetType.Equals(type))
            {
                _diags.Error(DiagnosticCodes.DuplicateImpl,
                    $"重复的 impl：'{trait.Name}' 已经为 '{TyDisplay.Print(type)}' 实现过了", im.Span);
                return;
            }
        }

        var methods = new List<MethodSymbol>();
        var seen = new HashSet<string>();

        foreach (var fn in im.Fns)
        {
            if (!seen.Add(fn.Name))
            {
                _diags.Error(DiagnosticCodes.DuplicateDefinition,
                    $"impl 里的方法 '{fn.Name}' 重复定义", fn.Span,
                    "同一个 impl 内方法名必须唯一；重复的那个被忽略");
                continue;
            }

            // 沿用它要覆盖的 trait 声明所占的槽位号；trait 里没有这个方法时留 -1，
            // 由 Pass 2 报 E0402（impl 了 trait 未声明的方法）
            var declared = trait.Method(fn.Name);

            var m = new MethodSymbol(
                _tables.AllocMethodId(), fn.Name, fn.Span,
                trait: trait,
                hasSelf: HasSelfParam(fn.Params),
                @params: BuildParams(fn.Params),
                hasDefaultBody: false)
            {
                OwnerType = (type as TyStruct)?.Sym,      // 基础类型的 impl 没有符号
                ImplFn = fn,
                Slot = declared?.Slot ?? -1,
            };
            methods.Add(m);
        }

        _tables.Impls.Add(new ImplSymbol(trait, type, methods, im.Span) { Ast = im });
    }

    /// <summary>
    /// impl 的目标类型：struct 名，或基础类型关键字（u8 / i32 / i64 / f64 / string / bool）。
    /// 基础类型没有符号，所以这里直接给出 Ty —— MethodsByType 按 Ty 作键，两边对得上。
    /// </summary>
    private Ty? ResolveImplTarget(ImplDecl im)
    {
        Ty? primitive = im.TypeName switch
        {
            "u8" => new TyU8(),
            "i32" => new TyI32(),
            "i64" => new TyI64(),
            "f64" => new TyF64(),
            "string" => new TyString(),
            "bool" => new TyBool(),
            _ => null,
        };
        if (primitive is not null) return primitive;

        if (_tables.Structs.TryGetValue(im.TypeName, out var st)) return new TyStruct(st);

        _diags.Error(DiagnosticCodes.UndefinedType,
            $"未定义的类型 '{im.TypeName}'", im.Span,
            "impl 的目标必须是已声明的 struct，或基础类型 u8 / i32 / i64 / f64 / string / bool");
        return null;
    }

    // ── 小工具 ────────────────────────────────────────────────────────

    /// <summary>trait 名与 struct 名共用一个名字空间（dyn X 要靠它区分），撞名就报错。</summary>
    private bool NameTaken(string name, SourceSpan span, string kind)
    {
        if (!_tables.TypeNameTaken(name)) return false;

        var hasStruct = _tables.Structs.ContainsKey(name);
        var hasTrait = _tables.Traits.ContainsKey(name);
        var other = hasStruct && hasTrait ? "struct 和 trait" : hasStruct ? "struct" : "trait";

        var hint = other == kind
            ? "同一个名字只能声明一次；先声明的那个生效"
            : "trait 名和 struct 名共用一个名字空间（dyn X 要靠它区分），不能同名";

        _diags.Error(DiagnosticCodes.DuplicateDefinition,
            $"重复定义 {kind} '{name}'：'{name}' 已被 {other} 占用", span, hint);
        return true;
    }

    /// <summary>语法层用 Param.Type == null 表示 self 参数。</summary>
    private static bool HasSelfParam(IReadOnlyList<Param> @params)
        => @params.Count > 0 && @params[0].Type is null;

    /// <summary>把 AST 形参转成 ParamSymbol 列表，跳过 self（它不算普通形参）。</summary>
    private static List<ParamSymbol> BuildParams(IReadOnlyList<Param> @params)
    {
        var list = new List<ParamSymbol>();
        foreach (var p in @params)
        {
            if (p.Type is null) continue;          // self
            list.Add(new ParamSymbol(p.Name, list.Count, p.Span));
        }
        return list;
    }
}
