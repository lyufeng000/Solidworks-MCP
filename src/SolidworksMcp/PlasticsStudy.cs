using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record NativePlasticsJob(string BaseName, string Stages, string Polymer, string? Mold,
        int ChangeStamp, string? Digest = null, DateTime? Submitted = null);
    readonly Dictionary<string,NativePlasticsJob> plasticsJobs = new();

    internal object PlasticsStudy(string document, string action, string stages, string? gate, string? channel,
        string polymer, string mold, bool reverse, string? inputSha256, bool confirm)
    {
        var model = Document(document);
        Need(model is IPartDoc && model.SketchManager.ActiveSketch == null, "需要退出草图的活动零件。");
        string config = model.ConfigurationManager.ActiveConfiguration.Name;
        var files = new PlasticsStudyFiles(model.GetPathName(), config);
        if (action is not ("load" or "read" or "results"))
            Need(confirm && !model.IsOpenedReadOnly(), "操作需要可写零件和 confirm=true。");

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

        plasticsJobs.TryGetValue(document,out var job);
        if (job?.BaseName != files.BaseName) job = null;
        if (action == "read")
            return new { action, document, config, loaded=plugin!=null, study=files.Folder, bound=files.IsBound,
                prepared=job!=null, stages=job?.Stages, submitted=job?.Submitted,
                mesh=files.Mesh(), hasOutput=files.HasResults, inputs=files.Inputs(), inputSha256=job?.Digest };
        if (action=="results")
        {
            string plan = job?.Stages ?? stages;
            Need(plan is "fp" or "fpw" or "cfpw","stages=fp/fpw/cfpw。");
            return new { action, document, config, stages=plan, submitted=job?.Submitted,
                results=files.Results(plan,job?.Submitted), study=files.Folder };
        }

        RequireSimplifiedChineseUi(App, "SOLIDWORKS Plastics");
        var pane = new PlasticsPane(App, model, plugin ?? throw new InvalidOperationException("请先 load 加载 Plastics。"), files);
        if (action=="prepare")
        {
            Need(stages is "fp" or "fpw" or "cfpw","stages=fp/fpw/cfpw。");
            Need(SwCompatibility.BuildMajor == 34, "自动配置目前仅支持 SOLIDWORKS 2026。");
            Need(!Directory.Exists(files.Folder) && job==null && pane.Enabled("NewStudy"),
                "仅支持新算例，不能覆盖已有算例或结果。请在新路径保存测试零件。");
            Need(!model.GetSaveFlag() && Items(((IPartDoc)model).GetBodies2(0,false)).Length==1,
                "需要已经保存的单实体零件。");
            Need(!string.IsNullOrWhiteSpace(polymer) && polymer.Length<=100 && polymer.Contains(" / ") &&
                 !string.IsNullOrWhiteSpace(mold) && mold.Length<=100, "请提供原生材料库中的完整材料名。");
            object Owned(string? handle)
            {
                if (handle == null || !owners.TryGetValue(handle,out var owner) || owner!=document)
                    throw new ArgumentException("需要当前零件的几何句柄。");
                return Resolve(handle);
            }
            var gateItem=Owned(gate);
            Need(gateItem is ISketchPoint or IFace2 or IVertex, "gate 需要草图点、面或顶点。");
            ISketchSegment? line=null;
            if (stages=="cfpw")
            {
                line=Required<ISketchSegment>(Owned(channel),"冷却水路草图线");
                Need(line is ISketchLine && line.GetLength()>0 && !line.ConstructionGeometry, "需要非构造直线水路。");
            }
            else Need(channel==null && !reverse,"仅 cfpw 支持冷却水路。");
            var transitions = new List<object>();
            var start = Interlocked.Read(ref operationStarted);
            string currentStep = "new";
            long stepStart = System.Environment.TickCount64;
            void Mark(string step)
            {
                currentStep = step;
                stepStart = System.Environment.TickCount64;
                transitions.Add(new { step, elapsedMs = stepStart - start });
            }
            try
            {
                pane.OperationStarted = start;
                pane.OnStep = Mark;
                Mark("new");
                pane.New(stages);
                Mark("polymer");
                pane.Polymer(polymer);
                Mark("gate");
                pane.Gate(gateItem);
                Mark("cooling");
                var cooling = line!=null ? pane.Cooling(line,reverse,mold) : null;
                var labels=PlasticsPane.Labels(pane.Tree().Roots);
                Mark("verified");
                plasticsJobs[document]=new(files.BaseName,stages,polymer,line==null?null:mold,model.GetUpdateStamp());
                return new { action,document,stages,config,study=files.Folder,polymer,cooling,labels,transitions,dialogs=pane.Dialogs,processId=App.GetProcessID(),frame=$"0x{App.IFrameObject().GetHWndx64():X}",revisionWarning=RevisionBaselineWarning() };
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Plastics prepare step={currentStep} elapsedMs={System.Environment.TickCount64-stepStart} " +
                    $"totalMs={System.Environment.TickCount64-start} {ex.Message}", ex);
            }
        }
        var state=job ?? throw new InvalidOperationException("请先在本会话 prepare 建立并核对当前算例。");
        if (action=="finish")
        {
            var info=files.Results(state.Stages,state.Submitted);
            Need(info.VerifiedThisRun, "尚无本次全部阶段的完整求解结果。");
            var labels = pane.Finish(state.Stages);
            return new { action, document, stages=state.Stages, results=info, nativeResults=true, labels };
        }
        Need(action is "mesh" or "run","支持 load/read/prepare/mesh/run/results/finish。");
        Need(!files.HasResults && state.Submitted==null, "存在旧输出或已提交求解，不重复执行。");
        Need(model.GetUpdateStamp()==state.ChangeStamp, "零件在准备后发生更改，请重新核实模型。");
        var expected=new List<string>{"浇口-1","(-"+state.Polymer.Split('/')[^1].Trim()+"-)"};
        if (state.Mold!=null) expected.AddRange(["冷却剂输入-1","(-Water-)","(-"+state.Mold+"-)","冷却 + 充填 + 保压 + 扭曲"]);
        pane.VerifyNodes(expected.ToArray());
        if (action=="mesh")
        {
            Need(!files.HasMesh,"已存在网格。");
            pane.Mesh();
            var mesh=files.Mesh() ?? throw new InvalidOperationException("未能核对网格。");
            Need(files.IsBound && (state.Mold==null || mesh.Mold>0 && mesh.Channels>0), "网格缺少模具或冷却水路。");
            string digest=files.SettledDigest();
            var inputs=files.Inputs();
            Need(inputs.Polymer == "Generic material / "+state.Polymer.Split('/')[^1].Trim() &&
                (state.Mold==null || inputs.Materials.Contains(state.Mold) && inputs.Materials.Contains("Water")),
                "网格材料文件与算例树不一致，不能求解。");
            Need(files.InputDigest()==digest, "读取网格参数期间文件发生改变。");
            plasticsJobs[document]=state with { Digest=digest, ChangeStamp=model.GetUpdateStamp() };
            return new { action, document, stages=state.Stages, mesh, inputs, inputSha256=digest };
        }

        Need(state.Digest != null && inputSha256==state.Digest && files.IsBound && files.InputDigest()==inputSha256,
            "必须先 mesh 并传回相同的 inputSha256。输入文件改变时不会启动求解。");
        var submitted = DateTime.UtcNow;
        pane.Start("Run" + state.Stages.ToUpperInvariant());
        plasticsJobs[document] = state with { Submitted = submitted };
        return new { action,document,stages=state.Stages,submitted,inputSha256,
            study=files.Folder, completed=false, next="轮询 results，verifiedThisRun=true 后执行 finish 并保存。" };
    }
}
