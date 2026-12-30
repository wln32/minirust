# MiniRust 语义分析方案（M3）

> 本文是**实现指南**，代码由你自己手写。配套文档：`docs/DESIGN.md`（语言设计）、`docs/samples/`（黄金语料）。
> 输入：`Parser` 产出的 AST（`src/syntax/Ast.cs`）。输出：带类型标注与符号解析结果的 `TypedAst`。

---

## 0. 目标与边界

**要做**：名字解析、类型检查、trait/impl 完备性、控制流检查、把解析出的调用目标写回 AST（供解释器/VM 使用）。

**不做**（本期）：
- 不做任何隐式数值转换（唯一允许的隐式转换：`具体类型 → dyn Trait`、`闭包 → fn 类型`）
- 不做生命周期 / 借用 / 所有权检查（语言里没有）
- 不做常量折叠、死代码消除等优化
- 不做泛型（`NamedTypeRef` 后面跟 `[` 目前应是语法错误）

---

## 1. 总体结构：5 个 Pass

```
Pass 0  DeclCollect      收集四张表（fn/struct/trait/impl）+ 重复定义检查
Pass 1  TypeResolve      TypeRef（语法）→ Ty（语义）；类型名必须已声明
Pass 2  SignatureCheck   参数/trait 完备性/impl 覆盖；产出方法查找表
Pass 3  TypeChecker      函数体：表达式类型推导 + 名字解析 + 调用解析   ← 主体，约 60% 工作量
Pass 4  ControlFlow      return 完备性、break/continue 合法性、不可达代码
Pass 5  SemaDriver       串起来，产出 TypedAst + 诊断
```

**为什么先收集再检查**：函数之间顺序无关、可互相递归（语言已定）。所以 Pass 0 必须先建完所有签名表，Pass 3 才能查函数体。

**贯穿全程的一条铁律**：任何一处出错就返回 **`TyError`**，并且 `TyError` 与任何类型都"兼容且不再报错"。一个错误只报一条，绝不级联。（参考：parser 那边靠 `ErrorExpr` / `ErrorTypeRef` 做同样的事，07 号样例的错误数从 29 降到 4。）

---

## 2. Pass 0 —— 顶层收集（DeclCollect）

建四张表：

| 表 | 键 | 值 |
|---|---|---|
| `Functions` | 函数名 | 签名（参数类型 + 返回类型）+ 对应 AST 节点 |
| `Structs` | struct 名 | 字段列表（名字 + `TypeRef`），保持声明顺序 |
| `Traits` | trait 名 | 方法列表（签名 + 是否有默认实现） |
| `Impls` | `(trait, 类型)` | 方法列表 |

**重复定义检查**（全部报错）：
- 同名 `fn` / 同名 `struct` / 同名 `trait`
- struct 内字段重名
- trait 内方法重名
- 同一 `(trait, 类型)` 重复 `impl`
- trait 名与 struct 名撞车（同一个名字空间，因为 `dyn X` 里的 X 要靠它区分）

注意：`fn main` 是入口，可以有也可以没有（解释器阶段再要求）；不要在这里强制。

### 2.1 实现说明（`DeclCollector` 已落地）

- **两遍扫描**：第一遍登记 `fn / struct / trait` 的名字，第二遍再把 `impl` 挂到 trait / 类型上 ⇒ 声明顺序无关，impl 可以引用写在它后面的 trait 或 struct。
- **名字空间**：struct 与 trait **共用**一个名字空间（撞名报 E0206，因为 `dyn X` 要靠它区分）。
  `fn` 用**另一个**名字空间，所以 `fn Point` 与 `struct Point` 可以共存 —— 调用 `Point()` 和 struct 字面量 `Point { }` 在语法上本来就分得开。
- **重复定义时保留先声明的那个**、跳过后来者，这样字段下标与虚表槽位保持连续（不然下标会出现空洞）。
- **Slot 的两种来源**：trait 方法声明侧 `Slot` = 声明下标；impl 侧方法**沿用**它要覆盖的 trait 方法的 `Slot`，trait 里没有这个方法时留 `-1`（由 Pass 2 报 E0402）。
- **`self` 不算普通形参**：`ParamSymbol` 列表里跳过它，首参是不是 self 用 `HasSelf` 另记。（语法层用 `Param.Type == null` 表示 self。）自由函数里出现 self 由 Pass 2 报错，Pass 0 只负责跳过。
- **impl 的目标是完整类型**（v0.10 起）：`impl Twice for i32`、`impl Labeled for string`、`impl Twice for [i32]`、`impl Twice for [i32; 3]` 都合法 —— `ParseImplDecl` 直接调 `ParseType()`，`ImplDecl.TargetType` 是 `TypeRef`。
- **但只允许具体类型**：`impl Nope for dyn Twice` 和 `impl Nope for fn(i32) -> i32` 报 **E0409**。解析放在第二遍扫描（struct/trait 名字已登记完）时做，用的是 `DeclCollector` 内部的 `TypeResolver`。
- 基础类型没有符号，所以 `ImplSymbol.TargetType` 存的是 **Ty** 而不是 `StructSymbol` —— 和 `MethodsByType` 按 Ty 作键是同一个理由；`ImplSymbol.Struct` 只在目标是 struct 时有值。
- **Pass 0 完全不解析类型**：`ParamSymbol.Type / FieldSymbol.Type` 还是 `TyError`，`ReturnType` 还是 null，一律 Pass 1 回填。
- **调试命令**：`minirust decls <file.mrs>` 打印四张表（含 id、字段下标、虚表槽位、解析后的类型、方法表）。
- **内建 trait 在 Pass 0 一开始就注册**（`Prelude.RegisterTraits`，幂等）：所以 `impl Show for Point` 能解析到 Show；用户自己写 `trait Show` 会按重名报 E0206。

---

## 3. Pass 1 —— 类型解析（TypeResolve）

语法树里的 `TypeRef` 换成语义层的 `Ty`：

```csharp
public abstract record Ty;
public sealed record TyU8 : Ty;
public sealed record TyI32 : Ty;
public sealed record TyI64 : Ty;
public sealed record TyF64 : Ty;
public sealed record TyString : Ty;
public sealed record TyBool : Ty;
public sealed record TyStruct(StructSymbol Sym) : Ty;
public sealed record TySlice(Ty Element) : Ty;
public sealed record TyArray(Ty Element, long Length) : Ty;
public sealed record TyFn(IReadOnlyList<Ty> Params, Ty? Return) : Ty;
public sealed record TyDyn(TraitSymbol Sym) : Ty;
public sealed record TyError : Ty;            // 错误哨兵，抑制级联
```

**映射规则**

```
PrimitiveTypeRef(u8/i32/i64/f64/string/bool) → 对应 Ty
NamedTypeRef(N)  → Structs 里查 N；查不到报"未定义类型"，返回 TyError
SliceTypeRef(T)  → TySlice(resolve(T))
ArrayTypeRef(T,N)→ TyArray(resolve(T), N)
FnTypeRef(...)   → TyFn(...)
DynTypeRef(X)    → Traits 里查 X（必须存在且是 trait，不能是 struct）→ TyDyn；否则报错
ErrorTypeRef     → TyError（静默，parser 已经报过了）
```

**要过这一步的地方**：struct 字段类型、函数签名（参数 + 返回）、trait 方法签名、impl 方法签名、函数体内所有注解类型（`let`、闭包参数、闭包返回、`as`/`is` 的目标类型）。

`Ty` 需要 `Equals` / 相等比较（用 record 天然的结构相等即可）和一个打印函数（错误信息里要用），打印格式跟 `AstPrinter` 一致：`[i32]`、`[i32; 5]`、`fn(i32) -> i32`、`dyn Shape`。

---

## 4. Pass 2 —— 签名与 trait 完备性（SignatureCheck）

对每个签名检查：
- 参数名不能重复 → **E0210**
- `self` 只能作首参，且只允许出现在 trait 方法 / impl 方法里（解析层面 `self` 已经是关键字，只会出现在参数表里，但要挡住普通 `fn f(self)`）→ **E0209**
- **v1 规定 trait / impl 的方法必须带 `self`** → **E0407**。理由：没有 receiver 就没有调用语法（`x.m()` 是唯一形式，也不存在 `Type::m()` 或 UFCS），留着只会是死代码；等以后加了再放开
- 返回类型解析成功

**impl 规则**（这是本 pass 的核心）：
- `impl Trait for Type`：Trait 必须存在；Type 必须存在
- impl 里的每个方法，必须能在 trait 中找到同名方法
- trait 里**没有默认实现**的方法，impl 必须全部提供
- 方法签名必须匹配：参数个数、每个参数类型（含"有没有 self"）、返回类型
- 覆盖了默认实现 → 可以记一条 info（不算错）
- impl 里出现 trait 没声明的方法 → 报错

**产出方法查找表**（给 Pass 3 用）：`类型 → (方法名 → MethodId)`，只放"确实可用"的方法。

---

## 5. Pass 3 —— 函数体类型检查（TypeChecker）

### 5.1 作用域与变量

```
作用域栈（每个 Block 压一层）
  名字 → LocalSymbol { Name, Ty, SlotIndex, DeclSpan }
循环栈（每个 for / labeled 语句压一层）
  记录：标签名?、是否循环
当前函数：函数符号、返回类型、self 类型?
```

- `let` 声明前不能使用（顺序敏感，跟表达式求值顺序一致）
- **同块内重名报错，嵌套块允许遮蔽**（D3★）
- 无 `mut`，所有变量可写；但赋值目标必须是 lvalue

### 5.2 表达式检查的两条信息流

每个表达式检查要同时用到：
1. **自顶向下**的"期望类型"（关键！没有它字面量没法定型）
2. **自底向上**算出来的实际类型

接口建议：

```csharp
Ty Check(Expr expr, Ty? expected = null);   // 返回算出的类型，同时把结果挂到 expr.Ty 上
```

**字面量定型规则**（这是"无隐式转换"能成立的关键）：

| 表达式 | 期望类型 | 结果 |
|---|---|---|
| 整数字面量 | 是 u8/i32/i64 之一 | 取期望类型 + **做范围检查**（`300` 给 u8 → 报错） |
| 整数字面量 | 是 f64 或其他/无期望 | 取 `i32`（若期望是 f64 则报"需要显式转换"） |
| 浮点字面量 | 是 f64 / 无期望 | 取 `f64` |
| 浮点字面量 | 是整数类型 | 报错，要求显式 `as` |
| 字符串 | 任何 | `string` |

**已定型的值之间一律不做转换**：`let a: i64 = 1; let b: i32 = 2; a + b` → 报错。这条是 06 号语料的头号检查目标。

### 5.3 运算符规则表

| 运算 | 要求 | 结果 |
|---|---|---|
| `+ - * / %` | 两侧**完全同类型**，且是整数或 f64 | 该类型 |
| `+`（特例） | 两侧都是 `string` → 拼接（prelude，见 D1） | `string` |
| `< <= > >=` | 两侧同类型，整数或 f64 | `bool` |
| `== !=` | 两侧同类型（string 比内容；struct/dyn 比引用身份） | `bool` |
| `& \| ^` | 两侧同类型，整数 | 该类型 |
| `<< >>` | 左操作数整数；**右操作数可以是任意整数类型**（Rust 行为，不做同类型要求） | 左操作数类型 |
| `&& \|\| !` | 只能 `bool` | `bool` |
| 一元 `-` | 整数或 f64 | 该类型 |
| `a = b` | `a` 是 lvalue（变量 / 字段 / 下标）；两侧**完全同类型** | 无值（语句位） |
| `a op= b` | 同 `=`，且该类型支持 `op` | 无值 |
| `a[i]` | `a` 是数组/切片；`i` 是 `u8/i32/i64` 之一 | 元素类型 |
| `a[i..j]` | `a` 是数组/切片/`string`；端点`是整数类型` | `[T]` / `string` |
| `if` / `for` 条件 | 必须 `bool`（没有 truthy） | — |

### 5.4 成员访问与方法解析

`x.f`：
1. `x` 是 `TyStruct(S)` 且 S 有字段 `f` → 字段访问，结果 → 字段类型，回写 `FieldIndex`
2. 否则当方法查：
   - `TyStruct(S)` → 在 Pass 2 的 `S → (名字 → MethodId)` 里查
   - `TyDyn(T)` → 在 trait T 的方法里查（虚调用，回写槽位号）
   - 基础类型 / `string` / 数组 / 切片 → 查 prelude 内建表
3. 都没有 → 报"未定义字段/方法"

**同名方法歧义**（D6★）：一个类型有多个 impl 都提供同名方法 → 报歧义错误（我们语法里没有 `<T as Trait>` 这种消歧写法）。

### 5.5 调用解析

`CallExpr(Callee, Args)`，Callee 只有四种形态，逐一处理：

| Callee 形态 | 判定 | 回写 |
|---|---|---|
| `IdentExpr(f)` | 查 `Functions`（注意优先级：先查局部变量，若同名变量是 `TyFn` 则是间接调用） | 直接调用 + 函数 id |
| `FieldExpr(x, f)` | 方法调用（见 5.4） | 方法 id / dyn 槽位号 |
| 其他表达式 | 该表达式必须类型为 `TyFn` | 间接调用 |
| `ParenExpr` | 拆掉括号再判 | — |

参数检查：个数必须相等；每个实参按对应形参的期望类型去检查（这样 `f(1)` 里 `1` 能随形参定型成 i64）；返回类型 → 函数返回类型（无返回类型表示"无值"，只能作语句）。

### 5.6 `is` / `as`

`x is T` → `bool`：
- `x` 的静态类型必须是**引用类型**（struct / dyn / string / 数组 / 切片）；基础类型和 `fn` 不允许
- `T` 是 struct 名或 `dyn Trait`
- `x` 是 `TyStruct(S)` 时，`x is S` 恒真（可以放行，也可以加 warning）

`x as T`：
- 数值 → 数值（u8/i32/i64/f64 任意组合，一共 4×4 种，都允许）
- `dyn Trait → Struct`：运行时检查的向下转型，要求该 struct 确实 impl 了该 trait，否则直接报错（编译期就能知道）
- 其他组合一律报错

### 5.7 闭包

- 参数类型必写（语法层已强制），返回类型可省略
- 类型 = `TyFn(参数类型列表, 返回类型)`
- **闭包 → fn 类型是隐式转换**：赋给 `fn` 类型的变量/参数/返回值时直接通过
- 闭包体内可以读写外层局部变量（捕获即共享引用），所以需要把外层的**可见作用域**传进去；被捕获的变量在解释器阶段要升级成堆单元（这一点在 TypedAst 上标记 `Captured`）
- 注意：闭包体内部检查时，"返回类型省略"意味着不断言返回值，此时任何 `return` 都不带值

### 5.8 必须回写的解析结果（写进 Annotations 旁表，不是挂在节点上）

只判定"合法"不够，后面的解释器/VM 需要这些：

| 节点 | 回写 |
|---|---|
| `IdentExpr` | 局部变量槽号 / `self` / 函数 id |
| `FieldExpr` | 字段下标，或方法 id |
| `CallExpr` | 调用种类（直接 / 方法 / 虚调用 + 槽位 / 间接）+ 目标 id |
| `StructLitExpr` | struct 符号（并按声明顺序校验字段齐全、无多余） |
| `LetStmt` | `LocalSymbol`（槽号）+ 是否需要堆单元（被闭包捕获） |
| 所有 Expr | `Ty` |

实现建议：给 `Node` 加两个可写属性（跟现在 `Span` 的写法一致），比如

```csharp
public abstract record Node
{
    public SourceSpan Span { get; set; }
    public Ty? Ty { get; set; }          // 语义分析填；语法分析不管
    public object? Resolved { get; set; } // 符号 / 槽号 / 方法 id，具体类型自己定
}
```

这样 `AstPrinter` 还能顺手打印类型（对调试极有价值，建议加个 `--typed` 开关）。

---

## 6. Pass 4 —— 控制流检查（ControlFlow）

- **return 完备性**：有返回类型的函数，所有路径必须以 `return` 结束。判定方式：递归"这段语句能否正常落到末尾"（`BlockStmt` 最后一条、`IfStmt` 两支都 return、`ReturnStmt` 自身）→ 落不到末尾就算完备。
- `break` / `continue` 必须在循环内（循环栈来自 5.1）
- 带 label 时，label 必须匹配外层某个 `for` 的标签（D4★：不支持跳出 labeled block）
- 不可达语句 → warning（不是 error），别让用户手写测试时被卡住

---

## 7. Pass 5 —— 汇总与诊断码

`SemaDriver`：`Parse → DeclCollect → TypeResolve → SignatureCheck → TypeChecker → ControlFlow`，任一阶段内部出错都继续（靠 `TyError` 抑制级联），最后统一渲染诊断。

**诊断码分配建议**（沿用现有 `E01xx` 是语法的，语义从 `E02xx` 开始）：

| 段 | 含义 | 例子 |
|---|---|---|
| E02xx | 名字 / 作用域 | E0201 未定义标识符、E0202 未定义类型、E0203 未定义函数、E0204 无此字段、E0205 无此方法、E0206 重复定义、E0207 同块变量重名、E0208 未知标签 |
| E03xx | 类型 | E0301 类型不匹配、E0302 需要显式 as、E0303 字面量越界、E0304 运算符不适用、E0305 下标类型非法、E0306 赋值目标不是 lvalue、E0307 返回类型不匹配、E0308 条件必须是 bool、E0309 非引用类型不能 is/as |
| E04xx | trait / impl | E0401 缺少 trait 方法、E0402 impl 了未声明的方法、E0403 重复 impl、E0404 dyn 的目标不是 trait、E0405 方法签名不匹配、E0406 方法歧义 |
| E05xx | 控制流 | E0501 缺少 return、E0502 break 在循环外、E0503 continue 在循环外、E0504 label 不是循环、E0505 不可达语句（warning） |

诊断信息请尽量带上"为什么"：`a + b` 类型不匹配时最好写成"The operation requires matching types: i64 and i32 (there is no implicit conversion; use 'as')"这种，`Diagnostic` 已经有 `Hint` 字段可用。

---

## 8. 模块划分（待你手写的文件）

```
src/sema/
  Ty.cs                  # 语义类型 + 相等比较 + 打印
  Symbols.cs             # StructSymbol / FnSymbol / TraitSymbol / ImplSymbol / MethodSymbol / LocalSymbol
  Prelude.cs             # 内建表（D1 决定后填）
  DeclCollector.cs       # Pass 0
  TypeResolver.cs        # Pass 1
  SignatureChecker.cs    # Pass 2
  TypeChecker.cs         # Pass 3（最大）
  ControlFlowChecker.cs  # Pass 4
  Annotations.cs         # 语义标注旁表（节点 → Ty / Resolved）← 语义分析的主要产物
  TypedDump.cs           # 标注的可视化（minirust typed / tests/typed）
  SemaDriver.cs          # 串起来
```

CLI：`minirust check` 升级为 词法+语法+语义；建议再加 `minirust typed <file>` 打印带类型的 AST。

---

## 9. 决策表（D1–D11 全部已定）

| # | 问题 | ★ 建议 | 备选 |
|---|---|---|---|
| **D1** ✅已定 | prelude 这次必须定了，否则 `03_structs.mrs` 的 `impl Show for Point` 会报"未声明的 trait Show" | ★ 最小内建表：trait `Show{ fn show(self) -> string }`、trait `Len{ fn len(self) -> i32 }`，各带基础类型/数组/切片的**内置 impl**；函数 `print(s: string)` / `println(s: string)` / `panic(s: string)`；`+` 与 `==` 对 `string` 特判 | 不做内建，改成 `prelude.mrs` 源文件（需要模块系统，本期没有） |
| **D2** ✅已定 | `s[i]` 对 string 返回什么 | **返回 `u8`**（UTF-8 字节索引，非 ASCII 不保证是完整字符）。⚠️ **临时方案**：以后按字符处理文本走专用 API，`s[i]` 可能被移除 | — |
| **D3** ✅已定 | 变量 shadowing | ★ 同块内重名报错，嵌套块允许遮蔽 | 一律禁止 |
| **D4** ✅已定 | `break label` 能否跳出 labeled 块（非循环） | ★ 不能，只认 `for` | 支持 labeled block break |
| **D5** ✅已定 | `[T; 0]` 零长数组 | ★ 允许（`[0.0; 0]` 是唯一的"空"来源） | 禁止 |
| **D6** ✅已定 | 同一类型多个 impl 提供同名方法 | ★ 报歧义错误 | 后定义覆盖 |
| **D7** ✅已定 | 语句位置允许哪些表达式 | **只允许赋值与调用**（裸 `a + b` → E0313） | — |
| **D8** ✅已定（v0.10 落地） | 能给基础类型 impl 吗 | **允许**，而且目标是**完整类型**：struct 名 / 基础类型 / `[T]` / `[T; N]` 都行；`dyn Trait` 与 `fn` 类型报 E0409 | — |

> **内建函数**：`print` / `println` **接受任意类型的 1 个参数**（`BuiltinFn.AnyArg`，只查个数不查类型，方便打任意结果）；`panic(msg)` 仍只收 `string`。三者都没有返回值。
>
> **D1 已定（v0.5）：暂时内建。** `Prelude` 里注册 trait `Show { fn show(self) -> string }` 与 `Len { fn len(self) -> i32 }`；内建实现**不建 ImplSymbol**，而是按类型形状判定（`show` ← u8/i32/i64/f64/bool/string；`len` ← string / [T] / [T; N]），入口是 `Prelude.TryBuiltinMethod`。等模块系统落地，把这块搬进 `prelude.mrs` 即可，方法解析路径不用改。
>
> **D2 / D7 已定（v0.6）**：`s[i]` 返回 `u8`（字节语义）；语句位置只允许赋值与调用。
>
> Pass 3 的完整规则见 **`docs/TYPECHECK.md`**：三条铁律、字面量定型表、二元运算 R1/R2 定型顺序、运算符全表、下标切片、方法解析四步、调用解析四步、闭包捕获、回写 AST、新增诊断码 E0310–E0315、自测语料计划。
>
> **D9 / D10 / D11 已定（v0.6）**：`==` 只支持 整数/f64/bool/string/struct/dyn（数组·切片·函数不可比较）；`x is dyn Trait` 不查实现性；`s[i]` 是**临时**的字节索引。详见 `docs/TYPECHECK.md` §19。
>
> **D1–D11 全部有结论**（Pass 3 已落地）。
>
> **D12 / D13 / D14 已定（v0.14，按 Rust 语义）**：整数溢出 → **panic**（Rust debug 语义；`as` 转换不 panic，f64→整数饱和）；越界/除零/字符串非字符边界切片 → **panic**；panic 走 stderr、**退出码 101**（编译错误 1、正常 0）。细则与解释器设计见 **`docs/INTERP.md` §11**。

---

## 13. Pass 1 / Pass 2 实现纪要（v0.5）

### 13.1 方法调用 = 函数调用（语义层统一）

语义上只有一种调用：**方法就是"首参是 `self` 的普通函数"**，执行时形参绑定成 `[receiver, ...args]`。

> ⚠️ 注意别把这件事和语法混起来：**AST 里的接收者仍然在 `CallExpr.Callee` 的 `FieldExpr` 里，并没有真的搬进 `Args`**。"首参是 self"是语义模型，不是语法重写。

方法调用不是另一套机制，只是"目标解析方式"不同：

| 源码 | 解析结果 | 调用形态 |
|---|---|---|
| `p.show()` | `MethodsByType[Point]["show"]` | 直接调用，args = [p] |
| `self.x.show()` | `Prelude.TryBuiltinMethod(f64, "show")` | 直接调用（内建） |
| `s.describe()`（`s: dyn Shape`） | trait Shape 的槽位 2 | **虚调用**：`vtable[2](s)` |
| `x.m(1).n()` | 两次直接调用 | `n(m(x, 1))`，链式自然消失 |

由此推出三条已落地的规则：

1. **`self` 不是特例**：它就是形参表 0 号位，类型 = impl 的目标类型。pass 3 里 `self` 当普通局部变量处理。
2. **trait / impl 的方法必须带 `self`**（E0407）：没有 receiver 就没有调用语法。
3. **`dyn Trait` 要求 trait 的方法都是非泛型的**（object safety）：虚表槽位必须编译期固定。这条现在只写进规则，等泛型落地时再检查。

另外：**`impl` 方法根本不需要名字**（由 `(Trait, 类型)` 唯一确定，只能通过接收者类型找到），所以它们不进函数名字空间 → 模块系统落地时零改名、零冲突，需要 import 的只有 trait 名和普通函数。

**语法层不做 UFCS（v0.11 决定）**：只能写 `x.m(...)`，写不出 `m(x, ...)`。所以 `Resolution` 里永远不会有"receiver 在 `Args` 里"的种类。

- **语义统一不依赖它**：上面那张表里的四行在 UFCS 缺席时完全一样 —— 统一的收益（一个执行器、`self` 无特例、一份 `CheckArgs`、虚表就是函数目标数组）都在语义侧，跟"有几种写法能到达同一个方法"无关。
- **不加的理由**：UFCS 一加上就要定"函数优先还是方法优先""同名怎么消歧"这类规则；等模块系统与泛型定型后再定更省事（泛型下 `impl Show for Vec[T]` 是类型模式，按 arg0 类型查方法要做匹配求解，且 `x: T` 时根本无从按类型查，只能靠 trait bound）。
- **要加的话很便宜**：Parser **零改动**（`show(p)` 本来就解析成 `Call(Ident "show", [p])`），只需在 `CheckNamedCall` 的查找链末尾加一档"看 `args[0]` 的类型查方法"（约 20 行，注意 arg0 要不带期望类型先查出类型，再拿方法签名去检查其余实参），再加一个 `Resolution` 种类告诉解释器 receiver 在 `Args` 里。

### 13.2 MethodsByType 的键是 Ty，不是符号

因为 `[T].len()` 对任意 T 成立，用符号作键就得为每种切片预生成条目（泛型落地后更是无穷多）。所以 Pass 2 填的表按 **Ty** 作键，内建方法走形状判定。Pass 3 里"查方法"的优先级固定为：

1. `TyStruct(S)` → `MethodsByType[TyStruct(S)][name]`（impl 写的 + trait 默认实现）
2. `TyDyn(T)` → trait T 的声明 → **虚调用**（用 Pass 0 算好的 `Slot`）
3. `Prelude.TryBuiltinMethod(recv, name)` → 内建
4. 都没有 → E0205

只有"trait 里声明过的方法"才会进 `MethodsByType`（trait 未声明的方法已报 E0402，不会污染方法表）。

### 13.3 Pass 1（TypeResolver）要点

- `Resolve(TypeRef) → Ty` 对外公开，Pass 3 检查 `let` 注解 / 闭包 / `as`·`is` 时直接调
- `ResolveAll()` 从符号上的 `Ast` 反向取 `TypeRef` 回填：字段、形参、返回类型；重复同名声明被 Pass 0 跳过，所以按**名字**配对而不是下标
- 错误：`Nope` → E0202；`y: Shape`（trait 当类型）→ E0202 并提示写 `dyn Shape`；`dyn Nope` → E0202；`dyn A`（A 是 struct）→ E0404
- 失败返回 `TyError`，后续用 `Ty.Same` 比较时自动"相等"并抑制级联

### 13.4 Pass 2（SignatureChecker）要点

- `Check()` 顺序：自由函数签名 → trait 方法签名 → 每个 impl → 建方法表
- impl 检查：多出的方法（E0402）、缺的方法（E0401）、逐个比签名（E0405：self 有无 / 参数个数 / 逐参类型 / 返回类型，**参数名不参与比较**）
- 歧义：两个不同 trait 给同一类型提供同名方法（E0406）。同一 trait 的 impl 覆盖自己的默认实现**不算**歧义
- 内建 trait 没有 `Ast`，签名检查直接跳过（它们的签名是代码里写死的）

### 13.5 黄金测试

`tests/sema/` 现在是 10 个用例，覆盖 Pass 0 / 1 / 2 全部报错路径（见 `tests/README.md`）。
注意 `SemaDump` 打印的是**符号上的 Ty**（Pass 1 的回填结果），所以 `<error>` 出现在 dump 里就说明解析失败了 —— dump 本身证明了 Pass 1 真的跑了。


## 14. Pass 3 / Pass 4 落地情况（v0.7）

前端的语义分析**已经走完**：`SemaPipeline.Run` = 声明收集 → 类型解析 → 签名检查 → 函数体类型检查 → 控制流检查。

| Pass | 文件 | 规则文档 |
|---|---|---|
| 0 声明收集 | `DeclCollector.cs` | 本文 §2 |
| 1 类型解析 | `TypeResolver.cs` | 本文 §3 |
| 2 签名与 trait 完备性 | `SignatureChecker.cs` | 本文 §4 |
| **3 函数体类型检查** | `TypeChecker.cs` | **`docs/TYPECHECK.md`** |
| **4 控制流检查** | `ControlFlowChecker.cs` | 本文 §6 |

### 14.1 Pass 3 的落地要点

- 新增诊断码 **E0310–E0315**（无返回值用在值位置 / 实参个数 / 方法当值 / 语句位置 / 字面量缺字段 / 字面量字段重复）
- 修掉前置问题 **E0118**：整数字面量超出 i64 范围时，之前 `Parser.ParsePrimary` 会静默当成 0
- 唯一允许的隐式转换（具体类型 → dyn Trait）在 `Check` 收尾的统一比对里实现，并给出针对性报错（`Square 没有实现 Shape，不能当 dyn Shape 用`）
- **闭包捕获**：`LookupLocal` 发现变量取自更外层的闭包作用域时，置 `LocalSymbol.Captured = true` 并记一条 `SemaTables.CapturedLocals`（`CapturedLocal(Owner, Local)`）。**解释器据此把这些变量放进堆单元** —— 闭包捕获的是共享引用不是拷贝
- `SemaDump` 因此多了一段 `Captured (N)`，黄金文件把它锁住（例如 `19_closures.sema` 里的 `函数 'f': n@slot0`）

### 14.2 Pass 4 的三件事 + 一个保守规则

1. **return 完备性（E0501）**：结构判断"能否落到函数体末尾"。`return` / `break` / `continue` 不会落到末尾；`if` 要有 `else` 且两支都不落到末尾；`for` **一律算"可能落到末尾"**。
   报错位置指向函数体的收尾 `}`。
2. **break / continue 必须在 `for` 里（E0502 / E0503）**
3. **带标签的跳转必须是外层的 `for`（E0504）**；标签根本不存在则 **E0208**。D4 已定：不能跳 labeled 块，所以 `lbl: { break lbl }` 报 E0504
4. **不可达语句（E0505，warning）**：块里某条语句不能落到末尾后，紧随其后的第一条语句警告一次（不是 error，免得手写测试被卡）

**无条件的循环怎么算**（v0.8 定）：没有 `never` 类型，所以不能靠"永远不返回"来表达，改成一条精确的结构规则：

| 循环形态 | 会不会落到末尾 | 理由 |
|---|---|---|
| `for cond { }` / 三段式 | **会** | 可能一次都不执行 |
| `for { }`（无条件，体内没有指向本层的 break） | **不会** | 回到循环头是同一次迭代的延续，不是"落到末尾" |
| `for { return 1 }` | **不会** | return 是离开函数，同样不是落到末尾 |
| `for { break }` | **会** | break 能出去 |
| `outer: for { for { break outer } }` | **会** | 带标签的 break 穿过内层循环指向本层 |
| `for { for { break } }` | **不会** | 内层的裸 break 属于内层，本层还是死循环 |

所以 `fn diverge() -> i32 { for { } }` 现在**不再报错**。实现是 `ControlFlowChecker.HasBreakForThisLoop`：
它带一个 `ownLevel` 标志递归，进了内层循环后裸 break 就不再属于本层，只有 `break 本层标签` 才算。
上面六种形态都锁在 `tests/sema/20_control_flow.mrs` 的黄金文件里。

### 14.3 不检查闭包体

闭包里的 `break` / `continue` 不能跳外层循环，v1 干脆**不进闭包体**做控制流检查（也不查闭包的 return 完备性）。见 `docs/TYPECHECK.md` §13。

---

## 10. 手写清单（按顺序勾）

**基础**
- [ ] `Ty.cs`：`Ty` 家族 + 打印 + 相等比较
- [ ] `Symbols.cs`：5 个 Symbol 类型
- [ ] `Node` 加 `Ty` / `Resolved` 属性；`AstPrinter` 加"带类型"打印

**Pass 0**
- [ ] 四张表的数据结构
- [ ] 收集 fn / struct / trait / impl
- [ ] 重复定义检查（含 trait 名与 struct 名撞车）

**Pass 1**
- [ ] `TypeRef → Ty` 递归转换 + 未定义类型报错
- [ ] 覆盖签名与函数体里的注解类型
- [ ] `dyn X` 必须指向 trait

**Pass 2**
- [ ] 参数名重复、`self` 位置
- [ ] impl 必须覆盖全部无默认实现的方法 + 签名匹配
- [ ] impl 不得有 trait 外的方法
- [ ] 产出 类型→方法表

**Pass 3**
- [ ] 作用域栈 + 变量表 + 循环栈
- [ ] `Check(expr, expected)` 框架（双向信息流）
- [ ] 字面量定型 + 范围检查
- [ ] 全部二元/一元运算符规则（含 `<< >>` 右操作数特例、string 特例）
- [ ] lvalue 判定（变量/字段/下标）
- [ ] 下标与切片（含 D2 决定）
- [ ] `x.f`：字段 vs 方法 vs 内建；虚调用槽位；歧义报错
- [ ] 调用解析四形态 + 参数按形参期望类型检查
- [ ] `is` / `as` 规则
- [ ] 闭包类型 + 捕获标记
- [ ] struct 字面量字段齐全/无多余检查
- [ ] 回写 `Resolved`（槽号 / 字段下标 / 方法 id / 调用种类）
- [ ] D1 的 prelude 表 + 内建 impl

**Pass 4**
- [ ] return 完备性
- [ ] break/continue + label 合法性
- [ ] 不可达 warning

**收尾**
- [ ] `SemaDriver` + 诊断码分段
- [ ] `minirust check` 接上语义；加 `minirust typed`

---

## 11. 自测语料的期望变化

**`docs/samples/06_errors.mrs`** 现在是"语法正确、8 处类型错误"的对照表。parser 阶段它必须 **0 错**；语义阶段它必须报出**恰好这 8 条**（这行改成"跳过"就不算通过）：

| 行 | 代码 | 期望诊断 |
|---|---|---|
| 8 | `let c = a + b` | E03xx 类型不匹配：i64 + i32（两个已定型的值，禁止隐式提升） |
| 9 | `let d: i32 = a` | E03xx / E0302：需要显式 `as` |
| 10 | `let e = 1 + 2.0` | E03xx：`1` 定型为 i32，与 f64 不匹配 |
| 11 | `let g: u8 = 300` | E0303：字面量越界 u8 |
| 12 | `let h = undefined_name` | E0201：未定义标识符 |
| 13 | `let i = "abc" + 1` | E03xx：`+` 不适用于 string 与 i32 |
| 15 | `foo()` | E0203：未定义函数 |
| 17 | `x = "str"` | E03xx：string 不能赋给 i32 |

其余 5 个语料（01–05）语义阶段必须 **0 错**（其中 03 依赖 D1 的 `Show`：`Show` 必须在 prelude 里，否则 `impl Show for Point` 会报"未声明 trait"）。07 号是 ASI 语法陷阱，语义阶段不再报新错。

**建议新增语料**（手写时边写边加，一个文件一个主题，很快就能攒出回归网）：

```
08_trait_errors.mrs     # 缺方法 / 多方法 / 签名不匹配 / 重复 impl / 方法歧义
09_control_errors.mrs   # 缺 return / break 在循环外 / 未知 label
10_type_edges.mrs       # 字面量定型边界、<< 右操作数、is/as 各种组合、闭包 -> fn 隐式转换
```

> ✅ 实际落地的是 `tests/sema/11–23`（见 `tests/README.md`），上面这张表是当时的设想，已被取代。

---

## 15. 为将来做 LSP 准备的三件事（v0.12）

#### 15.1 语义标注挪到旁表（`Annotations`）

`Node` 上的 `Ty` / `Resolved` **删掉了**，改放 `MiniRust.Sema.Annotations`：`Dictionary<Node, Annotation>`（`Annotation` = `{ Ty?, Resolved? }`）。

- **语法层重新变得纯粹**：`MiniRust.Syntax` 不再 `using MiniRust.Sema`
- **同一棵树可以配多份标注**（LSP：多快照 / 多视图）
- 写入方只有一处（`TypeChecker`），现在改最便宜 —— 等解释器按 `Node.Ty` 写完再改就得多改一遍
- ⚠️ 字典键必须是**引用相等**（`ReferenceEqualityComparer`）：`Node` 是 record，值相等会把 `Span` 算进去，而 `Span` 是 parser 事后填的 —— 用值相等当键，哈希会变，字典直接坏掉
- `LetStmt` 的 `Resolved` 也统一成 `ResolvedLocal(local)`（之前是裸 `LocalSymbol`）

#### 15.2 名字 token 自己的 span（`NameSpan`）

LSP 的跳转 / 引用 / 重命名需要"名字出现处"的精确区间，而 `Node.Span` 是**整节点**的（从关键字或接收者开始）。所以：

| record | 字段 | 例子 |
|---|---|---|
| `FnDecl` / `StructDecl` / `TraitDecl` / `TraitItem` / `LetStmt` | `NameSpan` | `fn add` → 指向 `add` |
| `ImplDecl` / `DynTypeRef` | `TraitNameSpan` | `impl Show for Point` → 指向 `Show` |
| `FieldExpr` | `NameSpan` | `x.foo` → 指向 `foo` |
| `BreakStmt` / `ContinueStmt` | `LabelSpan` | `break outer` → 指向 `outer` |

其余节点的 span 本来就从名字开始（`Param` / `FieldDecl` / `IdentExpr` / `NamedTypeRef` / `StructLitExpr` / `FieldInit` / `LabeledStmt`），不需要额外字段。

#### 15.3 注释进 `Lexer.Comments`

语法树里不留注释，但 `Lexer` 现在把扫到的注释区间记下来（行注释 + 块注释），给 LSP 的 hover / 折叠 / 将来的格式化器用。
`TokenDump` 因此多了一段 `== comments (N) ==`，锁进 11 个 lexer 黄金文件。

#### 15.4 锁定标注：`tests/typed/`

新增第 4 个黄金阶段：`tests/typed/X.mrs` → `X.typed`，输出 `TypedDump`：

```
== names ==
  FnDecl         add          [166..169]
== annotations (41) ==
  [  363..  369] Field   ty=fn() -> f64      method area name=[365..369]
  [  363..  371] Call    ty=f64              method area
  [  384..  390] Field   ty=fn() -> f64      virtual Shape@0 name=[386..390]
  [  178..  192] Let     ty=-                local n@slot1 (captured) name=[182..183]
```

`minirust typed <file>` 也走同一个 dump。这一格终于把"标注填得对不对"锁住了 —— 顺带把上一步修的 **`ParenExpr` 标注**也锁进去了（`(add)(3, 4)` 里那个 `Paren ty=fn(i32, i32) -> i32`）。

#### 15.5 明确**不做**的

- **lossless CST**（保留所有 token / 空白 / 红绿树）：那是为了格式化器和增量重解析，代价是前端重写一遍（≈2000 行 + 41 个黄金文件）。我们的文件几十行，**全量重解析就是 0.1ms 级**，收益极小。真要做格式化器可以沿现有 token 流另起一套，不必先动 AST。
- **增量重解析**：同上，等文件大到需要了再说。`Parse(text)` 保持纯函数即可。
- **位置编码**：我们的 offset 就是 .NET string 的 `char` 下标 = **UTF-16 code unit**，正好是 LSP 的默认 `positionEncoding`，不用换算；`SourceFile.Position()` 给 1-based 行列，转 LSP 的 0-based 一行代码搞定。

---

## 16. 给解释器补的三样前置（v0.13）

解释器要开帧、建闭包环境、分派内建方法，这三样信息以前 sema 没给。现在都补上了。

#### 16.1 `SlotCount`：帧多大

`FnSymbol.SlotCount` / `MethodSymbol.SlotCount` —— 这个函数体一共用了多少槽位（收尾时由 `TypeChecker` 写回）。
解释器 `Invoke` 时直接 `new Value[slotCount]`，不用自己去扫 AST 收集 `ResolvedLocal`。

> 注意：**闭包的形参/局部用的是它所在函数的槽位空间**（编号从那个空间继续排），所以体内闭包也会把所在函数的 `SlotCount` 撑大。

#### 16.2 每个闭包的捕获表 + 帧大小

`Annotation.Captures`（只对 `ClosureExpr` 有）= 这个闭包捕获了外层哪些局部变量；
`Annotation.FrameSize` = 调用它时要开的帧大小（= 所在函数的 `SlotCount`）。

**传递捕获**：内层闭包抓了外层函数的变量时，夹在中间的闭包也要列上 —— 因为槽位是共用的，内层要拿到的那个 Cell 必须一层层传下来。

```rust
fn nested() -> i32 {              // x=slot0, outer=1, inner=2 → SlotCount=3
    let x = 1
    let outer = fn() -> i32 {       // captures=[x@0] frame=3
        let inner = fn() -> i32 {   // captures=[x@0] frame=3
            return x
        }
        return inner()
    }
    return outer()
}
```

实现：`_closureCaptures` 是按闭包层级堆的 `List<HashSet<LocalSymbol>>`；`LookupLocal` 发现变量来自更外层的闭包作用域时，**跨过的每一层**都记进去。`FrameSize` 等所在函数体检查完才补（那时才知道槽位总数）。

> 解释器也可以偷懒：建闭包时把当前帧的 `Cell?[]` 整个拷一份（只有被捕获的槽才有 cell，数组很短），这样不用看捕获表也天然支持传递捕获。捕获表留给 LSP 和将来优化用。

#### 16.3 `MethodSymbol.IsBuiltin`

以前解释器只能靠"`ImplFn == null` 且 `!HasDefaultBody`"去**猜**哪个是内建 `show/len` —— 因为内建方法被解析成了 trait 声明的那个 `MethodSymbol`，和"trait 里的默认实现"长得一样。现在 `Prelude` 注册时直接置 `IsBuiltin = true`：

| 情形 | `ImplFn` | `HasDefaultBody` | `IsBuiltin` | 解释器怎么做 |
|---|---|---|---|---|
| impl 写了实现 | 有 | false | false | 跑 `ImplFn.Body` |
| trait 默认实现 | 无 | **true** | false | 跑 `Trait.Ast.Items[name].DefaultBody` |
| 内建 show / len | 无 | false | **true** | 按接收者的值种类分派 |

#### 16.4 黄金文件里怎么看

`tests/sema` 的 Functions 行多了 `slots=N`（impl 方法也标了），Traits 里内建方法标 `{内建}`；
`tests/typed` 的闭包节点多了 `captures=[...] frame=N`，内建方法标 `(builtin)`：

```
[  200..  246] Closure   ty=fn(i32) -> i32   captures=[n@1] frame=5
[  405..  411] Field     ty=fn() -> string   method show (builtin) name=[407..411]
[  440..  547] Closure   ty=fn() -> i32      captures=[x@0] frame=3   ← 中间那层也记上了
```
