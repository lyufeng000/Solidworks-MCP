using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record VScene(string? File = null, bool ReplaceLights = false, string? Background = null,
        string? Top = null, string? Bottom = null, string? Image = null, string? Environment = null,
        double? RotationDeg = null, double? FloorOffsetMm = null, bool? FloorShadows = null,
        bool? FloorReflections = null, bool? FlattenFloor = null);

    static ISwScene CurrentScene(IModelDoc2 doc) =>
        Required<ISwScene>(doc.ConfigurationManager.ActiveConfiguration.GetScene(), "GetScene");

    static object VSceneState(IModelDoc2 model)
    {
        var s = CurrentScene(model);
        string file = "";
        s.GetP2SFileName(ref file);
        return new {
            file, rotation = s.EnvironmentRotation, rotationDeg = s.EnvironmentRotation,
            floor = s.FloorOffset, floorOffsetMm = 1000*s.FloorOffset, floorShadows = s.FloorShadows,
            floorReflections = s.FloorReflections, flattenFloor = s.FlattenFloor,
            background = s.BackgroundType switch { 1 => "plain", 2 => "gradient", 3 => "image", 4 => "environment",
                5 => "color", _ => "none" },
            top = VRgb(s.BackgroundTopGradientColor), bottom = VRgb(s.BackgroundBottomGradientColor),
            image = s.BackgroundImage, environment = s.BackgroundEnvImage
        };
    }

    // SW converts scene colors through floating-point channels and can quantize
    // a channel down by one. Return the actual value to the caller.
    static bool SceneColorMatches(int a, int b) =>
        new[] {0, 8, 16}.All(k => Math.Abs(((a >> k) & 255) - ((b >> k) & 255)) <= 1);

    static object SetVScene(IModelDoc2 model, VScene spec)
    {
        int? kind = spec.Background switch { null => null, "plain" => 1, "gradient" => 2, "image" => 3,
            "environment" => 4, _ => throw new ArgumentException("background 支持 plain/gradient/image/environment。") };
        int? top = spec.Top == null ? null : VColor(spec.Top);
        int? bottom = spec.Bottom == null ? null : VColor(spec.Bottom);
        Need(spec.RotationDeg == null || spec.RotationDeg is >= 0 and <= 360, "rotationDeg 须在 0..360。");
        Need(spec.FloorOffsetMm == null || spec.FloorOffsetMm is >= 0 and <= 1e6, "floorOffsetMm 须在 0..1000000。");
        Need(spec.FloorReflections != true || spec.FloorShadows != false, "地面反射需要地面阴影。");
        Need(spec.File != null || spec with { ReplaceLights = false } != new VScene(), "请提供场景参数。");
        string? image = spec.Image == null ? null : VInputFile(spec.Image, ".png", ".bmp", ".jpg", ".jpeg");
        string? env = spec.Environment == null ? null : VInputFile(spec.Environment, ".hdr", ".exr");
        if (spec.File != null)
        {
            Need(spec.ReplaceLights, "替换 .p2s 场景会重设灯光。确认后指定 replaceLights=true。");
            var path = VInputFile(spec.File, ".p2s");
            Need(model.Extension.InsertScene(path), "InsertScene 失败。");
            model.SetSaveFlag();
            string actual = "";
            CurrentScene(model).GetP2SFileName(ref actual);
            Need(Path.GetFileName(actual).Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase),
                "场景文件未生效。");
        }
        var s = CurrentScene(model);
        int mode = kind ?? s.BackgroundType;
        Need(mode != 3 || File.Exists(image ?? s.BackgroundImage), "图片背景需要有效的 image。");
        Need(spec.FlattenFloor == null || mode == 4, "flattenFloor 需要 environment 背景。");
        Need(spec.FloorReflections != true || (spec.FloorShadows ?? s.FloorShadows), "地面反射需要地面阴影。");
        // On 34.5.2 a write of true can itself turn shadows off. Loading an
        // appropriate .p2s is the supported path back to a shadowed scene.
        Need(spec.FloorShadows != true || s.FloorShadows,
            "此版本无法可靠开启地面阴影。可选择已启用阴影的 .p2s 并确认替换灯光。");
        if (kind.HasValue) s.BackgroundType = mode;
        if (image != null) s.BackgroundImage = image;
        if (env != null) s.BackgroundEnvImage = env;
        if (top.HasValue) s.BackgroundTopGradientColor = top.Value;
        if (bottom.HasValue) s.BackgroundBottomGradientColor = bottom.Value;
        if (spec.RotationDeg is double angle) s.EnvironmentRotation = angle;
        if (spec.FloorOffsetMm is double floor) s.FloorOffset = Mm(floor);
        if (spec.FlattenFloor is bool flat) s.FlattenFloor = flat;
        if (spec.FloorReflections is bool reflections) s.FloorReflections = reflections;
        if (spec.FloorShadows == false && s.FloorShadows) s.FloorShadows = false;
        Need(s.Modify(), "场景修改未确认。");
        model.SetSaveFlag();
        s = CurrentScene(model);
        Need(s.BackgroundType == mode &&
            (image == null || string.Equals(s.BackgroundImage, image, StringComparison.OrdinalIgnoreCase)) &&
            (env == null || string.Equals(s.BackgroundEnvImage, env, StringComparison.OrdinalIgnoreCase)) &&
            (!top.HasValue || SceneColorMatches(s.BackgroundTopGradientColor, top.Value)) &&
            (!bottom.HasValue || SceneColorMatches(s.BackgroundBottomGradientColor, bottom.Value)) &&
            (!spec.RotationDeg.HasValue || VNear(s.EnvironmentRotation, spec.RotationDeg.Value)) &&
            (!spec.FloorOffsetMm.HasValue || VNear(s.FloorOffset*1000, spec.FloorOffsetMm.Value)) &&
            (!spec.FloorShadows.HasValue || s.FloorShadows == spec.FloorShadows) &&
            (!spec.FloorReflections.HasValue || s.FloorReflections == spec.FloorReflections) &&
            (!spec.FlattenFloor.HasValue || s.FlattenFloor == spec.FlattenFloor), "场景参数读回不一致。请核对当前配置。");
        return VSceneState(model);
    }

    sealed record VCamera(int? Id = null, double[]? PositionMm = null, double[]? TargetMm = null,
        bool? Active = null, bool? Locked = null);

    static double[] VPosition(ICamera c)
    {
        c.GetPositionCartesian(out double x, out double y, out double z);
        return [1000*x, 1000*y, 1000*z];
    }
    static double[]? VTarget(ICamera c) =>
        c.Type == 1 && c.TargetPointPosition?.ArrayData is double[] xyz ? xyz.Select(q => q*1000).ToArray() : null;

    object VCameraState(ICamera c, string document) => new {
        id = c.ID, handle = Ref(c, document), angle = c.FieldOfViewAngle,
        angleDeg = c.FieldOfViewAngle*180/Math.PI, aspectRatio = c.AspectRatio,
        locked = c.LockCameraPosition, perspective = c.Perspective, type = c.Type,
        positionMm = VPosition(c), targetMm = VTarget(c)
    };

    object SetVCamera(IModelDoc2 model, IModelView view, string document, VCamera spec)
    {
        var ext = model.Extension;
        if (spec == new VCamera(Active: false))
        {
            view.Camera = null;
            Need(view.Camera == null, "未退出相机视图。");
            return new { active = false };
        }
        bool edit = spec.PositionMm != null || spec.TargetMm != null;
        Need(edit || spec.Id.HasValue, "请指定已有相机 id，或同时提供 positionMm、targetMm 创建相机。");
        if (edit)
        {
            var p = VVector(spec.PositionMm);
            var q = VVector(spec.TargetMm);
            Need(p.Zip(q).Sum(x => Math.Pow(x.First - x.Second, 2)) > 1e-6, "相机位置与目标点重合。");
        }
        if (spec.Id.HasValue) Need(spec.Id >= 0 && spec.Id < ext.GetCameraCount(), "相机 id 无效。");
        var cam = Required<ICamera>(spec.Id.HasValue ? ext.GetCameraById(spec.Id.Value) : ext.InsertCamera(), "相机");
        int id = cam.ID;
        bool locked = spec.Locked ?? cam.LockCameraPosition;
        if (edit)
        {
            Need(!spec.Id.HasValue || !cam.TargetPointBySelection && cam.GetPositionEntity(out _, out _) == null,
                "相机已关联模型实体。请新建自由定位的相机。");
            double[] p = spec.PositionMm!;
            var math = Required<IMathUtility>(App.GetMathUtility(), "GetMathUtility");
            var target = (MathPoint)math.CreatePoint(spec.TargetMm!.Select(Mm).ToArray());
            try
            {
                cam.LockCameraPosition = false;
                cam.Type = 1;
                cam.PositionType = 1;
                cam.TargetPointBySelection = false;
                cam.TargetPointPosition = target;
                cam.SetPositionCartesian(Mm(p[0]), Mm(p[1]), Mm(p[2]));
            }
            finally { cam.LockCameraPosition = locked; model.SetSaveFlag(); }
        }
        else if (spec.Locked.HasValue) { cam.LockCameraPosition = locked; model.SetSaveFlag(); }
        if (spec.Active != false) view.Camera = (Camera)cam;
        else if (view.Camera?.ID == id) view.Camera = null;
        model.GraphicsRedraw2();
        cam = Required<ICamera>(ext.GetCameraById(id), "相机读回");
        Need((view.Camera?.ID == id) == (spec.Active != false) && cam.LockCameraPosition == locked &&
            (!edit || VNear(VPosition(cam), spec.PositionMm) && VNear(VTarget(cam), spec.TargetMm)),
            "相机参数或激活状态未生效。请检查相机约束。");
        return new { active = view.Camera?.ID == id, camera = VCameraState(cam, document) };
    }
}
