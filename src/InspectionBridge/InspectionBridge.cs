// .NET Framework add-in loaded by SOLIDWORKS only during an explicit Inspection operation.
// The caller supplies a single document-bound request. No shell, macro or callback code is accepted.
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swpublished;
using SolidWorks.Interop.swinspectionAddIn;

[assembly: ComVisible(true)]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: Guid("DBDEA942-DBF6-40C8-B675-3E72F8BEC789")]

namespace SolidworksMcp.Inspection
{
    [ComVisible(true), Guid("BE1DB7AF-0F44-494B-ACF8-6B77062CC0FE"), ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class Bridge : ISwAddin
    {
        public bool DisconnectFromSW() { return true; }

        public bool ConnectToSW(object instance, int cookie)
        {
            try
            {
                var app = (ISldWorks)instance;
                string channel = @"Local\SolidworksMcp.Inspection." + app.GetProcessID();
                using (var map = MemoryMappedFile.OpenExisting(channel))
                using (var stream = map.CreateViewStream())
                {
                    var reader = new BinaryReader(stream);
                    if (reader.ReadString() != "Inspection/1") return false;
                    string error = "";
                    try { Run(app, reader.ReadString(), reader.ReadString(), reader.ReadString()); }
                    catch (Exception e) { error = e.GetBaseException().Message; }
                    stream.Position = 0;
                    var writer = new BinaryWriter(stream);
                    writer.Write("Inspection/complete");
                    writer.Write(error);
                    writer.Flush();
                    return true;
                }
            }
            catch { return false; }
        }

        static void Run(ISldWorks app, string action, string path, string template)
        {
            var doc = app.IActiveDoc2;
            var drawing = doc as IDrawingDoc;
            if (drawing == null || doc.IsOpenedReadOnly() || String.IsNullOrWhiteSpace(path) ||
                !String.Equals(doc.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The active drawing changed or is read-only.");
            var api = (IInspectionAddinMgr)app.GetAddInObject("Inspection.ExtSwAddin");
            if (api == null) throw new InvalidOperationException("Inspection is not loaded.");
            if (action == "create")
            {
                if (api.GetInspectionProjectData() != null) throw new InvalidOperationException("A project already exists.");
                if (!File.Exists(template) || !String.Equals(Path.GetExtension(template), ".swidot", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Invalid Inspection template.");
                var data = api.CreateInspectionProjectData(template);
                if (data == null) throw new InvalidOperationException("Unable to read the template.");
                int error;
                var project = api.CreateInspectionProject(data, false, out error);
                if (error != 0 || project == null || api.GetInspectionProjectData() == null)
                    throw new InvalidOperationException("Inspection project error " + error);
                return;
            }
            if (api.GetInspectionProjectData() == null) throw new InvalidOperationException("No active Inspection project.");
            if (action == "balloons")
            {
                var settings = api.GetBalloonSettings();
                if (settings == null || !api.AddOrEditBalloons(settings))
                    throw new InvalidOperationException("Failed to apply balloon settings.");
                return;
            }
            if (action != "add") throw new InvalidOperationException("Unknown operation.");
            var annotations = new List<object>();
            var sheet = (IView)drawing.GetFirstView();
            for (var v = (IView)sheet.GetNextView(); v != null; v = (IView)v.GetNextView())
                for (var d = (IDisplayDimension)v.GetFirstDisplayDimension5(); d != null; d = (IDisplayDimension)d.GetNext5())
                    annotations.Add(d.GetAnnotation());
            if (annotations.Count == 0) throw new InvalidOperationException("No dimensions on the current sheet.");
            object items = annotations.ToArray();
            api.AddCharacteristics(ref items);
        }
    }
}
