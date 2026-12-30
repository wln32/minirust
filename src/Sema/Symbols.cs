using MiniRust.Diagnostics;
using MiniRust.Syntax;

namespace MiniRust.Sema;

// ─────────────────────────────────────────────────────────────────────
// 符号声明（docs/SEMA.md §2 / §5.8）。只有数据，不含逻辑。
//
// 约定：
//   · 符号用**引用相等**（一个声明 = 一个实例），不要给它们加相等的语义
//   · 类型字段（FieldSymbol.Type / ParamSymbol.Type / LocalSymbol.Type）建表时还没有，
//     Pass 1 回填；默认值是 TyError ⇒ 万一忘了回填会安静地抑制报错而不是崩掉
//   · 函数/方法的 ReturnType 用 null 表示"无返回值"，不要用 TyError
//   · XxxDecl? Ast 指回语法树节点，方便报错定位与后续解释器直接取
// ─────────────────────────────────────────────────────────────────────

public abstract class Symbol
{
    public string Name { get; }
    public SourceSpan DeclSpan { get; }

    protected Symbol(string name, SourceSpan declSpan)
    {
        Name = name;
        DeclSpan = declSpan;
    }

    public override string ToString() => $"{GetType().Name}({Name})";
}

// ── 函数 ──────────────────────────────────────────────────────────────

public sealed class FnSymbol : Symbol
{
    public int Id { get; }

    /// <summary>形参（不含 self；self 只出现在方法里）。类型在 Pass 1 回填。</summary>
    public IReadOnlyList<ParamSymbol> Params { get; }

    /// <summary>null = 无返回类型（语法上省略了 '->'）⇒ 只能作语句调用。Pass 1 回填。</summary>
    public Ty? ReturnType { get; set; }

    /// <summary>
    /// 这个函数体一共用了多少槽位（Pass 3 收尾写回）。解释器开帧用：
    /// new Value[SlotCount]。含形参、局部变量、以及体内闭包的形参/局部（共用同一套槽位空间）。
    /// </summary>
    public int SlotCount { get; set; }

    public FnDecl? Ast { get; set; }

    public FnSymbol(int id, string name, SourceSpan declSpan, IReadOnlyList<ParamSymbol> @params)
        : base(name, declSpan)
    {
        Id = id;
        Params = @params;
    }
}

public sealed class ParamSymbol
{
    public string Name { get; }
    public int Index { get; }
    public SourceSpan DeclSpan { get; }

    /// <summary>Pass 1 回填。</summary>
    public Ty Type { get; set; } = new TyError();

    public ParamSymbol(string name, int index, SourceSpan declSpan)
    {
        Name = name;
        Index = index;
        DeclSpan = declSpan;
    }

    public override string ToString() => $"{Name}: {Type}";
}

// ── struct ────────────────────────────────────────────────────────────

public sealed class StructSymbol : Symbol
{
    /// <summary>字段列表，保持声明顺序 = 字段下标 = 解释器的布局顺序。</summary>
    public IReadOnlyList<FieldSymbol> Fields { get; }

    public StructDecl? Ast { get; set; }

    public StructSymbol(string name, SourceSpan declSpan, IReadOnlyList<FieldSymbol> fields)
        : base(name, declSpan)
    {
        Fields = fields;
    }

    public FieldSymbol? Field(string name)
    {
        foreach (var f in Fields)
            if (f.Name == name) return f;
        return null;
    }
}

public sealed class FieldSymbol
{
    public string Name { get; }
    public int Index { get; }
    public SourceSpan DeclSpan { get; }

    /// <summary>Pass 1 回填。</summary>
    public Ty Type { get; set; } = new TyError();

    public FieldSymbol(string name, int index, SourceSpan declSpan)
    {
        Name = name;
        Index = index;
        DeclSpan = declSpan;
    }

    public override string ToString() => $".{Name}: {Type}";
}

// ── trait / 方法 / impl ───────────────────────────────────────────────

public sealed class TraitSymbol : Symbol
{
    /// <summary>trait 里声明的方法，保持声明顺序 = dyn 虚表槽位顺序。</summary>
    public IReadOnlyList<MethodSymbol> Methods { get; }

    public TraitDecl? Ast { get; set; }

    public TraitSymbol(string name, SourceSpan declSpan, IReadOnlyList<MethodSymbol> methods)
        : base(name, declSpan)
    {
        Methods = methods;
    }

    public MethodSymbol? Method(string name)
    {
        foreach (var m in Methods)
            if (m.Name == name) return m;
        return null;
    }
}

/// <summary>
/// 方法。trait 里的声明和 impl 里的实现共用这个类型：
///   声明侧：Trait != null，OwnerType == null，HasDefaultBody 表示有没有默认实现，Slot = 声明下标
///   实现侧：Trait = 所属 trait，OwnerType = impl 的目标类型，ImplFn 指向 impl 里的 FnDecl
/// </summary>
public sealed class MethodSymbol
{
    public int Id { get; }
    public string Name { get; }
    public SourceSpan DeclSpan { get; }

    /// <summary>所属 trait。trait 符号建好之后回填，所以是可写的。</summary>
    public TraitSymbol? Trait { get; set; }

    /// <summary>impl 的目标类型；trait 声明侧为 null。</summary>
    public StructSymbol? OwnerType { get; set; }

    /// <summary>首参是不是 self。</summary>
    public bool HasSelf { get; }

    /// <summary>形参（不含 self）。类型在 Pass 1 回填。</summary>
    public IReadOnlyList<ParamSymbol> Params { get; }

    /// <summary>null = 无返回值。Pass 1 回填。</summary>
    public Ty? ReturnType { get; set; }

    /// <summary>trait 里带默认实现（impl 可以不写）。</summary>
    public bool HasDefaultBody { get; }

    /// <summary>
    /// 内建方法（Prelude 注册的 show / len）。没有源码 body，运行时按接收者的值种类分派。
    /// 显式标记是为了让解释器不用靠"ImplFn == null 且没有默认实现"去猜。
    /// </summary>
    public bool IsBuiltin { get; set; }

    /// <summary>这个方法体一共用了多少槽位（Pass 3 收尾写回）。解释器开帧用。</summary>
    public int SlotCount { get; set; }

    /// <summary>
    /// dyn 虚调用槽位号 = 在 trait 方法声明里的下标；-1 表示未分配
    /// （impl 里出现 trait 未声明的方法时也是 -1）。
    /// </summary>
    public int Slot { get; set; } = -1;

    /// <summary>impl 里的实现节点；只有 trait 默认实现时可以为 null。</summary>
    public FnDecl? ImplFn { get; set; }

    public MethodSymbol(int id, string name, SourceSpan declSpan, TraitSymbol? trait,
                        bool hasSelf, IReadOnlyList<ParamSymbol> @params, bool hasDefaultBody)
    {
        Id = id;
        Name = name;
        DeclSpan = declSpan;
        Trait = trait;
        HasSelf = hasSelf;
        Params = @params;
        HasDefaultBody = hasDefaultBody;
    }

    public override string ToString()
    {
        var list = new List<string>();
        if (HasSelf) list.Add("self");
        foreach (var p in Params) list.Add(p.Name);
        return $"{Name}({string.Join(", ", list)})";
    }
}

public sealed class ImplSymbol
{
    public TraitSymbol Trait { get; }

    /// <summary>
    /// impl 的目标类型。可以是 struct（TyStruct），也可以是**基础类型**（TyI32 / TyString …），
    /// 所以用 Ty 而不是 StructSymbol —— 和 MethodsByType 用 Ty 作键是同一个理由。
    /// </summary>
    public Ty TargetType { get; }

    /// <summary>目标是 struct 时的便捷取值；基础类型的 impl 为 null。</summary>
    public StructSymbol? Struct => (TargetType as TyStruct)?.Sym;

    public IReadOnlyList<MethodSymbol> Methods { get; }
    public SourceSpan Span { get; }
    public ImplDecl? Ast { get; set; }

    public ImplSymbol(TraitSymbol trait, Ty targetType, IReadOnlyList<MethodSymbol> methods, SourceSpan span)
    {
        Trait = trait;
        TargetType = targetType;
        Methods = methods;
        Span = span;
    }

    public override string ToString() => $"impl {Trait.Name} for {TyDisplay.Print(TargetType)}";
}

/// <summary>一条"某函数里的某局部变量被闭包捕获"的记录（Pass 3 产出）。</summary>
public sealed record CapturedLocal(string Owner, LocalSymbol Local);

// ── 局部变量（Pass 3 用）─────────────────────────────────────────────

public sealed class LocalSymbol
{
    public string Name { get; }
    public SourceSpan DeclSpan { get; }

    /// <summary>函数内槽号，由 TypeChecker 分配（形参也在同一套槽里）。</summary>
    public int Slot { get; }

    /// <summary>Pass 3 填。</summary>
    public Ty Type { get; set; } = new TyError();

    /// <summary>被闭包捕获 ⇒ 解释器必须把它放进堆单元（GC 引用）。</summary>
    public bool Captured { get; set; }

    public LocalSymbol(string name, SourceSpan declSpan, int slot)
    {
        Name = name;
        DeclSpan = declSpan;
        Slot = slot;
    }

    public override string ToString() => $"local {Name}: {Type} @slot{Slot}";
}
