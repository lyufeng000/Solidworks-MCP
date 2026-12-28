using System.Diagnostics;
using Environment = System.Environment;
using System.Globalization;
using System.Runtime.CompilerServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swmotionstudy;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record VAnimation(string Mode = "turntable", int Frames = 12, int Fps = 24, bool Video = false,
        double? AngleDeg = null, string? StudyName = null, double? StartSec = null, double? EndSec = null,
        bool? Denoise = null, int? CameraId = null, double[]? Axis = null);

    static string VisualEncoder()
    {
        // Do not search the current directory or accept executable paths in the request.
        string[] candidates = [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "ffmpeg.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin", "ffmpeg.exe")
        ];
        return candidates.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("未找到 WinGet 或 Program Files 安装的 FFmpeg。可用 video=false 输出 PNG 序列。");
    }

    static void ValidateAnimation(VAnimation spec, int width, int height)
    {
        Need(spec.Mode is "turntable" or "motion" or "orbit" && spec.Frames is >= 2 and <= 1800 && spec.Fps is >= 1 and <= 120,
            "动画支持 turntable/orbit/motion，frames=2..1800，fps=1..120。");
        Need(spec.Axis == null || spec.Mode == "orbit", "仅 orbit 支持 axis。");
        if (spec.Mode is "turntable" or "orbit")
            Need(spec.StartSec == null && spec.EndSec == null && spec.StudyName == null &&
                Math.Abs(spec.AngleDeg ?? 360) is > 0 and <= 360, "转台只接受 0 < |angleDeg| ≤ 360。");
        else Need(spec.AngleDeg == null && !string.IsNullOrWhiteSpace(spec.StudyName), "motion 需要活动的 studyName。");
        if (spec.Video)
        {
            Need(width % 2 == 0 && height % 2 == 0, "MP4 需要偶数宽高。");
            VisualEncoder();
        }
    }

    static string EncodeAnimation(string folder, int fps, int count, CancellationToken ct)
    {
        var start = new ProcessStartInfo(VisualEncoder()) {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-n",
            "-framerate", fps.ToString(CultureInfo.InvariantCulture), "-start_number", "0", "-i", "frames/%06d.png",
            "-frames:v", count.ToString(CultureInfo.InvariantCulture), "-an", "-c:v", "libx264", "-crf", "16",
            "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "animation.mp4" }) start.ArgumentList.Add(arg);
        int timeoutSeconds = Math.Clamp(60 + count * 2, 120, 3600);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 FFmpeg。");
        var errors = process.StandardError.ReadToEndAsync();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            process.WaitForExitAsync(timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { process.WaitForExit(3000); } catch { }
            if (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                throw new TimeoutException($"FFmpeg 编码超过内部上限 {timeoutSeconds} 秒，已终止进程树并保留 PNG。");
            throw;
        }
        string video = Path.Combine(folder, "animation.mp4");
        Need(process.ExitCode == 0 && File.Exists(video) && new FileInfo(video).Length > 0,
            "FFmpeg 未完成编码。已保留 PNG。" + errors.GetAwaiter().GetResult());
        return video;
    }

    sealed record MotionAnimationSession(
        double FromSec,
        double EndSec,
        double InitialTimeSec,
        Action<double> SetTime,
        Func<double> GetTime);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static MotionAnimationSession PrepareMotionAnimationSession(IModelDoc2 doc, VAnimation spec)
    {
        Need(doc is IAssemblyDoc, "运动算例需要装配体。");
        var mgr = Required<IMotionStudyManager>(doc.Extension.GetMotionStudyManager(), "运动算例管理器");
        var study = MotionFindStudy(mgr, spec.StudyName!);
        Need(study.IsActive && !study.IsPlaying, "请先激活算例，并暂停播放。");
        if (study.GetResults(study.StudyType) is IMotionStudyResults results)
            Need(!results.IsOutOfDate(), "运动算例已过期。请先调用 sw_motion_run。");
        double from = spec.StartSec ?? 0;
        double end = spec.EndSec ?? study.GetDuration();
        double initialTime = study.GetTime();
        Need(0 <= from && from < end && end <= study.GetDuration(), "动画时间区间超出当前算例。");
        return new MotionAnimationSession(from, end, initialTime, t => study.SetTime(t), () => study.GetTime());
    }

    object RenderAnimation(IModelDoc2 doc, IModelView view, string folder, VAnimation spec, bool plate,
        Func<string, string> render, CancellationToken ct)
    {
        MotionAnimationSession? motion = null;
        if (spec.Mode == "motion")
        {
            Need(catalog.Interfaces.ContainsKey("IMotionStudy"),
                "未加载 SolidWorks.Interop.swmotionstudy.dll；请确认本机已安装 SOLIDWORKS Motion 接口库。");
            EnsureMotionInterop();
            motion = PrepareMotionAnimationSession(doc, spec);
        }
        else if (spec.Mode == "turntable") Need(view.Camera == null, "转台需要普通视图。请先用 camera 的 active=false 退出相机。");
        var math = Required<IMathUtility>(App.GetMathUtility(), "GetMathUtility");
        var rotation = (double[])view.Orientation3.ArrayData;
        var translation = (double[])view.Translation3.ArrayData;
        double scale = view.Scale2;
        int? camera = view.Camera?.ID;
        bool orbit = spec.Mode == "orbit";
        Need(spec.CameraId == null || camera == spec.CameraId, "指定的 cameraId 不是活动相机。");
        var cam = view.Camera;
        var position = cam == null ? null : VPosition(cam);
        var target = cam == null ? null : VTarget(cam);
        var locked = cam?.LockCameraPosition ?? false;
        double[] axis = [];
        if (orbit)
        {
            Need(cam != null && target != null && position != null && cam.PositionType == 1 &&
                !cam.TargetPointBySelection && cam.GetPositionEntity(out _, out _) == null && !cam.RotationRollBySelection,
                "orbit 需要活动的自由定位相机，不能绑定目标或方向实体。");
            Need(InspGeo.TryNormalize(VVector(spec.Axis ?? [0,1,0]),out axis) &&
                InspGeo.VecLen(InspGeo.VecCross(axis, Difference(position!, target!))) > 1e-5,
                "旋转轴需要有效方向，且不能与相机视线平行。");
        }

        void UseCamera(double[]? desired, bool move)
        {
            if (!camera.HasValue) return;
            var ext = doc.Extension;
            Need(camera.Value < ext.GetCameraCount(), "算例当前帧缺少活动相机。请在创建算例前设置相机。");
            var actual = Required<ICamera>(ext.GetCameraById(camera.Value), "当前帧相机");
            Need(actual.ID == camera && VNear(VTarget(actual),target), "相机标识已改变。");
            if (move)
            {
                Exception? camPrimary = null;
                try
                {
                    actual.LockCameraPosition = false;
                    actual.SetPositionCartesian(Mm(desired![0]), Mm(desired[1]), Mm(desired[2]));
                }
                catch (Exception ex)
                {
                    camPrimary = ex;
                    throw;
                }
                finally
                {
                    RunCleanup(camPrimary, () => actual.LockCameraPosition = locked, "恢复相机锁定状态失败");
                }
            }
            // SetTime can turn off the camera and switch the exporter to viewport auto-fit.
            // Reapply it explicitly, even if the previous COM view is still alive.
            if (move || view.Camera?.ID != camera) view.Camera = (Camera)actual;
            doc.GraphicsRedraw2();
            Need(view.Camera?.ID == camera && VNear(VPosition(actual), desired) && VNear(VTarget(actual), target)
                && actual.LockCameraPosition == locked, "活动相机位置或目标已改变。无法保证固定取景。");
        }
        double span = spec.AngleDeg ?? 360;
        var frames = Path.Combine(folder, "frames");
        Directory.CreateDirectory(frames);
        var files = new string[spec.Frames];
        var samples = new double[spec.Frames];
        void Reset()
        {
            view.Orientation3 = (MathTransform)math.CreateTransform(rotation);
            view.Scale2 = scale;
            view.Translation3 = (MathVector)math.CreateVector(translation);
        }
        void At(double time)
        {
            motion!.SetTime(time);
            UseCamera(position, false);
            Need(VNear(motion.GetTime(), time), "运动算例未到达指定时间。");
        }
        Exception? primaryError = null;
        try
        {
            for (int i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                Need(Same(doc, App.ActiveDoc), "活动文档已变化。");
                if (motion != null)
                {
                    samples[i] = motion.FromSec + (motion.EndSec - motion.FromSec) * i / (files.Length - 1);
                    At(samples[i]);
                }
                else
                {
                    // Reset before each frame to avoid drift. A full turn omits its duplicate end frame.
                    samples[i] = span*i/(Math.Abs(span) == 360 ? files.Length : files.Length-1);
                    double angle = samples[i]*Math.PI/180;
                    if (orbit) UseCamera(RotatePointAroundAxis(position!, target!, axis, angle), true);
                    else
                    {
                        Reset();
                        if (i > 0) view.RotateAboutCenter(0, angle);
                    }
                }
                doc.GraphicsRedraw2();
                var name = i.ToString("D6", CultureInfo.InvariantCulture);
                string file = render("SW_" + name);
                files[i] = Path.Combine(frames, name + ".png");
                File.Move(file, files[i], false);
                string dir = Path.GetDirectoryName(file)!;
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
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
                if (motion != null) At(motion.InitialTimeSec);
                if (orbit) UseCamera(position, true);
                if (!camera.HasValue)
                {
                    if (view.Camera != null) view.Camera = null;
                    Reset();
                }
                doc.GraphicsRedraw2();
                Need(view.Camera?.ID == camera && (camera.HasValue ||
                    VNear(rotation, (double[])view.Orientation3.ArrayData) &&
                    VNear(translation, (double[])view.Translation3.ArrayData) && VNear(scale, view.Scale2)),
                    "未确认原视角已恢复。请检查当前视图。");
            }, "Visualize 动画视角/时间状态恢复失败");
        }
        string? video = spec.Video ? EncodeAnimation(folder, spec.Fps, files.Length, ct) : null;
        return new { action = "animation", folder, accepted = true, spec.Mode, spec.StudyName, spec.Fps,
            cameraId = camera, axis = orbit ? axis : null, sampleUnit = motion == null ? "deg" : "s", samples, files, video, gradientPlate = plate, restored = true };
    }
}
