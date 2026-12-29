namespace MiniRust.Sema;

// ─────────────────────────────────────────────────────────────────────
// 语义分析的"四张表"容器（docs/SEMA.md §2）。
//
// 填充顺序：
//   Pass 0 → Functions / Structs / Traits / Impls（DeclCollector）
//   Pass 1 → 回填各符号上的 Ty（TypeResolver）
//   Pass 2 → 填 MethodsByType（SignatureChecker）
//
// MethodsByType 的键是 **Ty** 不是符号：因为 [T].len() 对任意 T 成立，
// 内建方法要按"类型形状"判定，用符号作键做不到（泛型落地后更是无穷多）。
// ─────────────────────────────────────────────────────────────────────

public sealed class SemaTables
{
    public Dictionary<string, FnSymbol> Functions { get; } = new();
    public Dictionary<string, StructSymbol> Structs { get; } = new();
    public Dictionary<string, TraitSymbol> Traits { get; } = new();

    /// <summary>所有 impl，保持源码顺序。</summary>
    public List<ImplSymbol> Impls { get; } = new();

    /// <summary>
    /// Pass 2 填：类型 → (方法名 → 该类型上真正可用的实现)。
    /// 只放用户声明/实现的：impl 里写的，或 trait 里带默认实现的。
    /// 内建方法（show / len）不在这里，走 Prelude.TryBuiltinMethod 按形状查。
    /// </summary>
    public Dictionary<Ty, Dictionary<string, MethodSymbol>> MethodsByType { get; } = new();

    /// <summary>
    /// Pass 3 填：被闭包捕获的局部变量（按发现顺序）。解释器据此把这些变量放进堆单元 ——
    /// 因为闭包捕获的是共享引用，不是拷贝。
    /// </summary>
    public List<CapturedLocal> CapturedLocals { get; } = new();

    // ── id 分配器 ─────────────────────────────────────────────────────

    private int _nextFnId;
    private int _nextMethodId;

    public int AllocFnId() => _nextFnId++;
    public int AllocMethodId() => _nextMethodId++;

    // ── 查询助手 ──────────────────────────────────────────────────────

    public StructSymbol? FindStruct(string name)
        => Structs.TryGetValue(name, out var s) ? s : null;

    public TraitSymbol? FindTrait(string name)
        => Traits.TryGetValue(name, out var t) ? t : null;

    public FnSymbol? FindFunction(string name)
        => Functions.TryGetValue(name, out var f) ? f : null;

    /// <summary>trait 名与 struct 名共用一个名字空间（dyn X 要靠它区分），这里一并查。</summary>
    public bool TypeNameTaken(string name)
        => Structs.ContainsKey(name) || Traits.ContainsKey(name);

    public IEnumerable<ImplSymbol> ImplsOf(StructSymbol type)
        => Impls.Where(i => ReferenceEquals(i.Type, type));

    /// <summary>按类型取 impl：只有 TyStruct 才有 impl，其他类型返回空。</summary>
    public IEnumerable<ImplSymbol> ImplsOf(Ty type)
        => type is TyStruct s ? ImplsOf(s.Sym) : Enumerable.Empty<ImplSymbol>();

    public bool Implements(StructSymbol type, TraitSymbol trait)
        => Impls.Any(i => ReferenceEquals(i.Type, type) && ReferenceEquals(i.Trait, trait));

    public bool Implements(Ty type, TraitSymbol trait)
        => type is TyStruct s && Implements(s.Sym, trait);

    /// <summary>取某类型的可用方法（Pass 2 之后才有结果）。</summary>
    public MethodSymbol? LookupMethod(Ty type, string name)
        => MethodsByType.TryGetValue(type, out var methods) && methods.TryGetValue(name, out var m) ? m : null;

    /// <summary>某类型上所有同名方法的候选（用来判歧义）。</summary>
    public IEnumerable<MethodSymbol> AllMethodsNamed(Ty type, string name)
        => ImplsOf(type).SelectMany(i => i.Methods).Where(m => m.Name == name);
}
