using System.Text;

namespace MiniRust.Syntax;

/// <summary>token 流的文本形式。minirust tokens 命令和黄金测试共用同一份格式。</summary>
public static class TokenDump
{
    public static string Print(IReadOnlyList<Token> tokens)
    {
        var sb = new StringBuilder();
        foreach (var t in tokens)
        {
            var text = t.IsInjected ? "; ⟨自动分号⟩"
                     : t.Kind == TokenKind.Eof ? "<eof>"
                     : t.Text;
            sb.Append($"{t.Span.Start,5} {t.Kind,-12} {text}\n");
        }
        return sb.ToString();
    }
}
