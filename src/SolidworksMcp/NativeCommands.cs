using System.Collections.Concurrent;

namespace SolidworksMcp;

/// <summary>
/// Controlled whitelist of SOLIDWORKS <c>swCommands_e</c> commands used by this server.
/// Arbitrary numeric command IDs or client-supplied command strings are strictly forbidden.
/// </summary>
public enum SwKnownCommand
{
    SimulationStd,
    SimulationPro,
    SimulationPremium,
    SimulationDesigner
}

internal static class SwCommandWhitelist
{
    internal sealed record CommandSpec(
        SwKnownCommand Command,
        string SwCommandsEnumName,
        int Sw2026DefaultId);

    // Verified against SOLIDWORKS 2026 SP5.2 SolidWorks.Interop.swcommands.dll (swCommands_e).
    static readonly IReadOnlyDictionary<SwKnownCommand, CommandSpec> Specs = new Dictionary<SwKnownCommand, CommandSpec>
    {
        [SwKnownCommand.SimulationStd] = new(SwKnownCommand.SimulationStd, "swCommands_SimulationStd", 3433),
        [SwKnownCommand.SimulationPro] = new(SwKnownCommand.SimulationPro, "swCommands_SimulationPro", 3434),
        [SwKnownCommand.SimulationPremium] = new(SwKnownCommand.SimulationPremium, "swCommands_SimulationPremium", 3435),
        [SwKnownCommand.SimulationDesigner] = new(SwKnownCommand.SimulationDesigner, "swCommands_SimulationDesigner", 3527),
    };

    static readonly ConcurrentDictionary<(Type? EnumType, SwKnownCommand Command), int> ResolvedCache = new();

    internal static IReadOnlyCollection<SwKnownCommand> AllKnownCommands => Specs.Keys.ToArray();

    internal static bool IsKnown(SwKnownCommand command) => Specs.ContainsKey(command);

    /// <summary>
    /// Strict whitelist name parser: rejects raw numeric IDs and unknown/unlisted command names.
    /// </summary>
    internal static bool TryParseKnownCommand(string? name, out SwKnownCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        if (trimmed.Length == 0 || char.IsDigit(trimmed[0]) || trimmed[0] is '+' or '-')
            return false;
        return Enum.TryParse(trimmed, ignoreCase: true, out command) && Specs.ContainsKey(command);
    }

    internal static bool TryResolveKnownCommandId(SwKnownCommand command, out int commandId, Type? swCommandsEnumType = null)
    {
        if (!Specs.TryGetValue(command, out var spec))
        {
            commandId = 0;
            return false;
        }

        commandId = ResolvedCache.GetOrAdd((swCommandsEnumType, command), static key =>
        {
            var s = Specs[key.Command];
            if (key.EnumType != null && key.EnumType.IsEnum
                && Enum.TryParse(key.EnumType, s.SwCommandsEnumName, ignoreCase: true, out var parsed)
                && parsed != null)
            {
                return Convert.ToInt32(parsed);
            }
            return s.Sw2026DefaultId;
        });
        return true;
    }

    internal static void ClearCacheForTests() => ResolvedCache.Clear();
}

#if !OFFLINE_TESTS
public sealed partial class SwWorker
{
    static bool WindowOf(nint handle, int pid)
    {
        GetWindowThreadProcessId(handle, out uint owner);
        return handle != 0 && owner == pid;
    }

    internal bool TryResolveKnownCommandId(SwKnownCommand command, out int commandId) =>
        TryResolveKnownCommandId(catalog, command, out commandId);

    internal static bool TryResolveKnownCommandId(ApiCatalog? apiCatalog, SwKnownCommand command, out int commandId)
    {
        Type? swCommandsEnum = null;
        apiCatalog?.Enums.TryGetValue("swCommands_e", out swCommandsEnum);
        return SwCommandWhitelist.TryResolveKnownCommandId(command, out commandId, swCommandsEnum);
    }

    internal bool RunKnownCommand(SwKnownCommand cmd)
    {
        var sw = App;
        Need(TryResolveKnownCommandId(cmd, out int commandId),
            $"命令 {cmd} 不在受控白名单内或无法解析命令 ID。");
        var frameObj = sw.IFrameObject();
        nint frame = frameObj != null ? (nint)frameObj.GetHWndx64() : 0;
        Need(frame != 0 && WindowOf(frame, sw.GetProcessID()) && IsWindowEnabled(frame),
            "SOLIDWORKS 主窗口当前不可操作，已拒绝执行原生命令。");
        Need(RunningCommandInfo(sw) == null, "SOLIDWORKS 当前有正在运行的命令，已拒绝并发执行新命令。");
        Need(sw.IsCommandEnabled(commandId), $"SOLIDWORKS 命令 {cmd}（ID={commandId}）当前未启用。");
        return sw.RunCommand(commandId, "");
    }

}
#endif
