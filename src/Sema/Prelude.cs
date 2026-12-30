namespace MiniRust.Sema;

// ─────────────────────────────────────────────────────────────────────
// prelude 的内建声明（docs/SEMA.md §9 的 D1 = 「暂时内建」）。
//
// 内容：
//   trait Show { fn show(self) -> string }   内建实现：u8 i32 i64 f64 bool string
//   trait Len  { fn len(self)  -> i32    }   内建实现：string / [T] / [T; N]
//   函数 print / println / panic
//
// 两点设计说明：
//   1. 内建实现**不建 ImplSymbol**，而是按"类型形状"判定（TryBuiltinMethod）。
//      因为 [T].len() 对任意 T 都成立，用符号表作键就得为每种切片预生成条目，
//      泛型落地后更是无穷多。方法解析时用类型形状判一次即可。
//   2. 以后有模块系统了，把这里的内容搬进 prelude.mrs 即可 —— 只是
//      "一个模块里声明两个 trait + 一堆 impl"，方法解析路径一行都不用改。
//
// 注意：string 的 '+' 拼接 和 '==' 比较是**运算符特例**，不是内建函数，
//       要在 TypeChecker 的运算符规则里直接处理。
// ─────────────────────────────────────────────────────────────────────

public enum BuiltinId
{
    Print,
    Println,
    Panic,
}

/// <summary>
/// 一个内建函数的签名。ReturnType 为 null = 无返回值。
/// AnyArg = true 表示**参数接受任意类型**（print / println：方便打任意结果，类型检查只查个数）。
/// </summary>
public sealed record BuiltinFn(BuiltinId Id, string Name, IReadOnlyList<Ty> ParamTypes, Ty? ReturnType,
                               bool AnyArg = false);

public static class Prelude
{
    public const string ShowTraitName = "Show";
    public const string LenTraitName = "Len";
    public const string ShowMethodName = "show";
    public const string LenMethodName = "len";

    public static readonly IReadOnlyList<BuiltinFn> Functions = new BuiltinFn[]
    {
        // print / println：接受**任意类型**的 1 个参数（AnyArg）—— 想打印什么都能打
        new(BuiltinId.Print,   "print",   new Ty[] { new TyString() }, null, AnyArg: true),
        new(BuiltinId.Println, "println", new Ty[] { new TyString() }, null, AnyArg: true),
        // panic 仍然只收 string
        new(BuiltinId.Panic,   "panic",   new Ty[] { new TyString() }, null),
    };

    public static BuiltinFn? Find(string name)
    {
        foreach (var f in Functions)
            if (f.Name == name) return f;
        return null;
    }

    /// <summary>
    /// 把内建 trait 注册进表（幂等）。DeclCollector 内部会调用它，
    /// 所以 impl Show for Point 能解析到 Show —— 不注册的话会报"未定义的类型 Show"。
    /// </summary>
    public static void RegisterTraits(SemaTables tables)
    {
        if (tables.Traits.ContainsKey(ShowTraitName)) return;

        tables.Traits[ShowTraitName] = MakeTrait(tables, ShowTraitName, ShowMethodName, new TyString());
        tables.Traits[LenTraitName] = MakeTrait(tables, LenTraitName, LenMethodName, new TyI32());
    }

    private static TraitSymbol MakeTrait(SemaTables tables, string traitName, string methodName, Ty returnType)
    {
        var m = new MethodSymbol(
            tables.AllocMethodId(), methodName, default,
            trait: null,
            hasSelf: true,
            @params: Array.Empty<ParamSymbol>(),
            hasDefaultBody: false)
        {
            ReturnType = returnType,
            Slot = 0,
            IsBuiltin = true,
        };
        var t = new TraitSymbol(traitName, default, new[] { m });
        m.Trait = t;
        return t;
    }

    /// <summary>
    /// 按类型形状查内建方法。找到就返回对应的 trait 方法符号（自带签名，Pass 3 直接用）。
    /// show ← u8/i32/i64/f64/bool/string；len ← string / [T] / [T; N]。
    /// </summary>
    public static MethodSymbol? TryBuiltinMethod(SemaTables tables, Ty receiver, string name)
    {
        var show = tables.FindTrait(ShowTraitName)?.Method(ShowMethodName);
        var len = tables.FindTrait(LenTraitName)?.Method(LenMethodName);

        if (name == ShowMethodName && show is not null
            && receiver is TyU8 or TyI32 or TyI64 or TyF64 or TyBool or TyString)
            return show;

        if (name == LenMethodName && len is not null
            && receiver is TyString or TySlice or TyArray)
            return len;

        return null;
    }
}
