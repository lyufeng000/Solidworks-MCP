using System.Runtime.ExceptionServices;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    int eventSoundsSuppressed;
    void RestoreEventSounds(SolidWorks.Interop.sldworks.ISldWorks target)
    {
        if (Volatile.Read(ref eventSoundsSuppressed) == 0) return;
        int option = (int)swUserPreferenceToggle_e.swEnableSoundsForSolidWorksEvents;
        target.SetUserPreferenceToggle(option, true);
        Need(target.GetUserPreferenceToggle(option), "无法恢复 SOLIDWORKS 原事件声音设置，请核对系统选项。");
        Volatile.Write(ref eventSoundsSuppressed, 0);
    }
    T WithoutEventSounds<T>(Func<T> action)
    {
        var target = app;
        if (target == null) return action();
        int option = (int)swUserPreferenceToggle_e.swEnableSoundsForSolidWorksEvents;
        RestoreEventSounds(target);
        bool enabled = target.GetUserPreferenceToggle(option);
        if (!enabled) return action();
        T result = default!; Exception? failure = null;
        try
        {
            target.SetUserPreferenceToggle(option, false);
            Volatile.Write(ref eventSoundsSuppressed, 1);
            Need(!target.GetUserPreferenceToggle(option), "无法临时关闭 SOLIDWORKS 事件声音，操作未开始。");
            result = action();
        }
        catch (Exception e) { failure = e; }
        try
        {
            RestoreEventSounds(target);
        }
        catch (Exception restore)
        {
            throw new AggregateException("操作结束后恢复事件声音设置失败；操作可能已完成，禁止盲目重试。",
                failure == null ? [restore] : [failure, restore]);
        }

        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        return result;
    }
}
