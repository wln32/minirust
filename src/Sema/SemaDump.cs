using System.Text;

namespace MiniRust.Sema;

/// <summary>
/// 符号表的文本形式。minirust decls 命令和黄金测试共用同一份格式。
/// 类型一律从**符号**上取（Pass 1 回填的结果），所以 dump 能证明 Pass 1 真的跑了：
/// 没解析成功的地方会显示 <error>。
/// </summary>
public static class SemaDump
{
    public static string Print(SemaTables t)
    {
        var sb = new StringBuilder();

        sb.Append($"Functions ({t.Functions.Count})" + "\n");
        foreach (var f in t.Functions.Values.OrderBy(f => f.Id))
        {
            var ps = f.Params.Select(p => $"{p.Name}: {TyDisplay.Print(p.Type)}");
            var ret = f.ReturnType is null ? "" : $" -> {TyDisplay.Print(f.ReturnType)}";
            sb.Append($"  [{f.Id,2}] fn {f.Name}({string.Join(", ", ps)}){ret}  slots={f.SlotCount}" + "\n");
        }

        sb.Append($"Structs ({t.Structs.Count})" + "\n");
        foreach (var s in t.Structs.Values.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var fields = s.Fields.Select(f => $"#{f.Index} {f.Name}: {TyDisplay.Print(f.Type)}");
            sb.Append($"  struct {s.Name} {{ {string.Join("; ", fields)} }}" + "\n");
        }

        sb.Append($"Traits ({t.Traits.Count})" + "\n");
        foreach (var tr in t.Traits.Values.OrderBy(tr => tr.Name, StringComparer.Ordinal))
        {
            var ms = tr.Methods.Select(Describe);
            sb.Append($"  trait {tr.Name} {{ {string.Join(" | ", ms)} }}" + "\n");
        }

        sb.Append($"Impls ({t.Impls.Count})" + "\n");
        foreach (var im in t.Impls)
        {
            var ms = im.Methods.Select(m => $"{(m.Slot >= 0 ? $"{m.Name}@slot{m.Slot}" : $"{m.Name}@?")} slots={m.SlotCount}");
            sb.Append($"  impl {im.Trait.Name} for {TyDisplay.Print(im.TargetType)} {{ {string.Join(", ", ms)} }}" + "\n");
        }

        sb.Append($"Methods ({t.MethodsByType.Count})" + "\n");
        foreach (var kv in t.MethodsByType.OrderBy(k => TyDisplay.Print(k.Key), StringComparer.Ordinal))
        {
            var entries = kv.Value
                .OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => $"{e.Key}@slot{e.Value.Slot}{(e.Value.ImplFn is null ? " default" : " impl")}");
            sb.Append($"  {TyDisplay.Print(kv.Key)} -> {string.Join(" | ", entries)}" + "\n");
        }

        sb.Append($"Captured ({t.CapturedLocals.Count})" + "\n");
        foreach (var c in t.CapturedLocals)
            sb.Append($"  {c.Owner}: {c.Local.Name}@slot{c.Local.Slot}" + "\n");

        return sb.ToString();
    }

    private static string Describe(MethodSymbol m)
    {
        var ps = new List<string>();
        if (m.HasSelf) ps.Add("self");
        foreach (var p in m.Params) ps.Add($"{p.Name}: {TyDisplay.Print(p.Type)}");
        var ret = m.ReturnType is null ? "" : $" -> {TyDisplay.Print(m.ReturnType)}";
        return $"slot{m.Slot} {m.Name}({string.Join(", ", ps)}){ret}{(m.HasDefaultBody ? " {默认实现}" : "")}{(m.IsBuiltin ? " {内建}" : "")}{(m.HasDefaultBody ? $" slots={m.SlotCount}" : "")}";
    }
}
