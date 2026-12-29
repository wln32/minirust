# 黄金文件差分测试

每个 `.mrs` 都是"源码"，与它同名的黄金文件是"必须逐字节一致的期望输出"。
改实现之后跑 `minirust test`，**任何一处输出变化都会立即失败并打印第一处差异**。

```
tests/lexer/X.mrs   ->  X.token   词法：token 流
tests/parser/X.mrs  ->  X.ast     语法：AST 缩进树（含错误恢复后的形状）
tests/sema/X.mrs    ->  X.sema    语义 Pass 0：四张符号表 + 诊断
```

golden 文件的内容 = 该阶段的输出 + `== diagnostics ==` 段（无诊断时写 `(none)`），
所以**报错信息、行号列号、caret、提示**都被锁进黄金文件里。

诊断里的文件名用 basename（与目录位置无关），所以整个 `tests/` 可以随便挪。

## 用法

```powershell
minirust test            # 逐个比对
minirust test --update   # 重新生成所有黄金文件（改完实现、人工确认差异后再提交）
minirust test tests      # 显式指定目录
```

失败时输出：

```
  ✗ 04_precedence.mrs：与 04_precedence.ast 不一致
      第 6 行
        期望:           IntLit 9
        实际:           IntLit 1
```

## 语料清单

### lexer/（10）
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

### parser/（7）
| 文件 | 覆盖 |
|---|---|
| `01_decls.mrs` | fn / struct（`;` 同行 + ASI 换行）/ trait（签名 + 默认实现）/ impl |
| `02_types.mrs` | 全部类型语法：基础类型、struct 名、`[T]`、`[T; N]`、`[[f64; 4]; 3]`、`[[i32]]`、`fn(..) -> ..`、`dyn X` |
| `03_stmts.mrs` | let、if/else if/else、for **三形态**、label、带 label 的 break/continue、嵌套块、`;` 空语句、`return` 无值 |
| `04_precedence.mrs` | 14 级优先级与结合性：`+/*`、`<`、`&&\|\|`、`<<` 与 `+`、位运算三级、一元、`as` 高于 `*`、`is`、赋值右结合 |
| `05_exprs.mrs` | 调用/尾逗号、方法链、下标、**5 种切片写法**、struct 字面量（含空）、数组字面量/尾逗号/重复、嵌套重复、闭包（有/无返回类型）、`as`/`is`、`self`、括号+字段、链式字段 |
| `06_struct_lit_in_condition.mrs` | 条件位置里 struct 字面量必须加括号（解析成功路径） |
| `07_errors.mrs` | 4 类语法错误 + 恢复后 AST：ASI 陷阱、`for` 缺 cond、`a[1..=]`、`a[]` |

### sema/（10）—— Pass 0 + 1 + 2，主要测报错是否准确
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
