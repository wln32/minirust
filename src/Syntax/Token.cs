using MiniRust.Diagnostics;

namespace MiniRust.Syntax;

/// <summary>一个 token。IsInjected 标记由自动分号插入产生的虚拟 ';'。</summary>
public sealed record Token(TokenKind Kind, string Text, SourceSpan Span, bool IsInjected = false)
{
    public bool Is(TokenKind kind) => Kind == kind;

    public string Describe() => Kind switch
    {
        TokenKind.Eof => "文件结尾",
        TokenKind.Semi when IsInjected => "换行（自动插入的分号）",
        TokenKind.Ident => $"标识符 '{Text}'",
        TokenKind.IntLit => $"整数 '{Text}'",
        TokenKind.FloatLit => $"浮点数 '{Text}'",
        TokenKind.StringLit => $"字符串 {Text}",
        _ => $"'{Text}'",
    };
}
