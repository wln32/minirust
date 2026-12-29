using System.Text;

namespace MiniRust.Diagnostics;

/// <summary>收集诊断信息，并渲染成 编译器风格 的文本（带源码行与 ^ 箭头）。</summary>
public sealed class DiagnosticBag
{
    private readonly List<Diagnostic> _items = [];

    public IReadOnlyList<Diagnostic> Items => _items;
    public int ErrorCount { get; private set; }
    public int WarningCount { get; private set; }
    public bool HasErrors => ErrorCount > 0;

    public void Error(string code, string message, SourceSpan span, string? hint = null)
    {
        ErrorCount++;
        _items.Add(new Diagnostic(code, Severity.Error, message, span, hint));
    }

    public void Warning(string code, string message, SourceSpan span, string? hint = null)
    {
        WarningCount++;
        _items.Add(new Diagnostic(code, Severity.Warning, message, span, hint));
    }

    public string Render(SourceFile file)
    {
        var sb = new StringBuilder();
        foreach (var d in _items.OrderBy(x => x.Span.Start).ThenBy(x => x.Code))
        {
            var (line, col) = file.Position(d.Span.Start);
            var lineText = file.LineText(line);
            var level = d.Severity == Severity.Error ? "error" : "warning";
            sb.AppendLine($"{file.Path}:{line}:{col}: {level} {d.Code}: {d.Message}");
            sb.AppendLine($"    {lineText}");
            var caretCol = Math.Clamp(col - 1, 0, lineText.Length);
            var caretLen = Math.Max(1, Math.Min(d.Span.Length, lineText.Length - caretCol));
            sb.AppendLine("    " + new string(' ', caretCol) + "^" + new string('~', caretLen - 1));
            if (d.Hint is not null) sb.AppendLine($"    提示: {d.Hint}");
        }
        return sb.ToString();
    }
}
