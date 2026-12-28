using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    static double[] SheetCoordinates(object? point) =>
        Items(point).Take(2).Select(x => Convert.ToDouble(x) * 1000).ToArray();

    static (double X, double Y) SheetPoint(double? x, double? y, double width, double height)
    {
        if (!x.HasValue || !y.HasValue || !(x > 0 && x < width * 1000 && y > 0 && y < height * 1000))
            throw new ArgumentException("指定图纸内的 xMm、yMm 坐标。");
        return (Mm(x.Value), Mm(y.Value));
    }

    IView FindSheetView(IDrawingDoc drawing, string? id)
    {
        var handle = Resolve(id ?? throw new ArgumentException("请指定本页视图句柄。"));
        return SheetViews(drawing).FirstOrDefault(v => Same(v, handle))
            ?? throw new ArgumentException("视图不属于当前图纸页。");
    }

    static void SetViewCenter(IView view, double x, double y)
    {
        view.Position = new double[] {x, y};
        var actual = (double[])view.Position;
        Need(Math.Abs(actual[0] - x) < 1e-6 && Math.Abs(actual[1] - y) < 1e-6,
            "视图移动未回读到目标位置，请检查视图锁定及对齐关系。");
    }

    static void ArrangeViews(IModelDoc2 doc, IDrawingDoc drawing, double width, double height,
        double[]? marginsMm, double gapMm)
    {
        var margins = (marginsMm ?? [20, 60, 15, 15]).Select(Mm).ToArray();
        Need(margins.Length == 4 && margins.All(v => v >= 0) && gapMm >= 0, "留白和间距不可为负，marginsMm 按左下右上指定。");
        double gap = Mm(gapMm);
        var views = SheetViews(drawing).Select(v => (View: v, Pos: (double[])v.Position, Box: (double[])v.GetOutline())).ToArray();
        Need(views.Length > 0 && views.All(v => v.View.Type is (int)swDrawingViewTypes_e.swDrawingNamedView
            or (int)swDrawingViewTypes_e.swDrawingStandardView && v.View.GetBaseView() == null),
            "仅自动排版独立模型视图，请在添加派生视图前调用。");
        // Group existing collinear centers so a front/top/right arrangement retains projection alignment.
        double[] Axis(int axis, double low, double high)
        {
            var positions = new double[views.Length];
            var groups = Enumerable.Range(0, views.Length).GroupBy(i => Math.Round(views[i].Pos[axis], 5))
                .OrderBy(g => g.Key).Select(g => new { Indices = g.ToArray(),
                    Left = g.Max(i => views[i].Pos[axis] - views[i].Box[axis]),
                    Right = g.Max(i => views[i].Box[axis+2] - views[i].Pos[axis]) }).ToArray();
            double size = groups.Sum(g => g.Left + g.Right) + gap * (groups.Length - 1);
            Need(size <= high - low + 1e-8, "当前比例、间距和留白放不下全部视图。");
            double next = low + (high - low - size) / 2;
            foreach (var g in groups)
            {
                next += g.Left;
                foreach (int i in g.Indices) positions[i] = next;
                next += g.Right + gap;
            }
            return positions;
        }
        var xs = Axis(0, margins[0], width - margins[2]);
        var ys = Axis(1, margins[1], height - margins[3]);
        Need(xs.Zip(ys).Distinct().Count() == views.Length, "视图中心重合，请先用 move 建立相对位置。");
        try
        {
            for (int i=0; i<views.Length; i++) SetViewCenter(views[i].View, xs[i], ys[i]);
            Need(doc.EditRebuild3(), "排版重建失败。");
            foreach (var item in views)
            {
                var b = (double[])item.View.GetOutline();
                Need(b[0] >= margins[0]-1e-6 && b[1] >= margins[1]-1e-6 &&
                     b[2] <= width-margins[2]+1e-6 && b[3] <= height-margins[3]+1e-6, "排版后视图超出留白区域。");
            }
        }
        catch
        {
            foreach (var v in views) v.View.Position = v.Pos;
            doc.EditRebuild3();
            throw;
        }
    }

    static string ChangeDrawingView(IModelDoc2 doc, IDrawingDoc drawing, string action, IView source,
        (double X, double Y) dest, double scale, string? label, double[]? line, bool reverse,
        double[]? center, double? radius)
    {
        if (action == "move")
        {
            Need(source.GetBaseView() == null, "仅支持移动独立视图。");
            var old = source.Position;
            try { SetViewCenter(source, dest.X, dest.Y); Need(doc.EditRebuild3(), "移动后重建失败。"); }
            catch (Exception primaryError)
            {
                try
                {
                    source.Position = old;
                    doc.EditRebuild3();
                }
                catch (Exception rollbackError)
                {
                    throw new AggregateException($"视图移动失败且回滚原位置/重建失败：{rollbackError.Message}", primaryError, rollbackError);
                }
                throw;
            }
            return source.GetName2();
        }
        Need(!string.IsNullOrWhiteSpace(label) && label.Length <= 8 && label.All(char.IsLetterOrDigit),
            "剖视和局部视图需要 1 到 8 个字母或数字的 label。");
        Need(scale > 0 && double.IsFinite(scale), "视图比例必须是正数。");
        var before = SheetViews(drawing).ToArray();
        var existingLabels = before.Select(v =>
            (v.GetSection() as IDrSection)?.GetLabel() ?? (v.GetDetail() as IDetailCircle)?.GetLabel());
        Need(!DrawingLogic.HasDuplicateViewLabel(existingLabels, label!),
            $"视图标签 \"{label}\"（忽略大小写）在当前页已存在。");
        var transform = (double[])source.GetXform();
        var outline = (double[])source.GetOutline();
        var s = transform[2];
        Need(s > 0, "视图比例无效。");
        double viewAngle = source.Angle;
        // Drawing sketch entities are created in view space (accounting for view rotation angle). Targets use sheet space.
        (double Vx, double Vy) ToView(double xMm, double yMm) =>
            DrawingLogic.SheetToViewPoint(Mm(xMm), Mm(yMm), transform[0], transform[1], s, viewAngle);
        doc.ClearSelection2(true);
        Need(drawing.ActivateView(source.GetName2()), "激活源视图失败。");
        var sk = doc.SketchManager;
        bool previousAddToDB = sk.AddToDB;
        bool addToDBChanged = false;
        Exception? primaryException = null;
        try
        {
            if (!previousAddToDB)
            {
                sk.AddToDB = true;
                addToDBChanged = true;
            }
            ISketchSegment segment;
            if (action == "section")
            {
                if (line is not { Length: 4 }) throw new ArgumentException("sectionLineMm 需要四个图纸坐标。");
                double dx = line[2]-line[0], dy = line[3]-line[1];
                Need(dx * dx + dy * dy > 1e-8, "剖切线端点重合。");
                var side = (from x in new[]{outline[0],outline[2]} from y in new[]{outline[1],outline[3]}
                            select dx * (y*1000 - line[1]) - dy * (x*1000 - line[0])).ToArray();
                Need(side.Min() < 0 && side.Max() > 0 && Math.Min(line[0],line[2]) < outline[2]*1000 &&
                    Math.Max(line[0],line[2]) > outline[0]*1000 && Math.Min(line[1],line[3]) < outline[3]*1000 &&
                    Math.Max(line[1],line[3]) > outline[1]*1000, "剖切线未穿过视图边界框。");
                var p1 = ToView(line[0], line[1]);
                var p2 = ToView(line[2], line[3]);
                segment = Required<ISketchSegment>(sk.CreateLine(p1.Vx, p1.Vy, 0, p2.Vx, p2.Vy, 0), "绘制剖切线");
            }
            else
            {
                if (center is not { Length: 2 } || !radius.HasValue) throw new ArgumentException("指定局部圆心 centerMm 和半径 radiusMm。");
                Need(Mm(center[0]) > outline[0] && Mm(center[0]) < outline[2] &&
                     Mm(center[1]) > outline[1] && Mm(center[1]) < outline[3], "圆心超出源视图。");
                var c = ToView(center[0], center[1]);
                segment = Required<ISketchSegment>(sk.CreateCircleByRadius(c.Vx, c.Vy, 0, Positive(radius.Value) / s), "绘制局部视图圆");
            }
            if (addToDBChanged)
            {
                sk.AddToDB = previousAddToDB;
                addToDBChanged = false;
            }
            doc.ClearSelection2(true);
            Need(segment.Select4(false, null), "剖切线或局部圆选择失败。");
            if (action == "section")
            {
                int options = (int)swCreateSectionViewAtOptions_e.swCreateSectionView_NotAligned;
                if (reverse) options |= (int)swCreateSectionViewAtOptions_e.swCreateSectionView_ChangeDirection;
                drawing.CreateSectionViewAt5(dest.X, dest.Y, 0, label, options, null, 0);
            }
            else drawing.CreateDetailViewAt4(dest.X, dest.Y, 0, (int)swDetViewStyle_e.swDetViewSTANDARD, scale, 1,
                label, (int)swDetCircleShowType_e.swDetCircleCIRCLE, true, false, false, 1);
            int kind = action == "section" ? (int)swDrawingViewTypes_e.swDrawingSectionView : (int)swDrawingViewTypes_e.swDrawingDetailView;
            var added = SheetViews(drawing).Where(v => v.Type == kind && !before.Any(b => Same(v, b))).ToArray();
            Need(added.Length == 1, "未确认新视图，请检查剖切线或局部圆是否残留，勿重复调用。");
            var view = added[0];
            view.UseSheetScale = 0;
            view.ScaleDecimal = scale;
            Need(doc.EditRebuild3() && Same(view.GetBaseView(), source) && Math.Abs(view.ScaleDecimal - scale) < 1e-8,
                "已添加视图，父视图、比例或重建结果未通过检查。");
            return view.GetName2();
        }
        catch (Exception ex)
        {
            primaryException = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryException, () =>
            {
                if (addToDBChanged) sk.AddToDB = previousAddToDB;
                doc.ClearSelection2(true);
                drawing.ActivateView("");
            }, "工程图派生视图恢复 AddToDB/视图激活状态失败");
        }
    }
}
