using MiniRust.Diagnostics;
using MiniRust.Sema;

namespace MiniRust.Syntax;

/// <summary>
/// AST 根节点。Span 由 parser 在构造后填充（parser 的 Sp() 助手），
/// 所以用可写属性而不是构造参数，避免每个 record 都要重复传 Span。
/// Ty / Resolved 由语义分析（Pass 3）填充，语法分析完全不碰它们。
/// </summary>
public abstract record Node
{
    public SourceSpan Span { get; set; }

    /// <summary>语义分析算出的类型。parser 不填（保持 null）。</summary>
    public Ty? Ty { get; set; }

    /// <summary>
    /// 语义分析解析出的符号信息，取值是 Resolution 的各种子类型
    /// （ResolvedLocal / ResolvedField / ResolvedMethod / ResolvedVirtualCall / …）。
    /// 用 object 是为了不让语法层依赖具体有哪些解析结果。
    /// </summary>
    public object? Resolved { get; set; }
}

// ── 顶层声明 ──────────────────────────────────────────────────────────
public sealed record Program(IReadOnlyList<Decl> Decls) : Node;

public abstract record Decl : Node;

public sealed record FnDecl(string Name, IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt Body) : Decl;

/// <summary>参数。self 参数的 Type 为 null（类型由 impl 的目标类型决定）。</summary>
public sealed record Param(string Name, TypeRef? Type) : Node;

public sealed record StructDecl(string Name, IReadOnlyList<FieldDecl> Fields) : Decl;

public sealed record FieldDecl(string Name, TypeRef Type) : Node;

public sealed record TraitDecl(string Name, IReadOnlyList<TraitItem> Items) : Decl;

public sealed record TraitItem(string Name, IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt? DefaultBody) : Node;

/// <summary>impl Trait for TargetType。TargetType 是完整类型（struct 名 / 基础类型 / [T] / [T; N]）。</summary>
public sealed record ImplDecl(string TraitName, TypeRef TargetType, IReadOnlyList<FnDecl> Fns) : Decl;

// ── 类型引用（语法层）─────────────────────────────────────────────────
public abstract record TypeRef : Node;

public sealed record PrimitiveTypeRef(TokenKind Kind) : TypeRef;              // u8 i32 i64 f64 string bool

public sealed record NamedTypeRef(string Name) : TypeRef;                     // struct 名

public sealed record SliceTypeRef(TypeRef Element) : TypeRef;                 // []i32

public sealed record ArrayTypeRef(long Length, TypeRef Element) : TypeRef;    // [5]i32

public sealed record FnTypeRef(IReadOnlyList<TypeRef> Params, TypeRef? ReturnType) : TypeRef;   // fn(i32) -> i32

public sealed record DynTypeRef(string TraitName) : TypeRef;                  // dyn Shape

public sealed record ErrorTypeRef() : TypeRef;                                // 错误恢复占位

// ── 语句 ──────────────────────────────────────────────────────────────
public abstract record Stmt : Node;

public sealed record BlockStmt(IReadOnlyList<Stmt> Stmts) : Stmt;

public sealed record LetStmt(string Name, TypeRef? AnnotatedType, Expr Init) : Stmt;

public sealed record ExprStmt(Expr Expr) : Stmt;

public sealed record IfStmt(Expr Cond, BlockStmt Then, Stmt? Else) : Stmt;

/// <summary>C 风格三段式 for：for [init]; [cond]; [post] { }。cond-only 形式时 Init/Post 为 null。</summary>
public sealed record ForStmt(Stmt? Init, Expr? Cond, Expr? Post, BlockStmt Body) : Stmt;

public sealed record LabeledStmt(string Label, Stmt Inner) : Stmt;

public sealed record ReturnStmt(Expr? Value) : Stmt;

public sealed record BreakStmt(string? Label) : Stmt;

public sealed record ContinueStmt(string? Label) : Stmt;

public sealed record EmptyStmt() : Stmt;

// ── 表达式 ────────────────────────────────────────────────────────────
public abstract record Expr : Node;

public sealed record IntLitExpr(long Value, string Raw) : Expr;

public sealed record FloatLitExpr(double Value, string Raw) : Expr;

public sealed record StringLitExpr(string Value, string Raw) : Expr;

public sealed record BoolLitExpr(bool Value) : Expr;

public sealed record IdentExpr(string Name) : Expr;

public sealed record SelfExpr() : Expr;

public sealed record UnaryExpr(TokenKind Op, Expr Operand) : Expr;

public sealed record BinaryExpr(Expr Left, TokenKind Op, Expr Right) : Expr;

/// <summary>赋值。没有值（无 unit 类型），只能出现在语句位置与 for 的 post 位置。</summary>
public sealed record AssignExpr(Expr Target, TokenKind Op, Expr Value) : Expr;

/// <summary>调用。函数调用与方法调用统一成这个形状：a.b(c) = Call(Field(a,b), [c])。</summary>
public sealed record CallExpr(Expr Callee, IReadOnlyList<Expr> Args) : Expr;

public sealed record FieldExpr(Expr Receiver, string Name) : Expr;

public sealed record IndexExpr(Expr Receiver, Expr Index) : Expr;

/// <summary>切片。a[1..4] / a[..2] / a[2..] / a[..] / a[1..=3]。</summary>
public sealed record SliceExpr(Expr Receiver, Expr? Start, Expr? End, bool Inclusive) : Expr;

public sealed record StructLitExpr(string TypeName, IReadOnlyList<FieldInit> Inits) : Expr;

public sealed record FieldInit(string Name, Expr Value) : Node;

public sealed record ArrayLitExpr(IReadOnlyList<Expr> Elements) : Expr;

public sealed record ArrayRepeatExpr(Expr Value, long Count) : Expr;

/// <summary>闭包。只支持全声明形式：fn(x: i32) -> i32 { ... }。</summary>
public sealed record ClosureExpr(IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt Body) : Expr;

public sealed record CastExpr(Expr Operand, TypeRef Target) : Expr;    // x as i32

public sealed record IsExpr(Expr Operand, TypeRef Target) : Expr;      // x is Point

public sealed record ParenExpr(Expr Inner) : Expr;

public sealed record ErrorExpr() : Expr;                               // 错误恢复占位
