namespace MiniRust.Diagnostics;

/// <summary>源文件中的一段区间 [Start, End)，单位是字符偏移。</summary>
public readonly record struct SourceSpan(int Start, int End)
{
    public int Length => End - Start;
    public static SourceSpan Merge(SourceSpan a, SourceSpan b) => new(Math.Min(a.Start, b.Start), Math.Max(a.End, b.End));
    public override string ToString() => $"[{Start}..{End})";
}
