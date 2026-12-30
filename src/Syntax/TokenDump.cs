using MiniRust.Diagnostics;
using System.Text;

namespace MiniRust.Syntax;

/// <summary>token 流的文本形式。minirust tokens 命令和黄金测试共用同一份格式。</summary>
public static class TokenDump
{
    public static string Print(IReadOnlyList<Token> tokens, IReadOnlyList<SourceSpan>? comments = null)
    {
        var sb = new StringBuilder();
        foreach (var t in tokens)
        {
            var text = t.IsInjected ? "; ⟨自动分号⟩"
                     : t.Kind == TokenKind.Eof ? "<eof>"
                     : t.Text;
            sb.Append($"{t.Span.Start,5} {t.Kind,-12} {text}\n");
        }

        // 注释不在语法树里，单独列出来（LSP 用；顺带锁进黄金文件）
        if (comments is not null)
        {
            sb.Append($"== comments ({comments.Count}) ==\n");
            foreach (var c in comments)
                sb.Append($"  [{c.Start,5}..{c.End,5}]  {c.Length} 字符\n");
        }

        return sb.ToString();
    }
}
