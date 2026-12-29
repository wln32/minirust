using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

/// <summary>
/// Pass 2：签名与 trait 完备性（docs/SEMA.md §4）。
///
/// 检查项：
///   · 参数名重复（E0210）
///   · self 只能作方法首参、不能出现在自由函数里（E0209）
///   · v1 规定 trait / impl 的方法必须带 self（E0407）—— 没有 receiver 就没有调用语法
///   · impl 缺 trait 方法（E0401）/ impl 多出方法（E0402）/ 签名不匹配（E0405）
///   · 同类型被多个 trait 提供同名方法（E0406）
///
/// 同时填 SemaTables.MethodsByType（供 Pass 3 查方法、后续解释器用）。
/// </summary>
public sealed class SignatureChecker
{
    private readonly SemaTables _tables;
    private readonly DiagnosticBag _diags;

    public SignatureChecker(SemaTables tables, DiagnosticBag diags)
    {
        _tables = tables;
        _diags = diags;
    }

    public void Check()
    {
        foreach (var fn in _tables.Functions.Values)
            CheckParams(fn.Ast?.Params, isMethod: false, $"函数 '{fn.Name}'", fn.Ast?.Span ?? fn.DeclSpan);

        foreach (var tr in _tables.Traits.Values)
        {
            if (tr.Ast is null) continue;              // 内建 trait 没有 Ast，跳过
            foreach (var item in tr.Ast.Items)
                CheckParams(item.Params, isMethod: true, $"trait '{tr.Name}' 的方法 '{item.Name}'", item.Span);
        }

        foreach (var im in _tables.Impls)
            CheckImpl(im);

        BuildMethodTable();
    }

    // ── 形参 / self ───────────────────────────────────────────────────

    private void CheckParams(IReadOnlyList<Param>? @params, bool isMethod, string owner, SourceSpan methodSpan)
    {
        if (@params is null) return;

        var selfIndex = -1;
        for (var i = 0; i < @params.Count; i++)
        {
            if (@params[i].Type is null) { selfIndex = i; break; }   // 语法层用 Type == null 表示 self
        }

        if (!isMethod && selfIndex >= 0)
        {
            _diags.Error(DiagnosticCodes.MisplacedSelf,
                $"{owner}：self 只能出现在 trait / impl 的方法里", @params[selfIndex].Span,
                "自由函数要接收某个值请写成普通参数");
        }
        else if (isMethod && selfIndex < 0)
        {
            _diags.Error(DiagnosticCodes.MethodMissingSelf,
                $"{owner} 必须带 self 作为第一个参数", methodSpan,
                "v1 只有 x.m(...) 这种调用形式，没有 self 的方法无法被调用");
        }
        else if (selfIndex > 0)
        {
            _diags.Error(DiagnosticCodes.MisplacedSelf,
                $"{owner}：self 必须是第一个参数", @params[selfIndex].Span);
        }

        var seen = new HashSet<string>();
        foreach (var p in @params)
        {
            if (p.Type is null) continue;
            if (!seen.Add(p.Name))
                _diags.Error(DiagnosticCodes.DuplicateParam, $"{owner} 的参数名 '{p.Name}' 重复", p.Span);
        }
    }

    // ── impl 与 trait 的对应关系 ──────────────────────────────────────

    private void CheckImpl(ImplSymbol im)
    {
        var label = $"impl {im.Trait.Name} for {TyDisplay.Print(im.TargetType)}";

        if (im.Ast is not null)
            foreach (var fn in im.Ast.Fns)
                CheckParams(fn.Params, isMethod: true, $"{label} 的方法 '{fn.Name}'", fn.Span);

        // 1) impl 里出现 trait 未声明的方法（Pass 0 已经把它们标记成 Slot = -1）
        foreach (var m in im.Methods)
        {
            var declared = im.Trait.Method(m.Name);
            if (declared is null)
            {
                _diags.Error(DiagnosticCodes.ExtraImplMethod,
                    $"{label}：trait '{im.Trait.Name}' 没有声明方法 '{m.Name}'", m.DeclSpan);
                continue;
            }
            CompareSignature(m, declared, im.Trait);
        }

        // 2) trait 里没有默认实现、impl 也没写的方法
        foreach (var dm in im.Trait.Methods)
        {
            if (dm.HasDefaultBody) continue;
            if (im.Methods.Any(m => m.Name == dm.Name)) continue;
            _diags.Error(DiagnosticCodes.MissingTraitMethod,
                $"{label} 缺少方法 '{dm.Name}'", im.Span,
                "trait 里没有默认实现的方法必须在 impl 里写出来");
        }
    }

    private void CompareSignature(MethodSymbol impl, MethodSymbol decl, TraitSymbol trait)
    {
        var name = $"{trait.Name}.{decl.Name}";

        if (impl.HasSelf != decl.HasSelf)
        {
            _diags.Error(DiagnosticCodes.MethodSignatureMismatch,
                $"方法 '{name}' 的 self 不一致：trait 里{(decl.HasSelf ? "有" : "没有")} self，impl 里{(impl.HasSelf ? "有" : "没有")}",
                impl.DeclSpan);
            return;
        }

        if (impl.Params.Count != decl.Params.Count)
        {
            _diags.Error(DiagnosticCodes.MethodSignatureMismatch,
                $"方法 '{name}' 的参数个数不匹配：期望 {decl.Params.Count} 个（不含 self），实际 {impl.Params.Count} 个",
                impl.DeclSpan);
            return;                                    // 参数个数不对就不再逐个比，避免刷屏
        }

        for (var i = 0; i < decl.Params.Count; i++)
        {
            if (Ty.Same(impl.Params[i].Type, decl.Params[i].Type)) continue;
            _diags.Error(DiagnosticCodes.MethodSignatureMismatch,
                $"方法 '{name}' 第 {i + 1} 个参数类型不匹配：期望 {decl.Params[i].Type}，实际 {impl.Params[i].Type}",
                impl.Params[i].DeclSpan);
        }

        if (!SameReturn(impl.ReturnType, decl.ReturnType))
        {
            _diags.Error(DiagnosticCodes.MethodSignatureMismatch,
                $"方法 '{name}' 的返回类型不匹配：期望 {ShowReturn(decl.ReturnType)}，实际 {ShowReturn(impl.ReturnType)}",
                impl.DeclSpan);
        }
    }

    private static bool SameReturn(Ty? a, Ty? b)
        => (a, b) switch
        {
            (null, null) => true,
            (null, _) or (_, null) => false,
            _ => Ty.Same(a, b),
        };

    private static string ShowReturn(Ty? t) => t is null ? "无返回值" : t.ToString();

    // ── 方法表 ────────────────────────────────────────────────────────

    private void BuildMethodTable()
    {
        foreach (var im in _tables.Impls)
        {
            var key = im.TargetType;
            if (!_tables.MethodsByType.TryGetValue(key, out var map))
                _tables.MethodsByType[key] = map = new Dictionary<string, MethodSymbol>();

            // trait 的默认实现先占位（impl 可以覆盖）
            foreach (var dm in im.Trait.Methods)
            {
                if (dm.HasDefaultBody && !map.ContainsKey(dm.Name))
                    map[dm.Name] = dm;
            }

            // impl 里写的实现覆盖上去；来自**另一个** trait 的同名方法算歧义
            foreach (var m in im.Methods)
            {
                // trait 没声明的方法（已报 E0402）不进方法表，否则 x.d() 会解析到一个非法目标
                if (im.Trait.Method(m.Name) is null) continue;

                // 这个类型已经有内建实现（如 i32 的 show）—— 用户的 impl 会覆盖它，提醒一句
                if (Prelude.TryBuiltinMethod(_tables, im.TargetType, m.Name) is { } builtin)
                {
                    _diags.Warning(DiagnosticCodes.BuiltinMethodShadowed,
                        $"{TyDisplay.Print(im.TargetType)} 的 '{m.Name}' 已有内建实现（trait {builtin.Trait?.Name}），这个 impl 会覆盖它",
                        m.DeclSpan,
                        "调用点会走你写的这个实现；如果只是想加新方法，换个名字");
                }

                if (map.TryGetValue(m.Name, out var existing) && !ReferenceEquals(existing, m)
                    && !ReferenceEquals(existing.Trait, m.Trait))
                {
                    _diags.Error(DiagnosticCodes.AmbiguousMethod,
                        $"类型 '{TyDisplay.Print(im.TargetType)}' 的方法 '{m.Name}' 有歧义：trait '{existing.Trait?.Name}' 和 '{im.Trait.Name}' 都提供了它",
                        m.DeclSpan,
                        "v1 没有 trait 消歧语法（没有 <T as Trait>），请改名避免冲突");
                    continue;
                }
                map[m.Name] = m;
            }
        }
    }
}
