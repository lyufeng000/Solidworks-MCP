using System.IO.Compression;
using System.Xml;
using SolidworksMcp;

static class VisualTests
{
    public static void Run()
    {
        const string part = "df0c743d-e5ce-4ed9-8e86-4a3b1f5d63aa";
        const string mesh = "7097b2fa-0045-4d64-8596-dd23fbe1b015";
        const string mat = "3b6674e0-d998-45b6-8bae-297370bba2e5";
        const string camera = "b77574c6-37cc-461d-b4a0-d54b384caccd";
        const string body = $"""
            <ProjectDocument Version="34.01" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
                <BaseNode xsi:type="ModelInstanceNode"/>
                <BaseNode xsi:type="CameraNode" Guid="{camera}" Name="View1"/>
                <BaseNode xsi:type="InventoryPartNode" Guid="{part}">
                    <MeshConstructionInfo><PackagedMeshHandle><Guid>{mesh}</Guid></PackagedMeshHandle></MeshConstructionInfo>
                </BaseNode>
                <BaseNode xsi:type="InventoryMaterialNode" Name="Red" Guid="{mat}"/>
                <BaseNode xsi:type="PartInstanceVariantNode">
                    <InventoryPartGuid>{part}</InventoryPartGuid><MaterialGuid>{mat}</MaterialGuid>
                </BaseNode>
            </ProjectDocument>
            """;
        var root = Directory.CreateTempSubdirectory("visualize-test-");
        var file = Path.Combine(root.FullName, "sample.svpj");
        try
        {
            void Verify(string test, string xml = body, string asset = mesh, string view = camera, bool valid = false)
            {
                using (var fs = new FileStream(file, FileMode.Create))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    using (var w = new StreamWriter(zip.CreateEntry("Project.xml").Open())) w.Write(xml);
                    using (var w = new StreamWriter(zip.CreateEntry("Currents.xml").Open()))
                        w.Write($"<ProjectCurrentsStorage><Camera>{view}</Camera></ProjectCurrentsStorage>");
                    using (var w = zip.CreateEntry($"Assets/{asset}.bmd").Open()) w.WriteByte(1);
                }
                try
                {
                    var state = VisualProject.Read(file);
                    if (!valid || state.Camera != "View1" || state.Parts != 1 || state.MeshBytes != 1 ||
                        state.Materials.Single() != "Red") throw new Exception(test);
                }
                catch (Exception e) when (!valid && e is InvalidDataException or XmlException) { }
                Console.WriteLine("PASS Visualize " + test);
            }
            Verify("mesh, material and active camera references", valid: true);
            Verify("unrelated mesh cannot satisfy reference", asset: part);
            Verify("orphaned material rejected", body.Replace($"<MaterialGuid>{mat}", $"<MaterialGuid>{part}"));
            Verify("missing current camera rejected", view: mesh);
            Verify("DTD rejected", "<!DOCTYPE ProjectDocument>" + body);
            Verify("unknown project rejected", "<Other/>");
        }
        finally { File.Delete(file); root.Delete(); }
    }
}
