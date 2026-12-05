using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using SColor = System.Drawing.Color;

namespace GoldPlus
{
    // One stone of the row: center and axis at the girdle, girdle radius
    class RowStone
    {
        public Point3d C;
        public Vector3d Up;
        public double R;
    }

    // Shared prongs along a row of stones, like "Prongs in Line" in RhinoGold / Matrix:
    // a prong on each side of every gap between neighbors (it grips both stones) and a pair at each end of the row
    static class ProngsInLine
    {
        public static double Dia = 0.8, Height = 0.5, Depth = 1.0, Grip = 0.15, EndAngle = 40;
        public static bool BothSides = true, Ends = true;

        // Stones in row order: start from one end of the longest span and walk to the nearest neighbor
        public static List<RowStone> Order(List<RowStone> stones)
        {
            if (stones.Count < 3) return stones.ToList();
            RowStone a = stones[0], b = stones[1];
            double best = -1;
            foreach (var p in stones)
                foreach (var q in stones)
                {
                    double d = p.C.DistanceTo(q.C);
                    if (d > best) { best = d; a = p; b = q; }
                }
            var rest = stones.Where(s => s != a).ToList();
            var row = new List<RowStone> { a };
            while (rest.Count > 0)
            {
                var last = row[row.Count - 1];
                var next = rest.OrderBy(s => s.C.DistanceTo(last.C)).First();
                row.Add(next);
                rest.Remove(next);
            }
            return row;
        }

        // Prong positions on the girdle level with the axis they stand on
        public static List<Tuple<Point3d, Vector3d>> Positions(List<RowStone> row, double mm)
        {
            var list = new List<Tuple<Point3d, Vector3d>>();
            double pr = Dia / mm / 2, grip = Grip / mm;
            for (int i = 0; i + 1 < row.Count; i++)
            {
                var s1 = row[i];
                var s2 = row[i + 1];
                var up = s1.Up + s2.Up;
                up.Unitize();
                var u = s2.C - s1.C;
                u = u - up * (u * up);
                double d = u.Length;
                if (!u.Unitize()) continue;
                var v = Vector3d.CrossProduct(up, u);
                // Point at distance R1 from stone 1 and R2 from stone 2: the prong overlaps both girdles by Grip
                double R1 = s1.R + pr - grip, R2 = s2.R + pr - grip;
                double a = (R1 * R1 - R2 * R2 + d * d) / (2 * d);
                double h2 = R1 * R1 - a * a;
                var basePt = s1.C + u * a;
                if (h2 <= 0)
                {
                    // Stones too far apart for one prong to reach both: a prong in the middle of the gap
                    list.Add(Tuple.Create(s1.C + u * (d / 2), up));
                    continue;
                }
                double h = Math.Sqrt(h2);
                list.Add(Tuple.Create(basePt + v * h, up));
                if (BothSides) list.Add(Tuple.Create(basePt - v * h, up));
            }
            if (Ends && row.Count >= 2)
            {
                AddEnd(list, row[0], row[1], pr, grip);
                AddEnd(list, row[row.Count - 1], row[row.Count - 2], pr, grip);
            }
            else if (Ends && row.Count == 1)
            {
                var s = row[0];
                var x = Perp(s.Up);
                var y = Vector3d.CrossProduct(s.Up, x);
                for (int k = 0; k < 4; k++)
                {
                    double t = Math.PI / 4 + k * Math.PI / 2;
                    list.Add(Tuple.Create(s.C + (x * Math.Cos(t) + y * Math.Sin(t)) * (s.R + pr - grip), s.Up));
                }
            }
            return list;
        }

        static Vector3d Perp(Vector3d up)
        {
            var x = Vector3d.CrossProduct(up, Vector3d.ZAxis);
            if (!x.Unitize()) x = Vector3d.XAxis;
            return x;
        }

        // Two prongs at the outer side of an end stone, EndAngle away from the row axis
        static void AddEnd(List<Tuple<Point3d, Vector3d>> list, RowStone end, RowStone inner, double pr, double grip)
        {
            var up = end.Up;
            var u = end.C - inner.C;
            u = u - up * (u * up);
            if (!u.Unitize()) return;
            var v = Vector3d.CrossProduct(up, u);
            double t = RhinoMath.ToRadians(EndAngle), r = end.R + pr - grip;
            list.Add(Tuple.Create(end.C + (u * Math.Cos(t) + v * Math.Sin(t)) * r, up));
            if (BothSides) list.Add(Tuple.Create(end.C + (u * Math.Cos(t) - v * Math.Sin(t)) * r, up));
        }

        // Prong: a rod from Depth under the girdle to Height above it, round top and bottom
        public static Brep Prong(Point3d p, Vector3d up, double mm, double tol)
        {
            double pr = Dia / mm / 2;
            var top = p + up * Math.Max(tol * 10, Height / mm - pr);
            var bottom = p - up * Math.Max(tol * 10, Depth / mm - pr);
            var pipes = Brep.CreatePipe(new LineCurve(bottom, top), pr, false, PipeCapMode.Round, true, tol, RhinoMath.ToRadians(1));
            return pipes != null && pipes.Length > 0 ? pipes[0] : null;
        }

        // How far a prong at p reaches over the nearest stone's girdle (mm); the hold on that stone
        public static double Hold(List<RowStone> row, Point3d p, double mm)
        {
            double pr = Dia / mm / 2;
            double best = double.MaxValue;
            foreach (var s in row)
            {
                var d = p - s.C;
                d = d - s.Up * (d * s.Up);
                best = Math.Min(best, d.Length - s.R);
            }
            return (pr - best) * mm;
        }
    }

    // Prongs drawn while they are arranged; the held one is yellow
    class ProngsConduit : DisplayConduit
    {
        public List<Tuple<Point3d, Vector3d>> Spots = new List<Tuple<Point3d, Vector3d>>();
        public int Held = -1;
        public double Mm, Tol;
        List<Brep> m_breps = new List<Brep>();
        List<Tuple<Point3d, Vector3d>> m_built;
        static readonly DisplayMaterial Gray = new DisplayMaterial(SColor.FromArgb(185, 185, 190), 0);

        public void Changed() { m_built = null; }

        List<Brep> Current()
        {
            if (m_built != Spots)
            {
                m_breps = Spots.Select(s => ProngsInLine.Prong(s.Item1, s.Item2, Mm, Tol)).Where(b => b != null).ToList();
                m_built = Spots;
            }
            return m_breps;
        }

        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            foreach (var b in Current()) e.IncludeBoundingBox(b.GetBoundingBox(false));
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            foreach (var b in Current()) e.Display.DrawBrepShaded(b, Gray);
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            e.Display.EnableDepthTesting(false);
            for (int i = 0; i < Spots.Count; i++)
            {
                var top = Spots[i].Item1 + Spots[i].Item2 * (ProngsInLine.Height / Mm);
                e.Display.DrawPoint(top, PointStyle.RoundSimple, i == Held ? 11 : 8,
                    i == Held ? SColor.FromArgb(255, 220, 40) : SColor.FromArgb(240, 200, 60));
            }
            e.Display.EnableDepthTesting(true);
        }
    }

    // While a prong is held it follows the cursor, with its hold on the nearest stone written next to it
    class ProngMoveGetPoint : GetPoint
    {
        public List<RowStone> Row;
        public Vector3d Up;
        public double Mm, Tol;

        protected override void OnDynamicDraw(GetPointDrawEventArgs e)
        {
            base.OnDynamicDraw(e);
            var b = ProngsInLine.Prong(e.CurrentPoint, Up, Mm, Tol);
            if (b != null) e.Display.DrawBrepWires(b, SColor.FromArgb(255, 220, 40), 1);
            double hold = ProngsInLine.Hold(Row, e.CurrentPoint, Mm);
            var color = hold < 0.05 ? SColor.FromArgb(230, 30, 30) : SColor.FromArgb(30, 70, 230);
            e.Display.Draw2dText(hold.ToString("0.00"), color, e.CurrentPoint + Up * (ProngsInLine.Height / Mm), false, 28);
        }
    }

    [Guid("b27e4c90-1d6a-4f35-8e2b-7c94a0d3f612")]
    public class GP_ProngsInLine : GoldCommand
    {
        public override string EnglishName { get { return "GP_ProngsInLine"; } }

        static List<RowStone> Stones(List<StoneOutline> outlines)
        {
            return outlines.Select(s => new RowStone { C = s.Plane.Origin, Up = s.Plane.ZAxis, R = GirdleSolids.Radius(s) }).ToList();
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var outlines = GP_GemCutter.PickStones(doc, "Выберите камни ряда (Enter — все камни со слоя Gems)");
            if (outlines == null) return Result.Cancel;
            var row = ProngsInLine.Order(Stones(outlines));

            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("крапаны в линию", "Крапаны в линию");
                w.Section("Крапан, мм");
                var fDia = w.Number("Диаметр крапана", ProngsInLine.Dia, 0.2, 5, 2, 0.05, 0.3, 1.5);
                var fHeight = w.Number("Высота над рундистом", ProngsInLine.Height, 0, 5, 2, 0.05, 0, 1.5);
                var fDepth = w.Number("Глубина под рундистом", ProngsInLine.Depth, 0, 10, 2, 0.1, 0.2, 3);
                var fGrip = w.Number("Захват камня", ProngsInLine.Grip, 0, 1, 2, 0.01, 0, 0.4);
                w.Section("Расстановка");
                var fBoth = w.Toggle("С обеих сторон ряда", ProngsInLine.BothSides);
                var fEnds = w.Toggle("Крапаны на концах ряда", ProngsInLine.Ends);
                var fAngle = w.Number("Угол крапанов на концах, °", ProngsInLine.EndAngle, 0, 90, 0, 1, 0, 80);
                Action pull = () =>
                {
                    ProngsInLine.Dia = fDia.Value; ProngsInLine.Height = fHeight.Value; ProngsInLine.Depth = fDepth.Value;
                    ProngsInLine.Grip = fGrip.Value; ProngsInLine.BothSides = fBoth.Value; ProngsInLine.Ends = fEnds.Value;
                    ProngsInLine.EndAngle = fAngle.Value;
                };
                w.OnInfo(() =>
                {
                    pull();
                    return string.Format("Камней в ряду: {0}, крапанов: {1}.\nПосле «ДАЛЕЕ» любой крапан можно передвинуть за жёлтую ручку.",
                        row.Count, ProngsInLine.Positions(row, mm).Count);
                });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    foreach (var s in ProngsInLine.Positions(row, mm))
                    {
                        var b = ProngsInLine.Prong(s.Item1, s.Item2, mm, tol);
                        if (b != null) set.Breps.Add(b);
                    }
                    return set;
                });
                if (!w.Run(doc, "ДАЛЕЕ")) return Result.Cancel;
                pull();
            }

            var spots = ProngsInLine.Positions(row, mm);
            if (mode == RunMode.Interactive) spots = MoveProngs(doc, row, spots, mm, tol);
            if (spots == null) return Result.Cancel;

            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = Util.EnsureLayer(doc, "Prongs", SColor.FromArgb(212, 175, 55));
            var ids = new List<Guid>();
            foreach (var s in spots)
            {
                var b = ProngsInLine.Prong(s.Item1, s.Item2, mm, tol);
                if (b != null) ids.Add(doc.Objects.AddBrep(b, attr));
            }
            if (ids.Count > 1) doc.Groups.Add(ids);
            RhinoApp.WriteLine(string.Format("Крапанов в линию: {0} на {1} камней (слой Prongs).", ids.Count, row.Count));
            doc.Views.Redraw();
            return ids.Count > 0 ? Result.Success : Result.Failure;
        }

        // Click a prong's yellow handle, click its new place; the hold on the nearest stone is shown while moving
        static List<Tuple<Point3d, Vector3d>> MoveProngs(RhinoDoc doc, List<RowStone> row, List<Tuple<Point3d, Vector3d>> spots,
            double mm, double tol)
        {
            spots = spots.ToList();
            var conduit = new ProngsConduit { Spots = spots, Mm = mm, Tol = tol, Enabled = true };
            try
            {
                while (true)
                {
                    conduit.Held = -1;
                    conduit.Spots = spots.ToList();
                    doc.Views.Redraw();
                    var gp = new GetPoint();
                    gp.SetCommandPrompt("Кликните жёлтую ручку крапана, чтобы передвинуть его. Enter — готово");
                    gp.AcceptNothing(true);
                    var r = gp.Get();
                    if (r == GetResult.Nothing || r == GetResult.Cancel) return spots;
                    if (r != GetResult.Point) return spots;
                    int k = Nearest(gp, spots, mm);
                    if (k < 0)
                    {
                        RhinoApp.WriteLine("Рядом с кликом нет ручки крапана.");
                        continue;
                    }
                    conduit.Held = k;
                    doc.Views.Redraw();
                    var spot = spots[k];
                    var mv = new ProngMoveGetPoint { Row = row, Up = spot.Item2, Mm = mm, Tol = tol };
                    // The prong moves on its girdle plane
                    mv.Constrain(new Plane(spot.Item1, spot.Item2), false);
                    mv.SetCommandPrompt("Новое место крапана (число — насколько он заходит на камень, мм)");
                    if (mv.Get() == GetResult.Point)
                    {
                        spots[k] = Tuple.Create(mv.Point(), spot.Item2);
                        RhinoApp.WriteLine(string.Format("Захват камня: {0:0.00} мм", ProngsInLine.Hold(row, mv.Point(), mm)));
                    }
                }
            }
            finally
            {
                conduit.Enabled = false;
                doc.Views.Redraw();
            }
        }

        static int Nearest(GetPoint gp, List<Tuple<Point3d, Vector3d>> spots, double mm)
        {
            Func<int, Point3d> handle = i => spots[i].Item1 + spots[i].Item2 * (ProngsInLine.Height / mm);
            int best = -1;
            double bestD = ProngsInLine.Dia / mm;
            for (int i = 0; i < spots.Count; i++)
            {
                double d = Math.Min(gp.Point().DistanceTo(handle(i)), gp.Point().DistanceTo(spots[i].Item1));
                if (d < bestD) { bestD = d; best = i; }
            }
            if (best >= 0) return best;
            var view = gp.View();
            if (view == null) return -1;
            var click = gp.Point2d();
            double bestPx = 15;
            for (int i = 0; i < spots.Count; i++)
            {
                var sc = view.ActiveViewport.WorldToClient(handle(i));
                double px = Math.Sqrt((sc.X - click.X) * (sc.X - click.X) + (sc.Y - click.Y) * (sc.Y - click.Y));
                if (px < bestPx) { bestPx = px; best = i; }
            }
            return best;
        }
    }
}
