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
        // Smallest clear gap between two prongs (mm): they never run into each other
        public static double MinGap = 0.1;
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

    // One prong while editing: its number in the automatic layout, where it stands and its axis
    class ProngSpot
    {
        public int Index;
        public Point3d P;
        public Vector3d Up;
    }

    // Prongs being edited by hand: automatic places plus the ones moved or removed with the mouse
    class ProngsEdit
    {
        public List<RowStone> Row;
        public double Mm, Tol;
        public Dictionary<int, Point3d> Moved = new Dictionary<int, Point3d>();
        public HashSet<int> Deleted = new HashSet<int>();
        public int Active = -1;
        int m_count = -1;

        public List<ProngSpot> Spots()
        {
            var auto = ProngsInLine.Positions(Row, Mm);
            if (auto.Count != m_count)
            {
                // The layout changed (ends on/off, one side): hand moves no longer match it
                if (m_count >= 0) Reset();
                m_count = auto.Count;
            }
            var list = new List<ProngSpot>();
            for (int i = 0; i < auto.Count; i++)
            {
                if (Deleted.Contains(i)) continue;
                Point3d p;
                if (!Moved.TryGetValue(i, out p)) p = auto[i].Item1;
                list.Add(new ProngSpot { Index = i, P = p, Up = auto[i].Item2 });
            }
            KeepApart(list);
            return list;
        }

        // Prongs closer than Dia + MinGap are pushed apart on their girdle plane (small stones, thick prongs,
        // a prong dragged onto another). Two automatic prongs move half each; a prong moved by hand stops at its neighbor
        void KeepApart(List<ProngSpot> list)
        {
            double need = (ProngsInLine.Dia + ProngsInLine.MinGap) / Mm;
            for (int it = 0; it < 50; it++)
            {
                bool any = false;
                for (int i = 0; i < list.Count; i++)
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        var d = list[i].P - list[j].P;
                        d = d - list[i].Up * (d * list[i].Up);
                        double len = d.Length;
                        if (len >= need - 1e-7) continue;
                        any = true;
                        if (len < 1e-9) d = Outward(list[i]);
                        else d = d / len;
                        double push = need - len + 1e-6;
                        bool mi = Moved.ContainsKey(list[i].Index), mj = Moved.ContainsKey(list[j].Index);
                        double wi = mi == mj ? 0.5 : (mi ? 1.0 : 0.0);
                        list[i].P = list[i].P + d * (push * wi);
                        list[j].P = list[j].P - d * (push * (1 - wi));
                    }
                if (!any) break;
            }
        }

        public ProngSpot ActiveSpot(List<ProngSpot> spots)
        {
            foreach (var s in spots) if (s.Index == Active) return s;
            return spots.Count > 0 ? spots[0] : null;
        }

        public void Reset()
        {
            Moved.Clear();
            Deleted.Clear();
        }

        // Away from the stones it holds (the two nearest), on the girdle plane: where the thickness handle sits.
        // For a prong between two stones this is straight out of the row
        public Vector3d Outward(ProngSpot s)
        {
            var v = Vector3d.Zero;
            foreach (var st in Row.OrderBy(x => x.C.DistanceTo(s.P)).Take(2))
            {
                var d = s.P - st.C;
                d = d - s.Up * (d * s.Up);
                double len = d.Length;
                if (len < 1e-9) continue;
                v += d / (len * len);
            }
            if (!v.Unitize())
            {
                v = Vector3d.CrossProduct(s.Up, Vector3d.ZAxis);
                if (!v.Unitize()) v = Vector3d.XAxis;
            }
            return v;
        }

        // Size handles stand a bit off the prong, so they do not cover its yellow point
        public const double HandleGap = 0.6;
        public Point3d DiaHandle(ProngSpot s) { return s.P + Outward(s) * ((ProngsInLine.Dia / 2 + HandleGap) / Mm); }
        public Point3d HeightHandle(ProngSpot s) { return s.P + s.Up * ((ProngsInLine.Height + HandleGap) / Mm); }
        public Point3d DepthHandle(ProngSpot s) { return s.P - s.Up * ((ProngsInLine.Depth + HandleGap) / Mm); }

        // Light mesh of a prong for drawing while the mouse moves (the real solid is built at the end)
        public Mesh PreviewMesh(ProngSpot s)
        {
            double pr = ProngsInLine.Dia / Mm / 2;
            var top = s.P + s.Up * Math.Max(Tol * 10, ProngsInLine.Height / Mm - pr);
            var bottom = s.P - s.Up * Math.Max(Tol * 10, ProngsInLine.Depth / Mm - pr);
            var m = new Mesh();
            var cyl = new Cylinder(new Circle(new Plane(bottom, s.Up), pr), bottom.DistanceTo(top));
            var c = Mesh.CreateFromCylinder(cyl, 1, 24);
            if (c != null) m.Append(c);
            m.Append(Mesh.CreateFromSphere(new Sphere(top, pr), 24, 12));
            m.Append(Mesh.CreateFromSphere(new Sphere(bottom, pr), 24, 12));
            m.Normals.ComputeNormals();
            return m;
        }
    }

    // The prongs and their handles: yellow — move a prong, blue — thickness, green — height, purple — depth
    class ProngsLiveConduit : DisplayConduit
    {
        public ProngsEdit Edit;
        public List<ProngSpot> Spots = new List<ProngSpot>();
        public int HeldIndex = -1;
        public int HeldKind = -1;
        List<Mesh> m_meshes = new List<Mesh>();
        static readonly DisplayMaterial Gray = new DisplayMaterial(SColor.FromArgb(190, 190, 195), 0);
        static readonly DisplayMaterial Gold = new DisplayMaterial(SColor.FromArgb(235, 200, 70), 0);
        public static readonly SColor Yellow = SColor.FromArgb(255, 215, 0);
        public static readonly SColor Blue = SColor.FromArgb(30, 110, 255);
        public static readonly SColor Green = SColor.FromArgb(20, 190, 60);
        public static readonly SColor Purple = SColor.FromArgb(170, 60, 220);

        public void Set(List<ProngSpot> spots)
        {
            Spots = spots;
            m_meshes = spots.Select(s => Edit.PreviewMesh(s)).ToList();
        }

        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            foreach (var m in m_meshes) e.IncludeBoundingBox(m.GetBoundingBox(false));
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            for (int i = 0; i < m_meshes.Count && i < Spots.Count; i++)
                e.Display.DrawMeshShaded(m_meshes[i], Spots[i].Index == HeldIndex ? Gold : Gray);
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            e.Display.EnableDepthTesting(false);
            var act = Edit.ActiveSpot(Spots);
            foreach (var s in Spots)
            {
                bool held = s.Index == HeldIndex && HeldKind == 0;
                e.Display.DrawPoint(s.P, PointStyle.RoundSimple, held ? 12 : 9, held ? SColor.FromArgb(255, 245, 120) : Yellow);
            }
            if (act != null)
            {
                e.Display.DrawPoint(Edit.DiaHandle(act), PointStyle.RoundSimple, HeldKind == 1 ? 12 : 9, Blue);
                e.Display.DrawPoint(Edit.HeightHandle(act), PointStyle.RoundSimple, HeldKind == 2 ? 12 : 9, Green);
                e.Display.DrawPoint(Edit.DepthHandle(act), PointStyle.RoundSimple, HeldKind == 3 ? 12 : 9, Purple);
            }
            // While dragging: the number that is being changed, next to the prong
            ProngSpot h = Spots.FirstOrDefault(s => s.Index == HeldIndex);
            if (h != null && HeldKind >= 0)
            {
                string text;
                SColor color;
                if (HeldKind == 0)
                {
                    double hold = ProngsInLine.Hold(Edit.Row, h.P, Edit.Mm);
                    text = hold.ToString("0.00");
                    color = hold < 0.05 ? SColor.FromArgb(230, 30, 30) : Blue;
                }
                else if (HeldKind == 1) { text = "Ø " + ProngsInLine.Dia.ToString("0.00"); color = Blue; }
                else if (HeldKind == 2) { text = "высота " + ProngsInLine.Height.ToString("0.00"); color = Green; }
                else { text = "глубина " + ProngsInLine.Depth.ToString("0.00"); color = Purple; }
                var at = e.Viewport.WorldToClient(Edit.HeightHandle(h));
                e.Display.Draw2dText(text, color, new Point2d(at.X + 18, at.Y - 18), false, 30);
            }
            e.Display.EnableDepthTesting(true);
        }
    }

    // Press on a handle, drag with the button held, let go: the prongs change while the mouse moves
    class ProngsDragGet : GetPoint
    {
        public ProngsEdit Edit;
        public ProngsLiveConduit Conduit;
        public int Kind = -1;
        public int Index = -1;
        public bool Changed;
        ProngSpot m_grab;

        // Handle under the cursor (within 14 pixels): the nearest one wins, a prong's yellow point on a tie
        public static void Pick(ProngsEdit edit, List<ProngSpot> spots, RhinoViewport vp, System.Drawing.Point wp,
            out int kind, out ProngSpot spot)
        {
            kind = -1;
            spot = null;
            double best = 14;
            Func<Point3d, double> px = p =>
            {
                var s = vp.WorldToClient(p);
                return Math.Sqrt((s.X - wp.X) * (s.X - wp.X) + (s.Y - wp.Y) * (s.Y - wp.Y));
            };
            var act = edit.ActiveSpot(spots);
            if (act != null)
            {
                var hs = new[] { edit.DiaHandle(act), edit.HeightHandle(act), edit.DepthHandle(act) };
                for (int k = 0; k < 3; k++)
                {
                    double d = px(hs[k]) + 2;
                    if (d < best) { best = d; kind = k + 1; spot = act; }
                }
            }
            foreach (var s in spots)
            {
                double d = px(s.P);
                if (d < best) { best = d; kind = 0; spot = s; }
            }
        }

        protected override void OnMouseDown(GetPointMouseEventArgs e)
        {
            base.OnMouseDown(e);
            Pick(Edit, Conduit.Spots, e.Viewport, e.WindowPoint, out Kind, out m_grab);
            if (Kind < 0) return;
            Index = m_grab.Index;
            if (Kind == 0) Edit.Active = Index;
            Conduit.HeldIndex = Index;
            Conduit.HeldKind = Kind;
            e.Viewport.ParentView.Redraw();
        }

        protected override void OnMouseMove(GetPointMouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Kind < 0 || !e.LeftButtonDown) return;
            Line line;
            if (!e.Viewport.GetFrustumLine(e.WindowPoint.X, e.WindowPoint.Y, out line)) return;
            if (!Apply(line)) return;
            Changed = true;
            Conduit.Set(Edit.Spots());
            e.Viewport.ParentView.Redraw();
        }

        // The prong or the size follows the mouse ray
        public bool Apply(Line ray)
        {
            if (m_grab == null) return false;
            double mm = Edit.Mm;
            if (Kind == 0 || Kind == 1)
            {
                double t;
                if (!Rhino.Geometry.Intersect.Intersection.LinePlane(ray, new Plane(m_grab.P, m_grab.Up), out t)) return false;
                var q = ray.PointAt(t);
                if (Kind == 0) Edit.Moved[Index] = q;
                else ProngsInLine.Dia = Math.Round(Math.Max(0.2, Math.Min(5, 2 * (q.DistanceTo(m_grab.P) * mm - ProngsEdit.HandleGap))), 2);
                return true;
            }
            var axis = new Line(m_grab.P - m_grab.Up * 1000, m_grab.P + m_grab.Up * 1000);
            double a, b;
            if (!Rhino.Geometry.Intersect.Intersection.LineLine(axis, ray, out a, out b)) return false;
            double h = (axis.PointAt(a) - m_grab.P) * m_grab.Up * mm;
            if (Kind == 2) ProngsInLine.Height = Math.Round(Math.Max(0, Math.Min(5, h - ProngsEdit.HandleGap)), 2);
            else ProngsInLine.Depth = Math.Round(Math.Max(0, Math.Min(10, -h - ProngsEdit.HandleGap)), 2);
            return true;
        }

        // For tests: grab a handle and drag it along a ray, as the mouse would
        public void Grab(int kind, ProngSpot spot)
        {
            Kind = kind;
            m_grab = spot;
            Index = spot.Index;
        }
    }

    [Guid("b27e4c90-1d6a-4f35-8e2b-7c94a0d3f612")]
    public class GP_ProngsInLine : GoldCommand
    {
        public override string EnglishName { get { return "GP_ProngsInLine"; } }

        // The prongs being edited by hand right now (tests look at it)
        internal static ProngsEdit Current;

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
            var edit = new ProngsEdit { Row = row, Mm = mm, Tol = tol };

            List<ProngSpot> spots = mode == RunMode.Interactive ? EditByHand(doc, edit) : edit.Spots();
            if (spots == null) return Result.Cancel;

            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = Util.EnsureLayer(doc, "Prongs", SColor.FromArgb(212, 175, 55));
            var ids = new List<Guid>();
            foreach (var s in spots)
            {
                var b = ProngsInLine.Prong(s.P, s.Up, mm, tol);
                if (b != null) ids.Add(doc.Objects.AddBrep(b, attr));
            }
            if (ids.Count > 1) doc.Groups.Add(ids);
            RhinoApp.WriteLine(string.Format("Крапанов в линию: {0} на {1} камней (слой Prongs).", ids.Count, row.Count));
            doc.Views.Redraw();
            return ids.Count > 0 ? Result.Success : Result.Failure;
        }

        // No window: the prongs stand on the stones right away and are pulled by hand.
        // Settings are also in the command line. Enter — make the prongs, Esc — cancel.
        static List<ProngSpot> EditByHand(RhinoDoc doc, ProngsEdit edit)
        {
            var conduit = new ProngsLiveConduit { Edit = edit };
            conduit.Set(edit.Spots());
            conduit.Enabled = true;
            Current = edit;
            try
            {
                while (true)
                {
                    conduit.HeldIndex = -1;
                    conduit.HeldKind = -1;
                    conduit.Set(edit.Spots());
                    doc.Views.Redraw();
                    var gp = new ProngsDragGet { Edit = edit, Conduit = conduit };
                    gp.SetCommandPrompt(string.Format(
                        "Тяните мышкой: жёлтая — крапан, синяя — толщина ({0:0.00}), зелёная — высота ({1:0.00}), фиолетовая — глубина ({2:0.00}). Enter — создать",
                        ProngsInLine.Dia, ProngsInLine.Height, ProngsInLine.Depth));
                    gp.AcceptNothing(true);
                    gp.PermitObjectSnap(false);
                    var oDia = new OptionDouble(ProngsInLine.Dia, 0.2, 5);
                    var oHeight = new OptionDouble(ProngsInLine.Height, 0, 5);
                    var oDepth = new OptionDouble(ProngsInLine.Depth, 0, 10);
                    var oGrip = new OptionDouble(ProngsInLine.Grip, 0, 1);
                    var oAngle = new OptionDouble(ProngsInLine.EndAngle, 0, 90);
                    var oGap = new OptionDouble(ProngsInLine.MinGap, 0, 2);
                    var tBoth = new OptionToggle(ProngsInLine.BothSides, "No", "Yes");
                    var tEnds = new OptionToggle(ProngsInLine.Ends, "No", "Yes");
                    gp.AddOptionDouble("Diameter", ref oDia);
                    gp.AddOptionDouble("Height", ref oHeight);
                    gp.AddOptionDouble("Depth", ref oDepth);
                    gp.AddOptionDouble("Grip", ref oGrip);
                    gp.AddOptionToggle("BothSides", ref tBoth);
                    gp.AddOptionToggle("Ends", ref tEnds);
                    gp.AddOptionDouble("EndAngle", ref oAngle);
                    gp.AddOptionDouble("MinGap", ref oGap);
                    int optDelete = gp.AddOption("Delete");
                    int optReset = gp.AddOption("Reset");
                    var r = gp.Get(true);
                    if (r == GetResult.Nothing) return edit.Spots();
                    if (r == GetResult.Option)
                    {
                        ProngsInLine.Dia = oDia.CurrentValue;
                        ProngsInLine.Height = oHeight.CurrentValue;
                        ProngsInLine.Depth = oDepth.CurrentValue;
                        ProngsInLine.Grip = oGrip.CurrentValue;
                        ProngsInLine.EndAngle = oAngle.CurrentValue;
                        ProngsInLine.MinGap = oGap.CurrentValue;
                        ProngsInLine.BothSides = tBoth.CurrentValue;
                        ProngsInLine.Ends = tEnds.CurrentValue;
                        if (gp.OptionIndex() == optDelete)
                        {
                            var a = edit.ActiveSpot(edit.Spots());
                            if (a != null) { edit.Deleted.Add(a.Index); edit.Active = -1; }
                        }
                        else if (gp.OptionIndex() == optReset) edit.Reset();
                        continue;
                    }
                    if (r != GetResult.Point) return null;
                    if (gp.Changed && gp.Kind == 0)
                    {
                        var s = edit.Spots().FirstOrDefault(x => x.Index == gp.Index);
                        if (s != null) RhinoApp.WriteLine(string.Format("Захват камня: {0:0.00} мм", ProngsInLine.Hold(edit.Row, s.P, edit.Mm)));
                    }
                    else if (!gp.Changed && gp.Kind == 0)
                    {
                        // A plain click on a prong makes it active: its size handles appear on it
                        edit.Active = gp.Index;
                    }
                }
            }
            finally
            {
                Current = null;
                conduit.Enabled = false;
                doc.Views.Redraw();
            }
        }
    }
}
