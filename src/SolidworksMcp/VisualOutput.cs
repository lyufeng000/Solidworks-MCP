using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record VProjectOptions(string Grouping = "part");
    sealed record VRenderOptions(bool? Alpha = null, bool? Denoise = null);
    static readonly string[] VKeys = ["JobName", "OutputFolder", "ImageFormat", "Width", "Height",
        "TerminationMode", "FrameCount", "IncludeAlpha", "DenoiserEnabled"];

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool Process32FirstW(nint hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool Process32NextW(nint hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint hObject);

    static Dictionary<int, int> SnapshotProcessParents()
    {
        var map = new Dictionary<int, int>();
        const uint TH32CS_SNAPPROCESS = 0x00000002;
        nint snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == 0 || snap == -1) return map;
        try
        {
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            if (Process32FirstW(snap, ref entry))
            {
                do { map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID; }
                while (Process32NextW(snap, ref entry));
            }
        }
        finally { CloseHandle(snap); }
        return map;
    }

    static bool IsProcessDescendantOf(int pid, int rootPid, Dictionary<int, int> parents)
    {
        if (rootPid <= 0 || pid <= 0) return false;
        int cur = pid;
        for (int depth = 0; depth < 32; depth++)
        {
            if (cur == rootPid) return true;
            if (!parents.TryGetValue(cur, out int parent) || parent <= 0 || parent == cur) return false;
            cur = parent;
        }
        return false;
    }

    static HashSet<int> SnapshotOfflineRendererPids()
    {
        var pids = new HashSet<int>();
        var procs = Process.GetProcessesByName("OfflineRenderer");
        try
        {
            foreach (var p in procs)
            {
                try { pids.Add(p.Id); } catch { }
            }
        }
        finally { foreach (var p in procs) p.Dispose(); }
        return pids;
    }

    static Dictionary<string, object?> VisualOptions(IOptions options) =>
        VKeys.ToDictionary(k => k, k => typeof(IOptions).GetProperty(k)!.GetValue(options));

    static void AwaitVisualRenderer(int swPid, HashSet<int> preExistingPids, CancellationToken ct, int timeoutMs = 30000)
    {
        // Render() completes just before OfflineRenderer exits. Wait only for renderers
        // spawned by this render (not present before start) or belonging to this SW process tree.
        long deadline = System.Environment.TickCount64 + timeoutMs;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var all = Process.GetProcessesByName("OfflineRenderer");
            if (all.Length == 0) return;
            var parents = SnapshotProcessParents();
            var relevant = new List<Process>();
            try
            {
                foreach (var p in all)
                {
                    int pid;
                    try { pid = p.Id; } catch { p.Dispose(); continue; }
                    if (IsProcessDescendantOf(pid, swPid, parents) || !preExistingPids.Contains(pid))
                        relevant.Add(p);
                    else
                        p.Dispose();
                }
                if (relevant.Count == 0) return;
                if (System.Environment.TickCount64 >= deadline)
                    throw new TimeoutException($"当前会话的 Visualize 离线渲染器在 {timeoutMs / 1000} 秒内未退出，已暂停提交后续帧。");
                foreach (var p in relevant)
                {
                    int remaining = (int)Math.Clamp(deadline - System.Environment.TickCount64, 1, 200);
                    try { p.WaitForExit(remaining); } catch (InvalidOperationException) { }
                }
            }
            finally { foreach (var p in relevant) p.Dispose(); }
        }
    }

    static (int Width, int Height) VerifyVisualPng(string path, int width, int height, double? aspect)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[24], trailer = stackalloc byte[12];
        stream.ReadExactly(header);
        stream.Position = stream.Length - 12;
        stream.ReadExactly(trailer);
        int actualWidth = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
        int actualHeight = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        // With an active SW camera, Visualize fits that camera's immutable aspect
        // inside the requested image rectangle. Do not stretch or crop the output.
        bool fits = aspect is > 0
            ? actualWidth <= width && actualHeight <= height &&
              (actualWidth == width && Math.Abs(actualWidth/aspect.Value - actualHeight) < 1 ||
               actualHeight == height && Math.Abs(actualHeight*aspect.Value - actualWidth) < 1)
            : actualWidth == width && actualHeight == height;
        Need(header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            && header[12..16].SequenceEqual("IHDR"u8) && fits && trailer[4..8].SequenceEqual("IEND"u8),
            $"Visualize 未生成符合视场的完整 PNG。请求 {width}×{height}，实得 {actualWidth}×{actualHeight}。");
        return (actualWidth, actualHeight);
    }

    // The add-in saves every graduated background to the same temporary PNG.
    // GDI+ can keep that file open after Render. Supply an equivalent, job-local
    // backplate and put the original scene settings back even on cancellation.
    object WithVisualBackground(IModelDoc2 model, string folder, Func<bool, object> operation)
    {
        var scene = CurrentScene(model);
        if (scene.BackgroundType != 2) return operation(false);
        var top = scene.BackgroundTopGradientColor;
        var bottom = scene.BackgroundBottomGradientColor;
        var original = scene.BackgroundImage ?? "";
        string plate = Path.Combine(folder, "backplate-" + Guid.NewGuid().ToString("N") + ".png");
        bool created = false, attached = false;
        try
        {
            using (var bitmap = new Bitmap(512, 1024))
            using (var graphics = Graphics.FromImage(bitmap))
            using (var brush = new LinearGradientBrush(new Point(0, 0), new Point(0, 1024),
                ColorTranslator.FromWin32(top), ColorTranslator.FromWin32(bottom)))
            {
                graphics.FillRectangle(brush, 0, 0, bitmap.Width, bitmap.Height);
                using var file = new FileStream(plate, FileMode.CreateNew, FileAccess.Write);
                created = true;
                bitmap.Save(file, ImageFormat.Png);
            }
            Exception? primaryError = null;
            try
            {
                attached = true;
                scene.BackgroundType = 3;
                scene.BackgroundImage = plate;
                Need(scene.Modify() && CurrentScene(model).BackgroundType == 3 &&
                    string.Equals(CurrentScene(model).BackgroundImage, plate, StringComparison.OrdinalIgnoreCase),
                    "未能临时设置渐变背景图片。");
                return operation(true);
            }
            catch (Exception ex)
            {
                primaryError = ex;
                throw;
            }
            finally
            {
                RunCleanup(primaryError, () =>
                {
                    scene = CurrentScene(model);
                    scene.BackgroundImage = original;
                    scene.BackgroundType = 2;
                    if (!SceneColorMatches(scene.BackgroundTopGradientColor, top)) scene.BackgroundTopGradientColor = top;
                    if (!SceneColorMatches(scene.BackgroundBottomGradientColor, bottom)) scene.BackgroundBottomGradientColor = bottom;
                    bool ok = scene.Modify();
                    var check = CurrentScene(model);
                    Need(ok && check.BackgroundType == 2 && (check.BackgroundImage ?? "") == original &&
                        SceneColorMatches(check.BackgroundTopGradientColor, top) &&
                        SceneColorMatches(check.BackgroundBottomGradientColor, bottom),
                        "未能恢复渐变背景。请检查当前配置。");
                    attached = false;
                }, "Visualize 渐变背景恢复失败");
            }
        }
        finally
        {
            if (created && !attached)
            {
                try { File.Delete(plate); }
                catch (Exception ex) { Console.Error.WriteLine($"背景临时图未清理 {plate} {ex.Message}"); }
            }
        }
    }

    object VisualOutput(IModelDoc2 model, IModelView view, object addin, IRenderManager manager,
        string action, string? outputDirectory, int width, int height, int passes, JsonElement? settings, CancellationToken ct)
    {
        var folder = Absolute(outputDirectory ?? throw new ArgumentException("须指定 outputDirectory。"));
        Need(!Directory.Exists(folder) && !File.Exists(folder), "仅允许使用全新输出目录。");
        if (action == "project")
        {
            var grouping = VSettings<VProjectOptions>(settings).Grouping;
            int code = grouping switch { "appearance" => 0, "part" => 1, "none" => 2,
                _ => throw new ArgumentException("grouping 支持 appearance/part/none。") };
            var export = Required<IVisualizer2>(addin, "IVisualizeAddin2").GetAddinManager2();
            Directory.CreateDirectory(folder);
            return WithVisualBackground(model, folder, substituted => {
                var file = Path.Combine(folder, "Visualize.svpj");
                export.SaveWithPartGrouping(file, code);
                var contents = VisualProject.Read(file);
                return new { action, folder, file, grouping, gradientPlate = substituted, contents,
                    bytes = new FileInfo(file).Length };
            });
        }
        Need(width is >= 64 and <= 8192 && height is >= 64 and <= 8192 && passes is >= 1 and <= 4096,
            "分辨率须在 64..8192，passes 须在 1..4096。");
        var animation = action == "animation" ? VSettings<VAnimation>(settings) : null;
        var spec = animation == null ? VSettings<VRenderOptions>(settings) : new VRenderOptions(false, animation.Denoise);
        var options = manager.RenderOptions ?? throw new InvalidOperationException("Visualize 未返回渲染选项。");
        var previous = VisualOptions(options);
        var activeConfig = model.ConfigurationManager.ActiveConfiguration.Name;
        int swPid = App.GetProcessID();
        (int Width, int Height)? size = null;
        string Frame(string name)
        {
            ct.ThrowIfCancellationRequested();
            Need(Same(App.ActiveDoc, model) && model.ConfigurationManager.ActiveConfiguration.Name == activeConfig,
                "活动模型或配置已改变。");
            var preExistingRenderers = SnapshotOfflineRendererPids();
            AwaitVisualRenderer(swPid, preExistingRenderers, ct);
            preExistingRenderers = SnapshotOfflineRendererPids();
            double? aspect = view.Camera?.AspectRatio;
            options.JobName = name;
            options.OutputFolder = folder;
            options.ImageFormat = 3;
            options.Width = width;
            options.Height = height;
            options.TerminationMode = 1;
            options.FrameCount = passes;
            if (spec.Alpha.HasValue) options.IncludeAlpha = spec.Alpha.Value;
            if (spec.Denoise.HasValue) options.DenoiserEnabled = spec.Denoise.Value;
            Need(manager.Render(), "Visualize 未确认渲染，请检查许可与窗口。");
            var dir = Path.Combine(folder, name);
            var file = Path.Combine(dir, name + ".png");
            if (!File.Exists(file))
            {
                string[] found = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.png") : [];
                Need(found.Length == 1, "未能核实本次渲染的 PNG。请检查输出目录。");
                file = found[0];
            }
            AwaitVisualRenderer(swPid, preExistingRenderers, ct);
            var dimensions = VerifyVisualPng(file, width, height, aspect);
            Need(!size.HasValue || dimensions == size.Value, "动画各帧的画幅不一致。");
            size = dimensions;
            return file;
        }
        Exception? primaryError = null;
        try
        {
            if (animation != null) ValidateAnimation(animation, width, height);
            Directory.CreateDirectory(folder);
            return WithVisualBackground(model, folder, substituted => {
                if (animation != null) return RenderAnimation(model, view, folder, animation, substituted, Frame, ct);
                string file = Frame("SW_Render");
                return new { action, folder, accepted = true, gradientPlate = substituted, width = size!.Value.Width,
                    height = size.Value.Height, files = new[] { file } };
            });
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () =>
            {
                var restore = new List<string>();
                foreach (var key in VKeys)
                {
                    try
                    {
                        var p = typeof(IOptions).GetProperty(key)!;
                        if (!Equals(p.GetValue(options), previous[key])) p.SetValue(options, previous[key]);
                        if (!Equals(p.GetValue(options), previous[key])) restore.Add(key);
                    }
                    catch (Exception e) { restore.Add(key + " " + e.Message); }
                }
                Need(restore.Count == 0, "未恢复的渲染设置 " + string.Join(", ", restore));
            }, "Visualize 渲染设置恢复失败");
        }
    }
}
