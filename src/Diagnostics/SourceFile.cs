namespace MiniRust.Diagnostics;

/// <summary>源文件文本 + 行索引，用于把偏移换算成行列并取出整行文本。</summary>
public sealed class SourceFile
{
    private readonly int[] _lineStarts;

    public string Path { get; }
    public string Text { get; }

    public SourceFile(string path, string text)
    {
        Path = path;
        Text = text;
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') starts.Add(i + 1);
        _lineStarts = [.. starts];
    }

    public int LineCount => _lineStarts.Length;

    /// <summary>1-based 行号与列号。</summary>
    public (int Line, int Col) Position(int offset)
    {
        offset = Math.Clamp(offset, 0, Text.Length);
        int lo = 0, hi = _lineStarts.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (_lineStarts[mid] <= offset) lo = mid; else hi = mid - 1;
        }
        return (lo + 1, offset - _lineStarts[lo] + 1);
    }

    /// <summary>1-based 行号所在的整行文本（不含换行符）。</summary>
    public string LineText(int line)
    {
        if (line < 1 || line > _lineStarts.Length) return "";
        var s = _lineStarts[line - 1];
        var e = line < _lineStarts.Length ? _lineStarts[line] : Text.Length;
        return Text[s..e].TrimEnd('\n', '\r');
    }
}
