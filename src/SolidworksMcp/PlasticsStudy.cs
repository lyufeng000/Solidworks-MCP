using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    internal object PlasticsStudy(string document, string action, string stages)
    {
        Need(action is "load" or "read" or "results", "支持 load/read/results。");
        var model = Document(document);
        Need(model is IPartDoc && model.SketchManager.ActiveSketch == null, "需要退出草图的活动零件。");
        string config = model.ConfigurationManager.ActiveConfiguration.Name;
        var files = new PlasticsStudyFiles(model.GetPathName(), config);
        var plugin = TryGetActivePlasticsAddInObjectNoInlining();
        if (action == "load")
        {
            if (plugin == null)
            {
                var id = PlasticsSimpoeWorksClsid ?? throw new InvalidOperationException("未注册 Plastics。");
                string dll = Path.Combine(ResolvePlasticsInstallDir(),"SimpoeWorks.dll");
                Need(File.Exists(dll), "未找到 Plastics 加载项。");
                var rc = LoadOptionalAddIn(id,dll);
                plugin = TryGetActivePlasticsAddInObjectNoInlining();
                Need(plugin != null, $"未获得 SimpoeWorks 回调，加载结果 {rc}。");
            }
            return new { action, document, config, loaded = plugin != null, version = CurrentRevision };
        }

        return ReadPlasticsStudy(files, document, action, stages, plugin != null);
    }

    // The file route never resolves a COM handle, opens the model or loads the add-in.
    internal static object PlasticsFileStudy(string document, string action, string stages, string? path, string? configuration)
    {
        Need((action is "read" or "results") && string.IsNullOrEmpty(document) &&
            !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(configuration),
            "离线读取需要 path 和 configuration，不能传 document，仅支持 read/results。");
        var files = new PlasticsStudyFiles(path!,configuration!);
        Need(files.IsBound, "算例 .sync 未绑定到指定零件，不读取其他模型的算例。");
        var snapshot = ReadPlasticsStudy(files,null,action,stages,null);
        Need(files.IsBound, "读取过程中算例绑定发生变化，结果已弃用。");
        return snapshot;
    }

    static object ReadPlasticsStudy(PlasticsStudyFiles files, string? document, string action, string stages, bool? loaded)
    {
        string config = files.Config;
        if (action == "read")
            return new { action, document, config, loaded, study = files.Folder, bound = files.IsBound,
                mesh = files.Mesh(), hasOutput = files.HasResults, inputs = files.Inputs() };

        Need(stages is "fp" or "fpw" or "cfpw", "stages=fp/fpw/cfpw。");
        // Existing files have no submission timestamp owned by this process.
        return new { action, document, config, stages, source = "existingFiles",
            results = files.Results(stages, null), study = files.Folder };
    }
}
