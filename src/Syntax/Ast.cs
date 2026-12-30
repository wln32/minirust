using MiniRust.Diagnostics;

namespace MiniRust.Syntax;

/// <summary>
/// AST 根节点。Span 由 parser 在构造后填充（parser 的 Sp() 助手），
/// 所以用可写属性而不是构造参数，避免每个 record 都要重复传 Span。
///
/// **语法层不知道语义层**：类型标注和符号解析结果放在 sema 侧的旁表里
/// （MiniRust.Sema.Annotations），不挂在节点上 —— 这样语法树对 LSP 来说是
/// "同一种树 + 多份可独立存在的标注"。
///
/// 节点的 Span 约定：**整个节点的区间**。名字 token 自己另有 NameSpan / TraitNameSpan / LabelSpan
/// （见下面各处注释）—— 因为很多节点的 Span 从关键字或接收者开始，代替不了名字的位置。
/// </summary>
public abstract record Node
{
    public SourceSpan Span { get; set; }
}

// ── 顶层声明 ──────────────────────────────────────────────────────────

/// <summary>整个源文件。Decls 是顶层声明（fn / struct / trait / impl），顺序与源码一致。</summary>
public sealed record Program(IReadOnlyList<Decl> Decls) : Node;

/// <summary>顶层声明：FnDecl / StructDecl / TraitDecl / ImplDecl 四选一。</summary>
public abstract record Decl : Node;

/// <summary>函数声明。<br/>
/// ReturnType == null ⇒ **无返回值**（只能作语句调用；值位置报 E0310）。<br/>
/// Span 从 'fn' 开始，名字在 NameSpan。</summary>
public sealed record FnDecl(string Name, IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt Body) : Decl
{
    /// <summary>名字 token 自己的 span（节点 Span 从关键字开始，代替不了它）。</summary>
    public SourceSpan NameSpan { get; init; }
}

/// <summary>形参。<br/>
/// **Type == null ⇒ 这是 self 参数**（类型由 impl 的目标类型决定，语法层写不出来）。<br/>
/// Span 从名字开始。</summary>
public sealed record Param(string Name, TypeRef? Type) : Node;

/// <summary>struct 声明。Fields 的顺序 = 字段下标（解释器的布局顺序）。</summary>
public sealed record StructDecl(string Name, IReadOnlyList<FieldDecl> Fields) : Decl
{
    /// <summary>名字 token 自己的 span（节点 Span 从关键字开始，代替不了它）。</summary>
    public SourceSpan NameSpan { get; init; }
}

/// <summary>struct 字段。Span 从名字开始；字段间用 ';' 分隔（显式写或由 ASI 在换行处补）。</summary>
public sealed record FieldDecl(string Name, TypeRef Type) : Node;

/// <summary>trait 声明。Items 的顺序 = dyn 虚表槽位顺序。</summary>
public sealed record TraitDecl(string Name, IReadOnlyList<TraitItem> Items) : Decl
{
    /// <summary>名字 token 自己的 span（节点 Span 从关键字开始，代替不了它）。</summary>
    public SourceSpan NameSpan { get; init; }
}

/// <summary>trait 里的一个方法。<br/>
/// DefaultBody == null ⇒ **只有签名**（impl 必须提供实现，否则 E0401）；
/// DefaultBody != null ⇒ trait 里的默认实现。<br/>
/// Span 从 'fn' 开始，方法名在 NameSpan。</summary>
public sealed record TraitItem(string Name, IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt? DefaultBody) : Node
{
    /// <summary>名字 token 自己的 span（节点 Span 从关键字开始，代替不了它）。</summary>
    public SourceSpan NameSpan { get; init; }
}

/// <summary>impl Trait for TargetType。TargetType 是**完整类型**：struct 名 / 基础类型 / [T] / [T; N]
/// （dyn Trait 与 fn 类型在语义层被拒，E0409）。<br/>
/// Span 从 'impl' 开始，trait 名在 TraitNameSpan。</summary>
public sealed record ImplDecl(string TraitName, TypeRef TargetType, IReadOnlyList<FnDecl> Fns) : Decl
{
    /// <summary>trait 名 token 的 span（impl Show for Point 里的 Show）。</summary>
    public SourceSpan TraitNameSpan { get; init; }
}

// ── 类型引用（语法层）─────────────────────────────────────────────────

/// <summary>语法层的类型写法。语义层会用 TypeResolver 换成 Ty。</summary>
public abstract record TypeRef : Node;

/// <summary>基础类型。Kind ∈ KwU8 / KwI32 / KwI64 / KwF64 / KwString / KwBool。</summary>
public sealed record PrimitiveTypeRef(TokenKind Kind) : TypeRef;

/// <summary>用名字引用的 struct 类型（Point）。Span 就是那个标识符。</summary>
public sealed record NamedTypeRef(string Name) : TypeRef;

/// <summary>切片类型 [T]（如 [i32]）。</summary>
public sealed record SliceTypeRef(TypeRef Element) : TypeRef;

/// <summary>定长数组类型 [T; N]（如 [i32; 5]）。Length 必须是非负整数字面量。</summary>
public sealed record ArrayTypeRef(long Length, TypeRef Element) : TypeRef;

/// <summary>函数 / 闭包类型 fn(i32) -> i32。ReturnType == null ⇒ 无返回值。</summary>
public sealed record FnTypeRef(IReadOnlyList<TypeRef> Params, TypeRef? ReturnType) : TypeRef;

/// <summary>trait object 类型 dyn Trait。Span 从 'dyn' 开始，trait 名在 TraitNameSpan。</summary>
public sealed record DynTypeRef(string TraitName) : TypeRef
{
    /// <summary>trait 名 token 的 span（dyn Shape 里的 Shape）。</summary>
    public SourceSpan TraitNameSpan { get; init; }
}

/// <summary>parser 错误恢复的占位类型（真程序里不该出现）。</summary>
public sealed record ErrorTypeRef() : TypeRef;

// ── 语句 ──────────────────────────────────────────────────────────────

/// <summary>语句：BlockStmt / LetStmt / … / EmptyStmt。</summary>
public abstract record Stmt : Node;

/// <summary>代码块 { ... }。Span 覆盖花括号（LSP 折叠范围用它）。</summary>
public sealed record BlockStmt(IReadOnlyList<Stmt> Stmts) : Stmt;

/// <summary>let 声明。<br/>
/// Init **必填**（本语言没有默认值）；AnnotatedType == null ⇒ 类型由 Init 推断。<br/>
/// Span 从 'let' 开始，变量名在 NameSpan；语义层这个节点的 Resolved = ResolvedLocal(local)。</summary>
public sealed record LetStmt(string Name, TypeRef? AnnotatedType, Expr Init) : Stmt
{
    /// <summary>名字 token 自己的 span（节点 Span 从关键字开始，代替不了它）。</summary>
    public SourceSpan NameSpan { get; init; }
}

/// <summary>表达式语句。**D7：只允许 AssignExpr 或 CallExpr**（裸的 a + b 报 E0313）。</summary>
public sealed record ExprStmt(Expr Expr) : Stmt;

/// <summary>if / else if / else。Else 可以是 IfStmt（else if 链）或 BlockStmt（else）。<br/>
/// Cond 必须是 bool（E0308）。</summary>
public sealed record IfStmt(Expr Cond, BlockStmt Then, Stmt? Else) : Stmt;

/// <summary>C 风格三段式 for：for init ; cond ; post { body }。三种形态靠字段判：<br/>
/// · **Cond == null ⇒ 无条件循环**（死循环；"条件恒真" 不是用某个字面量表示的）<br/>
/// · Init 只能是 LetStmt（循环自带的变量，出循环就不可见）或 ExprStmt(AssignExpr)<br/>
/// · Post 是 AssignExpr（语法层已强制），三段式里可以为 null（如 for let i = 0; i &lt; 3; { }）<br/>
/// · 运行时语义：每轮 判 cond → body → post；**continue 也会执行 post**，break 不执行<br/>
/// · 标签不在这个节点上 —— 外面套的 LabeledStmt 才带 label</summary>
public sealed record ForStmt(Stmt? Init, Expr? Cond, Expr? Post, BlockStmt Body) : Stmt;

/// <summary>带标签的语句：label: for ... / label: { ... }。<br/>
/// **标签挂在这里，不在 ForStmt 上** —— break / continue 匹配时要靠它。<br/>
/// Span 从 label 开始，所以 label 名字的位置就是 Span 起点。</summary>
public sealed record LabeledStmt(string Label, Stmt Inner) : Stmt;

/// <summary>return。Value == null ⇒ 裸 return（在无返回值函数里合法）。</summary>
public sealed record ReturnStmt(Expr? Value) : Stmt;

/// <summary>break。Label == null ⇒ 跳本层循环。标签 token 的位置在 LabelSpan（没有标签时是 default）。</summary>
public sealed record BreakStmt(string? Label) : Stmt
{
    /// <summary>标签 token 的 span（没有标签时是 default）。</summary>
    public SourceSpan LabelSpan { get; init; }
}

/// <summary>continue。Label == null ⇒ 本层循环（并且会执行那个循环的 post）。</summary>
public sealed record ContinueStmt(string? Label) : Stmt
{
    /// <summary>标签 token 的 span（没有标签时是 default）。</summary>
    public SourceSpan LabelSpan { get; init; }
}

/// <summary>空语句（单独的 ';'）。注意 parser 的 SkipSemis 会吞掉大多数分号，这个节点几乎不会出现。</summary>
public sealed record EmptyStmt() : Stmt;

// ── 表达式 ────────────────────────────────────────────────────────────

/// <summary>表达式：每种都会在语义层拿到一个 Annotation（Ty + 可能还有 Resolved）。</summary>
public abstract record Expr : Node;

/// <summary>整数字面量。**字符字面量也走这个**（Raw 是 'a'，Value 是码点）。<br/>
/// 定型在语义层做（Ty 标注就是定型后的类型；默认 i32，有期望类型时随期望）。</summary>
public sealed record IntLitExpr(long Value, string Raw) : Expr;

/// <summary>浮点字面量。Ty 标注固定是 f64。</summary>
public sealed record FloatLitExpr(double Value, string Raw) : Expr;

/// <summary>字符串字面量。Value 已解码（转义已处理），Raw 是源码里的样子。</summary>
public sealed record StringLitExpr(string Value, string Raw) : Expr;

/// <summary>true / false。</summary>
public sealed record BoolLitExpr(bool Value) : Expr;

/// <summary>标识符引用。解析后在 Annotations 里拿到 Resolved（ResolvedLocal / ResolvedFunction）。</summary>
public sealed record IdentExpr(string Name) : Expr;

/// <summary>关键字 self（**不是 IdentExpr**，虽然语义相似）。<br/>
/// 方法体里它就是个 0 号槽的局部变量；Resolved = ResolvedSelf。</summary>
public sealed record SelfExpr() : Expr;

/// <summary>一元运算。Op ∈ Minus / Bang。<br/>
/// ⚠️ 负号 + 整数字面量一般长这样（-1）；只有 i64 最小值那种溢出特例会被 parser 直接折成 IntLitExpr。</summary>
public sealed record UnaryExpr(TokenKind Op, Expr Operand) : Expr;

/// <summary>二元运算。Op 是运算符 token（+ - * / % == != &lt; &gt; &lt;= &gt;= &amp;&amp; || &amp; | ^ &lt;&lt; &gt;&gt;）。<br/>
/// 优先级/结合性在 parser 里已体现成树形（a + b * c → a + (b * c)），语义层不再重排。</summary>
public sealed record BinaryExpr(Expr Left, TokenKind Op, Expr Right) : Expr;

/// <summary>赋值：a = b / a += b / a.b[i] = c。<br/>
/// · **Target**：lvalue，只会是 IdentExpr / FieldExpr / IndexExpr 三种<br/>
/// · **Op**：Assign(=) 或复合赋值 PlusEq / MinusEq / StarEq / SlashEq / PercentEq / ShlEq / ShrEq<br/>
/// · **Value**：右侧表达式，期望类型 = Target 的静态类型<br/>
/// · **没有值**（无 unit 类型）⇒ 只有语句位置和 for 的 post 位置合法（语法层已保证）<br/>
/// · ⚠️ **这个节点自己没有任何标注**（Ty 为 null，Resolved 也没有）：<br/>
///   拿目标类型读 TyOf(Target)；看是哪种赋值看 Op；<br/>
///   拿槽号 / 字段下标 / 下标表达式，看 Target 自己的标注<br/>
/// · 复合赋值语义 = 读 Target → 用 Op 对应的基础运算算 → 写回 Target</summary>
public sealed record AssignExpr(Expr Target, TokenKind Op, Expr Value) : Expr;

/// <summary>调用。**函数调用与方法调用统一成这个形状**：<br/>
/// f(a, b) → Call(Ident f, [a, b])；x.m(a) → Call(Field(x, m), [a])。<br/>
/// ⚠️ **方法调用的接收者不在 Args 里** —— 它在 Callee 的 FieldExpr.Receiver 里。<br/>
/// 具体是哪种调用看这个节点的 Resolved：<br/>
/// · ResolvedFunction —— 直接调顶层函数<br/>
/// · ResolvedLocal —— 局部变量里存着 fn 值 → 间接调用<br/>
/// · ResolvedBuiltin —— 内建函数（print / println / panic）<br/>
/// · ResolvedMethod —— 静态派发的方法（接收者从 Receiver 求值）<br/>
/// · ResolvedVirtualCall(trait, slot) —— dyn 虚调用（接收者同上）<br/>
/// · ResolvedField —— struct 里存着 fn 类型的字段 → 间接调用<br/>
/// · ResolvedIndirect —— callee 是个表达式，求值得到 fn 值（make()(1)、闭包立即调用）<br/>
/// Ty 标注 = **调用结果的类型**；无返回值时 Ty 为 null（值位置报 E0310）。</summary>
public sealed record CallExpr(Expr Callee, IReadOnlyList<Expr> Args) : Expr;

/// <summary>成员访问 x.foo。语义层按"字段优先"解析：struct 有同名字段就是字段（ResolvedField），
/// 否则当方法（若没被调用 → E0312「方法不能当值使用」）。<br/>
/// Ty 标注：字段访问 = 字段类型；方法（被调用时）= 方法的签名类型 TyFn。<br/>
/// Span 从 Receiver 开始，**名字自己的位置在 NameSpan**。</summary>
public sealed record FieldExpr(Expr Receiver, string Name) : Expr
{
    /// <summary>字段/方法名 token 的 span（x.foo 里的 foo）。</summary>
    public SourceSpan NameSpan { get; init; }
}

/// <summary>下标 a[i]。数组/切片 → 元素类型；string → u8（D2：UTF-8 字节）。<br/>
/// 越界是运行时 panic（D13）。<br/>
/// ⚠️ 当它作赋值目标时，sema 已保证 receiver 不是 string（E0306：string 不可变）。</summary>
public sealed record IndexExpr(Expr Receiver, Expr Index) : Expr;

/// <summary>切片。五种写法都归到这里：<br/>
/// a[1..4] Start=1 End=4；a[1..=3] Start=1 End=3 Inclusive=true；<br/>
/// a[..2] Start=null；a[2..] End=null；a[..] 两个都 null。<br/>
/// 端点省略时取 0 / len。它**不是 lvalue**（赋值报 E0306）。</summary>
public sealed record SliceExpr(Expr Receiver, Expr? Start, Expr? End, bool Inclusive) : Expr;

/// <summary>struct 字面量 Point { x: 1.0, y: 2.0 }。<br/>
/// Inits 是**源码顺序**，跟字段顺序可能不同 → 按名字对应（Resolved = ResolvedStructLiteral）。</summary>
public sealed record StructLitExpr(string TypeName, IReadOnlyList<FieldInit> Inits) : Expr;

/// <summary>struct 字面量里的一个字段初始化。Span 从字段名开始。</summary>
public sealed record FieldInit(string Name, Expr Value) : Node;

/// <summary>数组字面量 [1, 2, 3]。Ty 标注 = [T; N]（N 就是 Elements.Count）。</summary>
public sealed record ArrayLitExpr(IReadOnlyList<Expr> Elements) : Expr;

/// <summary>重复字面量 [v; N]。Count 来自整数字面量。Ty 标注 = [T; N]。</summary>
public sealed record ArrayRepeatExpr(Expr Value, long Count) : Expr;

/// <summary>闭包。只支持全声明形式 fn(x: i32) -> i32 { ... }（参数类型必写）。<br/>
/// ReturnType == null ⇒ 无返回值。<br/>
/// 语义层在这个节点的 Annotation 上额外放了 **Captures**（捕获了外层哪些局部变量，含传递捕获）
/// 和 **FrameSize**（调用它时要开的帧大小）。</summary>
public sealed record ClosureExpr(IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt Body) : Expr;

/// <summary>显式转换 x as T。<br/>
/// 允许：数值互转（u8/i32/i64/f64 两两）、struct → dyn Trait（装箱）、dyn Trait → struct（运行时检查，失败 panic）。<br/>
/// **Ty 标注 = 目标类型**（不是源类型）—— 解释器直接读 TyOf(cast) 当目标类型即可。</summary>
public sealed record CastExpr(Expr Operand, TypeRef Target) : Expr;

/// <summary>运行时类型判断 x is T。<br/>
/// Ty 标注 = **bool**（⚠️ 目标类型没存进标注 —— 实现 is 时要自己 Resolve 这个 Target，
/// 或者让 sema 补一个 TargetTy 字段）。</summary>
public sealed record IsExpr(Expr Operand, TypeRef Target) : Expr;

/// <summary>括号 (a)。只是语法保留：去掉它语义完全一样。<br/>
/// 保留的意义：错误信息能指到括号、以及 (x) = 1 不算 lvalue 这类判断。<br/>
/// 在 call 的 callee 位置时（(add)(1,2)），语义层会把标注也补到括号节点上。</summary>
public sealed record ParenExpr(Expr Inner) : Expr;

/// <summary>parser 错误恢复的占位表达式（真程序里不该出现）。</summary>
public sealed record ErrorExpr() : Expr;
