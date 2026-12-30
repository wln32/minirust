using MiniRust.Diagnostics;
using MiniRust.Interp;
using MiniRust.Sema;
using MiniRust.Syntax;
using MiniRust.Testing;

namespace MiniRust;

// 类名不叫 Program：AST 根节点叫 MiniRust.Syntax.Program，
// 而语义层在 MiniRust.Sema 里，未限定的 Program 会优先解析到这里的静态类，撞名。
internal static class Cli
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length == 0) { Usage(); return 2; }
        return args[0] switch
        {
            "tokens" => RunTokens(args),
            "ast" => RunAst(args),
            "check" => RunCheck(args),
            "decls" => RunDecls(args),
            "typed" => RunTyped(args),
            "run" => RunProgram(args),
            "test" => RunGoldenTest(args),
            "selftest" => RunSelfTest(args),
            "help" or "-h" or "--help" => Help(),
            _ => Unknown(args[0]),
        };
    }

    private static void Usage()
    {
        Console.Error.WriteLine("用法: minirust <tokens|ast|check|decls|typed|run|test|selftest> <文件.mrs>");
        Console.Error.WriteLine("      minirust help   查看详细说明");
    }

    private static int Help()
    {
        Console.WriteLine("""
            minirust —— MiniRust 编译器前端（词法 + 语法 + 语义 Pass 0-4）

              minirust tokens <file.mrs>   打印 token 流（ASI 产生的虚拟分号标记为 ⟨自动分号⟩）
              minirust ast    <file.mrs>   打印 AST 缩进树（含语法错误恢复后的形状）
              minirust check  <file.mrs>   词法 + 语法 + 语义 全跑，报告诊断
              minirust decls  <file.mrs>   同 check，另外打印符号表（函数/结构体/trait/impl/方法/捕获）
              minirust typed  <file.mrs>   同 check，另外打印语义标注（名字 span + 每个节点的 Ty / Resolved）
              minirust run    <file.mrs>   编译并运行（要求有 fn main()；退出码 0 / 101 panic）
              minirust test   [目录]       黄金文件差分测试（tests/ 下 lexer/parser/sema/typed/run）；--update 重写黄金文件
              minirust selftest [目录]     用 docs/samples 的样例做回归（同样跑完整语义）

            文档：docs/DESIGN.md（语言设计）· docs/SEMA.md（Pass 0-4 实现）· docs/TYPECHECK.md（Pass 3 规则）
                  docs/INTERP.md（解释器设计 + 运行时语义）
            样例：docs/samples/*.mrs        黄金语料：tests/（说明见 tests/README.md）
            """);
        return 0;
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"未知命令: {cmd}");
        Usage();
        return 2;
    }

    // ── tokens ────────────────────────────────────────────────────────
    private static int RunTokens(string[] args)
    {
        if (!TryLoad(args, out var file, out var diags)) return 2;
        var lexer = new Lexer(file!.Text, diags);
        var tokens = lexer.Lex();
        Console.Write(TokenDump.Print(tokens, lexer.Comments));
        return Finish(file, diags);
    }

    // ── ast ───────────────────────────────────────────────────────────
    private static int RunAst(string[] args)
    {
        if (!TryLoad(args, out var file, out var diags)) return 2;
        var tokens = new Lexer(file!.Text, diags).Lex();
        var program = new Parser(tokens, diags).ParseProgram();
        if (diags.HasErrors)
        {
            Console.Error.Write(diags.Render(file));
            Console.Error.WriteLine($"解析失败，共 {diags.ErrorCount} 个错误（AST 仅供参考）");
        }
        Console.Write(AstPrinter.Print(program));
        return diags.HasErrors ? 1 : 0;
    }

    // ── check（词法 + 语法 + 语义 Pass 0-4 全跑）───────────────────────
    private static int RunCheck(string[] args)
    {
        if (!TryLoad(args, out var file, out var diags)) return 2;
        var tokens = new Lexer(file!.Text, diags).Lex();
        var program = new Parser(tokens, diags).ParseProgram();

        var tables = new SemaTables();
        SemaPipeline.Run(tables, program, diags);        // Pass 0-4

        if (diags.HasErrors)
        {
            Console.Error.Write(diags.Render(file));
            Console.Error.WriteLine($"✗ {file.Path}: {diags.ErrorCount} 个错误，{diags.WarningCount} 个警告");
            return 1;
        }

        // 成功时也把 warning 打出来（有警告不代表失败）
        if (diags.WarningCount > 0) Console.Error.Write(diags.Render(file));

        var fns = program.Decls.OfType<FnDecl>().Count();
        Console.WriteLine($"✓ {file.Path}: {tokens.Count} tokens | " +
            $"{fns} fn, {tables.Structs.Count} struct, {tables.Traits.Count} trait（含内建 Show/Len）, {tables.Impls.Count} impl | " +
            $"{diags.WarningCount} 个警告");
        return 0;
    }

    // ── decls（跑完整语义 + 打印符号表）───────────────────────────────
    private static int RunDecls(string[] args)
    {
        if (!TryLoad(args, out var file, out var diags)) return 2;
        var tokens = new Lexer(file!.Text, diags).Lex();
        var program = new Parser(tokens, diags).ParseProgram();

        var tables = new SemaTables();
        SemaPipeline.Run(tables, program, diags);            // Pass 0-4；有语法错也照样跑，尽量多报

        Console.Write(SemaDump.Print(tables));

        if (!diags.HasErrors) return 0;
        Console.Error.Write(diags.Render(file));
        Console.Error.WriteLine($"✗ {diags.ErrorCount} 个错误");
        return 1;
    }

    // ── typed（语义标注 dump）─────────────────────────────────────────
    private static int RunTyped(string[] args)
    {
        if (!TryLoad(args, out var file, out var diags)) return 2;
        var tokens = new Lexer(file!.Text, diags).Lex();
        var program = new Parser(tokens, diags).ParseProgram();
        var tables = new SemaTables();
        var annotations = SemaPipeline.Run(tables, program, diags);   // Pass 0-4
        Console.Write(TypedDump.Print(program, annotations));
        return Finish(file, diags);
    }

    // ── run（编译 + 运行；解释器自己的实现见 src/interp/Interpreter.cs）─────
    private static int RunProgram(string[] args)
    {
        if (!TryLoad(args, out var file, out var diags)) return 2;
        var tokens = new Lexer(file!.Text, diags).Lex();
        var program = new Parser(tokens, diags).ParseProgram();

        var tables = new SemaTables();
        var annotations = SemaPipeline.Run(tables, program, diags);   // Pass 0-4

        if (diags.HasErrors)
        {
            Console.Error.Write(diags.Render(file));
            Console.Error.WriteLine($"✗ {file.Path}: {diags.ErrorCount} 个错误，不运行");
            return 1;
        }
        if (diags.WarningCount > 0) Console.Error.Write(diags.Render(file));

        // 入口校验：只在 run 这里要求 main（lexer/parser/sema/check 都不要求）
        if (!tables.Functions.TryGetValue("main", out var main))
        {
            Console.Error.WriteLine($"error: {file.Path} 里没有入口函数 fn main()");
            return 1;
        }
        if (main.Params.Count != 0)
        {
            Console.Error.WriteLine($"error: 入口 main 不能有参数（现在有 {main.Params.Count} 个）");
            return 1;
        }
        if (main.ReturnType is not null)
        {
            Console.Error.WriteLine("error: 入口 main 不能有返回类型（本语言没有 unit 类型，main 必须是 fn main()）");
            return 1;
        }

        try
        {
            return new Interpreter(tables, annotations, program, file, main, Console.Out, Console.Error)
                .RunMain();
        }
        catch (NotImplementedException e)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 2;
        }
    }

    // ── test（黄金文件差分测试）────────────────────────────────────────
    private static int RunGoldenTest(string[] args)
    {
        var update = args.Any(a => a == "--update");
        var dir = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
        return GoldenTests.Run(dir, update);
    }

    // ── selftest ──────────────────────────────────────────────────────
    /// <summary>
    /// 一条逐条对照的期望：行号 + 诊断码 + 消息里必须出现的片段。
    /// 给了 Exact 就要求**诊断列表和它完全一致**（条数、顺序、行号、码、消息片段）。
    /// </summary>
    private record ExactDiag(int Line, string Code, string MsgPart);

    private record Expectation(string Name, int MinErrors, int MaxErrors, string Note, ExactDiag[]? Exact = null);

    private static readonly Expectation[] Expectations =
    [
        new("01_hello.mrs", 0, 0, "最小程序"),
        new("02_basics.mrs", 0, 0, "基础类型 / let 推断 / 显式转换 / string"),
        new("03_structs.mrs", 0, 0, "struct / trait 默认实现 / dyn / is / as"),
        new("04_control.mrs", 0, 0, "for 三形态 / label / break / continue / 闭包"),
        new("05_arrays.mrs", 0, 0, "数组(值语义) / 切片(视图) / string 切片"),
        new("06_errors.mrs", 8, 8, "语法正确、恰好 8 处类型错误（逐条对照 docs/SEMA.md §11）",
        [
            new(8,  "E0301", "+ 两侧类型必须相同：i64 和 i32"),
            new(9,  "E0301", "类型不匹配：期望 i32，实际 i64"),
            new(10, "E0301", "+ 两侧类型必须相同：i32 和 f64"),
            new(11, "E0303", "字面量 300 超出 u8 的范围（0..255）"),
            new(12, "E0201", "未定义的标识符 'undefined_name'"),
            new(13, "E0301", "类型不匹配：期望 string，实际 i32"),
            new(17, "E0203", "未定义的函数 'foo'"),
            new(19, "E0301", "类型不匹配：期望 i32，实际 string"),
        ]),
        new("07_asi_traps.mrs", 7, 7, "ASI 陷阱（4 条语法错 + 恢复后 AST 上的 3 条连带错）"),
    ];

    private static int RunSelfTest(string[] args)
    {
        var dir = FindSamplesDir(args.Length > 1 ? args[1] : null);
        if (dir is null)
        {
            Console.Error.WriteLine("找不到 docs/samples 目录");
            return 2;
        }

        Console.WriteLine($"样例目录: {dir}");
        var failed = 0;

        foreach (var exp in Expectations)
        {
            var path = Path.Combine(dir, exp.Name);
            if (!File.Exists(path))
            {
                Console.WriteLine($"✗ {exp.Name}: 文件不存在");
                failed++;
                continue;
            }

            var file = new SourceFile(exp.Name, File.ReadAllText(path));
            var diags = new DiagnosticBag();
            var tokens = new Lexer(file.Text, diags).Lex();
            var program = new Parser(tokens, diags).ParseProgram();
            var tables = new SemaTables();
            SemaPipeline.Run(tables, program, diags);        // 词法+语法+语义 Pass 0-3 全跑

            var ok = diags.ErrorCount >= exp.MinErrors && diags.ErrorCount <= exp.MaxErrors;

            // 逐条对照（只对 06 这类"报错内容本身就是规格"的样例）
            if (ok && exp.Exact is not null)
            {
                var actual = diags.Items.Where(d => d.Severity == Severity.Error)
                                        .OrderBy(d => d.Span.Start).ToList();
                for (var i = 0; i < Math.Max(actual.Count, exp.Exact.Length); i++)
                {
                    var want = i < exp.Exact.Length ? exp.Exact[i] : null;
                    var got = i < actual.Count ? actual[i] : null;
                    if (want is null || got is null)
                    {
                        Console.WriteLine($"  ✗ {exp.Name}: 第 {i + 1} 条" + (want is null ? "多出来了" : "缺失"));
                        ok = false;
                        break;
                    }
                    var line = file.Position(got.Span.Start).Line;
                    if (line == want.Line && got.Code == want.Code && got.Message.Contains(want.MsgPart)) continue;
                    Console.WriteLine($"  ✗ {exp.Name}: 第 {i + 1} 条对不上");
                    Console.WriteLine($"      期望: 行 {want.Line} {want.Code} …{want.MsgPart}…");
                    Console.WriteLine($"      实际: 行 {line} {got.Code} {got.Message}");
                    ok = false;
                    break;
                }
            }

            var mark = ok ? "✓" : "✗";
            Console.WriteLine($"{mark} {exp.Name,-18} errors={diags.ErrorCount,-3} {exp.Note}");
            if (!ok)
            {
                failed++;
                Console.Error.Write(diags.Render(file));
            }
            else if (exp.MaxErrors != 0 && diags.ErrorCount > 0)
            {
                // 负向用例：把报错内容打出来，便于人工确认报的是对的东西
                Console.Error.Write(diags.Render(file));
            }
        }

        Console.WriteLine(failed == 0 ? "全部通过" : $"{failed} 个用例失败");
        return failed == 0 ? 0 : 1;
    }

    private static string? FindSamplesDir(string? given)
    {
        if (given is not null) return Directory.Exists(given) ? Path.GetFullPath(given) : null;

        var candidates = new List<string>();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            candidates.Add(Path.Combine(dir.FullName, "docs", "samples"));
            dir = dir.Parent;
        }
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "docs", "samples"));
        return candidates.FirstOrDefault(Directory.Exists);
    }

    // ── 公共 ──────────────────────────────────────────────────────────
    private static bool TryLoad(string[] args, out SourceFile? file, out DiagnosticBag diags)
    {
        file = null;
        diags = new DiagnosticBag();
        if (args.Length < 2)
        {
            Console.Error.WriteLine($"命令 {args[0]} 需要一个文件参数");
            return false;
        }
        var path = args[1];
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"文件不存在: {path}");
            return false;
        }
        file = new SourceFile(path, File.ReadAllText(path));
        return true;
    }

    private static int Finish(SourceFile file, DiagnosticBag diags)
    {
        if (!diags.HasErrors) return 0;
        Console.Error.Write(diags.Render(file));
        return 1;
    }
}
