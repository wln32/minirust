namespace MiniRust.Diagnostics;

public enum Severity { Error, Warning }

/// <summary>一条诊断信息。Code 形如 E0100 / W0001，便于在文档与测试里引用。</summary>
public sealed record Diagnostic(string Code, Severity Severity, string Message, SourceSpan Span, string? Hint = null);
