namespace MiniRust.Sema;

// ─────────────────────────────────────────────────────────────────────
// 语义层的类型（docs/SEMA.md §3）。只有数据，不含检查逻辑。
//
// 约定：
//   · Ty 全是不可变 record ⇒ 相等判定是结构相等
//   · 内含符号的字段（StructSymbol / TraitSymbol）按引用相等：一个声明 = 一个实例
//   · 所有"两侧必须同类型"的判断都用 Ty.Same(a, b)，不要写裸 a == b
// ─────────────────────────────────────────────────────────────────────

public abstract record Ty
{
    /// <summary>错误哨兵。它和任何类型都算"相等"，用来抑制错误级联。</summary>
    public virtual bool IsError => false;

    /// <summary>u8 / i32 / i64</summary>
    public virtual bool IsInteger => false;

    /// <summary>整数或 f64</summary>
    public virtual bool IsNumeric => false;

    /// <summary>能出现在 is / as 左边的引用类型（struct / dyn / string / 数组 / 切片）</summary>
    public virtual bool IsReferenceType => false;

    public override string ToString() => TyDisplay.Print(this);

    /// <summary>
    /// 类型相等判定。任一侧是 TyError 就返回 true，并且调用方**不应再报错**。
    /// 检查器里每个"必须同类型"的位置都用它。
    /// </summary>
    public static bool Same(Ty a, Ty b) => a.IsError || b.IsError || a.Equals(b);
}

public sealed record TyU8 : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsInteger => true;
    public override bool IsNumeric => true;
}

public sealed record TyI32 : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsInteger => true;
    public override bool IsNumeric => true;
}

public sealed record TyI64 : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsInteger => true;
    public override bool IsNumeric => true;
}

public sealed record TyF64 : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsNumeric => true;
}

public sealed record TyString : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsReferenceType => true;
}

public sealed record TyBool : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
}

public sealed record TyStruct(StructSymbol Sym) : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsReferenceType => true;
    public string Name => Sym.Name;
}

/// <summary>切片 [T]：底层数组的视图（引用语义）。</summary>
public sealed record TySlice(Ty Element) : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsReferenceType => true;
}

/// <summary>定长数组 [T; N]：值语义（赋值/传参复制）。</summary>
public sealed record TyArray(Ty Element, long Length) : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsReferenceType => true;
}

/// <summary>函数 / 闭包类型。Return 为 null 表示"无返回值"。</summary>
public sealed record TyFn : Ty
{
    public IReadOnlyList<Ty> Params { get; }
    public Ty? Return { get; }

    public TyFn(IReadOnlyList<Ty> @params, Ty? ret)
    {
        Params = @params;
        Return = ret;
    }

    // record 默认对 IReadOnlyList 按引用比较，必须自己实现值比较，
    // 否则两个同形的 fn(i32) -> i32 永远不想等
    public override string ToString() => TyDisplay.Print(this);

    public bool Equals(TyFn? other)
    {
        if (other is null) return false;
        if (Params.Count != other.Params.Count) return false;
        for (var i = 0; i < Params.Count; i++)
            if (!Equals(Params[i], other.Params[i])) return false;
        return Equals(Return, other.Return);
    }

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Return);
        foreach (var p in Params) h.Add(p);
        return h.ToHashCode();
    }
}

/// <summary>trait object：dyn Trait。</summary>
public sealed record TyDyn(TraitSymbol Sym) : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsReferenceType => true;
    public string Name => Sym.Name;
}

public sealed record TyError : Ty
{
    // record 会自动合成 ToString()（打印成 TyI32 { IsError = False, ... }），
    // 基类里的 override 会被它覆盖 —— 所以每个具体类型都要自己声明一次。
    public override string ToString() => TyDisplay.Print(this);
    public override bool IsError => true;
}

/// <summary>Ty 的打印。格式与 AstPrinter.TypeText 保持一致。</summary>
public static class TyDisplay
{
    public static string Print(Ty t) => t switch
    {
        TyU8 => "u8",
        TyI32 => "i32",
        TyI64 => "i64",
        TyF64 => "f64",
        TyString => "string",
        TyBool => "bool",
        TyStruct s => s.Sym.Name,
        TySlice s => "[" + Print(s.Element) + "]",
        TyArray a => $"[{Print(a.Element)}; {a.Length}]",
        TyFn f => $"fn({string.Join(", ", f.Params.Select(Print))})" + (f.Return is null ? "" : $" -> {Print(f.Return)}"),
        TyDyn d => "dyn " + d.Sym.Name,
        TyError => "<error>",
        _ => "?",
    };
}
