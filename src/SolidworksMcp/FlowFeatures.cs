using SolidWorks.Interop.sldworks;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    internal object FlowFeature(string document, string uuid, string feature, string kind, string[] faces,
        double? value, int? goalParameter, string aggregation, bool confirm)
    {
        Need(confirm && faces is { Length: >= 1 and <= 256 } && faces.Distinct().Count() == faces.Length,
            "需要 confirm=true 和同一文档 1 至 256 个不同的面句柄。");
        var model = Document(document);
        foreach (string face in faces)
            Need(Resolve(face) is IFace2 && owners[face] == document, "面不属于当前文档。");
        void WithFaces(Action update)
        {
            var selection = (ISelectionMgr)model.SelectionManager;
            var original = SnapshotSelection(selection);
            try
            {
                Select(document, faces, 0, false);
                Need(selection.GetSelectedObjectCount2(-1) == faces.Length, "面选择不完整。");
                update();
            }
            finally { RestoreSelection(model, selection, original); }
        }
        var request = new FlowNativeComBridge.FeatureRequest(kind, faces.Length, goalParameter, aggregation, WithFaces);
        return FlowNativeComBridge.Project(App, model, "add", null, null, null, uuid, feature, null, null, value, request, loadAddIn: LoadOptionalAddIn);
    }
}

internal static partial class FlowNativeComBridge
{
    internal sealed record FeatureRequest(string Kind, int FaceCount, int? GoalParameter, string Aggregation, Action<Action> WithFaces);

    static void CheckFlow([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static IEnumerable<object> FlowMembers(object? enumerator, List<object> rcws, int limit = 4096)
    {
        if (enumerator == null) yield break;
        TryVoid(enumerator, "Reset");
        for (int i = 0; i < limit; ++i)
        {
            var obj = InvokeCom(enumerator, "Next", rcws);
            if (obj == null) yield break;
            yield return obj;
        }
        if (InvokeCom(enumerator, "Next", rcws) != null)
            throw new InvalidOperationException($"Flow 枚举超过上限 {limit}。");
    }

    static (string Text, Encoding OutputEncoding, byte[] OutputPreamble) DecodeFlowXmlBytes(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var enc = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
            return (enc.GetString(bytes, 3, bytes.Length - 3), enc, enc.GetPreamble());
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            var enc = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            return (enc.GetString(bytes, 2, bytes.Length - 2), enc, enc.GetPreamble());
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            var enc = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            return (enc.GetString(bytes, 2, bytes.Length - 2), enc, enc.GetPreamble());
        }

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            return (strictUtf8.GetString(bytes), strictUtf8, []);
        }
        catch (DecoderFallbackException)
        {
            Encoding gbk;
            try { gbk = Encoding.GetEncoding(54936); }
            catch { gbk = Encoding.GetEncoding(936); }
            string decoded = gbk.GetString(bytes);
            var decl = Regex.Match(decoded, @"^\s*<\?xml[^?]*encoding\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (decl.Success && decl.Groups[1].Value.Trim().ToLowerInvariant() is "gb2312" or "gbk" or "gb18030" or "cp936")
                return (decoded, gbk, []);
            return (decoded, strictUtf8, []);
        }
    }

    static object FlowExport(object project, string? outputPath, string name, string uuid, List<object> rcws)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        if (outputPath == null || !Path.IsPathFullyQualified(outputPath) || !Path.GetExtension(outputPath).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("需要完整的 outputPath，扩展名 .xml。");
        string path = Path.GetFullPath(outputPath);
        CheckFlow(!File.Exists(path) && !Directory.Exists(path) && Directory.Exists(Path.GetDirectoryName(path)), "输出的 XML 必须为新文件，父目录必须存在。");
        string staging = Path.Combine(Path.GetTempPath(), "sw-flow-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            InvokeCom(project, "ExportParametersToFile", rcws, staging, -1);
            byte[] bytes = File.ReadAllBytes(staging);
            int escapedNames = 0;
            // 2026 emits dimension names such as <Name value=""D1@Sketch3""/>.
            // Preserve the quotes in the decoded attribute and reject unrelated malformed XML.
            if (!WellFormed(bytes, out int elements))
            {
                var (text, outEncoding, preamble) = DecodeFlowXmlBytes(bytes);
                string fixedXml = Regex.Replace(text,
                    "(?m)^(\\s*<Name value=\")\"([^\"<>\\r\\n]+@[^\"<>\\r\\n]+)\"(\"\\s*/>)",
                    m => { escapedNames++; return m.Groups[1].Value + "&quot;" + m.Groups[2].Value + "&quot;" + m.Groups[3].Value; },
                    RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
                byte[] body = outEncoding.GetBytes(fixedXml);
                bytes = preamble.Length > 0 ? [.. preamble, .. body] : body;
                CheckFlow(escapedNames > 0 && WellFormed(bytes, out elements), "原生参数文件包含无法安全处理的 XML 错误。");
            }
            CheckFlow(elements > 0, "Flow 参数 XML 为空。");
            using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(bytes);
            return new { action = "export", projectName = name, uuid, path, elements, escapedNames, bytes = bytes.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() };
        }
        finally
        {
            try { if (File.Exists(staging)) File.Delete(staging); }
            catch { /* 临时 XML 清理失败不得覆盖主异常 */ }
        }

        static bool WellFormed(byte[] bytes, out int elements)
        {
            elements = 0;
            try
            {
                using var file = new MemoryStream(bytes);
                using var xml = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                xml.MoveToContent();
                CheckFlow(xml.LocalName == "settings", "导出文件不是 Flow 参数 XML。");
                while (xml.Read()) if (xml.NodeType == XmlNodeType.Element) elements++;
                return true;
            }
            catch (XmlException) { return false; }
        }
    }

    static void AddSurfaceFeature(object project, string name, FeatureRequest request, double? value,
        List<object> rcws, Func<object, IEnumerable<object>> parameters, Action checkIdentity)
    {
        // nikFeaturesTypes_e, nikBoundaryConditionTypes_e and nikParametersTypes_e from NIKCommonApi2.
        (int type, int boundary, int property) = request.Kind switch {
            "inlet-mass-flow" => (2,0,17), "inlet-volume-flow" => (2,1,18), "inlet-velocity" => (2,2,19),
            "outlet-mass-flow" => (2,5,17), "outlet-volume-flow" => (2,6,18), "outlet-velocity" => (2,7,19),
            "total-pressure" => (2,9,25), "static-pressure" => (2,10,24), "environment-pressure" => (2,11,9),
            "real-wall" => (2,12,0), "ideal-wall" => (2,14,0), "goal" => (12,0,0), "local-mesh" => (14,0,69),
            _ => throw new ArgumentException("未知 Flow 面特征类型。")
        };
        CheckFlow(property == 0 ? value == null : value.HasValue && double.IsFinite(value.Value) && value > 0,
            "流量、速度和绝压需提供正的 SI 数值。壁面和目标不接受 value。");
        if (type == 14) CheckFlow(value <= 9 && value == Math.Truncate(value!.Value), "局部网格细化等级应为 1..9 的整数。");
        if (type == 12) CheckFlow(request.GoalParameter is >= 0, "目标需要 goalParameter 枚举值。");
        else CheckFlow(request.GoalParameter == null, "仅 goal 接受 goalParameter。");
        object Call(object obj, string method, params object[] args) => InvokeCom(obj, method, rcws, args)
            ?? throw new InvalidOperationException($"Flow {method} 没有返回值。");
        var temp = Call(project, "CreateTemporaryFeature", type);
        var topology = Call(temp, "GetInterface", "ITopologyBasedFeature");
        int agg = 0;
        if (type == 12)
        {
            agg = request.Aggregation switch {
                "min" => 0, "max" => 1, "average" => 2, "bulk" => 3,
                _ => throw new ArgumentException("aggregation 支持 min/max/average/bulk。")
            };
            var goal = Call(temp, "GetInterface", "IParameterGoal");
            CheckFlow(TryToInt32(Call(goal, "SetParameter", request.GoalParameter!.Value)) == 0 &&
                TryToInt32(Call(goal, "SetValueToCalculate", agg)) == 0, "Flow 不支持该目标或统计方式。");
        }
        else
        {
            var pars = IndexFlowParametersByType(parameters(temp), p => TryToInt32(Call(p, "Type")), "Flow 临时特征参数");
            if (type == 2)
            {
                CheckFlow(pars.TryGetValue(41, out var bcTypeParam), "Flow 边界条件临时特征缺少类型参数 41。");
                CheckFlow(TryToInt32(Call(bcTypeParam, "SetLongValue", boundary)) == 0, "未能设置边界类型。");
            }
            if (property != 0)
            {
                CheckFlow(pars.TryGetValue(property, out var valParam), $"Flow 临时特征缺少参数 {property}。");
                var status = type == 14 ? Call(valParam, "SetLongValue", (int)value!.Value)
                    : Call(valParam, "SetValue", value!.Value);
                CheckFlow(TryToInt32(status) == 0, $"Flow 拒绝参数 {property}，返回 {status}。");
            }
        }

        request.WithFaces(() => {
            checkIdentity();
            // nikFTR_topology=0 consumes the selected faces. nikFTR_face=1 is a different reference slot.
            CheckFlow(TryToInt32(Call(topology, "UpdateReferenciesFromSelection", 0)) == request.FaceCount,
                "Flow 未完整绑定输入面。");
        });
        CheckFlow(SwWorker.Items(Call(topology, "GetReferencesNames")).Length == request.FaceCount, "Flow 引用计数不符。");
        checkIdentity();
        CheckFlow(Call(project, "AddTemporaryFeature", temp) is true, "Flow 未接受临时特征。");
        try
        {
            // Temporary features cannot be named until the project owns them.
            CheckFlow(Call(temp, "SetName", name) is true, "Flow 未接受特征名。");
            checkIdentity();
            var savedMatches = FlowMembers(Call(project, "EnumFeatures"), rcws)
                .Where(f => Equals(Call(f, "Name"), name)).ToArray();
            CheckFlow(savedMatches.Length == 1,
                $"未能唯一回读新建特征 \"{name}\"（命中 {savedMatches.Length} 个）。");
            var saved = savedMatches[0];
            var references = Call(Call(saved, "GetInterface", "ITopologyBasedFeature"), "GetReferencesNames");
            CheckFlow(TryToInt32(Call(saved, "Type")) == type && SwWorker.Items(references).Length == request.FaceCount,
                "Flow 特征回读不符。");
            if (type == 12)
            {
                var goal = Call(saved, "GetInterface", "IParameterGoal");
                CheckFlow(TryToInt32(Call(goal, "Parameter")) == request.GoalParameter &&
                    TryToInt32(Call(goal, "ValueToCalculate")) == agg, "目标回读不符。");
            }
            else
            {
                var pars = IndexFlowParametersByType(parameters(saved), p => TryToInt32(Call(p, "Type")), "Flow 回读特征参数");
                if (type == 2)
                {
                    CheckFlow(pars.TryGetValue(41, out var bcTypeParam), "回读边界条件缺少类型参数 41。");
                    CheckFlow(TryToInt32(Call(bcTypeParam, "LongValue")) == boundary, "边界类型回读不符。");
                }
                if (property != 0)
                {
                    CheckFlow(pars.TryGetValue(property, out var p), $"回读特征缺少参数 {property}。");
                    if (type == 14) CheckFlow(TryToInt32(Call(p, "LongValue")) == value, "局部网格等级回读不符。");
                    else
                    {
                        var read = TryReadConstant(p);
                        CheckFlow(read.Success && FlowDoubleClose(read.Value, value!.Value),
                            "边界条件回读不符。");
                    }
                }
            }
        }
        catch (Exception e)
        {
            try
            {
                checkIdentity();
                CheckFlow(Call(temp, "Delete") is true, "删除新特征返回失败。");
            }
            catch (Exception rollback) { throw new InvalidOperationException($"新增特征后校验失败，回退未确认。{e.Message} {rollback.Message}", e); }
            throw new InvalidOperationException($"已撤销未通过校验的新增特征。{e.Message}", e);
        }
    }
}
