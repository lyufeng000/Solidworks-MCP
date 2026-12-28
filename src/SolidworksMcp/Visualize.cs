using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // The 2026 type library exposes separate dual interface vtables. Manager2's
    // first slot is StartRender2, not the base manager's RenderOptions.
    [ComImport, Guid("7311364F-1B14-41D1-9625-6CC73D27729B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IVisualizer { IRenderManager GetAddinManager(); }
    [ComImport, Guid("575A9D52-2BCF-4E9D-8739-285949A38327"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IVisualizer2 { IRenderManager2 GetAddinManager2(); }
    [ComImport, Guid("8F5741E0-234E-4CF6-A685-8CB0674C274B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IRenderManager2
    {
        void _VtblGap1_1();
        void SaveWithPartGrouping([MarshalAs(UnmanagedType.BStr)] string file, int grouping);
    }
    [ComImport, Guid("C3D87C7E-93D3-480E-AA16-5827664525FF"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IRenderManager
    {
        IOptions RenderOptions { get; }
        [return: MarshalAs(UnmanagedType.VariantBool)] bool Render();
    }
    [ComImport, Guid("C180DB9B-86E3-474B-ABF8-5448C7943ACF"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IOptions
    {
        string JobName { get; set; }
        string OutputFolder { get; set; }
        int ImageFormat { get; set; }
        bool IncludeAlpha
        {
            [return: MarshalAs(UnmanagedType.VariantBool)]
            get;
            [param: MarshalAs(UnmanagedType.VariantBool)]
            set;
        }
        int Width { get; set; }
        int Height { get; set; }
        bool DenoiserEnabled
        {
            [return: MarshalAs(UnmanagedType.VariantBool)]
            get;
            [param: MarshalAs(UnmanagedType.VariantBool)]
            set;
        }
        int TerminationMode { get; set; }
        int FrameCount { get; set; }
        long Milliseconds { get; set; }
    }

    static readonly JsonSerializerOptions VisualJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    static T VSettings<T>(JsonElement? input) where T : class =>
        JsonSerializer.Deserialize<T>(input?.GetRawText() ?? "{}", VisualJson)
        ?? throw new ArgumentException("settings 必须是 JSON 对象。");

    static string VRgb(int c) => $"#{c & 255:X2}{c >> 8 & 255:X2}{c >> 16 & 255:X2}";
    static int VColor(string s)
    {
        if (s.Length != 7 || s[0] != '#' || !int.TryParse(s.AsSpan(1), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out int c)) throw new ArgumentException("颜色必须是 #RRGGBB。");
        return (c & 255) << 16 | (c & 0xff00) | (c >> 16 & 255);
    }

    static bool VNear(double a, double b) => double.IsFinite(a) && double.IsFinite(b) && Math.Abs(a - b) < 1e-5;
    static bool VNear(double[]? a, double[]? b) =>
        a == null || b == null ? a == b : a.Length == b.Length && a.Zip(b).All(p => VNear(p.First, p.Second));
    static double[] VVector(double[]? a) => a is {Length: 3} && a.All(double.IsFinite)
        ? a : throw new ArgumentException("需要三个有限数。");
    static string VInputFile(string path, params string[] extensions)
    {
        var file = Absolute(path);
        Need(extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) && File.Exists(file),
            "请提供已存在的文件，允许扩展名 " + string.Join(", ", extensions));
        return file;
    }

    sealed record VLibrary(string Kind = "material", string? Query = null, int Offset = 0, int Limit = 50);

    static object VisualLibrary(VLibrary spec)
    {
        var (dir, pattern) = spec.Kind switch
        {
            "material" => ("graphics/Materials", "*.p2m"),
            "scene" => ("graphics/Scenes", "*.p2s"),
            "environment" => ("Images/textures/background", "*.hdr"),
            _ => throw new ArgumentException("kind 应为 material、scene 或 environment。")
        };
        Need(spec.Offset >= 0 && spec.Limit is >= 1 and <= 200, "offset 必须非负，limit 应在 1..200。");
        var root = Path.GetFullPath(Path.Combine(SwCompatibility.InstallDir, "data", dir));
        var entries = Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Select(path => new { name = Path.GetRelativePath(root, path), path })
            .Where(x => x.name.Contains(spec.Query ?? "", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new { action = "library", spec.Kind, spec.Offset, total = entries.Length, items = entries.Skip(spec.Offset).Take(spec.Limit) };
    }

    public object Visualize(string document, string action, string? outputDirectory, int width, int height, int passes,
        JsonElement? settings, bool confirm, CancellationToken ct)
    {
        var model = Document(document);
        var op = action.Trim().ToLowerInvariant();
        Need(model is IPartDoc or IAssemblyDoc, "需要激活零件或装配体。");
        if (op == "library") return VisualLibrary(VSettings<VLibrary>(settings));
        var addin = App.GetAddInObject("{8FC35696-5C94-4093-AB24-77641F0F507F}")
            ?? App.GetAddInObject("SolidWorks.Visualize.Implementation.VisualizeAddin")
            ?? throw new InvalidOperationException("未取得 Visualize 回调。请先用 sw_addins 加载 visualize。");
        var manager = Required<IVisualizer>(addin, "IVisualizeAddin").GetAddinManager()
            ?? throw new InvalidOperationException("Visualize 未返回渲染管理器。");
        var view = Required<IModelView>(model.ActiveView, "活动模型视图");
        if (op == "read")
        {
            var camera = view.Camera;
            return new {
                action = op, options = VisualOptions(manager.RenderOptions),
                configuration = model.ConfigurationManager.ActiveConfiguration.Name,
                scene = VSceneState(model), lights = VLights(model),
                cameraCount = model.Extension.GetCameraCount(), perspective = view.HasPerspective(),
                camera = camera == null ? null : VCameraState(camera, document),
                cameras = Enumerable.Range(0, model.Extension.GetCameraCount()).Select(model.Extension.GetCameraById)
                    .Where(c => c != null).Select(c => VCameraState(c, document)).ToArray(),
                materials = VMaterials(model).Select(m => VMaterialState(m, document)).ToArray()
            };
        }
        Need(RunningCommandInfo() == null, "请先结束活动命令。");
        if (op == "animation" && VSettings<VAnimation>(settings).Mode == "orbit")
            Need(confirm && !model.IsOpenedReadOnly(), "orbit 会临时改变相机位置，请使用可写模型和 confirm=true。");
        if (op is "render" or "project" or "animation")
            return VisualOutput(model, view, addin, manager, op, outputDirectory, width, height, passes, settings, ct);
        Need(confirm && !model.IsOpenedReadOnly(), "编辑外观、场景、灯光或相机需可写模型和 confirm=true。");
        object actual = op switch
        {
            "material" => SetVMaterial(model, document, VSettings<VMaterial>(settings)),
            "scene" => SetVScene(model, VSettings<VScene>(settings)),
            "light" => SetVLight(model, VSettings<VLight>(settings)),
            "camera" => SetVCamera(model, view, document, VSettings<VCamera>(settings)),
            _ => throw new ArgumentException("支持 read/library/material/scene/light/camera/project/render/animation。")
        };
        model.GraphicsRedraw2();
        return new { action = op, document, actual, dirty = model.GetSaveFlag() };
    }
}
