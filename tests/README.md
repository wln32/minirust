# 黄金文件差分测试

每个 `.mrs` 都是"源码"，与它同名的黄金文件是"必须逐字节一致的期望输出"。
改实现之后跑 `minirust test`，**任何一处输出变化都会立即失败并打印第一处差异**。

```
tests/lexer/X.mrs   ->  X.token   词法：token 流 + 注释区间
tests/parser/X.mrs  ->  X.ast     语法：AST 缩进树（含错误恢复后的形状）
tests/sema/X.mrs    ->  X.sema    语义 Pass 0-4：符号表 / 方法表 / 捕获 + 诊断
tests/typed/X.mrs   ->  X.typed   语义标注：名字 span + 每个节点的 Ty / Resolved
tests/run/X.mrs     ->  X.run     运行：stdout + stderr + 退出码（**解释器实现之后**才能加，现在 tests/run/ 不存在）
```

`.typed` 的 `== names ==` 段覆盖**所有**名字 token 自己的 span：
声明（`FnDecl / StructDecl / TraitDecl / TraitItem / ImplDecl / ImplFn`）、`LetStmt` 的变量名、`break/continue` 的标签、`dyn Trait` 的 trait 名；表达式里的字段名在 `== annotations ==` 段里跟着节点一起印。

golden 文件的内容 = 该阶段的输出 + `== diagnostics ==` 段（无诊断时写 `(none)`），
所以**报错信息、行号列号、caret、提示**都被锁进黄金文件里。

诊断里的文件名用 basename（与目录位置无关），所以整个 `tests/` 可以随便挪。

## 用法

```powershell
minirust test            # 逐个比对
minirust test --update   # 重新生成所有黄金文件（改完实现、人工确认差异后再提交）
minirust test tests      # 显式指定目录
```

另外 `docs/samples/` 那 7 个样例走 `minirust selftest`：01-05 要求 0 错；
`06_errors.mrs` 按 `docs/SEMA.md` §11 的对照表**逐条**断言（行号 + 诊断码 + 消息片段，条数也必须一致）；
`07_asi_traps.mrs` 精确 7 条（4 条语法错 + 恢复后 AST 上的 3 条连带错）。

失败时输出：

```
  ✗ 04_precedence.mrs：与 04_precedence.ast 不一致
      第 6 行
        期望:           IntLit 9
        实际:           IntLit 1
```

## 语料清单

### lexer/（13）
| 文件 | 覆盖 |
|---|---|
| `01_keywords.mrs` | 24 个关键字 + 6 个类型关键字 |
| `02_numbers.mrs` | 十进制/0x/0b/0o/下划线/指数；`1..2`、`1.foo`、`a.1`、`1e` 四处歧义边界 |
| `03_strings.mrs` | 空串、普通串、`\n \t \" \\ \0 \' \xNN`、UTF-8 |
| `04_operators.mrs` | 全部运算符与标点的最长匹配（`<<=`、`>>=`、`..=`、`->`、`=>`、`&&`、`||`） |
| `05_asi_triggers.mrs` | 行尾是**每一个**会触发 ASI 的 token（字面量/标识符/类型关键字/`)``]``}`） |
| `06_asi_no_trigger.mrs` | 行尾是运算符/`,`/`(`/`:`/`[` 时**不**插分号（跨行表达式靠它） |
| `07_asi_explicit_semi.mrs` | 手写 `;` 与 ASI 不重复（`42\n;` 只出一个分号） |
| `08_asi_eof_no_newline.mrs` | 文件末尾**没有**换行时也要补分号（1 字节文件，Go 行为） |
| `09_comments.mrs` | 行注释、块注释、跨行块注释里的换行同样结束一行 |
| `10_lexer_errors.mrs` | 8 类词法错误：非法字符 / 未结束字符串 / 未知转义 / 坏 `\x` / `0x` 缺数字 / `0b2` / `0o9` / 未结束块注释 |
| `11_chars_and_nonascii.mrs` | 字符字面量：`'a'` / `'中'` / `'😀'`（代理对）+ 各种转义（`\n \r \t \\ \' \" \0 \x41 \u{4E2D} \u{1F600}`）；E0008 空 · 多字符 · 没结束；E0006 未知转义；E0005 坏 `\x`；E0009 `\u{}` · 代理项 · `\u{110000}` · 缺右花括号；非 ASCII 标识符 E0001；字符串里的中文与 `\x` 正常 |
| `12_crlf.mrs` | **CRLF 行尾**（`\r` 是空白、`\n` 才是换行）→ ASI 照常触发。此文件在 `.gitattributes` 里标了 `-text`，故意保持 CRLF |
| `13_lexer_edges.mrs` | 大写数字前缀 `0XFF 0B1010 0O17`、下划线标识符 `__ __x a1`、`1abc` 切成 `1`+`abc`、`1_` 尾下划线、**块注释不嵌套**（第一个 `*/` 就结束）、字符串里的 `/*` 不当注释 |

### parser/（8）
| 文件 | 覆盖 |
|---|---|
| `01_decls.mrs` | fn / struct（`;` 同行 + ASI 换行）/ trait（签名 + 默认实现）/ impl |
| `02_types.mrs` | 全部类型语法：基础类型、struct 名、`[T]`、`[T; N]`、`[[f64; 4]; 3]`、`[[i32]]`、`fn(..) -> ..`、`dyn X` |
| `03_stmts.mrs` | let、if/else if/else、for **三形态**、label、带 label 的 break/continue、嵌套块、`;` 空语句、`return` 无值 |
| `04_precedence.mrs` | 14 级优先级与结合性：`+/*`、`<`、`&&\|\|`、`<<` 与 `+`、位运算三级、一元、`as` 高于 `*`、`is`、赋值右结合 |
| `05_exprs.mrs` | 调用/尾逗号、方法链、下标、**5 种切片写法**、struct 字面量（含空）、数组字面量/尾逗号/重复、嵌套重复、闭包（有/无返回类型）、`as`/`is`、`self`、括号+字段、链式字段 |
| `06_struct_lit_in_condition.mrs` | 条件位置里 struct 字面量必须加括号（解析成功路径） |
| `07_errors.mrs` | 4 类语法错误 + 恢复后 AST：ASI 陷阱、`for` 缺 cond、`a[1..=]`、`a[]` |
| `08_parser_edges.mrs` | 空 `struct` / 空 `trait`、一元链 `- - x` / `!!true`、括号链 `((((x))))`、**字面量上的后缀**（`'a'.show()` / `1.show()` / `true.show()` / `[1, 2][0]` / `(1 + 2).show()`） |

### typed/（3）—— 语义标注（sema 的另一半产出）

| 文件 | 覆盖 |
|---|---|
| `01_calls_methods.mrs` | 声明名 span；函数调用 / 间接调用 / `(add)(3,4)` 的 Paren 标注 / 字段 / impl 方法 / dyn 虚调用 `virtual Shape@0` / 内建 `show`·`len`；槽号分配 |
| `02_locals_closures.mrs` | `self` 及其字段、`let` 的 NameSpan、闭包类型 `fn(i32) -> i32`、**捕获标记 `(captured)`**、`for{break}` 的控制流 |
| `03_index_cast_labels.mrs` | 下标（数组 / 切片 / string→u8）、切片（`[i32]` / `string`）、`as` 数值 + `dyn T as P`、`is`、`struct 字面量`、数组上的内建 `len (builtin)`；名字 span：`dyn T` 的 trait 名、`continue outer` / `break outer` 的标签 |

### sema/（26）—— Pass 0 + 1 + 2 + 3 + 4，测报错是否准确
| 文件 | 覆盖 |
|---|---|
| `01_ok.mrs` | 四张表 + 方法表全对：函数 id、字段下标、虚表槽位、默认实现走 trait 侧、内建 trait 已注册 |
| `02_duplicates.mrs` | 重复 fn / 重复字段（下标保持连续）/ 重复 struct / 重复 trait 方法 / 重复 impl 方法 / 重复 impl |
| `03_impl_errors.mrs` | trait 未定义、类型未定义、拿 struct 当 trait、impl 里出现 trait 未声明的方法（`slot = -1` 且不进方法表） |
| `04_namespace.mrs` | `fn Point` 与 `struct Point` 可共存；`trait Dup` 与 `struct Dup` 撞名报错 |
| `05_self_param.mrs` | `self` 不算普通形参；**E0407** 方法必须带 self（trait 侧 + impl 侧各一条）；**E0209** self 出现在自由函数里 |
| `06_builtin_traits.mrs` | D1 = 暂时内建：用户可 `impl Show / Len for P`，零错误，方法表两个条目 |
| `07_param_errors.mrs` | **E0210** 参数名重复（函数 + trait 方法）；参数名不同**不算**签名不匹配 |
| `08_signature_errors.mrs` | **E0405** 返回类型不匹配 + 参数类型不匹配、**E0401** 缺方法、**E0402** 多方法 |
| `09_ambiguity.mrs` | **E0406** 两个 trait 给同一类型提供同名方法 |
| `10_type_errors.mrs` | Pass 1：未定义类型（字段/切片/数组/参数/返回）、trait 当类型用、`dyn` 未知、`dyn` 指向 struct；表里留 `<error>` |
| `11_literals.mrs` | Pass 3 字面量定型全表：u8 255/256、i32 边界、无注解超 i32、整数当 f64（E0302）、浮点用于整数（E0302）、`u8 = -1` |
| `12_operators.mrs` | 运算符全表：i64+i32、bool+bool、string+i32、**数组不可比较**、u8 取负、bool 大小比较、`!` 非 bool、R1 定型（`1 + x` 通过、`y + 1.5` 报 E0302） |
| `13_index_slice.mrs` | `s[i]` → u8、下标非整数 E0305、非引用类型下标/切片 E0304、切片端点检查 |
| `14_methods.mrs` | 方法解析四步：字段优先、impl 方法、默认实现、dyn 虚调用、内建 `show/len`、E0205 无此方法、E0312 方法当值、E0311 参数个数 |
| `15_calls.mrs` | 调用解析：实参随形参定型、E0310 无返回值用在值位置、E0311、E0301 实参类型、间接调用、内建、E0203、局部变量遮蔽函数后 E0304 |
| `16_struct_lit.mrs` | E0314 缺字段、E0204 未知字段、E0315 重复字段、E0202 未知类型、数组长度/元素类型、`[]` 只允许 `[T; 0]` |
| `17_statements.mrs` | D7：E0313 裸表达式、E0306 非 lvalue、E0308 条件非 bool、E0301 赋值不符、复合赋值 |
| `18_is_as.mrs` | 数值互转、显式装箱 `p as dyn Shape`、向下转型、E0301 未实现 trait 的转型、E0309 非引用类型 is |
| `19_closures.mrs` | 闭包类型、闭包赋给 fn 类型、E0301 闭包签名不符、E0310 无返回值闭包、struct 里存闭包再调用；黄金文件里有 `Captured (1)` 段锁住捕获标记 |
| `26_println.mrs` | **`print/println` 接受任意类型**：i32 · f64 · string · bool · struct · 数组 · 切片 · `dyn` · 字面量 `'中'` · `show()` 结果 · `1 + 2` 都过；但仍然是无返回值（值位置 → E0310）、参数个数仍查（0 个 / 2 个 → E0311）、无返回值调用当实参 → E0310 |
| `25_misc_rules.mrs` | trait 默认体里摸 `self.x` → E0205（self 是 dyn，没有字段）；`self = p` → E0306；**无返回值调用当条件** → E0310；**无返回类型的闭包写 `return 1`** → E0307；而 `(p.touch)()` / `(p.v)` / `let g: fn(i32) -> i32 = fn(...)` 合法 |
| `24_scoping.mrs` | **D3 作用域**：嵌套块里 `let x` 遮蔽合法（内层是 string、外层是 i32）、**同块重名** → E0207 ×2、**for-init 里的 `let i` 出了循环就不可见** → E0201 |
| `23_char_literals.mrs` | 字符字面量定型：`'a'` 进 u8 ✓、`'中'` 进 u8 ✗ E0303（报错带码点 20013）、`'中'` 进 i32/i64 ✓、`'\x41'` · `'\u{4E2D}'` · `'😀'` ✓、无注解默认 i32、`'a' + 1` ✓、`let l: f64 = 'a'` ✗ E0302、`-'a'` 进 u8 ✗ E0303 |
| `22_impl_targets.mrs` | impl 目标是完整类型：`i32` / `[i32]` / `[i32; 3]` 都可用并可按接收者类型解析到；`dyn Trait` 与 `fn(..)` 目标报 **E0409**；方法表键是 `[i32]` / `[i32; 3]` / `i32` |
| `21_impl_builtin.mrs` | **给基础类型 impl**：`impl Twice for i32` / `impl Labeled for string` 可用并可调用；方法表按 Ty 作键（`i32 -> ...`）；覆盖内建方法时 **warning E0408**；E0205（i32 没有 len / bool·string 没有 twice） |
| `20_control_flow.mrs` | Pass 4：E0501 缺 return（函数 / impl 方法 / trait 默认实现 / 空函数体 / 死循环保守报错）、E0502 break 在循环外、E0503 continue 在循环外、E0504 标签不是 for、E0208 未知标签、**E0505 不可达语句（warning）** |
