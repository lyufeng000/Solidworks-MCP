// .NET Framework 4.8 unified resident lightweight SOLIDWORKS add-in bridge.
// Runs in-process inside SLDWORKS.exe. Strictly limited to fixed whitelisted opcodes:
// never accepts arbitrary reflection, scripts, or assembly paths from callers.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swpublished;
#if HAS_INSPECTION_INTEROP
using SolidWorks.Interop.swinspectionAddIn;
#endif

[assembly: ComVisible(true)]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: Guid("E4C9A7F2-5B13-48D6-9A2E-7C8F1D3B6E41")]

namespace SolidworksMcp.Bridge
{
    // Method order and parameter types from installed swscanto3d.tlb (dual in-process interface).
    [ComImport, Guid("0DF13470-8857-4880-A2B2-F6D7D10727B6"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IScanTo3D
    {
        [DispId(1)] int GetMeshCount();
        [DispId(2)] [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetMeshDataCountAtIndex(int index, out int points, out int facets);
        [DispId(3)] [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetMeshDataAtIndex(int index, [MarshalAs(UnmanagedType.Struct)] out object points,
            [MarshalAs(UnmanagedType.Struct)] out object facets);
    }

    // Read-only dual interfaces from cmotionswapi.tlb 3.0.
    [ComImport, Guid("7330DD18-F77F-4CC4-B295-AF2FFC24DE48"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IDDMAddin
    {
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_ActiveAssembly();
        int get_ProductID();
        void _VtblGap1_7();
        [return: MarshalAs(UnmanagedType.IDispatch)] object GetCADInterface();
    }

    [ComImport, Guid("25339320-35E9-4635-A6D6-105F55920E5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IDDMAssembly
    {
        int get_MechanismIsActive();
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_Mechanism();
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_Assembly();
        int get_BlockUpdates();
    }

    [ComImport, Guid("05675CEF-5C4B-4BC6-AA45-6A74B709D8B7"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IDDMMechanism
    {
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_Elements();
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_Plots();
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_Simulation();
        void _VtblGap1_6();
        int get_Simulated();
    }

    [ComImport, Guid("97947985-B227-44B5-8B15-418471569372"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IDDMElements { int get_Count(); }

    [ComImport, Guid("95BBE49F-EAF6-44D8-801C-83BBB8333363"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IDDMPlots { int get_Count(); }

    [ComImport, Guid("87DC2B23-92F7-4153-867A-314D889F50B5"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IDDMSimulation
    {
        int get_frames();
        double get_time();
        double get_CurrentFrame();
    }

    internal sealed class UndoEventRecord
    {
        public long Seq;
        public string EventType;
        public int MarkerId;
        public string DisplayName;
        public string TimestampUtc;
    }

    // Zero COM calls inside DoUndo / UndoReSet to guarantee reentrancy safety.
    // Must expose AutoDispatch because IModelDocExtension::SetApiUndoObject marshals PHandler as IDispatch
    // before SOLIDWORKS internally calls QueryInterface(IID_ISwUndoAPIHandler).
    [ComVisible(true), ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class BridgeUndoHandler : ISwUndoAPIHandler
    {
        readonly BridgeAddin _owner;
        readonly int _markerId;
        readonly string _displayName;

        internal BridgeUndoHandler(BridgeAddin owner, int markerId, string displayName)
        {
            _owner = owner;
            _markerId = markerId;
            _displayName = displayName;
        }

        public void DoUndo()
        {
            _owner.RecordUndoCallback("undo", _markerId, _displayName);
        }

        public void UndoReSet()
        {
            _owner.RecordUndoCallback("reset", _markerId, _displayName);
        }
    }

    [ComVisible(true)]
    [Guid("9F4E2C81-6A73-4D15-B8E4-3C9A1F7D5E26")]
    [ProgId("SolidworksMcp.BridgeAddin.1")]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class BridgeAddin : ISwAddin
    {
        const int ProtocolMajor = 1;
        const int ProtocolMinor = 0;
        const string BridgeVersion = "1.0.0.0";
        const string TrackingDefinitionName = "SolidworksMcp.Track";
        const string AutoDrawingsAddInClsid = "{25790E12-81A6-4505-A99A-FDA8B90F9BAB}";
        const string AutoDrawingsBridgeClsid = "{E8A7B6C5-D4F3-4A2B-9C1D-0E8F7A6B5C4D}";
        const int MaxUndoEvents = 512;
        const int MaxRetainedUndoHandlers = 256;
        const uint WM_BRIDGE_INVOKE = 0x8412; // WM_APP + 0x412
        static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        static readonly WndProcDelegate SharedWndProc = BridgeWndProc;
        static readonly object WindowClassLock = new object();
        static string RegisteredWindowClass;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSW
        {
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
        }

        sealed class UiWorkItem
        {
            public Func<object> Func;
            public object Result;
            public Exception Error;
        }

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowExW(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        static IntPtr BridgeWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_BRIDGE_INVOKE && lParam != IntPtr.Zero)
            {
                try
                {
                    var handle = GCHandle.FromIntPtr(lParam);
                    var item = handle.Target as UiWorkItem;
                    if (item != null)
                    {
                        try { item.Result = item.Func(); }
                        catch (Exception ex) { item.Error = ex; }
                    }
                }
                catch
                {
                }
                return IntPtr.Zero;
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        static IntPtr CreateMessageOnlyWindow()
        {
            IntPtr hInst = GetModuleHandleW(null);
            string className;
            lock (WindowClassLock)
            {
                if (RegisteredWindowClass == null)
                {
                    string candidate = "SolidworksMcpBridgeMsgWnd_" + Process.GetCurrentProcess().Id + "_" + Guid.NewGuid().ToString("N");
                    var wc = new WNDCLASSW
                    {
                        lpfnWndProc = SharedWndProc,
                        hInstance = hInst,
                        lpszClassName = candidate
                    };
                    if (RegisterClassW(ref wc) != 0)
                        RegisteredWindowClass = candidate;
                }
                className = RegisteredWindowClass;
            }
            if (string.IsNullOrEmpty(className))
                return IntPtr.Zero;
            return CreateWindowExW(0, className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
        }

        static readonly string[] Capabilities = new[]
        {
            "inspection",
            "scan_mesh",
            "legacy_motion",
            "brep_summary",
            "assembly_transforms",
            "undo_marker",
            "tracking",
            "auto_drawing"
        };

        ISldWorks _swApp;
        int _cookie;
        int _trackingCookie = -1;
        uint _uiThreadId;
        IntPtr _dispatchHwnd;
        long _undoEventSeq;
        int _undoMarkerSeq;
        readonly ConcurrentQueue<UndoEventRecord> _undoEvents = new ConcurrentQueue<UndoEventRecord>();
        readonly ConcurrentQueue<BridgeUndoHandler> _undoHandlers = new ConcurrentQueue<BridgeUndoHandler>();

        T RunOnUiThread<T>(Func<T> func)
        {
            if (_dispatchHwnd == IntPtr.Zero || _uiThreadId == 0 || GetCurrentThreadId() == _uiThreadId)
                return func();

            var item = new UiWorkItem { Func = () => func() };
            var handle = GCHandle.Alloc(item);
            try
            {
                SendMessageW(_dispatchHwnd, WM_BRIDGE_INVOKE, IntPtr.Zero, GCHandle.ToIntPtr(handle));
            }
            finally
            {
                if (handle.IsAllocated) handle.Free();
            }
            if (item.Error != null)
                throw item.Error;
            return item.Result != null ? (T)item.Result : default(T);
        }

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            try
            {
                _swApp = (ISldWorks)ThisSW;
                _cookie = Cookie;
                _uiThreadId = GetCurrentThreadId();
                if (_dispatchHwnd == IntPtr.Zero)
                    _dispatchHwnd = CreateMessageOnlyWindow();
                _swApp.SetAddinCallbackInfo2(0L, this, Cookie);
                if (_trackingCookie < 0)
                {
                    try { _trackingCookie = _swApp.RegisterTrackingDefinition(TrackingDefinitionName); }
                    catch { _trackingCookie = -1; }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            try
            {
                UndoEventRecord droppedEvent;
                while (_undoEvents.TryDequeue(out droppedEvent)) { }
                BridgeUndoHandler droppedHandler;
                while (_undoHandlers.TryDequeue(out droppedHandler)) { }
                if (_dispatchHwnd != IntPtr.Zero && GetCurrentThreadId() == _uiThreadId)
                {
                    DestroyWindow(_dispatchHwnd);
                    _dispatchHwnd = IntPtr.Zero;
                }
                _swApp = null;
                _cookie = 0;
                _uiThreadId = 0;
            }
            catch
            {
            }
            return true;
        }

        internal void RecordUndoCallback(string eventType, int markerId, string displayName)
        {
            long seq = Interlocked.Increment(ref _undoEventSeq);
            _undoEvents.Enqueue(new UndoEventRecord
            {
                Seq = seq,
                EventType = eventType,
                MarkerId = markerId,
                DisplayName = displayName,
                TimestampUtc = DateTime.UtcNow.ToString("o")
            });
            UndoEventRecord overflow;
            while (_undoEvents.Count > MaxUndoEvents && _undoEvents.TryDequeue(out overflow)) { }
        }

        static JavaScriptSerializer CreateSerializer()
        {
            var serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;
            return serializer;
        }

        static string SerializeOk(Dictionary<string, object> payload)
        {
            payload["ok"] = true;
            return CreateSerializer().Serialize(payload);
        }

        static string SerializeError(string message)
        {
            var err = new Dictionary<string, object>();
            err["ok"] = false;
            err["error"] = message ?? "Unknown bridge error.";
            return CreateSerializer().Serialize(err);
        }

        static Dictionary<string, object> ParsePayload(string payloadJson)
        {
            if (string.IsNullOrWhiteSpace(payloadJson))
                return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var parsed = CreateSerializer().DeserializeObject(payloadJson) as Dictionary<string, object>;
            if (parsed == null)
                throw new InvalidOperationException("Bridge payload must be a JSON object.");
            return new Dictionary<string, object>(parsed, StringComparer.OrdinalIgnoreCase);
        }

        static string GetString(Dictionary<string, object> map, string key, string defaultValue)
        {
            object val;
            if (!map.TryGetValue(key, out val) || val == null) return defaultValue;
            return Convert.ToString(val) ?? defaultValue;
        }

        static int GetInt(Dictionary<string, object> map, string key, int defaultValue)
        {
            object val;
            if (!map.TryGetValue(key, out val) || val == null) return defaultValue;
            return Convert.ToInt32(val);
        }

        static long GetLong(Dictionary<string, object> map, string key, long defaultValue)
        {
            object val;
            if (!map.TryGetValue(key, out val) || val == null) return defaultValue;
            return Convert.ToInt64(val);
        }

        static bool GetBool(Dictionary<string, object> map, string key, bool defaultValue)
        {
            object val;
            if (!map.TryGetValue(key, out val) || val == null) return defaultValue;
            return Convert.ToBoolean(val);
        }

        public string GetProtocolInfo()
        {
            try
            {
                uint callerTid = GetCurrentThreadId();
                return RunOnUiThread(() =>
                {
                    int pid = _swApp != null ? _swApp.GetProcessID() : Process.GetCurrentProcess().Id;
                    var info = new Dictionary<string, object>();
                    info["protocolMajor"] = ProtocolMajor;
                    info["protocolMinor"] = ProtocolMinor;
                    info["version"] = BridgeVersion;
                    info["moduleId"] = typeof(BridgeAddin).Module.ModuleVersionId.ToString("D");
                    info["loadedPath"] = typeof(BridgeAddin).Assembly.Location;
                    info["processId"] = pid;
                    info["cookie"] = _cookie;
                    info["trackingCookie"] = _trackingCookie;
                    info["apartmentState"] = Thread.CurrentThread.GetApartmentState().ToString();
                    info["uiThreadId"] = _uiThreadId;
                    info["callerThreadId"] = callerTid;
                    info["dispatchedToUi"] = callerTid != _uiThreadId && _dispatchHwnd != IntPtr.Zero;
                    info["capabilities"] = Capabilities;
                    return SerializeOk(info);
                });
            }
            catch (Exception ex)
            {
                return SerializeError(ex.GetBaseException().Message);
            }
        }

        public string ExecuteJson(string op, string payloadJson)
        {
            try
            {
                return RunOnUiThread(() => ExecuteJsonOnUiThread(op, payloadJson));
            }
            catch (Exception ex)
            {
                return SerializeError(ex.GetBaseException().Message);
            }
        }

        string ExecuteJsonOnUiThread(string op, string payloadJson)
        {
            try
            {
                if (_swApp == null)
                    return SerializeError("BridgeAddin is not connected to SOLIDWORKS.");

                string normalized = (op ?? "").Trim().ToLowerInvariant();
                var payload = ParsePayload(payloadJson);

                switch (normalized)
                {
                    case "inspection":
                        return HandleInspection(payload);
                    case "legacy_motion":
                        return HandleLegacyMotion(payload);
                    case "brep_summary":
                        return HandleBrepSummary(payload);
                    case "assembly_transforms":
                        return HandleAssemblyTransforms(payload);
                    case "undo_marker":
                        return HandleUndoMarker(payload);
                    case "undo_events":
                        return HandleUndoEvents(payload);
                    case "auto_drawing_probe":
                        return HandleAutoDrawingProbe();
                    case "auto_drawing_enqueue":
                        return HandleAutoDrawingEnqueue(payload);
                    case "auto_drawing_poll":
                        return HandleAutoDrawingPoll(payload);
                    case "auto_drawing_generate":
                        return HandleAutoDrawingGenerate(payload);
                    default:
                        return SerializeError("Unsupported bridge operation: " + normalized);
                }
            }
            catch (Exception ex)
            {
                return SerializeError(ex.GetBaseException().Message);
            }
        }

        public string ExecuteBinaryChannel(string op, string mmfName)
        {
            try
            {
                return RunOnUiThread(() => ExecuteBinaryChannelOnUiThread(op, mmfName));
            }
            catch (Exception ex)
            {
                return SerializeError(ex.GetBaseException().Message);
            }
        }

        string ExecuteBinaryChannelOnUiThread(string op, string mmfName)
        {
            try
            {
                if (_swApp == null)
                    return SerializeError("BridgeAddin is not connected to SOLIDWORKS.");

                string normalized = (op ?? "").Trim().ToLowerInvariant();
                if (normalized != "scan_mesh")
                    return SerializeError("Unsupported binary bridge operation: " + normalized);

                int pid = _swApp.GetProcessID();
                string requiredPrefix = @"Local\SolidworksMcp.Bridge." + pid + ".";
                if (string.IsNullOrWhiteSpace(mmfName) ||
                    !mmfName.StartsWith(requiredPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return SerializeError("Invalid bridge binary channel name.");
                }

                using (var map = MemoryMappedFile.OpenExisting(mmfName))
                using (var stream = map.CreateViewStream())
                {
                    var reader = new BinaryReader(stream);
                    if (reader.ReadString() != "Bridge/1")
                        return SerializeError("Invalid bridge binary protocol header.");

                    var writer = new BinaryWriter(stream);
                    try
                    {
                        string title = reader.ReadString();
                        string path = reader.ReadString();
                        int index = reader.ReadInt32();
                        int points = reader.ReadInt32();
                        int facets = reader.ReadInt32();

                        var doc = RequireActiveDocument(title, path);
                        ReadScanMesh(doc, index, points, facets, writer);
                        writer.Flush();

                        var res = new Dictionary<string, object>();
                        res["op"] = "scan_mesh";
                        res["points"] = points;
                        res["facets"] = facets;
                        return SerializeOk(res);
                    }
                    catch (Exception ex)
                    {
                        string msg = ex.GetBaseException().Message;
                        ReplyBinary(writer, msg);
                        writer.Flush();
                        return SerializeError(msg);
                    }
                }
            }
            catch (Exception ex)
            {
                return SerializeError(ex.GetBaseException().Message);
            }
        }

        IModelDoc2 RequireActiveDocument(string expectedTitle, string expectedPath)
        {
            var doc = _swApp.IActiveDoc2;
            if (doc == null)
                throw new InvalidOperationException("No active document in SOLIDWORKS.");
            if (!string.IsNullOrEmpty(expectedTitle) &&
                !string.Equals(doc.GetTitle() ?? "", expectedTitle, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The active document changed.");
            }
            if (!string.IsNullOrEmpty(expectedPath) &&
                !string.Equals(doc.GetPathName() ?? "", expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The active document path changed.");
            }
            return doc;
        }

        string HandleInspection(Dictionary<string, object> payload)
        {
#if HAS_INSPECTION_INTEROP
            string action = GetString(payload, "action", "").Trim().ToLowerInvariant();
            string path = GetString(payload, "path", "");
            string template = GetString(payload, "template", "");

            var doc = _swApp.IActiveDoc2;
            var drawing = doc as IDrawingDoc;
            if (drawing == null || doc.IsOpenedReadOnly() || string.IsNullOrWhiteSpace(path) ||
                !string.Equals(doc.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The active drawing changed or is read-only.");

            var api = (IInspectionAddinMgr)_swApp.GetAddInObject("Inspection.ExtSwAddin");
            if (api == null)
                throw new InvalidOperationException("Inspection is not loaded.");

            if (action == "create")
            {
                if (api.GetInspectionProjectData() != null)
                    throw new InvalidOperationException("A project already exists.");
                if (!File.Exists(template) ||
                    !string.Equals(Path.GetExtension(template), ".swidot", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Invalid Inspection template.");
                var data = api.CreateInspectionProjectData(template);
                if (data == null)
                    throw new InvalidOperationException("Unable to read the template.");
                int error;
                var project = api.CreateInspectionProject(data, false, out error);
                if (error != 0 || project == null || api.GetInspectionProjectData() == null)
                    throw new InvalidOperationException("Inspection project error " + error);
            }
            else
            {
                if (api.GetInspectionProjectData() == null)
                    throw new InvalidOperationException("No active Inspection project.");
                if (action == "balloons")
                {
                    var settings = api.GetBalloonSettings();
                    if (settings == null || !api.AddOrEditBalloons(settings))
                        throw new InvalidOperationException("Failed to apply balloon settings.");
                }
                else if (action == "add")
                {
                    var annotations = new List<object>();
                    var sheet = (IView)drawing.GetFirstView();
                    for (var v = (IView)sheet.GetNextView(); v != null; v = (IView)v.GetNextView())
                    {
                        for (var d = v.GetFirstDisplayDimension6() as IDisplayDimension; d != null; d = d.GetNext5() as IDisplayDimension)
                            annotations.Add(d.GetAnnotation());
                    }
                    if (annotations.Count == 0)
                        throw new InvalidOperationException("No dimensions on the current sheet.");
                    object items = annotations.ToArray();
                    api.AddCharacteristics(ref items);
                }
                else
                {
                    throw new InvalidOperationException("Unknown Inspection operation: " + action);
                }
            }

            var res = new Dictionary<string, object>();
            res["action"] = action;
            res["path"] = path;
            res["engine"] = "bridge_addin";
            return SerializeOk(res);
#else
            throw new InvalidOperationException("Inspection interop was not available when BridgeAddin was built.");
#endif
        }

        [DllImport("oleaut32.dll", PreserveSig = false)]
        static extern void GetActiveObject(ref Guid classId, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

        string HandleLegacyMotion(Dictionary<string, object> payload)
        {
            string title = GetString(payload, "title", "");
            string path = GetString(payload, "path", "");
            var doc = RequireActiveDocument(title, path);
            if (!(doc is IAssemblyDoc))
                throw new InvalidOperationException("Motion requires an assembly.");

            Guid classId = new Guid("A5CBFA81-EEA3-43FE-8624-CEA25D868080");
            object root = null, assembly = null, mech = null, elements = null, plots = null, simulation = null;
            try
            {
                GetActiveObject(ref classId, IntPtr.Zero, out root);
                var addin = (IDDMAddin)root;
                var sw = addin.GetCADInterface() as ISldWorks;
                if (sw == null || sw.GetProcessID() != _swApp.GetProcessID())
                    throw new InvalidOperationException("Motion belongs to a different SOLIDWORKS instance.");
                assembly = addin.get_ActiveAssembly();
                var active = (IDDMAssembly)assembly;
                if (active == null || !object.ReferenceEquals(active.get_Assembly(), doc))
                    throw new InvalidOperationException("The active Motion assembly does not match the requested document.");

                int product = addin.get_ProductID();
                bool enabled = active.get_MechanismIsActive() != 0;
                bool blocked = active.get_BlockUpdates() != 0;
                if (enabled && !blocked) mech = active.get_Mechanism();

                int itemCount = -1, plotCount = -1, frames = -1;
                bool simulated = false;
                double time = 0, frame = 0;
                if (mech != null)
                {
                    var info = (IDDMMechanism)mech;
                    simulated = info.get_Simulated() != 0;
                    elements = info.get_Elements();
                    plots = info.get_Plots();
                    if (elements != null) itemCount = ((IDDMElements)elements).get_Count();
                    if (plots != null) plotCount = ((IDDMPlots)plots).get_Count();
                    if (simulated) simulation = info.get_Simulation();
                    if (simulation != null)
                    {
                        var result = (IDDMSimulation)simulation;
                        frames = result.get_frames();
                        time = result.get_time();
                        frame = result.get_CurrentFrame();
                    }
                }

                if (!object.ReferenceEquals(doc, _swApp.IActiveDoc2))
                    throw new InvalidOperationException("The active assembly changed during the read.");

                var res = new Dictionary<string, object>();
                res["processId"] = sw.GetProcessID();
                res["productId"] = product;
                res["active"] = enabled;
                res["blockUpdates"] = blocked;
                res["available"] = mech != null;
                res["elementCount"] = itemCount;
                res["plotCount"] = plotCount;
                res["simulated"] = simulated;
                res["frames"] = frames;
                res["time"] = time;
                res["currentFrame"] = frame;
                return SerializeOk(res);
            }
            finally
            {
                var acquired = new object[] { simulation, plots, elements, mech, assembly, root };
                for (int i = 0; i < acquired.Length; i++)
                {
                    if (acquired[i] != null && Marshal.IsComObject(acquired[i]))
                        Marshal.ReleaseComObject(acquired[i]);
                }
            }
        }

        static void ReplyBinary(BinaryWriter writer, string error)
        {
            writer.BaseStream.Position = 0;
            writer.Write("Bridge/complete");
            writer.Write(error ?? "");
        }

        static void ReadScanMesh(IModelDoc2 doc, int index, int points, int facets, BinaryWriter writer)
        {
            if (!(doc is IPartDoc) || index < 1 || points < 3 || facets < 1 ||
                24L * points + 12L * facets > Math.Min(100663296L, writer.BaseStream.Length - 1024L))
                throw new InvalidOperationException("Invalid mesh size.");

            var api = (IScanTo3D)doc.Extension.GetScanto3D();
            int p, f;
            object xyz, triangles;
            if (api == null || index > api.GetMeshCount() || !api.GetMeshDataCountAtIndex(index, out p, out f) ||
                p != points || f != facets || !api.GetMeshDataAtIndex(index, out xyz, out triangles))
                throw new InvalidOperationException("Mesh unavailable or changed.");

            var v = xyz as double[];
            var t = triangles as int[];
            if (v == null || v.Length != 3 * p || t == null || t.Length != 3 * f)
                throw new InvalidOperationException("Inconsistent ScanTo3D mesh arrays.");

            ReplyBinary(writer, "");
            writer.Write(p);
            writer.Write(f);
            WriteArray(writer, v);
            WriteArray(writer, t);
        }

        static void WriteArray(BinaryWriter writer, Array source)
        {
            int bytes = Buffer.ByteLength(source);
            byte[] buf = new byte[Math.Min(bytes, 65536)];
            for (int i = 0; i < bytes; i += buf.Length)
            {
                int n = Math.Min(bytes - i, buf.Length);
                Buffer.BlockCopy(source, i, buf, 0, n);
                writer.Write(buf, 0, n);
            }
        }

        string HandleBrepSummary(Dictionary<string, object> payload)
        {
            string title = GetString(payload, "title", "");
            string path = GetString(payload, "path", "");
            var doc = RequireActiveDocument(title, path);
            var part = doc as IPartDoc;
            if (part == null)
                throw new InvalidOperationException("brep_summary requires an active part document.");

            var rawBodies = part.GetBodies2(0 /* swSolidBody */, true) as object[];
            var bodyList = new List<Dictionary<string, object>>();
            int totalFaces = 0;
            int totalEdges = 0;
            double totalAreaMm2 = 0.0;
            int totPlane = 0, totCyl = 0, totCone = 0, totSphere = 0, totTorus = 0, totBspline = 0, totOther = 0;

            if (rawBodies != null)
            {
                for (int i = 0; i < rawBodies.Length; i++)
                {
                    var body = rawBodies[i] as IBody2;
                    if (body == null) continue;

                    int faceCount = body.GetFaceCount();
                    int edgeCount = body.GetEdgeCount();
                    double bodyAreaMm2 = 0.0;
                    int plane = 0, cyl = 0, cone = 0, sphere = 0, torus = 0, bspline = 0, other = 0;

                    for (var face = body.GetFirstFace() as IFace2; face != null; face = face.GetNextFace() as IFace2)
                    {
                        double areaM2 = face.GetArea();
                        if (!double.IsNaN(areaM2) && !double.IsInfinity(areaM2))
                            bodyAreaMm2 += areaM2 * 1e6;

                        var surf = face.GetSurface() as ISurface;
                        int id = surf != null ? surf.Identity() : -1;
                        switch (id)
                        {
                            case 4001: plane++; break;
                            case 4002: cyl++; break;
                            case 4003: cone++; break;
                            case 4004: sphere++; break;
                            case 4005: torus++; break;
                            case 4006: bspline++; break;
                            default: other++; break;
                        }
                    }

                    double[] boxMm = null;
                    var rawBox = body.GetBodyBox() as double[];
                    if (rawBox != null && rawBox.Length >= 6)
                    {
                        boxMm = new double[6];
                        for (int k = 0; k < 6; k++) boxMm[k] = rawBox[k] * 1000.0;
                    }

                    var surfStats = new Dictionary<string, object>();
                    surfStats["plane"] = plane;
                    surfStats["cylinder"] = cyl;
                    surfStats["cone"] = cone;
                    surfStats["sphere"] = sphere;
                    surfStats["torus"] = torus;
                    surfStats["bspline"] = bspline;
                    surfStats["other"] = other;

                    var bodyItem = new Dictionary<string, object>();
                    bodyItem["name"] = body.Name ?? "";
                    bodyItem["visible"] = body.Visible;
                    bodyItem["boxMm"] = boxMm;
                    bodyItem["faceCount"] = faceCount;
                    bodyItem["edgeCount"] = edgeCount;
                    bodyItem["areaMm2"] = bodyAreaMm2;
                    bodyItem["surfaceTypes"] = surfStats;
                    bodyList.Add(bodyItem);

                    totalFaces += faceCount;
                    totalEdges += edgeCount;
                    totalAreaMm2 += bodyAreaMm2;
                    totPlane += plane;
                    totCyl += cyl;
                    totCone += cone;
                    totSphere += sphere;
                    totTorus += torus;
                    totBspline += bspline;
                    totOther += other;
                }
            }

            var totals = new Dictionary<string, object>();
            totals["plane"] = totPlane;
            totals["cylinder"] = totCyl;
            totals["cone"] = totCone;
            totals["sphere"] = totSphere;
            totals["torus"] = totTorus;
            totals["bspline"] = totBspline;
            totals["other"] = totOther;

            var res = new Dictionary<string, object>();
            res["engine"] = "bridge_addin_inproc";
            res["bodyCount"] = bodyList.Count;
            res["totalFaces"] = totalFaces;
            res["totalEdges"] = totalEdges;
            res["totalAreaMm2"] = totalAreaMm2;
            res["surfaceTypes"] = totals;
            res["bodies"] = bodyList;
            return SerializeOk(res);
        }

        string HandleAssemblyTransforms(Dictionary<string, object> payload)
        {
            string title = GetString(payload, "title", "");
            string path = GetString(payload, "path", "");
            var doc = RequireActiveDocument(title, path);
            var asm = doc as IAssemblyDoc;
            if (asm == null)
                throw new InvalidOperationException("assembly_transforms requires an active assembly document.");

            var rawComps = asm.GetComponents(false) as object[];
            var items = new List<Dictionary<string, object>>();

            if (rawComps != null)
            {
                for (int i = 0; i < rawComps.Length; i++)
                {
                    var comp = rawComps[i] as IComponent2;
                    if (comp == null) continue;

                    double[] xformArray = null;
                    try
                    {
                        var xform = comp.Transform2;
                        if (xform != null)
                            xformArray = xform.ArrayData as double[];
                    }
                    catch
                    {
                        xformArray = null;
                    }

                    var entry = new Dictionary<string, object>();
                    entry["name"] = comp.Name2 ?? "";
                    entry["path"] = comp.GetPathName() ?? "";
                    entry["configuration"] = comp.ReferencedConfiguration ?? "";
                    entry["fixed"] = comp.IsFixed();
                    entry["suppressed"] = comp.IsSuppressed();
                    entry["suppressionState"] = comp.GetSuppression2();
                    entry["transform"] = xformArray;
                    items.Add(entry);
                }
            }

            var res = new Dictionary<string, object>();
            res["engine"] = "bridge_addin_inproc";
            res["componentCount"] = items.Count;
            res["components"] = items;
            return SerializeOk(res);
        }

        string HandleUndoMarker(Dictionary<string, object> payload)
        {
            string title = GetString(payload, "title", "");
            string path = GetString(payload, "path", "");
            string displayName = GetString(payload, "name", "SolidworksMcp").Trim();
            if (displayName.Length == 0) displayName = "SolidworksMcp";

            var doc = RequireActiveDocument(title, path);
            int markerId = Interlocked.Increment(ref _undoMarkerSeq);
            var handler = new BridgeUndoHandler(this, markerId, displayName);
            _undoHandlers.Enqueue(handler);
            BridgeUndoHandler overflow;
            while (_undoHandlers.Count > MaxRetainedUndoHandlers && _undoHandlers.TryDequeue(out overflow)) { }

            bool applied = doc.Extension.SetApiUndoObject(handler, displayName);

            var res = new Dictionary<string, object>();
            res["applied"] = applied;
            res["markerId"] = markerId;
            res["displayName"] = displayName;
            return SerializeOk(res);
        }

        string HandleUndoEvents(Dictionary<string, object> payload)
        {
            long after = GetLong(payload, "after", 0);
            int limit = GetInt(payload, "limit", 100);
            bool clear = GetBool(payload, "clear", false);
            if (limit < 1) limit = 1;
            if (limit > 512) limit = 512;

            long lastReturned = 0;
            var snapshot = _undoEvents.ToArray();
            var list = new List<Dictionary<string, object>>();
            for (int i = 0; i < snapshot.Length && list.Count < limit; i++)
            {
                var item = snapshot[i];
                if (item.Seq <= after) continue;
                var row = new Dictionary<string, object>();
                row["seq"] = item.Seq;
                row["eventType"] = item.EventType;
                row["markerId"] = item.MarkerId;
                row["displayName"] = item.DisplayName;
                row["timestampUtc"] = item.TimestampUtc;
                lastReturned = item.Seq;
                list.Add(row);
            }

            if (clear && list.Count != 0)
            {
                UndoEventRecord head;
                while (_undoEvents.TryPeek(out head) && head.Seq <= lastReturned)
                    if (!_undoEvents.TryDequeue(out head)) break;
            }

            var res = new Dictionary<string, object>();
            res["totalRecorded"] = Interlocked.Read(ref _undoEventSeq);
            res["retainedCount"] = _undoEvents.Count;
            res["events"] = list;
            return SerializeOk(res);
        }

        static bool IsComClsidRegistered(string clsid, out string codeBasePath)
        {
            codeBasePath = null;
            try
            {
                using (var key = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + clsid + @"\InprocServer32"))
                {
                    if (key == null) return false;
                    var rawCodeBase = key.GetValue("CodeBase") as string;
                    if (!string.IsNullOrWhiteSpace(rawCodeBase))
                    {
                        Uri uri;
                        if (Uri.TryCreate(rawCodeBase, UriKind.Absolute, out uri) && uri.IsFile)
                            codeBasePath = uri.LocalPath;
                        else
                            codeBasePath = rawCodeBase;
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        string ResolveSwInstallDir()
        {
            try
            {
                string exePath = _swApp != null ? _swApp.GetExecutablePath() : null;
                if (!string.IsNullOrWhiteSpace(exePath))
                    return exePath.TrimEnd('\\', '/');
            }
            catch
            {
            }
            try
            {
                return Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName) ?? "";
            }
            catch
            {
                return "";
            }
        }

        static Assembly FindLoadedAssembly(string simpleName)
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    if (string.Equals(assemblies[i].GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        return assemblies[i];
                }
                catch
                {
                }
            }
            return null;
        }

        Dictionary<string, object> BuildAutoDrawingProbeData()
        {
            string swDir = ResolveSwInstallDir();
            string addInCodeBase;
            string bridgeCodeBase;
            bool addInRegistered = IsComClsidRegistered(AutoDrawingsAddInClsid, out addInCodeBase);
            bool bridgeRegistered = IsComClsidRegistered(AutoDrawingsBridgeClsid, out bridgeCodeBase);

            string addInDllPath = !string.IsNullOrWhiteSpace(addInCodeBase)
                ? addInCodeBase
                : (string.IsNullOrWhiteSpace(swDir) ? "" : Path.Combine(swDir, "SWAutoDrawingsAddIn.dll"));
            bool addInDllExists = !string.IsNullOrWhiteSpace(addInDllPath) && File.Exists(addInDllPath);

            string onnxDir = string.IsNullOrWhiteSpace(swDir) ? "" : Path.Combine(swDir, "data", "ONNX");
            string layoutModelPath = string.IsNullOrWhiteSpace(onnxDir) ? "" : Path.Combine(onnxDir, "layout_model.onnx");
            string holeModelPath = string.IsNullOrWhiteSpace(onnxDir) ? "" : Path.Combine(onnxDir, "holeCallout_model.onnx");
            bool layoutModelExists = !string.IsNullOrWhiteSpace(layoutModelPath) && File.Exists(layoutModelPath);
            bool holeCalloutModelExists = !string.IsNullOrWhiteSpace(holeModelPath) && File.Exists(holeModelPath);

            bool addInAssemblyLoaded = FindLoadedAssembly("SWAutoDrawingsAddIn") != null;
            bool addInCallbackLoaded = false;
            try
            {
                addInCallbackLoaded = _swApp != null && _swApp.GetAddInObject(AutoDrawingsAddInClsid) != null;
            }
            catch
            {
                addInCallbackLoaded = false;
            }

            var data = new Dictionary<string, object>();
            data["addInClsid"] = AutoDrawingsAddInClsid;
            data["bridgeClsid"] = AutoDrawingsBridgeClsid;
            data["addInRegistered"] = addInRegistered;
            data["bridgeRegistered"] = bridgeRegistered;
            data["addInDllPath"] = addInDllPath;
            data["addInDllExists"] = addInDllExists;
            data["addInAssemblyLoaded"] = addInAssemblyLoaded;
            data["addInCallbackLoaded"] = addInCallbackLoaded;
            data["addInLoadedInProcess"] = addInAssemblyLoaded || addInCallbackLoaded;
            data["onnxDir"] = onnxDir;
            data["layoutModelExists"] = layoutModelExists;
            data["holeCalloutModelExists"] = holeCalloutModelExists;
            data["ready"] = addInRegistered && bridgeRegistered && addInDllExists && layoutModelExists && holeCalloutModelExists;
            return data;
        }

        string HandleAutoDrawingProbe()
        {
            return SerializeOk(BuildAutoDrawingProbeData());
        }

        static void PreserveAddInStartup(string clsid, Action action)
        {
            string startupPath = @"Software\SolidWorks\AddInsStartup\" + clsid;
            object originalValue = null;
            bool existed;
            using (var before = Registry.CurrentUser.OpenSubKey(startupPath))
            {
                existed = before != null;
                if (before != null)
                    originalValue = before.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            }
            if (originalValue != null && !(originalValue is int))
                throw new InvalidOperationException("Unexpected AddInsStartup registry value type.");

            try
            {
                action();
            }
            finally
            {
                bool deleteEmpty = false;
                using (var after = Registry.CurrentUser.OpenSubKey(startupPath, true))
                {
                    if (after != null)
                    {
                        // Restore only the automatic enablement performed during LoadAddIn.
                        if (object.Equals(after.GetValue(""), 1) && !object.Equals(originalValue, 1))
                        {
                            if (originalValue == null) after.DeleteValue("", false);
                            else after.SetValue("", originalValue, RegistryValueKind.DWord);
                        }
                        deleteEmpty = !existed && after.SubKeyCount == 0 && after.ValueCount == 0;
                    }
                }
                if (deleteEmpty)
                    Registry.CurrentUser.DeleteSubKey(startupPath, false);
            }
        }

        sealed class AutoTaskSnapshot
        {
            public bool Found;
            public bool QueueAvailable;
            public string StatusName;
            public int StatusCode;
            public int ProgressPercentage;
            public string OutputFilePath;
            public string InputFilePath;
            public string ErrorDetails;
            public int TotalTaskCount;
        }

        sealed class TaskIdentity { public long Id; }
        readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, TaskIdentity> taskIds =
            new System.Runtime.CompilerServices.ConditionalWeakTable<object, TaskIdentity>();
        long taskSequence;

        AutoTaskSnapshot InspectAutoDrawingTasks(string expectedOutputPath, string inputFilePath, long watermark)
        {
            var snap = new AutoTaskSnapshot();
            snap.StatusName = "Unknown";
            snap.StatusCode = -1;

            try
            {
                var helperAsm = FindLoadedAssembly("SWAutogenerateDrawings");
                if (helperAsm == null) return snap;
                var helperType = helperAsm.GetType("SWAutogenerateDrawings.SWAutogenerateDrawingsHelper", false);
                if (helperType == null) return snap;
                var getHelper = helperType.GetMethod("getSWAutogenerateDrawingsHelper", BindingFlags.Public | BindingFlags.Static);
                if (getHelper == null) return snap;
                var helper = getHelper.Invoke(null, null);
                if (helper == null) return snap;

                var candidates = new List<object>();

                var runningProp = helperType.GetProperty("_runningTask", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (runningProp != null)
                {
                    var running = runningProp.GetValue(helper, null);
                    if (running != null) candidates.Add(running);
                }

                var vmProp = helperType.GetProperty("dataContextModel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var vm = vmProp != null ? vmProp.GetValue(helper, null) : null;
                if (vm != null)
                {
                    var taskListProp = vm.GetType().GetProperty("TaskList", BindingFlags.Public | BindingFlags.Instance);
                    var taskList = taskListProp != null ? taskListProp.GetValue(vm, null) as IEnumerable : null;
                    if (taskList != null)
                    {
                        var allItems = new List<object>();
                        foreach (var item in taskList)
                        {
                            if (item != null) allItems.Add(item);
                        }
                        snap.QueueAvailable = true;
                        snap.TotalTaskCount = allItems.Count;
                        for (int i = allItems.Count - 1; i >= 0; i--)
                            candidates.Add(allItems[i]);
                    }
                }

                object matched = null;
                object matchedIdentity = null;
                for (int i = 0; i < candidates.Count; i++)
                {
                    var t = candidates[i];
                    var tiProp = t.GetType().GetProperty("TaskItem", BindingFlags.Public | BindingFlags.Instance);
                    var ti = tiProp != null ? tiProp.GetValue(t, null) : null;
                    string outPath = ReadPropString(ti, "OutputFilePath");
                    string inPath = ReadPropString(ti, "InputFilePath");
                    object identity = ti ?? t;
                    TaskIdentity stamp = taskIds.GetValue(identity, delegate(object unused) {
                        return new TaskIdentity { Id = ++taskSequence };
                    });
                    if (stamp.Id <= watermark || string.IsNullOrWhiteSpace(expectedOutputPath) ||
                        !string.Equals(outPath, expectedOutputPath, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(inPath, inputFilePath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (matched != null && !object.ReferenceEquals(matchedIdentity, identity))
                        throw new InvalidOperationException("Ambiguous auto-drawing tasks for the same output.");
                    matched = t;
                    matchedIdentity = identity;
                }

                if (matched != null)
                {
                    snap.Found = true;
                    var mt = matched.GetType();
                    var statusProp = mt.GetProperty("TaskStatus", BindingFlags.Public | BindingFlags.Instance);
                    if (statusProp != null)
                    {
                        var stVal = statusProp.GetValue(matched, null);
                        if (stVal != null)
                        {
                            snap.StatusName = stVal.ToString();
                            snap.StatusCode = Convert.ToInt32(stVal);
                        }
                    }
                    var progProp = mt.GetProperty("ProgressPercentage", BindingFlags.Public | BindingFlags.Instance);
                    if (progProp != null)
                    {
                        var pVal = progProp.GetValue(matched, null);
                        if (pVal != null) snap.ProgressPercentage = Convert.ToInt32(pVal);
                    }
                    var errField = mt.GetField("TaskErrorDetails", BindingFlags.Public | BindingFlags.Instance);
                    if (errField != null)
                        snap.ErrorDetails = errField.GetValue(matched) as string;
                    var tiProp = mt.GetProperty("TaskItem", BindingFlags.Public | BindingFlags.Instance);
                    var ti = tiProp != null ? tiProp.GetValue(matched, null) : null;
                    snap.OutputFilePath = ReadPropString(ti, "OutputFilePath");
                    snap.InputFilePath = ReadPropString(ti, "InputFilePath");
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Unable to identify the auto-drawing task.", ex);
            }

            return snap;
        }

        static string ReadPropString(object target, string propName)
        {
            if (target == null) return "";
            var prop = target.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (prop == null) return "";
            return (prop.GetValue(target, null) as string) ?? "";
        }

        string HandleAutoDrawingEnqueue(Dictionary<string, object> payload)
        {
            string specJson = GetString(payload, "specJson", "");
            string expectedOutputPath = GetString(payload, "expectedOutputPath", "");

            if (string.IsNullOrWhiteSpace(specJson))
                throw new InvalidOperationException("auto_drawing_enqueue requires specJson.");

            var probe = BuildAutoDrawingProbeData();
            bool addInRegistered = (bool)probe["addInRegistered"];
            bool bridgeRegistered = (bool)probe["bridgeRegistered"];
            bool addInDllExists = (bool)probe["addInDllExists"];
            string addInDllPath = (string)probe["addInDllPath"];
            bool layoutOk = (bool)probe["layoutModelExists"];
            bool holeOk = (bool)probe["holeCalloutModelExists"];

            if (!addInRegistered || !bridgeRegistered || !addInDllExists || !layoutOk || !holeOk)
            {
                var notReady = new Dictionary<string, object>();
                notReady["ok"] = false;
                notReady["status"] = "Unavailable";
                notReady["error"] = "SWAutoDrawingsAddIn or ONNX models are not ready on this machine.";
                notReady["probe"] = probe;
                return CreateSerializer().Serialize(notReady);
            }

            bool loadedNow = false;
            int loadRc = 0;
            if (!(bool)probe["addInLoadedInProcess"])
            {
                PreserveAddInStartup(AutoDrawingsAddInClsid, delegate
                {
                    loadRc = _swApp.LoadAddIn(addInDllPath);
                });
                if (loadRc != 0 && !(loadRc == 2 && (bool)BuildAutoDrawingProbeData()["addInLoadedInProcess"]))
                    throw new InvalidOperationException("LoadAddInFailed (" + loadRc + ")");
                loadedNow = loadRc == 0;
            }

            // Strictly in-process activation inside SLDWORKS.exe!
            var bridgeType = Type.GetTypeFromCLSID(new Guid(AutoDrawingsBridgeClsid), true);
            object bridgeObj = Activator.CreateInstance(bridgeType);
            if (bridgeObj == null)
                throw new InvalidOperationException("Failed to activate AutoDrawingsComBridge in-process.");

            object rawReturn;
            int baselineCount;
            long watermark;
            try
            {
                var baseline = InspectAutoDrawingTasks("", "", 0);
                if (!baseline.QueueAvailable)
                    throw new InvalidOperationException("Cannot read the auto-drawing queue before enqueue.");
                baselineCount = baseline.TotalTaskCount;
                watermark = taskSequence;
                rawReturn = bridgeType.InvokeMember(
                    "autoGenerateDrawings",
                    BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance,
                    null, bridgeObj, new object[] { specJson });
            }
            finally
            {
                if (Marshal.IsComObject(bridgeObj)) Marshal.ReleaseComObject(bridgeObj);
            }

            string enqueueResult = rawReturn as string ?? Convert.ToString(rawReturn) ?? "";
            if (!string.Equals(enqueueResult, "success", StringComparison.OrdinalIgnoreCase))
            {
                var enqueueErr = new Dictionary<string, object>();
                enqueueErr["ok"] = false;
                enqueueErr["status"] = "EnqueueFailed";
                enqueueErr["enqueueResult"] = enqueueResult;
                enqueueErr["loadedAddInNow"] = loadedNow;
                enqueueErr["loadAddInRc"] = loadRc;
                enqueueErr["error"] = "AutoDrawingsComBridge.autoGenerateDrawings did not return success: " + enqueueResult;
                return CreateSerializer().Serialize(enqueueErr);
            }

            var res = new Dictionary<string, object>();
            res["enqueueResult"] = enqueueResult;
            res["loadedAddInNow"] = loadedNow;
            res["loadAddInRc"] = loadRc;
            res["baselineCount"] = baselineCount;
            res["watermark"] = watermark;
            res["expectedOutputPath"] = expectedOutputPath;
            return SerializeOk(res);
        }

        string HandleAutoDrawingPoll(Dictionary<string, object> payload)
        {
            string inputFilePath = GetString(payload, "inputFilePath", "");
            string expectedOutputPath = GetString(payload, "expectedOutputPath", "");
            long watermark = GetLong(payload, "watermark", -1);
            if (watermark < 0 || watermark > taskSequence) throw new InvalidOperationException("Missing auto-drawing watermark.");
            AutoTaskSnapshot latest = InspectAutoDrawingTasks(expectedOutputPath, inputFilePath, watermark);
            bool terminal = false;

            if (latest.Found)
            {
                // SWAutoDrawingDataClasses.TaskItemStatus:
                // 0=NotYetStarted, 1=InProgress, 2=Cancelled, 3=Failed, 4=Succeeded
                if (latest.StatusCode == 2 || latest.StatusCode == 3 || latest.StatusCode == 4 ||
                    string.Equals(latest.StatusName, "Succeeded", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(latest.StatusName, "Failed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(latest.StatusName, "Cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    terminal = true;
                }
            }

            string finalOutputPath = !string.IsNullOrWhiteSpace(latest.OutputFilePath)
                ? latest.OutputFilePath
                : expectedOutputPath;
            bool outputExists = !string.IsNullOrWhiteSpace(finalOutputPath) && File.Exists(finalOutputPath);
            bool succeeded = terminal &&
                (latest.StatusCode == 4 || string.Equals(latest.StatusName, "Succeeded", StringComparison.OrdinalIgnoreCase)) &&
                outputExists && new FileInfo(finalOutputPath).Length > 0;

            var res = new Dictionary<string, object>();
            res["found"] = latest.Found;
            res["status"] = latest.Found ? latest.StatusName : "Queued";
            res["statusCode"] = latest.StatusCode;
            res["progressPercentage"] = latest.ProgressPercentage;
            res["outputPath"] = finalOutputPath;
            res["outputFileExists"] = outputExists;
            res["taskErrorDetails"] = latest.ErrorDetails ?? "";
            res["totalTaskCount"] = latest.TotalTaskCount;
            res["terminal"] = terminal;
            res["succeeded"] = succeeded;
            return SerializeOk(res);
        }

        string HandleAutoDrawingGenerate(Dictionary<string, object> payload)
        {
            // Never sleep/block on SOLIDWORKS main UI thread because SWAutoDrawingsAddIn uses
            // BackgroundWorker / WPF Dispatcher marshaling back to SW's UI thread.
            // Callers should use auto_drawing_enqueue + out-of-proc auto_drawing_poll.
            return HandleAutoDrawingEnqueue(payload);
        }
    }
}
