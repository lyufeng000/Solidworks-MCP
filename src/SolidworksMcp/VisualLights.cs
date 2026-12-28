using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record VLight(int? Id = null, string? Name = null, string? Kind = null, string? Color = null,
        double? Intensity = null, double? Specular = null, double? Ambient = null, bool? Enabled = null,
        double[]? PositionMm = null, double[]? TargetMm = null, double[]? Direction = null, double? ConeDeg = null);

    // LightSourcePropertyValues stores two integer bit patterns in a double array.
    // Use numeric indices. Default directional lights may share one internal name.
    static double[] VLightValues(IModelDoc2 doc, int i)
    {
        Need(i >= 0 && i < doc.GetLightSourceCount(), "灯光 id 越界。");
        var props = doc.LightSourcePropertyValues[i] as double[];
        return props is { Length: 19 } ? props : throw new InvalidOperationException("不支持的光源数据。");
    }

    static VLight VLightAt(IModelDoc2 doc, int id)
    {
        double[] p = VLightValues(doc, id);
        int type = (int)BitConverter.DoubleToInt64Bits(p[0]);
        int Byte(int i) => (int)Math.Round(Math.Clamp(p[i], 0, 1)*255);
        return new(id, doc.LightSourceUserName[id],
            type switch { 1 => "ambient", 2 => "spot", 3 => "point", 4 => "directional", _ => "other" },
            VRgb(Byte(2) | Byte(3)<<8 | Byte(4)<<16), p[1], p[16], p[15], BitConverter.DoubleToInt64Bits(p[17]) == 0,
            type is 2 or 3 ? p[5..8].Select(x => x*1000).ToArray() : null,
            type == 2 ? new[] { (p[5]+p[8])*1000, (p[6]+p[9])*1000, (p[7]+p[10])*1000 } : null,
            type == 4 ? p[5..8] : null, type == 2 ? p[11] : null);
    }

    static VLight[] VLights(IModelDoc2 model) =>
        Enumerable.Range(0, model.GetLightSourceCount()).Select(i => VLightAt(model, i)).ToArray();

    static object SetVLight(IModelDoc2 model, VLight spec)
    {
        var old = spec.Id.HasValue ? VLightAt(model, spec.Id.Value) : null;
        var type = spec.Kind ?? old?.Kind;
        var code = type switch { "ambient" => 1, "spot" => 2, "point" => 3, "directional" => 4,
            _ => throw new ArgumentException("kind 支持 directional、point、spot 和已有 ambient。") };
        if (old == null)
        {
            Need(code != 1 && spec.Name is {Length: > 0 and <= 60} && !string.IsNullOrWhiteSpace(spec.Name) &&
                !spec.Name.Any(char.IsControl) && model.GetLightSourceIdFromName(spec.Name) == -1 &&
                !VLights(model).Any(x => string.Equals(x.Name, spec.Name, StringComparison.OrdinalIgnoreCase)),
                "新光源需要唯一名称 name，环境光只能编辑。");
        }
        else Need(spec.Name == null && old.Kind == type && spec with { Id = null, Kind = null } != new VLight(),
            "按 id 编辑时保留原来的名称和类型。请提供要更改的属性。");
        Need((code == 4 || spec.Direction == null) && (code is 2 or 3 || spec.PositionMm == null)
            && (code == 2 || spec.TargetMm == null && spec.ConeDeg == null), "光源位置、方向或锥角与类型不匹配。");
        var position = spec.PositionMm ?? old?.PositionMm;
        var target = spec.TargetMm ?? old?.TargetMm;
        var direction = spec.Direction ?? old?.Direction;
        if (code == 4)
        {
            var dirVec = VVector(direction);
            double lenSq = dirVec.Sum(x => x * x);
            Need(lenSq > 1e-12, "direction 必须为非零三维向量。");
            double len = Math.Sqrt(lenSq);
            direction = [dirVec[0] / len, dirVec[1] / len, dirVec[2] / len];
        }
        if (code is 2 or 3) VVector(position);
        if (code == 2) Need(!VNear(VVector(target), position), "聚光灯光源和目标不能重合。");
        if (spec.ConeDeg != null) Need(spec.ConeDeg is > 0 and < 90, "coneDeg 须大于 0、小于 90。");
        foreach (var n in new[] {spec.Intensity, spec.Specular, spec.Ambient})
            Need(n == null || n is >= 0 and <= 1, "光照系数须在 0..1。");
        int? rgb = spec.Color == null ? null : VColor(spec.Color);
        int id = spec.Id ?? model.GetLightSourceCount();
        if (old == null)
        {
            Need(model.AddLightSource(spec.Name!, code, spec.Name!), "SW 未添加光源。请检查光源数量。");
            id = model.GetLightSourceIdFromName(spec.Name!);
            Need(id >= 0 && VLightAt(model, id).Name == spec.Name, "新增光源无法定位。");
        }
        double[] before = VLightValues(model, id), p = (double[])before.Clone();
        try
        {
            if (rgb is int color)
                for (int i = 0; i < 3; i++) p[2+i] = ((color >> (8*i)) & 255)/255d;
            if (spec.Intensity.HasValue) p[1] = spec.Intensity.Value;
            if (spec.Ambient.HasValue) p[15] = spec.Ambient.Value;
            if (spec.Specular.HasValue) p[16] = spec.Specular.Value;
            if (spec.Enabled.HasValue) p[17] = BitConverter.Int64BitsToDouble(spec.Enabled.Value ? 0L : 1L);
            if (direction != null) direction.CopyTo(p, 5);
            if (position != null) position.Select(Mm).ToArray().CopyTo(p, 5);
            if (target != null) for (int i = 0; i < 3; i++) p[8+i] = Mm(target[i]) - p[5+i];
            if (spec.ConeDeg.HasValue) p[11] = spec.ConeDeg.Value;
            model.LightSourcePropertyValues[id] = p;
            var after = VLightValues(model, id);
            Need(Enumerable.Range(0, p.Length).All(i => i is 0 or 17
                ? BitConverter.DoubleToInt64Bits(p[i]) == BitConverter.DoubleToInt64Bits(after[i])
                : VNear(p[i], after[i])), "灯光参数读回不一致。");
            model.SetSaveFlag();
            return VLightAt(model, id);
        }
        catch
        {
            if (old == null && id < model.GetLightSourceCount() && model.GetLightSourceName(id) == spec.Name)
                model.DeleteLightSource(id);
            else if (old != null && model.LightSourceUserName[id] == old.Name)
                model.LightSourcePropertyValues[id] = before;
            throw;
        }
    }
}
