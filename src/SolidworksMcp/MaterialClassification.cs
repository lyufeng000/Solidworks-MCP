using System.Text.RegularExpressions;

namespace SolidworksMcp;

internal static class MaterialClassification
{
    internal readonly record struct CostingMaterialProfile(
        string Key,
        string ClassName,
        string DefaultName,
        double Density,
        double PriceUsdPerKg,
        double Machinability,
        double ScrapRecovery,
        string Category);

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex AluminumSeriesRegex = new(
        @"(?<![a-z0-9])[123567]\d{3}(?![a-z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        RegexTimeout);

    internal static bool HasWord(string text, string word)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(word))
            return false;
        return Regex.IsMatch(
            text,
            $@"(?<![a-z0-9]){Regex.Escape(word)}(?![a-z0-9])",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            RegexTimeout);
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        foreach (string term in terms)
        {
            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool HasAnyWord(string text, params string[] words)
    {
        foreach (string word in words)
        {
            if (HasWord(text, word))
                return true;
        }
        return false;
    }

    private static bool IsGenericNonAluminumAlloyMetal(string text) =>
        ContainsAny(text, "nickel", "cobalt", "tungsten", "platinum", "chrome", "chromium", "plated",
            "gold", "silver", "lead", "tin", "inconel", "monel", "hastelloy", "superalloy",
            "镍", "钴", "钨", "铂", "铬", "镀");

    /// <summary>
    /// Classifies a material name/class pair into a Sustainability LCA material family key.
    /// Specific metals precede generic alloy rules; short polymer acronyms use word boundaries.
    /// </summary>
    internal static string ClassifySustainabilityFamily(string? matName, string? matClass = null)
    {
        string text = $"{matClass ?? ""} {matName ?? ""}".Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text))
            return "steel_carbon";

        // 1. Ferrous metals (stainless before carbon steel)
        if (ContainsAny(text, "stainless", "aisi 3", "不锈钢") || HasAnyWord(text, "304", "316", "304l", "316l", "301", "303", "321", "410", "420", "430", "17-4ph"))
            return "steel_stainless";
        if (ContainsAny(text, "iron", "铸铁"))
            return "iron";
        if (ContainsAny(text, "steel", "aisi", "钢") || HasAnyWord(text, "1018", "1020", "1045", "4140", "4340", "s235", "s355", "q235", "q345"))
            return "steel_carbon";

        // 2. Non-ferrous specific metals BEFORE aluminum "alloy"
        if (ContainsAny(text, "copper", "brass", "bronze", "cupronickel", "铜"))
            return "copper";
        if (ContainsAny(text, "titanium", "ti-6al", "ti6al", "钛") || HasAnyWord(text, "ti6", "ti-64"))
            return "titanium";
        if (ContainsAny(text, "magnesium", "镁") || HasAnyWord(text, "az31", "az91"))
            return "magnesium";
        if (ContainsAny(text, "zinc", "zamak", "锌"))
            return "zinc";

        // 3. Aluminum (explicit aluminum/series or generic alloy without competing metal markers)
        if (ContainsAny(text, "alumin", "铝")
            || HasAnyWord(text, "1060", "2014", "2024", "3003", "5052", "6061", "6063", "7075")
            || (HasWord(text, "alloy") && (AluminumSeriesRegex.IsMatch(text) || !IsGenericNonAluminumAlloyMetal(text))))
            return "aluminum";

        // 4. Specific polymers & engineering plastics (before polyolefin PE/PP so PEEK/PET/PETG/Polyester are never misclassified)
        if (HasWord(text, "abs") || ContainsAny(text, "acrylonitrile butadiene"))
            return "abs";
        if (ContainsAny(text, "nylon", "polyamide", "尼龙", "聚酰胺") || HasAnyWord(text, "pa", "pa6", "pa66", "pa11", "pa12", "pa6-gf30", "pa66-gf30"))
            return "nylon";
        if (ContainsAny(text, "polyetheretherketone", "polyethylene terephthalate", "polyester", "polybutylene terephthalate",
                "polycarbonate", "acetal", "delrin", "polylactic", "聚醚醚酮", "聚碳酸酯", "聚甲醛", "聚酯", "涤纶")
            || HasAnyWord(text, "peek", "pet", "petg", "pbt", "pc", "pom", "pla", "psu", "pps", "pei", "ultem", "pmma", "pvc", "ptfe"))
            return "eng_plastic";
        if (ContainsAny(text, "polypropylene", "polyethylene", "聚丙烯", "聚乙烯")
            || HasAnyWord(text, "hdpe", "ldpe", "lldpe", "uhmwpe", "pp", "pe"))
            return "polyolefin";
        if (ContainsAny(text, "rubber", "silicone", "silicon", "elastomer", "橡胶", "硅胶")
            || HasAnyWord(text, "tpu", "tpe", "epdm", "nbr", "viton"))
            return "elastomer";
        if (ContainsAny(text, "plastic", "polymer", "resin", "塑料", "聚合物", "树脂"))
            return "eng_plastic";

        // 5. Ceramics, glass, wood
        if (ContainsAny(text, "glass", "ceramic", "porcelain", "玻璃", "陶瓷"))
            return "glass";
        if (ContainsAny(text, "wood", "oak", "pine", "birch", "maple", "timber", "plywood", "木"))
            return "wood";

        // 6. Noble / plated / other metals (e.g., Platinum, Chrome Plated) fall back to metal baseline
        return "steel_carbon";
    }

    private static readonly CostingMaterialProfile ProfileAluminum1060 = new("1060", "Aluminium Alloys", "1060 Alloy", 2700.0, 2.201, 1.0, 0.25, "metal");
    private static readonly CostingMaterialProfile ProfileAluminum6061 = new("6061", "Aluminium Alloys", "6061 Alloy", 2700.0, 2.65, 1.05, 0.25, "metal");
    private static readonly CostingMaterialProfile ProfileAluminum7075 = new("7075", "Aluminium Alloys", "7075-T6", 2810.0, 4.40, 1.15, 0.25, "metal");
    private static readonly CostingMaterialProfile ProfileAluminumGeneric = new("aluminum", "Aluminium Alloys", "Aluminum Alloy", 2710.0, 2.50, 1.05, 0.25, "metal");
    private static readonly CostingMaterialProfile ProfileStainless304 = new("304", "Steel", "AISI 304", 8000.0, 2.405, 2.6, 0.18, "metal");
    private static readonly CostingMaterialProfile ProfileStainless316 = new("316", "Steel", "AISI 316", 8000.0, 3.60, 2.8, 0.18, "metal");
    private static readonly CostingMaterialProfile ProfileStainlessGeneric = new("stainless", "Steel", "AISI 304", 7950.0, 2.60, 2.6, 0.18, "metal");
    private static readonly CostingMaterialProfile ProfileSteel4140 = new("4140", "Steel", "AISI 4140", 7850.0, 1.45, 2.1, 0.12, "metal");
    private static readonly CostingMaterialProfile ProfileSteel1020 = new("1020", "Steel", "AISI 1020", 7900.0, 0.95, 1.7, 0.12, "metal");
    private static readonly CostingMaterialProfile ProfileCarbonSteel = new("carbon steel", "Steel", "Plain Carbon Steel", 7800.0, 0.90, 1.75, 0.12, "metal");
    private static readonly CostingMaterialProfile ProfileSteelGeneric = new("steel", "Steel", "Plain Carbon Steel", 7850.0, 1.05, 1.85, 0.12, "metal");
    private static readonly CostingMaterialProfile ProfileIron = new("iron", "Iron", "Ductile Iron", 7150.0, 0.85, 1.5, 0.10, "metal");
    private static readonly CostingMaterialProfile ProfileBrass = new("brass", "Copper Alloys", "Brass", 8500.0, 6.20, 0.95, 0.30, "metal");
    private static readonly CostingMaterialProfile ProfileCopper = new("copper", "Copper Alloys", "Copper", 8900.0, 8.80, 1.35, 0.32, "metal");
    private static readonly CostingMaterialProfile ProfileTitanium = new("titanium", "Titanium Alloys", "Ti-6Al-4V", 4430.0, 32.0, 4.2, 0.15, "metal");
    private static readonly CostingMaterialProfile ProfileMagnesium = new("magnesium", "Magnesium Alloys", "Magnesium Alloy", 1780.0, 5.20, 0.90, 0.22, "metal");
    private static readonly CostingMaterialProfile ProfileZinc = new("zinc", "Zinc Alloys", "Zinc Alloy", 6700.0, 2.30, 1.0, 0.20, "metal");
    private static readonly CostingMaterialProfile ProfilePlatinum = new("platinum", "Other Metals", "Platinum", 21450.0, 32000.0, 2.5, 0.50, "metal");
    private static readonly CostingMaterialProfile ProfileAbs = new("abs", "Plastics", "ABS", 1020.0, 2.91, 0.65, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePla = new("pla", "Plastics", "PLA", 1240.0, 2.40, 0.65, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePetg = new("petg", "Plastics", "PETG", 1270.0, 2.80, 0.65, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePet = new("pet", "Plastics", "PET", 1380.0, 2.30, 0.65, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePolyester = new("polyester", "Plastics", "Polyester", 1350.0, 2.60, 0.68, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfileNylon = new("nylon", "Plastics", "PA66 Nylon", 1140.0, 4.10, 0.75, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePolycarbonate = new("pc", "Plastics", "Polycarbonate", 1200.0, 3.80, 0.75, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePom = new("pom", "Plastics", "Acetal (POM)", 1410.0, 3.20, 0.60, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePeek = new("peek", "Plastics", "PEEK", 1320.0, 85.0, 1.30, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePp = new("pp", "Plastics", "Polypropylene", 910.0, 1.85, 0.65, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePe = new("pe", "Plastics", "HDPE", 950.0, 1.75, 0.65, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfilePlasticGeneric = new("plastic", "Plastics", "ABS", 1050.0, 2.80, 0.65, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfileCarbonFiber = new("carbon", "Carbon Fibers", "Carbon Fiber Composite", 1600.0, 28.0, 3.2, 0.0, "composite");
    private static readonly CostingMaterialProfile ProfileSilicone = new("silicon", "Silicons", "Silicone", 1150.0, 5.50, 0.8, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfileRubber = new("rubber", "Rubber", "Silicone Rubber", 1180.0, 3.60, 0.9, 0.0, "plastic");
    private static readonly CostingMaterialProfile ProfileWood = new("wood", "Woods", "Hardwood", 650.0, 1.80, 0.5, 0.0, "wood");

    /// <summary>
    /// Classifies a Costing material probe string into a built-in material profile.
    /// Avoids substring false positives such as Copper/Zinc Alloy -> Aluminum, PEEK/PET/PETG/Polyester -> PE,
    /// and Platinum/Chrome Plated -> PLA.
    /// </summary>
    internal static CostingMaterialProfile ClassifyCostingProfile(string? probeText, string methodKey = "machining")
    {
        string text = (probeText ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(text))
        {
            // 1. Ferrous metals
            if (HasWord(text, "316") || HasWord(text, "316l")) return ProfileStainless316;
            if (HasWord(text, "304") || HasWord(text, "304l")) return ProfileStainless304;
            if (ContainsAny(text, "stainless", "不锈钢")) return ProfileStainlessGeneric;
            if (HasWord(text, "4140")) return ProfileSteel4140;
            if (HasWord(text, "1020")) return ProfileSteel1020;
            if (ContainsAny(text, "carbon steel")) return ProfileCarbonSteel;
            if (ContainsAny(text, "iron", "铸铁")) return ProfileIron;
            if (ContainsAny(text, "steel", "钢")) return ProfileSteelGeneric;

            // 2. Specific non-ferrous metals BEFORE generic aluminum alloy
            if (ContainsAny(text, "brass", "黄铜")) return ProfileBrass;
            if (ContainsAny(text, "copper", "bronze", "铜")) return ProfileCopper;
            if (ContainsAny(text, "titanium", "ti-6al", "ti6al", "钛") || HasAnyWord(text, "ti6", "ti-64")) return ProfileTitanium;
            if (ContainsAny(text, "magnesium", "镁")) return ProfileMagnesium;
            if (ContainsAny(text, "zinc", "zamak", "锌")) return ProfileZinc;
            if (ContainsAny(text, "platinum", "铂")) return ProfilePlatinum;

            // 3. Aluminum grades & alloys
            if (HasWord(text, "1060")) return ProfileAluminum1060;
            if (HasWord(text, "6061")) return ProfileAluminum6061;
            if (HasWord(text, "7075")) return ProfileAluminum7075;
            if (ContainsAny(text, "alumin", "铝")
                || HasAnyWord(text, "2014", "2024", "3003", "5052", "6063")
                || (HasWord(text, "alloy") && (AluminumSeriesRegex.IsMatch(text) || !IsGenericNonAluminumAlloyMetal(text))))
                return ProfileAluminumGeneric;

            // 4. Specific plastics (all short acronyms require word boundaries; PEEK/PETG/PET/Polyester precede PE)
            if (HasWord(text, "peek") || ContainsAny(text, "polyetheretherketone", "聚醚醚酮")) return ProfilePeek;
            if (HasWord(text, "petg")) return ProfilePetg;
            if (HasWord(text, "pet") || ContainsAny(text, "polyethylene terephthalate")) return ProfilePet;
            if (ContainsAny(text, "polyester", "polybutylene terephthalate", "聚酯", "涤纶") || HasWord(text, "pbt")) return ProfilePolyester;
            if (HasWord(text, "abs") || ContainsAny(text, "acrylonitrile butadiene")) return ProfileAbs;
            if (HasWord(text, "pla") || ContainsAny(text, "polylactic")) return ProfilePla;
            if (ContainsAny(text, "nylon", "polyamide", "尼龙") || HasAnyWord(text, "pa6", "pa66", "pa12", "pa")) return ProfileNylon;
            if (ContainsAny(text, "polycarbonate", "聚碳酸酯") || HasWord(text, "pc")) return ProfilePolycarbonate;
            if (HasWord(text, "pom") || ContainsAny(text, "acetal", "delrin", "聚甲醛")) return ProfilePom;
            if (ContainsAny(text, "polypropylene", "聚丙烯") || HasWord(text, "pp")) return ProfilePp;
            if (ContainsAny(text, "polyethylene", "聚乙烯") || HasAnyWord(text, "hdpe", "ldpe", "lldpe", "uhmwpe", "pe")) return ProfilePe;
            if (ContainsAny(text, "silicone", "silicon", "硅胶")) return ProfileSilicone;
            if (ContainsAny(text, "rubber", "elastomer", "橡胶") || HasAnyWord(text, "tpu", "tpe", "epdm")) return ProfileRubber;
            if (ContainsAny(text, "plastic", "polymer", "塑", "聚合物")) return ProfilePlasticGeneric;

            // 5. Composites, wood, chrome/plated metals (after ABS so "Chrome Plated ABS" stays ABS)
            if (ContainsAny(text, "carbon", "碳纤维")) return ProfileCarbonFiber;
            if (ContainsAny(text, "wood", "木")) return ProfileWood;
            if (ContainsAny(text, "chrome", "chromium", "plated", "nickel", "cobalt", "tungsten", "铬", "镀", "镍"))
                return ProfileSteelGeneric;
        }

        return methodKey is "plastic" or "printing_3d" ? ProfileAbs : ProfileCarbonSteel;
    }
}
