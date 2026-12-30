using System.Text;
using MiniRust.Diagnostics;
using MiniRust.Interp;
using MiniRust.Sema;
using MiniRust.Syntax;

namespace MiniRust.Testing;

/// <summary>
/// 黄金文件（差分）测试：tests/&lt;stage&gt;/X.mrs 的输出必须与同名黄金文件逐字节一致。
///
///   tests/lexer/X.mrs  →  X.token    词法：token 流
///   tests/parser/X.mrs →  X.ast      语法：AST 缩进树
///   tests/sema/X.mrs   →  X.sema     语义（Pass 0）：四张符号表 + 诊断
///
/// 每个黄金文件 = 该阶段的内容 + "== diagnostics ==" 段（无诊断时写 (none)），
/// 所以报错信息本身也被锁进黄金文件。诊断里的文件名用 basename，与目录无关。
///
/// 用法：
///   minirust test [目录]            逐个比对
///   minirust test [目录] --update   重新生成所有黄金文件（人工确认后提交）
/// </summary>
public static class GoldenTests
{
    private static readonly (string Stage, string Ext, string Desc)[] Stages =
    {
        ("lexer", ".token", "词法 token 流"),
        ("parser", ".ast", "语法 AST"),
        ("sema", ".sema", "语义 Pass 0-4：符号表 + 诊断"),
        ("typed", ".typed", "语义标注：名字 span + 每个节点的 Ty / Resolved"),
        ("run", ".run", "运行：stdout + stderr + 退出码（需要解释器实现）"),
    };

    public static int Run(string? dir, bool update)
    {
        var root = FindTestsDir(dir);
        if (root is null)
        {
            Console.Error.WriteLine("找不到 tests 目录");
            return 2;
        }

        Console.WriteLine($"测试目录: {root}" + (update ? "  [--update：重写黄金文件]" : ""));

        var pass = 0;
        var fail = 0;
        var written = 0;

        foreach (var (stage, ext, desc) in Stages)
        {
            var stageDir = Path.Combine(root, stage);
            if (!Directory.Exists(stageDir))
            {
                Console.WriteLine($"── {stage}/ 不存在，跳过 ──");
                continue;
            }

            var sources = Directory.GetFiles(stageDir, "*.mrs").OrderBy(p => p, StringComparer.Ordinal).ToList();
            Console.WriteLine($"── {stage}（{desc}）：{sources.Count} 个用例 ──");

            foreach (var src in sources)
            {
                var baseName = Path.GetFileNameWithoutExtension(src);
                var goldenPath = Path.Combine(stageDir, baseName + ext);
                var actual = Produce(stage, File.ReadAllText(src), Path.GetFileName(src));

                if (update)
                {
                    File.WriteAllText(goldenPath, actual);   // 一律写 LF
                    written++;
                    Console.WriteLine($"  ↻ {baseName}{ext}");
                    continue;
                }

                if (!File.Exists(goldenPath))
                {
                    Console.WriteLine($"  ✗ {Path.GetFileName(src)}：缺少黄金文件 {baseName}{ext}（用 --update 生成）");
                    fail++;
                    continue;
                }

                // 两侧统一行尾再比：黄金文件被 VS / git 存成 CRLF 时不该误报
                var expected = Normalize(File.ReadAllText(goldenPath));
                actual = Normalize(actual);
                if (expected == actual)
                {
                    pass++;
                    Console.WriteLine($"  ✓ {Path.GetFileName(src)}");
                }
                else
                {
                    fail++;
                    Console.WriteLine($"  ✗ {Path.GetFileName(src)}：与 {baseName}{ext} 不一致");
                    PrintDiff(expected, actual);
                }
            }
        }

        if (update)
        {
            Console.WriteLine($"已写出 {written} 个黄金文件。请人工检查 diff 后再提交。");
            return 0;
        }

        Console.WriteLine($"通过 {pass}，失败 {fail}");
        return fail == 0 ? 0 : 1;
    }

    // 说明：sema 阶段跑的是完整语义 Pass 0-4（SemaPipeline.Run）。
    //       以后加解释器 / 模块系统等阶段时，黄金文件会跟着变，届时 --update 并人工确认。
    // ── 各阶段的输出 ──────────────────────────────────────────────────

    private static string Produce(string stage, string text, string name)
    {
        var diags = new DiagnosticBag();
        var file = new SourceFile(name, text);      // 用 basename，黄金文件与目录无关
        var lexer = new Lexer(text, diags);
        var tokens = lexer.Lex();

        string body;
        switch (stage)
        {
            case "lexer":
                body = TokenDump.Print(tokens, lexer.Comments);
                break;

            case "parser":
            {
                var program = new Parser(tokens, diags).ParseProgram();
                body = AstPrinter.Print(program);
                break;
            }

            case "sema":
            {
                var program = new Parser(tokens, diags).ParseProgram();
                var tables = new SemaTables();
                SemaPipeline.Run(tables, program, diags);      // Pass 0-4
                body = SemaDump.Print(tables);
                break;
            }

            case "typed":   // 语义标注（名字 span + 每个节点的 Ty / Resolved）
            {
                var program = new Parser(tokens, diags).ParseProgram();
                var tables = new SemaTables();
                var annotations = SemaPipeline.Run(tables, program, diags);
                body = TypedDump.Print(program, annotations);
                break;
            }

            default:   // run —— 跑起来，记 stdout / stderr / 退出码
            {
                var program = new Parser(tokens, diags).ParseProgram();
                var tables = new SemaTables();
                var annotations = SemaPipeline.Run(tables, program, diags);

                var outW = new StringWriter();
                var errW = new StringWriter();
                var exit = 1;

                if (!tables.Functions.TryGetValue("main", out var main))
                {
                    errW.WriteLine("error: 没有入口函数 fn main()");
                }
                else
                {
                    try
                    {
                        exit = new Interpreter(tables, annotations, program, file, main, outW, errW).RunMain();
                    }
                    catch (NotImplementedException e)
                    {
                        errW.WriteLine("error: " + e.Message);
                        exit = 2;
                    }
                }

                body = "== stdout ==" + NL + Text(outW)
                     + "== stderr ==" + NL + Text(errW)
                     + "== exit ==" + NL + exit + NL;
                break;
            }
        }

        var sb = new StringBuilder();
        sb.Append(body);
        if (!body.EndsWith('\n')) sb.Append('\n');
        sb.Append("== diagnostics ==\n");
        sb.Append(diags.Items.Count == 0 ? "(none)\n" : diags.Render(file));
        return sb.ToString();
    }

    // ── 失败时打印第一处差异 ──────────────────────────────────────────

    /// <summary>换行。黄金文件一律 LF（见 .gitattributes）。</summary>
    private const string NL = "\n";

    /// <summary>捕获到的流内容；空就写 (none)。</summary>
    private static string Text(StringWriter w)
    {
        var s = w.ToString();
        if (s.Length == 0) return "(none)" + NL;
        return s.EndsWith('\n') ? s : s + NL;
    }

    /// <summary>把 CRLF 折成 LF。只影响行尾，内容仍是逐字符比较。</summary>
    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static void PrintDiff(string expected, string actual)
    {
        var e = expected.Split('\n');
        var a = actual.Split('\n');
        var shown = 0;

        for (var i = 0; i < Math.Max(e.Length, a.Length) && shown < 5; i++)
        {
            var el = i < e.Length ? e[i] : "<无此行>";
            var al = i < a.Length ? a[i] : "<无此行>";
            if (el == al) continue;
            Console.WriteLine($"      第 {i + 1} 行");
            Console.WriteLine($"        期望: {el}");
            Console.WriteLine($"        实际: {al}");
            shown++;
        }

        if (shown == 0) Console.WriteLine("      （内容相同，但结尾换行不同）");
    }

    // ── 找 tests 目录 ─────────────────────────────────────────────────

    private static string? FindTestsDir(string? given)
    {
        if (given is not null) return Directory.Exists(given) ? Path.GetFullPath(given) : null;

        var candidates = new List<string>();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            candidates.Add(Path.Combine(dir.FullName, "tests"));
            dir = dir.Parent;
        }
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "tests"));
        return candidates.FirstOrDefault(Directory.Exists);
    }
}
