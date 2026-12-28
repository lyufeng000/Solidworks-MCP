using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record VMaterial(string? File = null, string? Handle = null, string[]? Targets = null,
        string? Color = null, double? Roughness = null, double? Metallic = null, double? Specular = null,
        double? Transparency = null, double? Clearcoat = null);

    const int VDisplay = (int)swDisplayStateOpts_e.swThisDisplayState;

    static IRenderMaterial[] VMaterials(IModelDoc2 model) =>
        Items(model.Extension.GetRenderMaterials2(VDisplay, null)).OfType<IRenderMaterial>().ToArray();

    static (int, int) VIds(IRenderMaterial material)
    {
        material.GetMaterialIds(out int a, out int b);
        return (a, b);
    }

    static IDSPBRMaterial? VPbr(IRenderMaterial m) => m.HasDSPBRProperties
        ? Required<IDSPBRMaterial>(m.GetDSPBRMaterial(), "DSPBR") : null;

    object VMaterialState(IRenderMaterial m, string document)
    {
        var pbr = VPbr(m);
        var (a, b) = VIds(m);
        return new {
            file = m.FileName, handle = Ref(m, document), ids = new[] { a, b },
            displayStates = Items(m.GetLinkedDisplayStates()).OfType<string>().ToArray(),
            targets = Items(m.GetEntities()).Select(x => new {
                kind = x switch { IFace2 => "face", IBody2 => "body", IComponent2 => "component",
                    IModelDoc2 => "document", IFeature => "feature", _ => "other" }, handle = Ref(x, document)
            }).ToArray(),
            primary = VRgb(m.PrimaryColor), color = VRgb(pbr?.Albedo ?? m.PrimaryColor),
            pbr = pbr != null, metallic = pbr?.Metallic, roughness = pbr?.Roughness ?? m.Roughness,
            specular = pbr?.Specular ?? m.Specular, transparency = pbr?.Transparency ?? m.Transparency,
            clearcoat = pbr?.Clearcoat
        };
    }

    object SetVMaterial(IModelDoc2 model, string document, VMaterial spec)
    {
        Need((spec.File == null) != (spec.Handle == null), "请指定新外观 file 或要编辑的外观 handle。");
        foreach (double? n in new[] { spec.Roughness, spec.Metallic, spec.Specular, spec.Transparency, spec.Clearcoat })
            Need(n == null || n is >= 0 and <= 1, "材质系数须在 0..1。");
        int? color = spec.Color == null ? null : VColor(spec.Color);
        var ext = model.Extension;
        IRenderMaterial m;
        object[] targets;
        if (spec.Handle != null)
        {
            Need(spec.Targets == null && (color.HasValue || spec.Roughness.HasValue || spec.Metallic.HasValue ||
                spec.Transparency.HasValue || spec.Specular.HasValue || spec.Clearcoat.HasValue),
                "编辑已有外观时请提供材质参数，保留原有目标。");
            var old = Required<IRenderMaterial>(Resolve(spec.Handle), "外观");
            Need(owners[spec.Handle] == document, "外观不属于当前文档。");
            var key = VIds(old);
            m = VMaterials(model).SingleOrDefault(item => VIds(item) == key)
                ?? throw new InvalidOperationException("外观已失效或不在当前显示状态中。");
            targets = Items(m.GetEntities());
            Need(targets.Length > 0 && targets.All(x => x is IBody2 or IFace2 or IComponent2),
                "请将外观直接绑定到实体、面或装配体零部件。");
        }
        else
        {
            var file = VInputFile(spec.File!, ".p2m");
            // Assigning at document scope can leave a default grey material on the exported geometry.
            targets = spec.Targets == null && model is IPartDoc part
                ? Items(part.GetBodies2(0, true)).Concat(Items(part.GetBodies2(1, true))).ToArray()
                : (spec.Targets ?? []).Select(id => {
                    var entity = Resolve(id);
                    Need(owners[id] == document && entity is IBody2 or IFace2 or IComponent2,
                        "targets 必须是当前模型中的实体、面或零部件句柄。");
                    return entity;
                }).ToArray();
            Need(targets.Length > 0 && targets.Distinct().Count() == targets.Length, "需要不重复的外观目标。装配体须指定 targets。");
            m = Required<IRenderMaterial>(ext.CreateRenderMaterial(file), "CreateRenderMaterial");
        }
        var pbr = VPbr(m);
        Need(pbr != null || spec.Metallic == null && spec.Clearcoat == null, "此外观没有 DSPBR 金属度或清漆属性。");
        if (color.HasValue)
        {
            m.PrimaryColor = m.SecondaryColor = m.TertiaryColor = color.Value;
            if (pbr != null) pbr.Albedo = color.Value;
        }
        if (spec.Roughness is double roughness) { m.Roughness = roughness; if (pbr != null) pbr.Roughness = roughness; }
        if (spec.Specular is double specular) { m.Specular = specular; if (pbr != null) pbr.Specular = specular; }
        if (spec.Transparency is double alpha) { m.Transparency = alpha; if (pbr != null) pbr.Transparency = alpha; }
        if (spec.Metallic is double metal) pbr!.Metallic = metal;
        if (spec.Clearcoat is double coat) pbr!.Clearcoat = coat;
        if (spec.File != null)
            foreach (var target in targets) Need(m.AddEntity(target), "无法将所选目标加入外观。");
        Need(ext.AddDisplayStateSpecificRenderMaterial((RenderMaterial)m, VDisplay, null, out int a, out int b),
            "添加显示状态外观失败。");
        model.SetSaveFlag();
        ext.UpdateRenderMaterialsInSceneGraph(true);
        // 34.5.2 can return the previous appearance ID when applying to a
        // component (e.g. 1 from Add, then 2 from GetMaterialIds). Rebind
        // by the complete set of actual targets, never by name alone.
        var list = VMaterials(model);
        bool Matches(IRenderMaterial candidate)
        {
            var attached = Items(candidate.GetEntities());
            return attached.Length == targets.Length && targets.All(t => attached.Any(x => Same(t, x)));
        }
        var actual = list.SingleOrDefault(x => VIds(x) == (a, b) && Matches(x))
            ?? list.SingleOrDefault(x => string.Equals(Path.GetFullPath(x.FileName), Path.GetFullPath(m.FileName),
                StringComparison.OrdinalIgnoreCase) && Matches(x))
            ?? throw new InvalidOperationException("未能唯一匹配外观及其目标。请检查模型。");
        var after = VPbr(actual);
        Need((!color.HasValue || (after?.Albedo ?? actual.PrimaryColor) == color) &&
            (!spec.Roughness.HasValue || VNear(after?.Roughness ?? actual.Roughness, spec.Roughness.Value)) &&
            (!spec.Metallic.HasValue || after != null && VNear(after.Metallic, spec.Metallic.Value)) &&
            (!spec.Clearcoat.HasValue || after != null && VNear(after.Clearcoat, spec.Clearcoat.Value)) &&
            (!spec.Specular.HasValue || VNear(after?.Specular ?? actual.Specular, spec.Specular.Value)) &&
            (!spec.Transparency.HasValue || VNear(after?.Transparency ?? actual.Transparency, spec.Transparency.Value)),
            "目标或外观参数与读回值不同。请检查显示状态和上层外观。");
        return VMaterialState(actual, document);
    }
}
