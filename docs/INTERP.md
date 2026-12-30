# MiniRust 解释器设计（M4）

> 实现指南，配套：`docs/DESIGN.md`（语言设计）· `docs/SEMA.md`（语义 Pass 0-4）· `docs/TYPECHECK.md`（Pass 3 规则）。
> 状态：**设计已定，代码未写**。运行时语义（D12 / D13 / D14）按 **Rust 的语义**定（见 §11）。

---

## 1. 输入 / 输出

```csharp
int Run(Program program, Annotations annotations, SemaTables tables)
```

三样输入**已经备齐**（Pass 0-4 的产出）：

| 输入 | 装什么 | 解释器怎么用 |
|---|---|---|
| `Program` | 不可变的 AST（名字 span 齐全） | 遍历的对象 |
| `Annotations` | 节点 → `Ty` / `Resolved`；闭包还有 `Captures` + `FrameSize` | **只按 Resolved 走，不做任何推导** |
| `SemaTables` | 符号、`MethodsByType`、`SlotCount`、`CapturedLocals` | 开帧、查方法、虚调用 |

所以解释器基本是"照着标注执行"，不需要重新做名字解析或类型推导。

---

## 2. 值模型

```csharp
abstract record Value;

// 数值：带上是哪个类型 —— show / as / 溢出检查 / 比较都靠它
sealed record VInt(long V, Ty T);      // u8(0..255) / i32 / i64 共用
sealed record VF64(double V);
sealed record VBool(bool V);
sealed record VString(byte[] Utf8);    // 见 §11.4：规范存储是 UTF-8 字节

sealed class  VStruct { StructSymbol Sym; Value[] Fields; }    // 引用语义 → 赋值就是别名
sealed class  VArray  { Ty ElemType; Value[] Items; }          // 值语义 → 转移时 Clone
sealed record VSlice(VArray Backing, int Start, int Length);   // 视图，写进去改 Backing
sealed record VDyn(Value Instance, TraitSymbol Trait);         // dyn 装箱 = 外面套一层

abstract record VCallable;
sealed record VFn(FnSymbol Fn) : VCallable;
sealed record VClosure(ClosureExpr Node, Cell?[] Cells, int FrameSize) : VCallable;

sealed class Cell { public Value? Value; }   // 被闭包捕获的槽：箱化后共享
```

**数值为什么带 `Ty`**：`show()` 要格式化、`as` 要截断、溢出要按目标类型判、`==` 要选对分支。静态 `Ty` 在标注里也有，但**让它跟着值走**就不用在每个运算点回查节点。

**字符串为什么存 UTF-8 字节**：D2 已定 `s[i]` 取的是 **UTF-8 第 i 个字节**、`len()` 是**字节数**、切片端点必须在**字符边界**上（§11.4）。用 `byte[]` 当规范存储，`show` / `print` 时再解码成文本。

---

## 3. 帧与槽位

```csharp
sealed class Frame
{
    FnSymbol? Fn;  MethodSymbol? Method;   // 正在执行谁（报错用）
    Value?[] Slots;                        // 按 LocalSymbol.Slot 下标
    Cell?[]  Cells;                        // 同一个下标：非 null 说明该槽被捕获，值在 Cell 里
    Value?   Self;                         // 方法的接收者（它同时也在 0 号槽）
}
```

- **槽位直接从标注取**：`ResolvedLocal(local)` 里就有 `local.Slot`
- **读/写槽的统一规则**：`Cells[i] is { } c ? c.Value : Slots[i]`（写同理）
- **哪些槽要箱化**：`local.Captured == true` 的（`CapturedLocals` 只是汇总，判据就在 `LocalSymbol` 上）
- 帧大小 = `FnSymbol.SlotCount` / `MethodSymbol.SlotCount`

---

## 4. 统一的调用执行器（方法 = 首参 self 的函数）

```text
Value? Invoke(target, Value? self, IReadOnlyList<Value> args)
  1. 新帧：Slots = new Value?[slotCount]，Cells 同理
  2. 方法：0 号槽 = self（若该槽被捕获则先包成 Cell）
  3. 逐参绑定：形参槽 ← CopyIfValueType(实参)（数组按值语义拷贝）
  4. body 来源三选一：
       普通函数            → fn.Ast.Body
       impl 方法           → m.ImplFn.Body
       trait 默认实现      → m.Trait.Ast.Items[m.Name].DefaultBody
  5. try { ExecuteBlock(body) }
     catch (ReturnSignal r) { return r.Value; }      // 没有 return → 返回 null（"无返回值"）
```

---

## 5. 控制流：用异常做信号

```csharp
sealed class ReturnSignal(Value? value) : Exception;
sealed class BreakSignal(string? label) : Exception;
sealed class ContinueSignal(string? label) : Exception;
```

```csharp
// for 的骨架（注意 continue 要先跑 post 再进下一轮，见 §6）
while (CondHolds())            // cond 省略 → true
{
    try { ExecuteStmt(body); }
    catch (BreakSignal b)    when (b.Label is null || b.Label == myLabel) { break; }        // break：不跑 post
    catch (ContinueSignal c) when (c.Label is null || c.Label == myLabel) { /* 落到下面的 Post */ }
    ExecutePost();             // 正常结束和 continue 都走这里
}
```

`when` 过滤让 `break outer` 自然穿过内层循环（不匹配就继续抛）。异常做控制流在性能上不划算，但树遍历解释器 + 几十行的程序可以忽略；备选是每条语句返回 `Flow` 枚举手工传播（代码更啰嗦）。

---

## 6. 语句

| 语句 | 怎么做 |
|---|---|
| `BlockStmt` | 顺序执行（帧是平的，槽号全局唯一，不用开作用域） |
| `LetStmt` | 求值 Init → 按 `ResolvedLocal` 写槽（被捕获就先建 Cell） |
| `ExprStmt` | 求值（赋值会自己写回） |
| `IfStmt` | 条件必是 `VBool`（sema 已保证） |
| `ForStmt` | Init → 循环 { 判 cond（省略=true）→ Body → **Post** }；外面套 §5 的 try/catch。**`continue` 也会跑到 Post**（和正常跑完 body 一样），`break` 不跑 Post；`continue outer` 由 outer 那层消费 → 跑的是 **outer 的 Post** |
| `LabeledStmt` | 把 label 传给下面的 for / block |
| `ReturnStmt` | `throw ReturnSignal(Eval(Value))`（无值 → null） |
| `BreakStmt` / `ContinueStmt` | `throw Break/ContinueSignal(label)` |
| `EmptyStmt` | 什么都不做 |

---

## 7. 表达式求值（`Value? Eval(Expr)`，null = 无返回值）

| 节点 | 怎么做 |
|---|---|
| 字面量 | `IntLitExpr` → `VInt(lit.Value, TyOf(node))`（**用 TyOf，不是默认 i32**：`'a'` 在 u8 上下文里 Ty 就是 u8）；浮点 / 字符串 / bool 类似 |
| `IdentExpr` | `ResolvedLocal` → 读槽；`ResolvedFunction` → `VFn` |
| `SelfExpr` | `Frame.Self` |
| `ParenExpr` | `Eval(Inner)` |
| `UnaryExpr` | `!` → 取反；`-` → 按目标类型算（溢出见 §11.1） |
| `BinaryExpr` | 两侧求值 → 按 Op 分派；`+` 遇 VString 是拼接；`==` 对 VString 比内容、其他比值 |
| `AssignExpr` | 见 §8 |
| `CallExpr` | 见 §9 |
| `FieldExpr` | `ResolvedField(f)` → `((VStruct)recv).Fields[f.Index]` |
| `IndexExpr` | 见 §11.3 |
| `SliceExpr` | 数组/切片 → `VSlice`；string → 取字节子串 → `VString`（端点要字符边界，§11.4） |
| `StructLitExpr` | 分配 `VStruct`，**按 `StructSymbol.Fields` 的顺序**填（字面量里的顺序可能不同） |
| `ArrayLitExpr` / `ArrayRepeatExpr` | 建 `VArray`；`[v; N]` 填 N 份 |
| `ClosureExpr` | 见 §10 |
| `CastExpr` | 数值互转（规则见 §11.2）；`dyn → struct` 向下转型：查运行时类型，不对就 panic |
| `IsExpr` | 运行时类型比较 → `VBool` |
| `ErrorExpr` | 编译期已报错，跑到这里说明检查有 bug → 内部错误 |

---

## 8. 赋值与值语义拷贝

**赋值三步走**（`AssignExpr(Target, Op, Value)`，⚠️ 它自己没有标注，目标类型读 `TyOf(Target)`）：

1. **求"地址"**：按 Target 的三种形态各走一路（下表）
2. **求右值**：`Eval(Value)`
3. **写回**：`Op == Assign` 就写；复合赋值则"读旧值 → 套对应基础运算 → 写回"

**求值顺序（左到右，Java / Rust 一致）**：先 `receiver` → 再 `index__@` → 最后右值。
所以 `a[i()] = f()` 里 `i()` 先跑、`f()` 后跑；**下标表达式只求值一次**（别在写回时再求一遍）。

| Target | 怎么定位 | 写回 | 注意 |
|---|---|---|---|
| `IdentExpr` | `ResolvedLocal` 给槽号 `local.Slot` | 写槽；`local.Captured` 的槽写进它的 `Cell` | 被闭包捕获的变量必须连 Cell 一起改，否则闭包看不到 |
| `FieldExpr` | 先 `Eval(Receiver)` 得 `VStruct`，`ResolvedField` 给字段下标 | `Fields[idx] = v`（按字段类型做值语义拷贝） | 接收者是个引用，改字段就是改原对象（struct 引用语义） |
| `IndexExpr` | `Eval(Receiver)` + `Eval(Index)` | `VArray` → `Items[i]`；`VSlice` → `Backing.Items[Start + i]` | 越界 panic（写也要查，§11.3）；切片写回**底层数组**；`string` 不会出现（sema 已挡 E0306） |

**复合赋值 `a op= b`**：`Op` 映射成基础运算 token（`PlusEq → Plus` …），然后
`新值 = Binary(基础运算, 读旧值, 右值)` —— **溢出检查 / `+` 拼字符串 / `<<` 右操作数任意整数** 全都复用你那套二元运算，不要另写一份。
结果按 `TyOf(Target)` 归一化后写回。

**值语义拷贝**：写回前对右值做一次 `CopyIfValueType(值, TyOf(Target))` —— 数组赋值要复制（数组是值语义），struct / string / 切片 / 闭包不动。

**`AssignExpr` 没有值**：`Eval` 返回 null；它只出现在语句位置和 for 的 post 位置。

**数组的值语义**只在四个"转移点"生效：

```csharp
Value CopyIfValueType(Value v, Ty t)
    => t is TyArray a ? new VArray(a.Element, v.Items.Select(x => CopyIfValueType(x, a.Element)).ToArray())
                      : v;   // VStruct / VString / VSlice / VCallable 一律不动（引用语义）
```

调用点：`let` 初始化、赋值右侧、实参绑定、return 值（+ struct 字段初始化、数组元素初始化）。

---

## 9. 调用分发（看 `Annotations.ResolvedOf(call)`）

| 解析结果 | 怎么做 |
|---|---|
| `ResolvedFunction(f)` | `Invoke(f.Fn, self: null, args)` |
| `ResolvedLocal(l)` | 间接：读槽得到 `VCallable` → `Invoke` |
| `ResolvedBuiltin(id)` | print / println / panic（§10） |
| `ResolvedMethod(m)` | 接收者 = 求值 `((FieldExpr)Unparen(callee)).Receiver` → `Invoke(m.Method, self: 接收者, args)` |
| `ResolvedVirtualCall(trait, slot)` | 见下 |
| `ResolvedIndirect` | 求值 callee → 必须是 `VCallable` → `Invoke` |

**⚠️ 接收者不在 `Args` 里** —— 它在 `CallExpr.Callee` 的 `FieldExpr.Receiver` 里。方法分支要自己去求一次并当 `self` 传。

**虚调用不需要另建虚表**：

```text
接收者 = VDyn(instance, trait)
运行时类型 = ((VStruct)instance).Sym
槽位名    = trait.Methods[slot].Name
实现      = tables.MethodsByType[new TyStruct(运行时类型)][槽位名]     ← 已含 impl 写的 + trait 默认实现
```

基础类型的 `impl X for i32` 也在这张表里（键是 `Ty` 不是符号）。

---

## 10. 内建与闭包

**内建函数**：`print` / `println`（写 stdout）/ `panic(msg)`（抛 `MinirustPanic`）。

> ⚠️ **`print` / `println` 的参数可以是任意类型**（sema 只查个数、不查类型，见 `docs/SEMA.md` 的 prelude 段）。
> 运行期怎么把它变文本（建议，和 `show()` 保持一致）：
>   · 基础类型 / `string` → 内建 `Show` 的格式（整数原样、`f64` 整数部分不带 `.0`、`bool` 打 `true`/`false`、`string` 原样）
>   · `struct` / `dyn` → 有 `impl Show` 就用它；**没有就用一个默认 dump**（例如 `Point { x: 1, y: 2 }`）—— 因为 sema 已经放行了，运行期不能崩
>   · 数组 / 切片 → 元素逐个格式化（`[1, 2, 3]`）
>   · 闭包 / 函数值 → 打个占位（`<fn>`）
>   · `println` 在末尾补 `\n`；两者都**没有返回值**（所以仍不能用在值位置 → E0310）

**内建方法**：靠 `MethodSymbol.IsBuiltin` 显式判别（不再靠"ImplFn 为空且没有默认实现"去猜）：

```text
IsBuiltin == true
  trait 名 == "Show" → 按 VInt / VF64 / VBool / VString 格式化
  trait 名 == "Len"  → VString.Utf8.Length / VArray.Items.Length / VSlice.Length
```

**闭包**（`ClosureExpr` 的标注里有 `Captures` + `FrameSize`）：

```text
VClosure(node, cells: Cell?[FrameSize], frameSize)
  外层网格里已被捕获的槽 → Cells 已经是 Cell 对象（引用共享，不是拷贝值）
  建闭包时：把当前帧的 Cells 拷一份（短数组），并保证 Captures 里的每个槽都已在 Cells 上
  调用时：新 frame 的 Slots = new Value?[FrameSize]，Cells = 闭包带的那份
          → 闭包体读写外层变量走 Cells，读写自己的局部走 Slots
```

> 因为槽位是共用的（闭包的形参/局部排在所在函数的槽位空间里），
> **闭包帧 = 所在函数的槽位总数**，不需要另外映射。
> 传递捕获（内层闭包抓外层函数的变量）已由 sema 的 `Captures` 保证 —— 中间那层闭包也列上了。

---

## 11. 运行时语义细则（D12 / D13 / D14 —— **按 Rust 语义**）

### 11.1 整数溢出（D12）：**溢出即 panic**（等价 Rust debug）

Rust 的 `overflow-checks` 在 debug 默认开、release 默认关；解释器只有一种模式，取 **debug 语义**。

| 运算 | 行为 |
|---|---|
| `+ - *` 结果超出类型范围（u8 0..255 / i32 / i64） | **panic** `attempt to add/subtract/multiply with overflow` |
| 一元 `-`（`-i32::MIN`） | **panic** `attempt to negate with overflow` |
| `/` 除 0 | **panic** `attempt to divide by zero` |
| `/` `MIN / -1` | **panic** `attempt to divide with overflow` |
| `%` 除 0 | **panic** `attempt to calculate the remainder with a divisor of zero` |
| `%` `MIN % -1` | **panic** `attempt to calculate the remainder with overflow` |
| `<<` / `>>` 移位量 ≥ 位宽 | **panic** `attempt to shift left/right with overflow` |
| `f64` 运算 | 不做检查（IEEE 754：Inf / NaN 照常） |

> 溢出检查在**运行时按值的类型**做（`VInt.V + VInt.V` 算完再比范围）—— 编译期只查字面量（E0303 已有）。

### 11.2 `as` 转换：**不 panic**（按 Rust）

| 转换 | 行为 |
|---|---|
| 整数 → 整数 | 截断 / 符号扩展（等价 Rust `as`：取低 N 位） |
| 整数 → f64 | 精确或就近（IEEE） |
| f64 → 整数 | **饱和**（Rust 1.45 起：`1e30 as i32 == i32::MAX`），`NaN → 0` |
| `dyn Trait → struct` | **panic**（运行时检查；sema 已静态要求该 struct 实现了该 trait，这里只查"实际装的是不是它"） |

> 注意 `as` 和算术溢出是**两套规则**：`as` 截断不报错，算术溢出 panic。这也和 Rust 一致。

### 11.3 下标 / 切片：越界即 panic（D13）

| 场景 | 行为 |
|---|---|
| `a[i]` 读 | 越界（含 i < 0）→ **panic** `index out of bounds: the len is N but the index is i` |
| `a[i] = v` 写 | 同上 |
| 切片的 `a[start..end]` | `start > end` 或 `end > len` → **panic** `slice index starts at X but ends at Y` / `range end index Y out of range for slice of length N` |
| 切片省略端 | 缺省 start=0、end=len |
| 负下标 | 我们只定义非负索引 → 越界 panic（i32 可能为负，运行时按有符号比较） |

### 11.4 string 的字节语义（D2 的运行时含义）

- 规范存储 `byte[] Utf8`；`s[i]` → `VInt(Utf8[i], u8)`；`len()` → 字节数
- `s[a..b]` → 取字节子串 → `VString`
- **端点必须落在 UTF-8 字符边界上**，否则 **panic** `byte index X is not a char boundary`（Rust 行为；也是实现上必须 —— 半个字符没法表示成字符串）
- `string` 不可变：sema 已禁止 `s[i] = x`（E0306），运行时不会有写入

### 11.5 panic 输出格式与退出码（D14）

**stdout**：程序 `print` / `println` 原样输出（`println` 补 `\n`）。

**stderr**：panic 时按 Rust 的形状打：

```text
thread 'main' panicked at file.mrs:12:14:
下标越界：the len is 3 but the index is 5
note: 设 MINIRUST_BACKTRACE=1 可打印调用栈（可选实现）
```

- 消息体可以是中文（和编译器诊断风格一致）；**外壳格式照 Rust**
- 位置 = 出问题那个节点的 `Span`（用现有的 `SourceFile.Position` 转行列）

**退出码**：

| 情况 | 退出码 |
|---|---|
| 正常跑完 | **0** |
| 编译期有诊断（词法/语法/语义） | **1**（Rust: rustc 也是 1） |
| 运行时 panic | **101**（Rust 的 panic 退出码） |
| 用法错误 / 找不到文件 | 2（现有约定） |

---

## 12. `run` 命令（✅ 已落地）

```text
minirust run <file.mrs>
   词法 → 语法 → 语义（Pass 0-4）
   有错 → 打诊断、退出码 1，不跑
   入口校验（只在 run 这里做，lexer/parser/sema/check 都不要求 main）：
       没有 fn main()            → "error: ... 里没有入口函数 fn main()"，退出码 1
       main 带形参               → "error: 入口 main 不能有参数（现在有 N 个）"，退出码 1
       main 有返回类型           → "error: 入口 main 不能有返回类型（本语言没有 unit 类型…）"，退出码 1
   → new Interpreter(tables, annotations, program, file, main, Console.Out, Console.Error).RunMain()
```

**解释器本体留给使用者实现**：`src/interp/Interpreter.cs` 是骨架（构造函数收好 6 样输入 + `RunMain()` 抛 `NotImplementedException`）。
约定写在那个文件的注释里：进到这里时语义已全通过（`Resolved` / `Ty` 一定有值，不用再校验）、
程序输出写 `Stdout`、运行时错写 `Stderr`、`RunMain` 返回进程退出码（0 / 101）。

---

## 13. 黄金测试：`tests/run/`（第 5 个阶段，✅ 已接好）

`tests/run/X.mrs → X.run`，沿用现有 `GoldenTests` 的格式（`GoldenTests` 里的 `run` 阶段已写好；目录不存在时自动跳过）：

```text
== stdout ==
50
== stderr ==
(none)
== diagnostics ==
(none)
```

- panic 用例：`stderr` 段就是 §11.5 那条消息（退出码不进黄金文件，或者也放进去？建议放：`== exit: 101 ==`）
- 语料计划：算术与溢出 panic、控制流 / 循环 / label、struct 引用语义、数组值语义、切片视图、string 字节索引与非边界切片 panic、trait 虚调用、闭包捕获（含传递捕获）、递归、print/show 格式化、除零 panic、越界 panic、`panic()` 内建

---

## 14. 文件划分与工作量

| 文件 | 估算 | 内容 |
|---|---|---|
| `src/Interp/Value.cs` | ~220 | 值模型 + `Cell` + `Frame` + 拷贝助手 |
| `src/Interp/Runtime.cs` | ~250 | `Invoke`、内建、虚调用查表、panic、槽位/cell 读写 |
| `src/Interp/Interpreter.cs` | ~700 | `ExecuteStmt` / `Eval` |
| `Program.cs` | +35 | `run` 命令 |
| `GoldenTests.cs` | +40 | 第 5 阶段 `run`（含 exit 段） |

**分阶段**：

| 阶段 | 工作量 | 跑通什么 |
|---|---|---|
| 1 | ~450 行 | 值模型 + 帧 + 语句/表达式 + 调用 + print → `01_hello` / `02_basics` |
| 2 | ~300 行 | struct / 数组 / 切片 / string → `05_arrays` |
| 3 | ~250 行 | trait 分发 + dyn 虚调用 + 默认实现 + 内建 show/len → `03_structs` |
| 4 | ~200 行 | 闭包 + 捕获 cell → `04_control` |
| 5 | ~150 行 | panic（§11 全部细则）+ `tests/run/` → 5 个正向样例全部真跑 |

**不做**（M4 范围外）：GC（吃 .NET 的）、调试器、JIT、优化。
