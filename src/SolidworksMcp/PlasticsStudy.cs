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

        if (action == "read")
            return new { action, document, config, loaded = plugin != null, study = files.Folder, bound = files.IsBound,
                mesh = files.Mesh(), hasOutput = files.HasResults, inputs = files.Inputs() };

        Need(stages is "fp" or "fpw" or "cfpw", "stages=fp/fpw/cfpw。");
        // Existing files have no submission timestamp owned by this process.
        return new { action, document, config, stages, source = "existingFiles",
            results = files.Results(stages, null), study = files.Folder };
    }
}
