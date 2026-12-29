namespace MiniRust.Sema;

// ─────────────────────────────────────────────────────────────────────
// 挂在 Node.Resolved 上的解析结果（docs/SEMA.md §5.8）。
// Pass 3 把"这个名字到底指向什么"写回 AST，后面的解释器/VM 就不用再解析一遍。
//
// 用法示例：
//   IdentExpr.Ty = new TyI32();  IdentExpr.Resolved = new ResolvedLocal(local);
//   CallExpr.Resolved  = new ResolvedMethod(method) 或 new ResolvedVirtualCall(trait, slot)
//   FieldExpr.Resolved = new ResolvedField(field)
// ─────────────────────────────────────────────────────────────────────

public abstract record Resolution;

/// <summary>标识符指向一个局部变量。</summary>
public sealed record ResolvedLocal(LocalSymbol Local) : Resolution;

/// <summary>标识符是 self（impl / trait 方法的接收者）。</summary>
public sealed record ResolvedSelf() : Resolution;

/// <summary>标识符指向顶层函数。</summary>
public sealed record ResolvedFunction(FnSymbol Fn) : Resolution;

/// <summary>标识符指向内建函数。</summary>
public sealed record ResolvedBuiltin(BuiltinId Id) : Resolution;

/// <summary>x.f 是字段访问。</summary>
public sealed record ResolvedField(FieldSymbol Field) : Resolution;

/// <summary>x.m() 是静态派发的方法调用（x 是具体类型）。</summary>
public sealed record ResolvedMethod(MethodSymbol Method) : Resolution;

/// <summary>x.m() 是 dyn 虚调用：运行时按 Slot 从虚表取实现。</summary>
public sealed record ResolvedVirtualCall(TraitSymbol Trait, int Slot) : Resolution;

/// <summary>callee 是个值（闭包 / fn 类型变量）⇒ 间接调用。</summary>
public sealed record ResolvedIndirect() : Resolution;

/// <summary>struct 字面量指向哪个 struct。</summary>
public sealed record ResolvedStructLiteral(StructSymbol Struct) : Resolution;
