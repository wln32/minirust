# MiniRust（GC 版）语言设计 v0.1

> 定位：**Rust 的语法外观 + Go 的语法糖 + 全 GC 引用语义 + 静态类型 + 动态派发**
> 不是 Rust 子集，只是"借 Rust 好用的特性"。本期目标：**Lexer + Parser**（含诊断与 AST dump）。

---

## 1. 决策总表（已定）

| 领域 | 决定 |
|---|---|
| 内存模型 | 全 GC 托管；**无**所有权 / 生命周期 / 借用检查；实现期可复用 .NET GC |
| 值语义 | **struct / string / 切片 / `dyn` = 引用语义**（赋值、传参、返回都不复制，共享可写）；**数组 `[T; N]` = 值语义**（赋值/传参复制，与 Go 一致）；切片是底层数组的视图（与 Go 一致） |
| 可变性 | **无** `mut`、`&`、`&mut`（`&` 仅作按位与）；变量与字段一律可写 |
| 类型 | 静态强类型；`let` 局部推断；**禁止隐式类型转换与提升**（字面量上下文定型不算转换） |
| 基础类型 | `u8` `i32` `i64` `f64` `string` `bool` |
| 复合类型 | struct、`[T; N]` 数组、`[T]` 切片、`fn(..) -> ..` 函数/闭包、`dyn Trait` |
| 抽象 | `trait` + `impl` + **动态派发**（v1 唯一派发方式）；泛型 → 后期 |
| 控制流 | `if`/`else`、`for`（三形态：`for cond {}` / `for init; cond; post {}` / `for {}`）、`break`/`continue`（可带 label）；**无 `while`** |
| 分号 | **Go 风格自动分号插入** |
| 表达式风格 | 语句导向；**无 unit 类型** ⇒ 无返回值函数只能作语句；**无 never 类型** |
| 闭包 | 支持，捕获即共享引用 |
| 切片语法 | 支持 `a[i..j]`、`a[i..=j]`、`a[i..]`、`a[..j]`、`a[..]` |
| `is` / `as` | `is` = 运行时类型判断；`as` = 显式数值转换 / 运行时检查的向下转型 |

**明确不做（v1）**：enum、模式匹配、宏、defer、异常/Result/`?`、泛型、元组（待讨论，见 §9）、元组结构体、unit、never、const、模块系统、运算符重载、并发/async、unsafe、裸指针、Drop。

**保留关键字（现在报错，为后期留位）**：`enum` `match` `pub` `mod` `use` `type` `defer` `async` `await` `mut` `ref` `const` `static` `where` `yield` `unsafe` `macro`

---

## 2. 词法规范

### 2.1 字符集 / 空白 / 注释
- 源文件 UTF-8；空白 = space、tab、CR、LF。
- 行注释 `// ... ` 到行尾；块注释 `/* ... */`，**不嵌套**。
- 注释与空白在 ASI 判定中被视为"行内填充"，见 §2.6。

### 2.2 关键字
```
fn  let  struct  trait  impl  for  if  else  return  break  continue
self  true  false  is  as  dyn
u8  i32  i64  f64  string  bool
```
说明：基础类型名是**关键字**（不是预声明标识符），因此不能被 `let` 遮蔽——换来更清晰的错误信息。
`for` 一词两用：C 三段式循环头 `for`，以及 `impl Trait for Type`。

### 2.3 字面量
| 种类 | 形式 | 备注 |
|---|---|---|
| INT | `[0-9][0-9_]*`、`0x[0-9a-fA-F_]+`、`0b[01_]+`、`0o[0-7_]+` | 下划线分隔符允许 |
| FLOAT | `digits '.' digits [('e'|'E') ['+'|'-'] digits]`、`digits ('e'|'E') ['+'|'-'] digits` | **`1.` 非法**；`1..2` 是 `INT DOTDOT INT` |
| STRING | `"..."`，转义 `\n \r \t \\ \" \0 \xNN` | 支持直接写 UTF-8（`"中文"`） |
| CHAR | `'a'`、`'中'`、`'😀'`；转义 `\n \r \t \\ \' \" \0 \xNN \u{XXXX}` | **没有 char 类型**：字符字面量就是**整数字面量**，值是它的**码点**。`'a'` = 97（能进 u8 / i32 / i64），`'中'` = 20013（只能进 i32 / i64，放 u8 报 E0303） |
| BOOL | `true` / `false`（关键字） | |

词法优先级：扫描数字时，只有"数字 + `.` + 数字"才合成 FLOAT，因此 `1..2`、`a.1` 这类不会误判。

### 2.4 运算符与标点（最长匹配）
```
<<=  >>=  +=  -=  *=  /=  %=  &&  ||  ==  !=  <=  >=  <<  >>  ->  ..=  ..  =>
=  +  -  *  /  %  !  &  |  ^  <  >  .  ,  ;  :  (  )  [  ]  {  }
```
- `&` 只有按位与含义（没有引用）。
- `=>` 当前未使用，先留作 token（未来 match/闭包）。
- 没有 `::`、没有 `?`、没有 `#`。

### 2.5 Token 种类（`TokenKind` 枚举顺序即分组）
```
// 字面量
IntLit, FloatLit, StringLit, CharLit
// 标识符
Ident
// 关键字
KwFn, KwLet, KwStruct, KwTrait, KwImpl, KwFor, KwWhile, KwIf, KwElse,
KwReturn, KwBreak, KwContinue, KwSelf, KwTrue, KwFalse, KwIs, KwAs, KwDyn,
KwU8, KwI32, KwI64, KwF64, KwString, KwBool
// 标点
LParen, RParen, LBracket, RBracket, LBrace, RBrace,
Comma, Semi, Colon, Dot, DotDot, DotDotEq, ThinArrow /* -> */, FatArrow /* => */
// 运算符
Assign, Plus, Minus, Star, Slash, Percent,
PlusEq, MinusEq, StarEq, SlashEq, PercentEq,
EqEq, BangEq, Lt, Gt, LtEq, GtEq,
AndAnd, OrOr, Bang, Amp, Pipe, Caret, Shl, Shr, ShlEq, ShrEq
// 特殊
Eof                 // 虚拟分号不单列 kind：生成为 Semi 且 IsInjected = true
```
每个 token 携带：`Kind`、`Text`（切片）、`Span`、`LeadingTrivia`(可选)、`IsInjected`。

### 2.6 自动分号插入（Go 规则，精确版）

**规则**：词法器在换行处（`\n`，以及文件结束时）检查"该行最后一个真实 token"。若它属于集合 **S**，则在换行处插入一个虚拟 `;`（`Semi` 且 `IsInjected = true`，parser 无需区分）。

**S 集合**：
1. 字面量：`IntLit` `FloatLit` `StringLit`
2. 关键字：`true` `false` `self` `break` `continue` `return`
3. `Ident`（结构体名、trait 名、变量名都算）
4. 类型关键字：`u8 i32 i64 f64 string bool`（等价于标识符）
5. 标点：`)` `]` `}`

**补充规则**：
- 空行 / 纯注释行不触发。
- 行尾是运算符（`+` `-` `*` 等）、`,`、`(`、`[`、`{`、`:`、`->` 时 **不** 插入 ⇒ 跨行表达式天然合法。
- 若插入点后面紧跟一个手写的 `;`，则不生成虚拟分号（不重复）。
- 跟在虚拟分号后的手写 `;` 视为空语句，parser 容忍。
- **`}` 后换行再写 `else` 会报错**（`}` 触发了 ASI）：必须写 `} else {`。
- **`{` 必须与 `if`/`for`/`fn` 头部同行**：条件行末尾是标识符 ⇒ 触发 ASI ⇒ `if x\n{` 报错。这是 Go 同款约束。

**块尾容错**：`fn f() -> i32 { 1 }` 这种写成单行时，`1` 后没有换行 ⇒ 不插分号；parser 允许"块内最后一个语句"以及 `}` 之前省略分号（即 Go 的 "semicolon may be omitted before ) or }"）。

**示例**
```rust
let x = 1                  // -> let x = 1 ;
let y = f(a, b)            // -> let y = f(a, b) ;
let z = a +                // 行尾是 '+' => 不插
        b                  // -> 收尾插 ;
if x > 0 {                 // '>' 后行尾... 实际行尾是 '{' => 不插
    y = 2                  // -> y = 2 ;
}                          // -> } ;  （块后有分号，parser 容忍）
else { }                   // 上一行 } 已插分号 => 报错 "unexpected else"
```

---

## 3. 文法（EBNF）

```ebnf
program      = { topDecl } EOF ;
topDecl      = fnDecl | structDecl | traitDecl | implDecl ;
                     (* 顶层额外容忍 ';' 被丢弃（ASI 产物） *)

(* ---- 声明 ---- *)
fnDecl       = "fn" IDENT "(" [ paramList ] ")" [ "->" type ] block ;
paramList    = param { "," param } [ "," ] ;
param        = IDENT ":" type ;

structDecl   = "struct" IDENT "{" { fieldDecl } "}" ;
fieldDecl    = IDENT ":" type [ ";" ] ;      (* 分隔符只有 ';'：显式写，或由 ASI 在换行处补 *)

traitDecl    = "trait" IDENT "{" { traitItem } "}" ;
traitItem    = fnSig [ block ] [ ";" ] ;     (* 无 body = 必须由 impl 提供；有 body = 默认实现 *)

implDecl     = "impl" IDENT "for" type "{" { fnDecl } "}" ;
                                             (* 目标是完整类型：struct 名 / 基础类型 / [T] / [T; N] *)
                                             (* dyn Trait 与 fn 类型不允许（E0409） *)
                                             (* 第一个 IDENT = trait，第二个 = 具体类型 *)

(* ---- 类型 ---- *)
type         = "u8" | "i32" | "i64" | "f64" | "string" | "bool"
             | "[" type "]"                  (* 切片，如 [i32] *)
             | "[" type ";" INT "]"          (* 定长数组，如 [i32; 5]，长度必须是整数字面量 *)
             | "fn" "(" [ typeList ] ")" [ "->" type ]   (* 函数/闭包类型 *)
             | "dyn" IDENT                   (* trait object *)
             | IDENT ;                       (* struct 名 *)
typeList     = type { "," type } ;

(* ---- 语句 ---- *)
block        = "{" { stmt } "}" ;
stmt         = letStmt
             | ifStmt
             | forStmt
             | returnStmt
             | breakStmt
             | continueStmt
             | labeledStmt
             | block
             | exprStmt
             | ";" ;                         (* 空语句 *)

letStmt      = "let" IDENT [ ":" type ] "=" expr ";" ;   (* '=' 必写：无默认值概念 *)
ifStmt       = "if" expr block [ "else" ( ifStmt | block ) ] ;
forStmt      = "for" forHeader block ;
forHeader    = [ forInit ] ";" [ expr ] ";" [ forPost ]   (* 三段式 *)
             | expr                                       (* 条件式，当 while 用 *)
             | ;                                          (* 无限循环 *)
forInit      = letStmt | assignExpr ;         (* letStmt 在此不含 ';' *)
forPost      = assignExpr ;
labeledStmt  = IDENT ":" ( forStmt | block ) ;
returnStmt   = "return" [ expr ] ";" ;
breakStmt    = "break" [ IDENT ] ";" ;
continueStmt = "continue" [ IDENT ] ";" ;
exprStmt     = expr ";" ;                    (* 值位置合法性交由语义检查 *)

(* ---- 表达式（优先级见 §4）---- *)
expr         = assignExpr ;
assignExpr   = binaryExpr [ assignOp binaryExpr ] ;   (* 右结合，仅语句/forPost 位置合法 *)
assignOp     = "=" | "+=" | "-=" | "*=" | "/=" | "%=" | "<<=" | ">>=" ;
binaryExpr   = 按优先级级联（见 §4）
unaryExpr    = ("-" | "!") unaryExpr | postfixExpr ;
postfixExpr  = primary { "." IDENT [ "(" [ argList ] ")" ]   (* 字段 / 方法调用 *)
                       | "(" [ argList ] ")"                 (* 调用 *)
                       | "[" sliceOrIndex "]" } ;
sliceOrIndex = expr                                  (* 索引 *)
             | [ expr ] ".." [ expr ]                (* 切片 a..b / a.. / ..b / .. *)
             | [ expr ] "..=" [ expr ] ;             (* 含尾切片 *)
argList      = expr { "," expr } [ "," ] ;

primary      = INT | FLOAT | STRING | "true" | "false" | "self"
             | IDENT "(" [ argList ] ")"             (* 函数调用（构造函数也用名字调用？见 §5.4）*)
             | IDENT "{" [ fieldInit { "," fieldInit } [ "," ] ] "}"   (* struct 字面量 *)
             | IDENT                                 (* 变量 *)
             | "(" expr ")"
             | closure ;
fieldInit    = IDENT ":" expr ;
closure      = "fn" "(" [ paramList ] ")" [ "->" type ] block ;
             (* 只支持全声明形式：参数类型必写，不支持 |x| 简写 *)
             (* 与函数类型同形，靠位置区分：类型在 type 位，字面量在 expr 位 *)
```

### 3.1 struct 字面量与块歧义（Go 同款解法）
`if` / `for` 的**条件位置**只解析普通表达式，遇到 `{` 立即判定为"块开始"。
因此 `if Point { x: 1, y: 2 }.x > 0 { ... }` 需要在字面量两边加括号：`if (Point { x: 1, y: 2 }.x) > 0 { ... }`。
`for` 的 init / post 位置同理需要用括号。

---

## 4. 优先级与结合性（由低到高）

| 级别 | 运算符 | 结合性 |
|---|---|---|
| 1 | `=` `+=` `-=` `*=` `/=` `%=` `<<=` `>>=` | 右（仅语句位） |
| 2 | `||` | 左 |
| 3 | `&&` | 左 |
| 4 | `==` `!=` | 左（不链） |
| 5 | `<` `>` `<=` `>=` `is` | 左（不链） |
| 6 | `|` | 左 |
| 7 | `^` | 左 |
| 8 | `&` | 左 |
| 9 | `<<` `>>` | 左 |
| 10 | `+` `-` | 左 |
| 11 | `*` `/` `%` | 左 |
| 12 | `as` | 左（`x as i64 as f64`） |
| 13 | 一元 `-` `!` | 右 |
| 14 | `.` `()` `[]` | 左（后缀） |

`==` / 关系运算右操作数处不再允许同级比较，`a < b < c` 直接报错（不是链式比较）。

---

## 5. 语义要点（给类型检查阶段备好，本期只需留 AST 槽位）

1. **字面量上下文定型**：整数字面量默认 `i32`，浮点默认 `f64`；出现在有期望类型的位置时随期望类型（`let x: i64 = 1;` 合法）。这是"字面量定型"，**不是**隐式转换。已定型变量之间不做任何转换：`let a: i64 = 1; let b: i32 = 1; a + b` 报错。
2. **赋值无值**：`assignExpr` 只能出现在 `exprStmt` 与 `forPost`，不能出现在值位置（否则需要 unit 类型）。
3. **无返回值函数**（省略 `->`）只能作 `exprStmt`。
4. **唯一隐式转换**：具体类型 → `dyn Trait` 的自动装箱（要求该类型实现了该 trait）。
5. **`is`**：`e is T` → `bool`，`T` 为 struct 名或 `dyn Trait`；`e` 的静态类型必须是引用类型（struct/dyn/string/切片/数组）或 `dyn`。
6. **`as`**：数值之间显式互转（`u8`/`i32`/`i64`/`f64`）；以及 `dyn Trait as Concrete` 的运行时检查向下转型（失败 panic）。
7. **索引**：下标必须是 `u8`/`i32`/`i64`（内部统一按 `i64` 处理）。切片语法含头不含尾，`[i..=j]` 含尾；越界 → 运行时 panic。
8. **闭包**：捕获即按引用共享（GC 语义），因此闭包体内可写外部变量。类型 `fn(...) -> ...`，可直接赋给变量或传给参数。
9. **struct 引用语义**：`let p = Point { x: 1.0, y: 2.0 };` 是堆对象引用；`let q = p;` 之后 `q.x = 5.0` 会改变 `p.x`。
10. **顺序无关**：`fn` 之间的调用不要求先声明（先收集所有签名，后检查 body）。
11. **赋值（`=` / `op=`）的求值顺序**：**左到右** —— 先求目标的地址（receiver → 下标），再求右值，最后写回。所以 `a[i()] = f()` 里 `i()` 先于 `f()`；下标表达式只求值一次。复合赋值 `a op= b` = 读 a → 用 op 对应的基础运算算 → 写回，**溢出/拼接/移位规则与普通二元运算完全相同**。
12. **`for` / `break` / `continue` 的语义（C / Java / Go 一致）**：
    - 三段式 `for init; cond; post { body }` 每一轮：**判 cond → 跑 body → 跑 post**，然后回到判 cond
    - **`continue` 会执行 `post`**（不是直接跳过到下一轮）—— 和正常跑完 body 的效果一样
    - **`break` 不执行 `post`**，直接跳出循环
    - **带标签的 `continue outer`**：从内层跳出去 → 执行的是 **outer 那个循环的 `post`**，然后检查 outer 的 cond（Java 同款语义）
    - 带标签的 `break outer`：跳出 outer，外层循环的 `post` 也不执行
    - `for cond { }`（无 post）/ `for { }`（无条件无 post）当然就没有 post 可跑
    - `post` 只能是赋值表达式（语法层已强制），所以它自身不会触发 `continue`/`return`

---

## 6. AST（C# 15 records，`sealed record`，全部带 `Span`）

```csharp
// 顶层
Program(IReadOnlyList<Decl> Decls)
abstract record Node(SourceSpan Span);
abstract record Decl : Node;
FnDecl(string Name, IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt Body, bool IsTraitDefault)
Param(string Name, TypeRef Type, SourceSpan Span)
StructDecl(string Name, IReadOnlyList<FieldDecl> Fields)
FieldDecl(string Name, TypeRef Type, SourceSpan Span)
TraitDecl(string Name, IReadOnlyList<TraitItem> Items)
TraitItem(string Name, IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt? DefaultBody)
ImplDecl(string TraitName, string TypeName, IReadOnlyList<FnDecl> Fns)

// 类型引用（语法层）
abstract record TypeRef : Node;
NamedTypeRef(string Name)                       // struct 名
PrimitiveTypeRef(TokenKind Kind)                // u8/i32/i64/f64/string/bool
SliceTypeRef(TypeRef Element)
ArrayTypeRef(long Length, TypeRef Element)   // [i32; 5]
FnTypeRef(IReadOnlyList<TypeRef> Params, TypeRef? ReturnType)
DynTypeRef(string TraitName)

// 语句
abstract record Stmt : Node;
BlockStmt(IReadOnlyList<Stmt> Stmts)
LetStmt(string Name, TypeRef? AnnotatedType, Expr Init)
ExprStmt(Expr Expr)
IfStmt(Expr Cond, BlockStmt Then, Stmt? Else)      // Else 可为 IfStmt 或 BlockStmt
WhileStmt(Expr Cond, BlockStmt Body)
ForStmt(Stmt? Init, Expr? Cond, Expr? Post, BlockStmt Body)
LabeledStmt(string Label, Stmt Inner)              // for/block
ReturnStmt(Expr? Value)
BreakStmt(string? Label)
ContinueStmt(string? Label)
EmptyStmt()

// 表达式
abstract record Expr : Node;
IntLitExpr(long Value, string RawText)             // 定型在类型检查阶段做
FloatLitExpr(double Value, string RawText)
StringLitExpr(string Value)
BoolLitExpr(bool Value)
IdentExpr(string Name)
SelfExpr()
UnaryExpr(TokenKind Op, Expr Operand)
BinaryExpr(Expr Left, TokenKind Op, Expr Right)
AssignExpr(Expr Target, TokenKind Op, Expr Value)  // Op: = += -= ...
CallExpr(Expr Callee, IReadOnlyList<Expr> Args)    // 函数调用 / 方法调用统一形式
FieldExpr(Expr Receiver, string Name)
IndexExpr(Expr Receiver, Expr Index)
SliceExpr(Expr Receiver, Expr? Start, Expr? End, bool Inclusive)
StructLitExpr(string TypeName, IReadOnlyList<FieldInit> Inits)
FieldInit(string Name, Expr Value, SourceSpan Span)
ClosureExpr(IReadOnlyList<Param> Params, TypeRef? ReturnType, BlockStmt Body)
CastExpr(Expr Operand, TypeRef Target)             // x as T
IsExpr(Expr Operand, TypeRef Target)               // x is T
ParenExpr(Expr Inner)                              // 保留以便错误信息与打印
```

**Parser 侧要求**：
- 每个节点都带 `Span`（起止 token 位置），供后续错误信息用。
- **错误恢复**：语句级同步点 = `;`、`}`、以及下一个顶层 `fn`/`struct`/`trait`/`impl`；一次解析报告多个错误，不中断。
- 提供 `--ast` 缩进树 dump（调试/黄金测试用）。

---

## 7. 工程结构（.NET 10 / C#）

```
minirust/
  Program.cs                        # CLI 入口：tokens / ast / check / selftest
  src/
    diagnostics/
      SourceSpan.cs                 # 偏移区间 [Start, End)
      SourceFile.cs                 # 文本 + 行索引（offset <-> 行列，取整行文本）
      Diagnostic.cs                 # Code + Severity + Message + Span + Hint
      DiagnosticBag.cs              # 收集 + 渲染（源码行 + ^~~ 箭头 + 提示行）
    syntax/
      TokenKind.cs                  # token 种类
      Token.cs                      # Kind + Text + Span + IsInjected
      Lexer.cs                      # 扫描 + 字面量解码 + ASI（虚拟分号）
      Ast.cs                        # §6 的全部 record
      Parser.cs                     # 递归下降 + Pratt + 错误恢复
      AstPrinter.cs                 # AST 缩进树（确定性输出）
  docs/
    DESIGN.md                       # 本文件
    samples/*.mrs                   # 7 个语言样例 = parser 的黄金语料
  # 测试：暂不引 xunit，用 `minirust selftest` 跑 docs/samples 做回归（见 §11.3）
```

**CLI（v0.1 只需要两个）**
```
minirust tokens <file.mrs>     # 打印 token 流（虚拟分号打印为 ;⟨asi⟩）
minirust ast    <file.mrs>     # 打印 AST 缩进树
```
失败时先打印诊断，再返回非 0 退出码。

**里程碑**
- **M1 词法器**：字符扫描、字面量、注释、ASI、`tokens` 命令、诊断渲染。
- **M2 语法器**：§3 全部文法、优先级、错误恢复、AST dump。
- **M3 类型检查**：符号表、字面量定型、无隐式转换、trait 实现检查、`is`/`as` 检查。
- **M4 树遍历解释器**：跑通真实程序（GC 直接吃 .NET 的）。
- **M5** trait + `dyn` 派发、闭包、切片、标准库（`print` 等普通函数，非宏）。
- **M6（可选）** 自写 VM + 自写 GC，替换 M4。

---

## 8. 首轮待确认问题（已裁定，结论见 §9）

1. **闭包与切片语法是否本期就进 lexer/parser 的文法？**（默认：**进**，因为 token 与文法一次成型比后面改动便宜）
2. **`while` 要不要？**（默认：**要**，零成本语法糖，实现上就是 `for ; cond ; {}`）
3. **元组**：我按"**不做**"处理——没有模式匹配时元组价值有限，多返回值用 struct。
4. **数组/切片是引用语义还是值语义？**（默认：**引用语义**，与 struct 统一）
5. **struct 字段分隔用换行还是逗号？**（默认：**两者都接受**，`,` 和 ASI 产生的 `;` 都行，避免写起来难受）
6. **trait 方法能否有默认实现？**（默认：**允许**，parser 直接留槽位）
7. **`self` 在方法签名里是否写类型？**（默认：方法首参写 `self`，不带类型；impl 内方法自动注入）
8. **struct 实例化方式**：`Point { x: 1.0, y: 2.0 }` （默认）还是强制走 `Point(1.0, 2.0)` 构造函数？（前者有 §3.1 的括号约束）
9. **`<<=` / `>>=` 这些复合移位赋值要不要？**（默认：要，词法零成本）
10. **整数字面量默认类型**：`i32`（默认）还是 `i64`？

---

## 9. 首轮裁定纪要（v0.2）

| # | 问题 | 结论 |
|---|---|---|
| 1 | 闭包与切片语法是否本期进文法 | **进** |
| 2 | `while` | **不要**。改用 `for cond { }`（Go 的 while 形态），词法与文法里彻底删除 `while` |
| 3 | 元组 | **待讨论**（见 §9.1）。v0.1 文法先不含，但 token 已足够（`(` `)` `,`），后续加入无成本 |
| 4 | 数组 / 切片语义 | **与 Go 一致**：`[T; N]` 数组是**值语义**（赋值/传参复制）；`[T]` 切片是**底层数组的视图**（共享元素）；`string` 仍为不可变引用 |
| 5 | struct 字段分隔 | **只用 `;`**：同行显式写，换行由 ASI 补。**不接受 `,`** |
| 6 | trait 默认实现 | **允许** |
| 7 | 方法首参 | 写 `self`，不写类型 |
| 8 | struct 实例化 | `Point { x: 1.0, y: 2.0 }` 字面量（带 §3.1 的括号约束）；无构造函数语法 |
| 9 | `<<=` `>>=` | **要** |
| 10 | 整数字面量默认类型 | **`i32`**（浮点默认 `f64`） |

### 9.1 元组待讨论的选项

| 方案 | 内容 | 代价 |
|---|---|---|
| **T1** | 只做值元组：类型 `(i32, string)`、字面量 `(1, "a")`、字段访问 `t.0`/`t.1`；**不解构** | parser 要消解 `(a)` vs `(a,)`；没有解构时元组几乎只能进不能出，用处有限 |
| **T2** | T1 + **仅**在 `let` 位置允许解构：`let (a, b) = f()` | 等于引入一小块模式匹配，与"不做模式匹配"表面冲突（但只限 `let`，实现等价于多条 `let`） |
| **T3** | 只做多返回值语法糖：`fn f() -> (i32, i64)`，调用侧只能 `let a, b = f()`；元组不是一等值 | 最简单，但元组不能存变量、不能当参数 |
| **T4** | 不做 | 多返回值只能靠 struct |

倾向：**T2**（元组不做解构基本等于不能用）。语义待定项：元组的赋值语义是值语义还是引用语义（建议与数组一致 = 值语义）。

---

## 10. 第二轮裁定纪要（v0.3）

| # | 问题 | 结论 |
|---|---|---|
| a | 内建 prelude | **暂缓**。样例里的 `println` / `show()` / `len()` 先当成"将来 prelude 会提供"，本期不设计 |
| b | `len()` 返回类型 | **`i32`** |
| c | label 语法 | 裸 `IDENT:`（`outer: for ...`） |
| d | struct 声明的 `;` / 字面量的 `,` | 保持不对称：声明 `;`，字面量 `,` |
| e | 多行列表尾逗号 | **要**（Go 同款；否则行尾会被 ASI 插 `;`） |
| f | 闭包语法 | **只支持全声明形式**：`fn(x: i32) -> i32 { ... }`。**不用** `|x| ...` 简写 ⇒ `\|\|` 与逻辑或冲突的整个问题消失 |
| g | 可变长数组 | v1 只有 `[T; N]` 定长数组 + `[T]` 切片视图，无 `Vec` / `append` |

**本版语法两处变化**

1. **类型语法：Go 式 → 已改回 Rust 式**（见 §12）：
   - 切片：`[T]`（如 `[i32]`）
   - 定长数组：`[T; N]`（如 `[i32; 5]`）
   - 多维：`[[i32]]`、`[[f64; 4]; 3]`
   - 表达式侧的数组字面量不变：`[1, 2, 3]`、`[0; 8]`
2. **闭包 = 匿名 `fn` 表达式**：`fn(x: i32) -> i32 { return x * 2 }`。
   参数类型必写；返回类型省略即"无返回值函数值"。类型与字面量同形（`fn(i32) -> i32` vs `fn(x: i32) -> i32 { }`），靠位置（type 位 / expr 位）区分，不产生歧义。

---

## 11. 实现现状（v0.1 词法 + 语法已落地）

### 11.1 命令

```
minirust tokens <file.mrs>    # token 流 + 注释区间；ASI 产生的虚拟分号打印为 ; ⟨自动分号⟩
minirust ast    <file.mrs>    # AST 缩进树
minirust check  <file.mrs>    # 词法 + 语法 + 语义 全跑，报告诊断
minirust decls  <file.mrs>    # 同 check，另打印符号表（四张表 + 方法表 + 捕获）
minirust typed  <file.mrs>    # 同 check，另打印语义标注（名字 span + 每个节点的 Ty / Resolved）
minirust run    <file.mrs>    # 编译并运行（**只有它要求 fn main()**；退出码 0 / 101 panic）
minirust test   [目录]        # 黄金文件差分测试（tests/ 五阶段）；--update 重写黄金文件
minirust selftest [目录]      # 用 docs/samples 做回归（含逐条断言）
```
退出码：0 成功 / 1 有诊断 / 2 用法或文件错误。

### 11.2 诊断码

| 码 | 含义 |
|---|---|
| E0001 | 无法识别的字符 |
| E0002 | 块注释未结束 |
| E0003 / E0004 | 0x/0b/0o 字面量里的非法数字 / 缺少数字 |
| E0005 / E0006 / E0007 | \x 转义非法 / 未知转义 / 字符串未结束 |
| E0008 | 字符字面量格式错误（空 `''` / 多个字符 `'ab'` / 没结束的单引号） |
| E0009 | 字符字面量里的码点非法（孤立代理项 / `'\u{D800}'` / `'\u{110000}'` / `'\u{...'` 缺右花括号） |
| E0100 | 期望某 token（实际是虚拟分号时附带 ASI 提示） |
| E0101 | 顶层只能出现 fn / struct / trait / impl |
| E0102 | struct 字段之间需要 ; |
| E0103 / E0104 | trait / impl 体内只能写 fn |
| E0105 | 数组长度不是合法整数 |
| E0106 | 此处需要类型 |
| E0107 | 标签后面只能跟 for 或代码块 |
| E0108 | 语句末尾需要 ; |
| E0109 | let 必须写 = 初值 |
| E0110 / E0111 | for 的第一段 / 第三段必须是赋值（或 let 声明） |
| E0112 | ..= 缺少右端点 |
| E0113 | 此处需要表达式 |
| E0114 / E0115 | struct 字面量 / 数组字面量缺少逗号（多行时最后一个字段后也要写） |
| E0116 | 下标为空 |
| E0117 | 孤立的 else（前一行的 } 触发了 ASI） |

### 11.3 错误恢复策略（已实现）

- **必定前进**：每个循环体末尾 `if (_p == before) Advance()`，任何畸形输入都能终止（10 组畸形输入实测全部秒退）。
- **块越界回退**：块里出现 `fn 名字` / struct / trait / impl ⇒ 判定当前块未闭合，直接 break 回外层同步。否则一个漏括号会级联出 20+ 条假错误（07 号样例实测从 29 条降到 4 条）。
- **ASI 定向提示**：Expect、语句末尾、表达式开始处三处都会检测"意外 token 其实是虚拟分号"，提示把符号挪回上一行。
- **孤立 else**：单独识别报 E0117 并继续，不污染后续语句。

### 11.4 自测（docs/samples）

| 文件 | 期望 | 说明 |
|---|---|---|
| 01–05 | 0 错 | 正向语料，覆盖全部已定语法 |
| 06_errors.mrs | 0 错 | 语法正确、类型错误的对照表，parser 不得报错 |
| 07_asi_traps.mrs | 3–10 错 | 负向语料：3 个 ASI 陷阱，且错误数有上限防止级联 |

### 11.5 下一步（M3 类型检查）

已留好的接口：`Ast.cs` 语义槽位齐全（`Param.Type == null` 表示 self、`ErrorTypeRef` / `ErrorExpr` 占位、AssignExpr 只能出现在语句位这条约束留给检查器）；`Node.Span` 由 `Parser.Sp()` 统一填充。
prelude 相关（string 的 + 拼接、show() / len()）按 §10 暂缓，等类型检查阶段一起定。

**语义分析的完整步骤见 `docs/SEMA.md`**（Pass 0–5、规则表、诊断码分段、决策 D1–D14、手写清单）；
**Pass 3 的逐条规则见 `docs/TYPECHECK.md`**；**解释器设计（含运行时语义：溢出/越界 panic、退出码 101）见 `docs/INTERP.md`**。

---

## 12. 数组 / 切片类型语法：改回 Rust 式（v0.4）

**决定**：切片写 `[T]`，定长数组写 `[T; N]`（长度在后）。表达式侧字面量不变：`[1, 2, 3]`、`[0; 8]`。

| | 曾用（Go 式） | 现在（Rust 式） |
|---|---|---|
| 切片 | `[]i32` | `[i32]` |
| 定长数组 | `[5]i32` | `[i32; 5]` |
| 切片的切片 | `[][]i32` | `[[i32]]` |
| 数组的数组 | `[3][4]f64` | `[[f64; 4]; 3]` |

**解析难度：没有。** 类型位置上的产生式是

```ebnf
type := "[" type ( ";" INT )? "]"
```

`[` 开头的类型先解析一个 type，再看后面是 `;`（定长数组）还是 `]`（切片）——LL(2)，一次二分，无回溯。
与表达式侧的 `[1, 2, 3]` 不冲突，因为入口不同（`ParseType` vs `ParseExpr`）。

**为什么这个选择对后期泛型用 `[]` 反而更好**（按你的计划：`Vec[i32]`、`Map[K, V]`）：

1. **没有 `>>` 拆分问题**。Rust 用 `<>` 做泛型，嵌套时的 `Vec<Vec<T>>` 会把 `>>` 词法上切成一个右移 token，parser 必须做"token 劈叉"这种 hack。我们用 `[]`，`Vec[[i32]]` 是干净的 `]` `]` 两个 token，**不需要任何特殊处理**。（反过来说，如果我们用 Rust 式 `<T>`，而数组又是 `[T; N]`，就会同时有 `>` 的劈叉问题和 `[` 的切片歧义——所以你这个组合实际上比 Rust 更省事。）
2. **类型位置完全无歧义**：`[` 开头的类型是切片/数组，`Ident[` 才是泛型实参——两个产生式的首 token 就分开了。
3. **嵌套自洽**：`Vec[[i32]]`（元素是切片的 Vec）、`[Vec[i32]]`（元素是 Vec 的切片）、`Vec[[i32; 8]]` 全部可解析。

**唯一要预留的坑——表达式位置的泛型实参**：

今天 `a[b]` 是索引。等泛型落地后，如果允许在表达式里写 `identity[i32](x)`（turbofish），它会先被解析成 `(identity[i32])(x)`，与"索引后再调用"撞车。三条可选路线（等泛型阶段再定，现在的实现不受影响）：

| 路线 | 做法 | 代价 |
|---|---|---|
| G1 ✅ 推荐 | 泛型实参**只允许写在类型位置**，表达式里靠类型推导（`let v: Vec[i32] = make()`），不提供 turbofish | 少数需要显式指定的场合要绕道（先 `let` 一个带类型标注的变量） |
| G2 | 加个引入符号，如 `Vec@[i32]` 或 `make::[i32](n)` | 多一个 token / 多一条语法 |
| G3 | 靠"`[` 里是类型还是表达式"做语义区分 | 不可行，需要类型系统反哺 parser |

**当前实现的状态**：`Parser.ParseType` 的 `LBracket` 分支已按上面产生式改好，`AstPrinter` 同步打印 `[i32]` / `[i32; 5]`，`05_arrays.mrs` 全部改用新写法，回归测试 7/7 通过。`NamedTypeRef` 后面跟 `[` 的情况目前会报 E0100：等泛型阶段在 `ParseType` 里给 `NamedTypeRef` 分支加一个"后面是 `[` 就解析泛型实参列表"即可，不会影响本节任何结论。

