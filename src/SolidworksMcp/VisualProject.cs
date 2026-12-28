using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace SolidworksMcp;

// Read the newly produced project, independently of the add-in's return status.
// There is no extraction and no evaluation of external assets or XML references.
internal static class VisualProject
{
    internal sealed record Snapshot(string? Version, string? Camera, int ModelCount, int Parts,
        string[] Cameras, string[] Lights, string[] Materials, string[] Backgrounds, int AnimationCount,
        int MeshAssets, long MeshBytes);
    internal static Snapshot Read(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        XDocument Xml(string name)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Visualize 工程缺少 {name}。");
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 128L << 20
            });
            return XDocument.Load(reader);
        }
        var project = Xml("Project.xml");
        var currents = Xml("Currents.xml");
        if (project.Root?.Name != "ProjectDocument" || currents.Root?.Name != "ProjectCurrentsStorage")
            throw new InvalidDataException("无法识别 Visualize 工程结构。");
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var nodes = project.Descendants("BaseNode").ToLookup(n => (string?)n.Attribute(xsi + "type"));
        string[] Names(string type) => nodes[type].Select(n => (string?)n.Attribute("Name") ?? "").ToArray();
        var active = (string?)currents.Root.Element("Camera");
        var camera = nodes["CameraNode"].SingleOrDefault(n => (string?)n.Attribute("Guid") == active);
        var assets = zip.Entries.Where(e => e.FullName.StartsWith("Assets/", StringComparison.Ordinal)
            && e.Name.EndsWith(".bmd", StringComparison.OrdinalIgnoreCase) && e.Length > 0).ToArray();
        var meshes = nodes["InventoryPartNode"].Where(n => n.Element("MeshConstructionInfo") != null)
            .ToDictionary(n => (string)n.Attribute("Guid")!,
                n => (string?)n.Element("MeshConstructionInfo")?.Element("PackagedMeshHandle")?.Element("Guid"),
                StringComparer.OrdinalIgnoreCase);
        var present = assets.Select(e => Path.GetFileNameWithoutExtension(e.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var materials = nodes["InventoryMaterialNode"].Select(e => (string?)e.Attribute("Guid"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var live = nodes["PartInstanceVariantNode"].Where(n =>
            Guid.TryParse((string?)n.Element("InventoryPartGuid"), out var id) && id != Guid.Empty).ToArray();
        foreach (var node in live)
        {
            string part = node.Element("InventoryPartGuid")!.Value;
            if (!meshes.TryGetValue(part, out string? mesh) || string.IsNullOrWhiteSpace(mesh) || !present.Contains(mesh))
                throw new InvalidDataException("零件关联的 Visualize 几何资源缺失。");
            var appearance = (string?)node.Element("MaterialGuid");
            if (Guid.TryParse(appearance, out var id) && id != Guid.Empty && !materials.Contains(appearance))
                throw new InvalidDataException("零件关联的 Visualize 材质缺失。");
        }
        int parts = live.Length;
        int models = nodes["ModelInstanceNode"].Count();
        if (models == 0 || parts == 0 || assets.Length == 0 || camera == null)
            throw new InvalidDataException("Visualize 工程缺少模型、几何或活动相机。请检查工程内容。");
        return new((string?)project.Root.Attribute("Version"), (string?)camera.Attribute("Name"), models,
            parts, Names("CameraNode"), Names("LightNode"), Names("InventoryMaterialNode"),
            Names("BackgroundNode"), nodes["AnimationNode"].Count(), assets.Length, assets.Sum(a => a.Length));
    }
}
