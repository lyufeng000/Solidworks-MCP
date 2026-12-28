using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
#if !OFFLINE_TESTS
using SolidWorks.Interop.sldworks;
#endif

namespace SolidworksMcp;

internal readonly record struct FlowConstantReadResult(
    bool Success,
    double Value,
    int? Status,
    string? StatusName,
    string? Reason);

internal sealed record FlowUnavailableParameter(
    string Name,
    int Type,
    int? Status,
    string? StatusName,
    int? DependencyType,
    string Reason);

internal sealed record FlowInitialParameterHandle(
    int Type,
    Func<int?> ReadType,
    Func<int?> ReadDependencyType,
    Func<FlowConstantReadResult> TryRead,
    Action<double> Write);

internal readonly record struct FlowAddInAcquireResult(
    object? AddIn,
    bool FreshlyLoaded,
    bool LoadRejected,
    bool LoadSucceeded,
    string? Error);

internal readonly record struct FlowAttachAttemptResult(
    bool Attached,
    bool Fatal,
    object? InteractiveApp,
    string? Error);

internal readonly record struct FlowSessionConnectResult(
    bool Success,
    object? InteractiveApp,
    bool LoadRejected,
    int AttachAttempts,
    string? Error);

internal static partial class FlowNativeComBridge
{
    internal const int FreshlyLoadedAttachAttempts = 12;
    internal const int ExistingAddInAttachAttempts = 3;
    internal const int AttachRetryDelayMs = 250;

    // nikParametersTypes_e, restricted to GlobalInitialConditions. These IDs are
    // not the fwFPAR codes used to query a result field.
    private static readonly Dictionary<int, string> InitialFields = new()
    {
        [9] = "referencePressurePa",
        [10] = "referenceTemperatureK",
        [11] = "velocityX",
        [12] = "velocityY",
        [13] = "velocityZ",
        [94] = "solidTemperatureK",
    };

    internal static string? DescribeParameterManageStatus(int? status) => status switch
    {
        null => null,
        0 => "nikParameterManageValueErrors_NoError",
        1 => "nikParameterManageValueErrors_InvalidDependencyType",
        2 => "nikParameterManageValueErrors_ErrorUnknown",
        3 => "nikParameterManageValueErrors_InvalidEquation",
        4 => "nikParameterManageValueErrors_InvalidValue",
        5 => "nikParameterManageValueErrors_NotSupportedByParent",
        _ => $"nikParameterManageValueErrors_{status.Value}",
    };

    internal static string DescribeDependencyType(int dependencyType) => dependencyType switch
    {
        0 => "nikParameterDependencyTypes_Unknown",
        1 => "nikParameterDependencyTypes_Constant",
        2 => "nikParameterDependencyTypes_TimeTable",
        3 => "nikParameterDependencyTypes_Formula",
        4 => "nikParameterDependencyTypes_XTable",
        5 => "nikParameterDependencyTypes_YTable",
        6 => "nikParameterDependencyTypes_ZTable",
        7 => "nikParameterDependencyTypes_RTable",
        8 => "nikParameterDependencyTypes_PhiTable",
        9 => "nikParameterDependencyTypes_ThetaTable",
        _ => $"nikParameterDependencyTypes_{dependencyType}",
    };

    internal static int? TryToInt32(object? raw)
    {
        if (raw is null) return null;
        if (raw is int i) return i;
        if (raw is Enum e) return Convert.ToInt32(e, CultureInfo.InvariantCulture);
        if (raw is sbyte or byte or short or ushort or uint or long or ulong)
        {
            try { return Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
            catch { return null; }
        }
        return null;
    }

    internal static double? TryToFiniteDouble(object? raw)
    {
        if (raw is not IConvertible c)
            return null;
        try
        {
            var value = c.ToDouble(CultureInfo.InvariantCulture);
            return double.IsFinite(value) ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsFatalRpcException(Exception ex)
    {
        const int RpcServerUnavailable = unchecked((int)0x800706BA);
        const int RpcCallFailed = unchecked((int)0x800706BE);
        const int RpcCallFailedDne = unchecked((int)0x800706BF);
        const int RpcDisconnected = unchecked((int)0x80010108);
        const int RpcServerFault = unchecked((int)0x80010105);
        return ex.HResult is RpcServerUnavailable or RpcCallFailed or RpcCallFailedDne or RpcDisconnected or RpcServerFault;
    }

    internal static FlowConstantReadResult EvaluateConstantRead(object? rawStatus, object? rawValue)
    {
        var statusCode = TryToInt32(rawStatus);
        var statusName = DescribeParameterManageStatus(statusCode);
        if (statusCode != 0)
        {
            var suffix = statusName is not null ? $" ({statusName})" : "";
            return new FlowConstantReadResult(
                false,
                double.NaN,
                statusCode,
                statusName,
                $"Flow GetValue 返回状态 {rawStatus ?? "null"}{suffix}");
        }

        if (rawValue is not double value || !double.IsFinite(value))
        {
            return new FlowConstantReadResult(
                false,
                double.NaN,
                statusCode,
                statusName,
                $"Flow GetValue 返回非有限值 ({rawValue ?? "null"})");
        }

        return new FlowConstantReadResult(true, value, 0, statusName, null);
    }

    internal static FlowConstantReadResult TryReadConstant(object parameter)
    {
        try
        {
            var args = new object[] { double.NaN };
            var modifier = new ParameterModifier(1);
            modifier[0] = true;
            var rawStatus = parameter.GetType().InvokeMember(
                "GetValue",
                BindingFlags.InvokeMethod,
                null,
                parameter,
                args,
                [modifier],
                CultureInfo.InvariantCulture,
                null);
            return EvaluateConstantRead(rawStatus, args[0]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            if (IsFatalRpcException(ex.InnerException)) throw ex.InnerException;
            return new FlowConstantReadResult(
                false,
                double.NaN,
                null,
                null,
                $"Flow GetValue 异常：{ex.InnerException.Message} (0x{ex.InnerException.HResult:X8})");
        }
        catch (COMException ex)
        {
            if (IsFatalRpcException(ex)) throw;
            return new FlowConstantReadResult(
                false,
                double.NaN,
                null,
                null,
                $"Flow GetValue 异常：{ex.Message} (0x{ex.HResult:X8})");
        }
    }

    private static double ReadConstantOrThrow(string key, Func<FlowConstantReadResult> tryRead)
    {
        var result = tryRead();
        if (!result.Success)
        {
            var statusLabel = result.Status.HasValue
                ? $"{result.Status.Value}" + (result.StatusName is not null ? $" ({result.StatusName})" : "")
                : "unknown";
            throw new InvalidOperationException(
                $"Flow GetValue({key}) 失败，状态 {statusLabel}：{result.Reason}。");
        }
        return result.Value;
    }

    internal static void CollectInitialParameters(
        IEnumerable<FlowInitialParameterHandle> enumerated,
        Dictionary<string, NativeSettings.Setting> settings,
        Dictionary<string, FlowUnavailableParameter> unavailable)
    {
        var seen = new HashSet<int>();
        int count = 0;
        foreach (var item in enumerated)
        {
            if (count++ >= 512)
                throw new InvalidOperationException("Flow 初始条件枚举未终止。");

            int type = item.Type;
            if (!InitialFields.TryGetValue(type, out var key))
                continue;

            if (!seen.Add(type))
            {
                settings.Remove(key);
                unavailable[key] = new FlowUnavailableParameter(
                    key,
                    type,
                    null,
                    null,
                    null,
                    $"Flow 初始条件枚举包含重复参数类型 {type}（{key}），已拒绝读写。");
                continue;
            }

            int? dependencyType = item.ReadDependencyType();
            if (dependencyType != 1) // nikParameterDependencyTypes_Constant
            {
                var depLabel = dependencyType.HasValue
                    ? $"{dependencyType.Value} ({DescribeDependencyType(dependencyType.Value)})"
                    : "null";
                unavailable[key] = new FlowUnavailableParameter(
                    key,
                    type,
                    null,
                    null,
                    dependencyType,
                    $"参数 {key}（type={type}）的 DependencyType={depLabel}，仅支持常量（Constant=1）。");
                continue;
            }

            var probe = item.TryRead();
            if (!probe.Success)
            {
                unavailable[key] = new FlowUnavailableParameter(
                    key,
                    type,
                    probe.Status,
                    probe.StatusName,
                    1,
                    probe.Reason ?? $"Flow GetValue({key}) 不可读。");
                continue;
            }

            settings.Add(key, new(() =>
            {
                if (item.ReadDependencyType() != 1 || item.ReadType() != type)
                    throw new InvalidOperationException($"{key} 不再是同一常量。");
                return ReadConstantOrThrow(key, item.TryRead);
            }, value => item.Write((double)value)));
        }
    }

    internal static Dictionary<string, object> ApplyOrReadNativeParameters(
        Dictionary<string, NativeSettings.Setting> settings,
        IReadOnlyDictionary<string, FlowUnavailableParameter> unavailable,
        string expectedUuid,
        string expectedConfiguration,
        JsonElement? request,
        Action checkTarget)
    {
        if (request is JsonElement patch)
        {
            var args = NativeSettings.Fields(patch, "uuid", "configuration", "changes");
            if (args["uuid"].GetString() != expectedUuid || args["configuration"].GetString() != expectedConfiguration)
                throw new InvalidOperationException("工程 UUID 或配置与读取时不符。");

            var requestedChanges = NativeSettings.Fields(args["changes"]);
            foreach (var key in requestedChanges.Keys)
            {
                if (unavailable.TryGetValue(key, out var blocked))
                {
                    var statusPart = blocked.Status.HasValue
                        ? $"，status={blocked.Status.Value}" + (blocked.StatusName is not null ? $" ({blocked.StatusName})" : "")
                        : "";
                    throw new InvalidOperationException(
                        $"原生字段 {blocked.Name}（type={blocked.Type}{statusPart}）当前不可用，拒绝写入：{blocked.Reason}");
                }
            }

            return NativeSettings.Apply(settings, args["changes"], checkTarget);
        }

        var values = settings.ToDictionary(p => p.Key, p => p.Value.Read());
        checkTarget();
        return values;
    }

    internal static object LoadResultHandler(
        object? reader,
        Func<object, object?> invokeLoadLastResults,
        Func<object, bool> isValidHandler,
        Action<object>? trackObject = null)
    {
        if (reader is null || !isValidHandler(reader))
            throw new InvalidOperationException("Flow CreateResultHandler 未返回有效的结果句柄。");

        object? returned;
        try
        {
            returned = invokeLoadLastResults(reader);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw new InvalidOperationException($"Flow LoadLastResults 失败：{ex.InnerException.Message}", ex.InnerException);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Flow LoadLastResults 失败：{ex.Message}", ex);
        }

        if (returned is null)
            return reader;

        if (!isValidHandler(returned))
            throw new InvalidOperationException($"Flow LoadLastResults 返回了无效的结果对象（类型：{returned.GetType().Name}）。");

        if (!ReferenceEquals(returned, reader))
            trackObject?.Invoke(returned);

        return returned;
    }

    internal static FlowSessionConnectResult AcquireAndAttachWithRetry(
        Func<FlowAddInAcquireResult> acquireAddIn,
        Func<(bool Ready, string? Error)> initNikApi,
        Func<FlowAttachAttemptResult> tryAttachOnce,
        int freshlyLoadedMaxAttempts = FreshlyLoadedAttachAttempts,
        int existingAddInMaxAttempts = ExistingAddInAttachAttempts,
        int retryDelayMs = AttachRetryDelayMs,
        Action<int>? sleep = null)
    {
        var addIn = acquireAddIn();
        if (addIn.AddIn is null && addIn.LoadRejected && !addIn.LoadSucceeded)
        {
            return new FlowSessionConnectResult(
                false,
                null,
                LoadRejected: true,
                AttachAttempts: 0,
                Error: addIn.Error ?? "Flow Simulation 插件加载失败。");
        }

        var (apiReady, apiError) = initNikApi();
        if (!apiReady)
        {
            return new FlowSessionConnectResult(
                false,
                null,
                addIn.LoadRejected,
                AttachAttempts: 0,
                Error: CombineDiagnostics(addIn.Error, apiError ?? "NIKCommonApi2 初始化失败。"));
        }

        int maxAttempts = Math.Max(1, addIn.FreshlyLoaded ? freshlyLoadedMaxAttempts : existingAddInMaxAttempts);
        var wait = sleep ?? Thread.Sleep;
        string? lastAttachError = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var res = tryAttachOnce();
            if (res.Attached && res.InteractiveApp is not null)
            {
                return new FlowSessionConnectResult(
                    true,
                    res.InteractiveApp,
                    LoadRejected: false,
                    AttachAttempts: attempt,
                    Error: null);
            }

            lastAttachError = res.Error;
            if (res.Fatal)
            {
                return new FlowSessionConnectResult(
                    false,
                    null,
                    addIn.LoadRejected,
                    AttachAttempts: attempt,
                    Error: CombineDiagnostics(addIn.Error, lastAttachError));
            }

            if (attempt < maxAttempts && retryDelayMs > 0)
                wait(retryDelayMs);
        }

        var retryNote = maxAttempts > 1 ? $"（共尝试附加 {maxAttempts} 次）" : "";
        return new FlowSessionConnectResult(
            false,
            null,
            addIn.LoadRejected,
            AttachAttempts: maxAttempts,
            Error: CombineDiagnostics(
                addIn.Error,
                (lastAttachError ?? "NIKCommonApi2.Attach2RunningObject 未能附加到正在运行的 Flow Simulation 会话") + retryNote));
    }

    internal static string CombineDiagnostics(params string?[] parts) =>
        string.Join(" | ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        nint processHandle,
        int processInformationClass,
        nint processInformation,
        int processInformationLength,
        out int returnLength);

    internal static string? TryGetProcessCommandLine(int pid)
    {
        if (!OperatingSystem.IsWindows() || pid <= 0)
            return null;

        nint handle = 0;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == 0)
                return null;

            _ = NtQueryInformationProcess(handle, ProcessCommandLineInformation, 0, 0, out int required);
            if (required <= Marshal.SizeOf<NativeUnicodeString>() || required > 131072)
                return null;

            nint buffer = Marshal.AllocHGlobal(required);
            try
            {
                int status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, required, out _);
                if (status != 0)
                    return null;

                var us = Marshal.PtrToStructure<NativeUnicodeString>(buffer);
                if (us.Length == 0 || us.Buffer == 0)
                    return string.Empty;

                long offset = us.Buffer - buffer;
                if (offset < 0 || offset + us.Length > required)
                    return null;

                return Marshal.PtrToStringUni(us.Buffer, us.Length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (handle != 0)
                CloseHandle(handle);
        }
    }

    internal static bool IsComAutomationCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return false;

        static bool IsSeparator(char c) => char.IsWhiteSpace(c) || c == '\0';

        int i = 0;
        int n = commandLine.Length;
        int argIndex = 0;
        while (i < n)
        {
            while (i < n && IsSeparator(commandLine[i])) i++;
            if (i >= n) break;

            bool quoted = false;
            int start = i;
            bool inQuotes = false;
            while (i < n && (inQuotes || !IsSeparator(commandLine[i])))
            {
                if (commandLine[i] == '"')
                {
                    quoted = true;
                    inQuotes = !inQuotes;
                }
                i++;
            }

            if (argIndex > 0 && !quoted)
            {
                var token = commandLine.AsSpan(start, i - start);
                // SOLIDWORKS 在打开文档时会原地将 PEB 命令行里的 `-Embedding` 前缀 `-` 改写为空格（变为 `  Embedding`）。
                if (token.Equals("/Automation", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("-Automation", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("Automation", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("/Embedding", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("-Embedding", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("Embedding", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            argIndex++;
        }

        return false;
    }

    internal static string BuildAutomationModeDiagnostic(int pid) =>
        $"SOLIDWORKS 进程 PID={pid} 当前处于 COM 嵌入/自动化启动模式（-Embedding / /Automation），SOLIDWORKS Flow Simulation 插件（FW03.dll）不支持在该模式下注册原生 ROT，且在已有打开文档时动态调用 LoadAddIn 会触发访问冲突崩溃（FW03.dll 0xC0000005）；已拦截动态加载以保护会话安全。请以常规方式启动 SLDWORKS.exe 后再连接并执行原生 Flow 操作。";

    internal static string BuildUnknownCommandLineDiagnostic(int pid) =>
        $"无法读取 SOLIDWORKS 进程 PID={pid} 的启动命令行（常见原因：SOLIDWORKS 以管理员权限运行而当前客户端为普通权限，导致权限隔离无法确认是否为 -Embedding / /Automation 模式）。为防止动态调用 LoadAddIn(FW03.dll) 触发访问冲突闪退（0xC0000005），已拒绝冒险自动加载 Flow Simulation 插件。请保持权限一致，或在 SOLIDWORKS 内预先勾选启用 Flow Simulation 插件后重试。";

    internal static FlowAddInAcquireResult? EvaluateAutomationLoadGuard(int pid, string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return new FlowAddInAcquireResult(
                null,
                FreshlyLoaded: false,
                LoadRejected: true,
                LoadSucceeded: false,
                Error: BuildUnknownCommandLineDiagnostic(pid));
        }

        return IsComAutomationCommandLine(commandLine)
            ? new FlowAddInAcquireResult(
                null,
                FreshlyLoaded: false,
                LoadRejected: true,
                LoadSucceeded: false,
                Error: BuildAutomationModeDiagnostic(pid))
            : null;
    }

#if !OFFLINE_TESTS
    internal static object Parameters(ISldWorks app, IModelDoc2 doc, string? name, JsonElement? request,
        Func<string, string, int>? loadAddIn = null)
    {
        var path = doc.GetPathName();
        if (string.IsNullOrWhiteSpace(path) || !SwWorker.Same(app.ActiveDoc, doc))
            throw new InvalidOperationException("需要已保存的活动文档。");
        int pid = app.GetProcessID();
        string configuration = doc.ConfigurationManager.ActiveConfiguration.Name;
        var rcws = new List<object>();
        object? nik = null;
        bool loaded = false;
        try
        {
            if (!TryEnsureAndAttachNikBaseApi(app, pid, rcws, out nik, out loaded, out var ia, out var error, loadAddIn) || ia == null)
                throw new InvalidOperationException($"Flow Simulation 附加失败。{error}");

            object Get(object target, string member, params object[] args) =>
                InvokeCom(target, member, rcws, args) ?? throw new InvalidOperationException($"无法读取 Flow {member}。");

            object ActiveProject()
            {
                if (!Equals(Get(ia, "ProcessID"), pid) || !SwWorker.Same(app.ActiveDoc, doc) ||
                    doc.ConfigurationManager.ActiveConfiguration.Name != configuration ||
                    !string.Equals(doc.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("SOLIDWORKS 进程、活动文档或配置已变化。");
                var md = Get(ia, "ActiveDocument");
                if (Get(md, "GetPathName") is not string full ||
                    !string.Equals(Path.GetFullPath(full), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
                    !Equals(Get(Get(md, "ActiveConfiguration"), "Name"), configuration))
                    throw new InvalidOperationException("Flow 文档或配置不匹配。");
                return Get(md, "GetActiveProject");
            }

            var project = ActiveProject();
            var projectName = (string)Get(project, "Name");
            var uuid = (string)Get(project, "UUID");
            if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(projectName) ||
                ((name != null || request.HasValue) && name != projectName))
                throw new InvalidOperationException("Flow 工程名或 UUID 不匹配。");

            void CheckTarget()
            {
                var active = ActiveProject();
                if (!Equals(Get(active, "Name"), projectName) || !Equals(Get(active, "UUID"), uuid))
                    throw new InvalidOperationException("活动 Flow 工程已变化。");
            }

            var settings = new Dictionary<string, NativeSettings.Setting>();
            void Flag(string key, string property)
            {
                settings.Add(key, new(() =>
                {
                    var raw = Get(project, property);
                    if (raw is not bool flagValue)
                        throw new InvalidOperationException($"Flow {property} 返回非布尔值：{raw}。");
                    return flagValue;
                }, value =>
                {
                    try
                    {
                        project.GetType().InvokeMember(property, BindingFlags.SetProperty, null,
                            project, [value], CultureInfo.InvariantCulture);
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is not null)
                    {
                        throw new InvalidOperationException($"Flow 写入 {property} 失败：{ex.InnerException.Message}", ex.InnerException);
                    }
                }));
            }
            Flag("heatConduction", "EnableHeatTransferInSolids");
            Flag("radiation", "EnableRadiation");
            Flag("gravity", "EnableGravitation");

            var initial = Get(project, "GlobalInitialConditions");
            var feature = Get(initial, "GetInterface", "IParametrizedFeature");
            var items = Get(feature, "EnumParameters");
            TryVoid(items, "Reset");

            IEnumerable<FlowInitialParameterHandle> EnumerateInitialParameters()
            {
                for (int i = 0; ; i++)
                {
                    if (i >= 512)
                        throw new InvalidOperationException("Flow 初始条件枚举未终止。");

                    object? parameter;
                    try
                    {
                        parameter = items.GetType().InvokeMember("Next", BindingFlags.InvokeMethod, null, items, null);
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is not null)
                    {
                        throw new InvalidOperationException($"Flow 枚举初始条件参数失败：{ex.InnerException.Message}", ex.InnerException);
                    }
                    if (parameter == null)
                        yield break;

                    TrackRcw(rcws, parameter);
                    int type = TryToInt32(Get(parameter, "Type"))
                        ?? throw new InvalidOperationException("Flow 初始条件参数 Type 无效。");
                    var fieldName = InitialFields.TryGetValue(type, out var mapped) ? mapped : $"type_{type}";
                    var captured = parameter;

                    yield return new FlowInitialParameterHandle(
                        type,
                        () => TryToInt32(Get(captured, "Type")),
                        () => TryToInt32(Get(captured, "DependencyType")),
                        () => TryReadConstant(captured),
                        value =>
                        {
                            object? status;
                            try
                            {
                                status = captured.GetType().InvokeMember(
                                    "SetValue",
                                    BindingFlags.InvokeMethod,
                                    null,
                                    captured,
                                    [value],
                                    CultureInfo.InvariantCulture);
                            }
                            catch (TargetInvocationException ex) when (ex.InnerException is not null)
                            {
                                throw new InvalidOperationException(
                                    $"Flow SetValue({fieldName}) 异常：{ex.InnerException.Message}", ex.InnerException);
                            }

                            var statusCode = TryToInt32(status);
                            if (statusCode != 0)
                            {
                                var statusName = DescribeParameterManageStatus(statusCode);
                                var suffix = statusName is not null ? $" ({statusName})" : "";
                                throw new InvalidOperationException(
                                    $"Flow SetValue({fieldName}) 失败，状态 {status ?? "null"}{suffix}。");
                            }
                        });
                }
            }

            var unavailable = new Dictionary<string, FlowUnavailableParameter>(StringComparer.Ordinal);
            CollectInitialParameters(EnumerateInitialParameters(), settings, unavailable);

            var values = ApplyOrReadNativeParameters(settings, unavailable, uuid, configuration, request, CheckTarget);
            var unavailableParameters = unavailable.Values.OrderBy(u => u.Type).ToArray();

            return new
            {
                pid,
                path,
                configuration,
                projectName,
                uuid,
                values,
                unavailableParameters,
                verified = true,
                synchronized = request.HasValue,
                saved = false,
                solved = false,
            };
        }
        finally
        {
            CleanupNativeSession(null, false, null, false, nik, loaded, rcws);
        }
    }
#endif
}
