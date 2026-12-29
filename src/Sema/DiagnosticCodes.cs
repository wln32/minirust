namespace MiniRust.Sema;

// ─────────────────────────────────────────────────────────────────────
// 语义分析的诊断码（docs/SEMA.md §7）。语法用的是 E00xx / E01xx，这里从 E02xx 开始。
// 只放常量；什么时候报、报什么文案是检查逻辑的事。
// ─────────────────────────────────────────────────────────────────────

public static class DiagnosticCodes
{
    // ── E02xx 名字 / 作用域 ───────────────────────────────────────
    public const string UndefinedIdent = "E0201";      // 未定义标识符
    public const string UndefinedType = "E0202";       // 未定义类型
    public const string UndefinedFunction = "E0203";   // 未定义函数
    public const string NoSuchField = "E0204";         // 类型没有这个字段
    public const string NoSuchMethod = "E0205";        // 类型没有这个方法
    public const string DuplicateDefinition = "E0206"; // 重复定义
    public const string DuplicateLocal = "E0207";      // 同块内变量重名
    public const string UnknownLabel = "E0208";        // 未知 label
    public const string MisplacedSelf = "E0209";       // self 只能作方法首参
    public const string DuplicateParam = "E0210";      // 参数名重复

    // ── E03xx 类型 ────────────────────────────────────────────────
    public const string TypeMismatch = "E0301";           // 类型不匹配
    public const string NeedsExplicitCast = "E0302";      // 需要显式 as
    public const string LiteralOutOfRange = "E0303";      // 字面量越界
    public const string OperatorNotApplicable = "E0304";  // 运算符不适用
    public const string BadIndexType = "E0305";           // 下标类型非法
    public const string NotAnLValue = "E0306";            // 赋值目标不是 lvalue
    public const string ReturnTypeMismatch = "E0307";     // 返回类型不匹配
    public const string ConditionMustBeBool = "E0308";    // 条件必须是 bool
    public const string NotAReferenceType = "E0309";        // 非引用类型不能 is / as
    public const string VoidCallInValuePosition = "E0310"; // 无返回值调用出现在值位置
    public const string ArgCountMismatch = "E0311";        // 实参个数与形参不符
    public const string MethodUsedAsValue = "E0312";       // 方法当值使用（没调用）
    public const string StatementNotAllowed = "E0313";     // 语句位置只能放赋值或调用
    public const string StructLitMissingField = "E0314";   // struct 字面量缺字段
    public const string StructLitDuplicateField = "E0315"; // struct 字面量字段写了两遍

    // ── E04xx trait / impl ────────────────────────────────────────
    public const string MissingTraitMethod = "E0401";     // impl 缺少 trait 方法
    public const string ExtraImplMethod = "E0402";        // impl 里有 trait 未声明的方法
    public const string DuplicateImpl = "E0403";          // 重复 impl
    public const string NotATrait = "E0404";              // dyn / impl 的目标不是 trait
    public const string MethodSignatureMismatch = "E0405"; // 方法签名与 trait 不匹配
    public const string AmbiguousMethod = "E0406";        // 多个 impl 提供同名方法
    public const string MethodMissingSelf = "E0407";      // trait / impl 的方法必须带 self
    public const string BuiltinMethodShadowed = "E0408";  // 用户的 impl 覆盖了内建方法（warning）
    public const string InvalidImplTarget = "E0409";      // impl 的目标不是具体类型（dyn / fn）

    // ── E05xx 控制流 ──────────────────────────────────────────────
    public const string MissingReturn = "E0501";        // 函数可能没有 return
    public const string BreakOutsideLoop = "E0502";     // break 在循环外
    public const string ContinueOutsideLoop = "E0503";  // continue 在循环外
    public const string LabelIsNotALoop = "E0504";      // label 指向的不是 for
    public const string UnreachableCode = "E0505";      // 不可达语句（warning）
}
