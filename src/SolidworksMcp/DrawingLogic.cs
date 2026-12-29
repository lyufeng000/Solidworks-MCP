namespace SolidworksMcp;

internal static class DrawingLogic
{
    private static readonly string[][] StandardViewAliases =
    [
        ["*Front", "*前视", "*前視", "*正面", "Front", "前视", "前視"],
        ["*Back", "*后视", "*後視", "*背面", "Back", "后视", "後視"],
        ["*Left", "*左视", "*左視", "*左侧", "Left", "左视", "左視"],
        ["*Right", "*右视", "*右視", "*右侧", "Right", "右视", "右視"],
        ["*Top", "*上视", "*上視", "*顶部", "Top", "上视", "上視"],
        ["*Bottom", "*下视", "*下視", "*底部", "Bottom", "下视", "下視"],
        ["*Isometric", "*等轴测", "*等角視", "*等角", "Isometric", "等轴测", "等角視"],
        ["*Trimetric", "*三轴测", "*不等角視", "Trimetric", "三轴测", "不等角視"],
        ["*Dimetric", "*上下二等角轴测", "*二等角轴测", "*二等角視", "*正二测", "Dimetric", "上下二等角轴测", "二等角轴测"],
    ];

    /// <summary>
    /// Resolves a requested drawing model view name against the model's actual available view names
    /// without relying on fragile fixed array indices from GetModelViewNames().
    /// </summary>
    internal static string ResolveModelViewName(string requestedViewName, IReadOnlyList<string> availableViewNames)
    {
        if (string.IsNullOrWhiteSpace(requestedViewName))
            throw new ArgumentException("必须指定 viewName。");

        string trimmed = requestedViewName.Trim();

        // 1. Direct exact match against existing views (handles custom views & localized names)
        foreach (string avail in availableViewNames)
        {
            if (string.Equals(avail, trimmed, StringComparison.OrdinalIgnoreCase))
                return avail;
        }

        string withStar = trimmed.StartsWith('*') ? trimmed : "*" + trimmed;
        string withoutStar = trimmed.TrimStart('*');
        foreach (string avail in availableViewNames)
        {
            if (string.Equals(avail, withStar, StringComparison.OrdinalIgnoreCase)
                || string.Equals(avail, withoutStar, StringComparison.OrdinalIgnoreCase))
                return avail;
        }

        // 2. Match via standard view bilingual alias table against actual existing model views
        foreach (string[] group in StandardViewAliases)
        {
            if (!group.Any(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, withStar, StringComparison.OrdinalIgnoreCase)))
                continue;

            foreach (string alias in group)
            {
                string? hit = availableViewNames.FirstOrDefault(v =>
                    string.Equals(v, alias, StringComparison.OrdinalIgnoreCase));
                if (hit != null)
                    return hit;
            }

            // If model did not report a localized match, fall back to canonical "*ViewName"
            return group[0];
        }

        return trimmed;
    }

    /// <summary>
    /// Checks whether a proposed section/detail view label collides with an existing sheet view label,
    /// ignoring ASCII case ("a" collides with "A").
    /// </summary>
    internal static bool HasDuplicateViewLabel(IEnumerable<string?> existingLabels, string candidateLabel)
    {
        if (string.IsNullOrWhiteSpace(candidateLabel))
            return false;

        string target = candidateLabel.Trim();
        foreach (string? label in existingLabels)
        {
            if (!string.IsNullOrWhiteSpace(label) && string.Equals(label.Trim(), target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Transforms a sheet-space point (metres) into view sketch space (metres),
    /// accounting for view translation (tx, ty), scale, and in-plane rotation angleRad (CCW radians).
    /// </summary>
    internal static (double Vx, double Vy) SheetToViewPoint(
        double sheetXM,
        double sheetYM,
        double tx,
        double ty,
        double scale,
        double angleRad)
    {
        double dx = (sheetXM - tx) / scale;
        double dy = (sheetYM - ty) / scale;
        if (Math.Abs(angleRad) < 1e-12)
            return (dx, dy);

        double cos = Math.Cos(angleRad);
        double sin = Math.Sin(angleRad);
        return (dx * cos + dy * sin, -dx * sin + dy * cos);
    }

    /// <summary>
    /// Selects the standard BOM template matching SOLIDWORKS current UI language first,
    /// falling back to english, chinese-simplified, then any installed language directory.
    /// </summary>
    internal static string ResolveBomTemplate(string? requestedPath, string? currentLanguage, string langRootDir)
    {
        if (requestedPath != null)
        {
            if (!Path.IsPathFullyQualified(requestedPath))
                throw new ArgumentException("必须提供绝对路径。");
            string full = Path.GetFullPath(requestedPath);
            if (!Path.GetExtension(full).Equals(".sldbomtbt", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                throw new InvalidOperationException("请指定现有的 BOM 模板。");
            return full;
        }

        if (!Directory.Exists(langRootDir))
            throw new InvalidOperationException("未安装标准 BOM 模板，请指定 template。");

        string normalizedLang = (currentLanguage ?? "").Trim();
        int Rank(string dir)
        {
            string name = Path.GetFileName(dir);
            if (!string.IsNullOrEmpty(normalizedLang) && name.Equals(normalizedLang, StringComparison.OrdinalIgnoreCase))
                return 0;
            if (name.Equals("english", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (name.Equals("chinese-simplified", StringComparison.OrdinalIgnoreCase))
                return 2;
            return 3;
        }

        return Directory.EnumerateDirectories(langRootDir)
            .OrderBy(Rank)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(d => Path.Combine(d, "bom-standard.sldbomtbt"))
            .FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("未安装标准 BOM 模板，请指定 template。");
    }

    // Values match SolidWorks.Interop.swconst.swBalloonFit_e
    internal const int SwBalloonFitTightest = 0;
    internal const int SwBalloonFit1Char = 1;
    internal const int SwBalloonFit2Chars = 2;
    internal const int SwBalloonFit3Chars = 3;
    internal const int SwBalloonFit4Chars = 4;
    internal const int SwBalloonFit5Chars = 5;

    /// <summary>
    /// Chooses a SOLIDWORKS circular balloon fit enum value sized to hold the given balloon text
    /// without overflowing at 3+ digits (100, 1000, ...).
    /// 1-2 chars keep 2-char uniform circles; 3-5 chars step up to 3/4/5 chars; 6+ chars use Tightest.
    /// </summary>
    internal static int ResolveBalloonFit(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("气泡文本不能为空。");

        int length = text.Trim().Length;
        return length switch
        {
            <= 2 => SwBalloonFit2Chars,
            3 => SwBalloonFit3Chars,
            4 => SwBalloonFit4Chars,
            5 => SwBalloonFit5Chars,
            _ => SwBalloonFitTightest
        };
    }

    /// <summary>
    /// Formats a 1-based inspection balloon item number and its matching swBalloonFit_e enum value.
    /// </summary>
    internal static (string Text, int BalloonFit) FormatInspectionBalloon(int itemNumber)
    {
        if (itemNumber <= 0)
            throw new ArgumentOutOfRangeException(nameof(itemNumber), "检验气泡编号必须为正整数。");

        string text = itemNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (text, ResolveBalloonFit(text));
    }
}
