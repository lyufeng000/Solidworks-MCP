// Compiled with the installed .NET Framework compiler for the SOLIDWORKS process.
// One fixed, document-bound request per load. Never accept a script or assembly path.
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swpublished;

[assembly: ComVisible(true)]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: Guid("28FDC78D-BEF9-4A8B-B474-2D2CB574F3F6")]

namespace SolidworksMcp.Native
{
    // Method order and parameter types from the installed swscanto3d.tlb.
    // IDispatch reports success with empty arrays on 34.5.2. Use the dual
    // interface in-process. No type-library registration is required.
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

    // Only the read paths of the cmotionswapi.tlb 3.0 dual interfaces.
    // The gaps preserve the vtable positions of unused methods.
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

    [ComVisible(true), Guid("6754E979-C843-4C92-81F1-214DF2103362"), ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class Bridge : ISwAddin
    {
        public bool DisconnectFromSW() { return true; }

        public bool ConnectToSW(object instance, int cookie)
        {
            try
            {
                var app = (ISldWorks)instance;
                string channel = @"Local\SolidworksMcp.Native." + app.GetProcessID();
                using (var map = MemoryMappedFile.OpenExisting(channel))
                using (var stream = map.CreateViewStream())
                {
                    var reader = new BinaryReader(stream);
                    if (reader.ReadString() != "Native/1") return false;
                    var writer = new BinaryWriter(stream);
                    try
                    {
                        string action = reader.ReadString();
                        var doc = app.IActiveDoc2;
                        if (doc == null || doc.GetTitle() != reader.ReadString() || (doc.GetPathName() ?? "") != reader.ReadString())
                            throw new InvalidOperationException("The active document changed.");
                        if (action == "scan") ReadMesh(doc, reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), writer);
                        else if (action == "motion") ReadMotion(app, doc, writer);
                        else throw new InvalidOperationException("Unsupported native operation.");
                    }
                    catch (Exception e) { Reply(writer, e.GetBaseException().Message); }
                    writer.Flush();
                    return true;
                }
            }
            catch { return false; }
        }

        static void Reply(BinaryWriter writer, string error)
        {
            writer.BaseStream.Position = 0;
            writer.Write("Native/complete");
            writer.Write(error);
        }

        [DllImport("oleaut32.dll", PreserveSig = false)]
        static extern void GetActiveObject(ref Guid classId, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

        static void ReadMotion(ISldWorks app, IModelDoc2 doc, BinaryWriter writer)
        {
            if (!(doc is IAssemblyDoc)) throw new InvalidOperationException("Motion requires an assembly.");
            Guid classId = new Guid("A5CBFA81-EEA3-43FE-8624-CEA25D868080");
            object root = null, assembly = null, mech = null, elements = null, plots = null, simulation = null;
            try
            {
                GetActiveObject(ref classId, IntPtr.Zero, out root);
                var addin = (IDDMAddin)root;
                var sw = addin.GetCADInterface() as ISldWorks;
                if (sw == null || sw.GetProcessID() != app.GetProcessID())
                    throw new InvalidOperationException("Motion belongs to a different SOLIDWORKS instance.");
                assembly = addin.get_ActiveAssembly();
                var active = (IDDMAssembly)assembly;
                if (active == null || !Object.ReferenceEquals(active.get_Assembly(), doc))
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
                if (!Object.ReferenceEquals(doc, app.IActiveDoc2))
                    throw new InvalidOperationException("The active assembly changed during the read.");
                Reply(writer, "");
                writer.Write(sw.GetProcessID());
                writer.Write(product);
                writer.Write(enabled);
                writer.Write(blocked);
                writer.Write(mech != null);
                writer.Write(itemCount);
                writer.Write(plotCount);
                writer.Write(simulated);
                writer.Write(frames);
                writer.Write(time);
                writer.Write(frame);
            }
            finally
            {
                // Balance only these legacy interface acquisitions. The host application
                // and active model are owned by SOLIDWORKS and may share RCWs.
                foreach (var value in new[] { simulation, plots, elements, mech, assembly, root })
                    if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
            }
        }

        static void ReadMesh(IModelDoc2 doc, int index, int points, int facets, BinaryWriter writer)
        {
            if (!(doc is IPartDoc) || index < 1 || points < 3 || facets < 1 ||
                24L*points + 12L*facets > Math.Min(100663296, writer.BaseStream.Length - 1024))
                throw new InvalidOperationException("Invalid mesh size.");
            var api = (IScanTo3D)doc.Extension.GetScanto3D();
            int p, f;
            object xyz, triangles;
            if (api == null || index > api.GetMeshCount() || !api.GetMeshDataCountAtIndex(index, out p, out f)
                || p != points || f != facets || !api.GetMeshDataAtIndex(index, out xyz, out triangles))
                throw new InvalidOperationException("Mesh unavailable or changed.");
            var v = xyz as double[];
            var t = triangles as int[];
            if (v == null || v.Length != 3*p || t == null || t.Length != 3*f)
                throw new InvalidOperationException("Inconsistent ScanTo3D mesh arrays.");
            Reply(writer, "");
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
                int n = Math.Min(bytes-i, buf.Length);
                Buffer.BlockCopy(source, i, buf, 0, n);
                writer.Write(buf, 0, n);
            }
        }
    }
}
