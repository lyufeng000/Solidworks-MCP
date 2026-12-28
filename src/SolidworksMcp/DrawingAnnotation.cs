using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    const string RequirementsTag = "SWCLI_Note_";
    static IView[] ViewsWithSheet(IDrawingDoc drawing) =>
        SheetViews(drawing).Prepend(Required<IView>(drawing.GetFirstView(), "图纸")).ToArray();

    static IEnumerable<ITableAnnotation> BomTables(IDrawingDoc drawing)
    {
        foreach (var v in ViewsWithSheet(drawing))
            foreach (var table in Items(v.GetTableAnnotations()).OfType<ITableAnnotation>())
                if (table.Type == (int)swTableAnnotationType_e.swTableAnnotation_BillOfMaterials) yield return table;
    }

    static object BomSnapshot(ITableAnnotation table)
    {
        int rows = table.RowCount, columns = table.ColumnCount;
        int take = Math.Min(rows, 500);
        Need(columns is >= 0 and <= 256, "表格列数异常或过大。");
        var cells = Enumerable.Range(0, take).Select(i => Enumerable.Range(0, columns)
            .Select(j => table.get_DisplayedText2(i, j, false)).ToArray()).ToArray();
        return new { rows, columns, truncated = take < rows, cells, positionMm = SheetCoordinates(table.GetAnnotation().GetPosition()) };
    }

    static INote[] RequirementNotes(IDrawingDoc drawing) => ViewsWithSheet(drawing).SelectMany(v => Items(v.GetNotes()))
        .OfType<INote>().Where(n => n.TagName?.StartsWith(RequirementsTag, StringComparison.Ordinal) == true).ToArray();

    string BomTemplate(string? requested)
    {
        string? currentLang = null;
        try { currentLang = App.GetCurrentLanguage(); } catch { }
        return DrawingLogic.ResolveBomTemplate(requested, currentLang, Path.Combine(SwCompatibility.InstallDir, "lang"));
    }

    static (int Kind, double? Lower, double? Upper) ToleranceValues(IDimensionTolerance t)
    {
        int kind = t.Type;
        double? lo = t.GetMinValue2(out var l) == 0 ? l : null;
        double? hi = t.GetMaxValue2(out var h) == 0 ? h : null;
        return (kind, lo, hi);
    }

    object? DimensionSnapshot(IDisplayDimension display, string owner)
    {
        if (display.GetDimension2(0) is not IDimension dim) return null;
        var tol = ToleranceValues(dim.Tolerance);
        return new { display = Ref(display, owner), name = dim.FullName, valueSI = dim.SystemValue, displayType = display.Type2,
            toleranceType = tol.Kind, lowerSI = tol.Lower, upperSI = tol.Upper,
            positionMm = SheetCoordinates(((IAnnotation)display.GetAnnotation()).GetPosition()) };
    }

    void ChangeTolerance(IDrawingDoc drawing, string? model, string? display, string? type, double? low, double? high, bool confirm)
    {
        Need(confirm && model != null && display != null, "此操作会修改源模型。请指定 display、model 和 confirm=true。");
        var src = Document(model!, false);
        Need(!src.IsOpenedReadOnly(), "源模型为只读。");
        var obj = Resolve(display!);
        var match = (from view in SheetViews(drawing) from d in ViewDimensions(view) where Same(d, obj) select (view,d)).FirstOrDefault();
        Need(match.view != null && Same(match.view.ReferencedDocument, src), "显示尺寸不在本页或不属于所选模型。");
        var dim = Required<IDimension>(match.d.GetDimension2(0), "读取模型尺寸");
        Need(match.d.Type2 is (int)swDimensionType_e.swLinearDimension or (int)swDimensionType_e.swHorLinearDimension
            or (int)swDimensionType_e.swVertLinearDimension or (int)swDimensionType_e.swDiameterDimension
            or (int)swDimensionType_e.swRadialDimension, "仅支持线性、径向和直径尺寸。");
        var newKind = type switch { "none" => swTolType_e.swTolNONE, "basic" => swTolType_e.swTolBASIC,
            "bilateral" => swTolType_e.swTolBILAT, "symmetric" => swTolType_e.swTolSYMMETRIC,
            "limits" => swTolType_e.swTolLIMIT, _ => throw new ArgumentException("指定有效的 toleranceType。") };
        bool offsets = type is "bilateral" or "symmetric" or "limits";
        if (type == "symmetric")
        {
            Need(high > 0 && (low == null || low == -high), "对称公差需要正 upperMm。");
            low = -high;
        }
        Need(offsets ? low.HasValue && high.HasValue && low <= high && dim.SystemValue + Mm(low.Value) >= 0 :
            low == null && high == null, "公差上下限不完整、顺序不正确或该类型不接受偏差。");
        double min = Mm(low ?? 0), max = Mm(high ?? 0);
        var t = dim.Tolerance;
        var prior = ToleranceValues(t);
        Need(prior.Kind is >= 0 and <= 4, "原尺寸使用配合或其他特殊公差，未覆盖。");
        string? viewConfig = null;
        try { viewConfig = match.view?.ReferencedConfiguration; } catch { }
        string? srcActiveConfig = null;
        try { srcActiveConfig = src.ConfigurationManager?.ActiveConfiguration?.Name; } catch { }
        int configCount = 1;
        try { configCount = src.GetConfigurationCount(); } catch { }
        int configOpt;
        object? configNames;
        if (!string.IsNullOrWhiteSpace(viewConfig)
            && !string.Equals(viewConfig, srcActiveConfig, StringComparison.OrdinalIgnoreCase))
        {
            configOpt = (int)swSetValueInConfiguration_e.swSetValue_InSpecificConfigurations;
            configNames = new[] { viewConfig };
        }
        else
        {
            configOpt = (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration;
            configNames = null;
        }
        // SW 2026 sldapiu.dll::auDimTolerance_c::SetValues2 checks hasMultipleConfigurations() and
        // unconditionally returns false on single-configuration models; use SetValues on 1-config models
        // (no other configs to mutate) and SetValues2 on multi-config models for strict config isolation.
        static bool WriteToleranceValues(IDimensionTolerance tol, double minVal, double maxVal, int cfgCount, int cfgOpt, object? cfgNames) =>
            cfgCount > 1 ? tol.SetValues2(minVal, maxVal, cfgOpt, cfgNames) : tol.SetValues(minVal, maxVal);
        try
        {
            t.Type = (int)newKind;
            if (offsets) Need(WriteToleranceValues(t, min, max, configCount, configOpt, configNames), "公差偏差写入失败。");
            var actual = ToleranceValues(dim.Tolerance);
            Need(actual.Kind == (int)newKind && (!offsets || actual.Upper.HasValue && Math.Abs(actual.Upper.Value-max) < 1e-9
                && (type=="symmetric" || actual.Lower.HasValue && Math.Abs(actual.Lower.Value-min) < 1e-9)), "公差回读与目标不一致。");
        }
        catch (Exception primaryError)
        {
            try
            {
                t.Type = prior.Kind;
                if (prior.Lower.HasValue || prior.Upper.HasValue)
                    WriteToleranceValues(t, prior.Lower ?? 0, prior.Upper ?? 0, configCount, configOpt, configNames);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException($"写入公差失败且恢复原公差失败：{rollbackError.Message}", primaryError, rollbackError);
            }
            throw;
        }
    }

    public object DrawingAnnotation(string document, string action, string? view, double? x, double? y, string? template,
        string bomType, string? text, string tag, string? display, string? model, string? toleranceType, double? low, double? high, bool confirm)
    {
        var doc = Document(document);
        var drawing = Required<IDrawingDoc>(doc, "活动工程图");
        var sheet = Required<ISheet>(drawing.GetCurrentSheet(), "当前页");
        double width=0, height=0;
        sheet.GetSize(ref width, ref height);
        if (action != "read") Need(!doc.IsOpenedReadOnly() && drawing.GetEditSheet() && !drawing.GetEditBlock(), "请使用可写图纸，先退出图纸格式和块编辑。");
        if (action == "bom")
        {
            var v = FindSheetView(drawing, view);
            Need(v.ReferencedDocument is IAssemblyDoc, "BOM 需要已解析的装配视图。");
            var pt = SheetPoint(x,y,width,height);
            var kind = bomType switch { "top"=>swBomType_e.swBomType_TopLevelOnly, "parts"=>swBomType_e.swBomType_PartsOnly,
                "indented"=>swBomType_e.swBomType_Indented, _ => throw new ArgumentException("bomType 支持 parts、top、indented。") };
            Need(!BomTables(drawing).Any(), "当前页已有 BOM，未重复插入。");
            var bom = v.InsertBomTable6(false, pt.X, pt.Y, (int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft,
                (int)kind, bomType == "top" ? "" : v.ReferencedConfiguration, BomTemplate(template), false,
                (int)(bomType == "indented" ? swNumberingType_e.swNumberingType_Detailed : swNumberingType_e.swNumberingType_None),
                false, false, false);
            Need(bom != null, "插入 BOM 失败，请检查表格模板和装配体。");
        }
        else if (action == "note")
        {
            var pt = SheetPoint(x,y,width,height);
            Need(!string.IsNullOrWhiteSpace(text) && text.Length <= 8000 && !string.IsNullOrWhiteSpace(tag) && tag.Length<=64,
                "指定技术要求 text 和不超过 64 字符的 tag。");
            string id = RequirementsTag + tag;
            Need(!RequirementNotes(drawing).Any(n => n.TagName == id), "当前页已有相同标签的技术要求。");
            doc.ClearSelection2(true);
            drawing.ActivateView("");
            var note = Required<INote>(doc.InsertNote(text), "添加技术要求");
            note.TagName = id;
            Need(Required<IAnnotation>(note.GetAnnotation(), "获取注解").SetPosition2(pt.X,pt.Y,0), "放置技术要求失败。");
            doc.ClearSelection2(true);
        }
        else if (action=="tolerance") ChangeTolerance(drawing, model, display, toleranceType, low, high, confirm);
        else Need(action=="read", "支持 read、bom、note、tolerance。");
        if (action!="read") { Need(doc.EditRebuild3(), "标注后重建失败。"); doc.GraphicsRedraw2(); }
        var tables = BomTables(drawing).Select(BomSnapshot).ToArray();
        var notes = RequirementNotes(drawing).Select(n => new { tag=n.TagName[RequirementsTag.Length..], text=n.GetText(),
            positionMm=SheetCoordinates(((IAnnotation)n.GetAnnotation()).GetPosition()) }).ToArray();
        Need(action!="note" || notes.Any(n => n.tag==tag), "技术要求写入未确认。");
        Need(action!="bom" || tables.Length>0, "BOM 写入未确认。");
        var dimensions = SheetViews(drawing).SelectMany(ViewDimensions).Select(d => DimensionSnapshot(d,document)).OfType<object>().ToArray();
        return new { document, action, sheet=sheet.GetName(), tables, notes, dimensions, touchesModel=action=="tolerance" };
    }
}
