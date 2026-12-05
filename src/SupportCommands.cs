using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using SColor = System.Drawing.Color;

namespace GoldPlus
{
    // Points picked on the part: the part is meshed once and the cursor stays on that mesh
    class PartSurface
    {
        readonly Mesh m_mesh;

        PartSurface(Mesh mesh) { m_mesh = mesh; }

        public static PartSurface From(IEnumerable<RhinoObject> objects)
        {
            var mesh = new Mesh();
            foreach (var o in objects)
            {
                var m = Util.ObjectMesh(o, MeshingParameters.Default);
                if (m == null) continue;
                // Inside-out solids would give normals pointing into the metal
                if (m.IsClosed && m.SolidOrientation() < 0) m.Flip(true, true, true);
                mesh.Append(m);
            }
            if (mesh.Vertices.Count == 0) return null;
            mesh.Normals.ComputeNormals();
            mesh.FaceNormals.ComputeFaceNormals();
            return new PartSurface(mesh);
        }

        public Mesh Mesh { get { return m_mesh; } }

        // Point on the part next to p and the outward normal there
        public bool Frame(Point3d p, out Point3d onPart, out Vector3d normal)
        {
            onPart = p;
            normal = Vector3d.ZAxis;
            var mp = m_mesh.ClosestMeshPoint(p, 0);
            if (mp == null) return false;
            onPart = mp.Point;
            normal = m_mesh.NormalAt(mp);
            return normal.Unitize();
        }

        public static List<RhinoObject> PickParts(string prompt)
        {
            var go = new GetObject();
            go.SetCommandPrompt(prompt);
            go.GeometryFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.InstanceReference;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            if (go.GetMultiple(1, 0) != GetResult.Object) return null;
            var list = new List<RhinoObject>();
            for (int i = 0; i < go.ObjectCount; i++) list.Add(go.Object(i).Object());
            return list;
        }
    }

    // GetPoint on the part that draws what the next click would build
    class PartGetPoint : GetPoint
    {
        public Func<Point3d, Brep> Preview;

        protected override void OnDynamicDraw(GetPointDrawEventArgs e)
        {
            base.OnDynamicDraw(e);
            if (Preview == null) return;
            var b = Preview(e.CurrentPoint);
            if (b != null) e.Display.DrawBrepWires(b, SColor.FromArgb(170, 110, 230), 1);
        }
    }

    // A bridge support: two ends on the part (with their outward normals) and three bend handles between them.
    // The rail runs from inside the metal at one end, through the handles, into the metal at the other end.
    class BridgeShape
    {
        public const int HandleCount = 5;   // 0 = end A, 1..3 = bend handles, 4 = end B
        public Point3d A, B;
        public Vector3d NA, NB;
        public Point3d[] Mid = new Point3d[3];
        public double Dia;   // rod thickness, model units

        public static BridgeShape Initial(Point3d a, Vector3d na, Point3d b, Vector3d nb, double dia, double bend, bool flip)
        {
            var chord = b - a;
            double len = chord.Length;
            if (len < dia) return null;
            // Bulge away from the metal (the mean normal), or sideways when the normals face each other
            var side = na + nb;
            side = side - chord * (side * chord) / (len * len);
            if (!side.Unitize())
            {
                side = Vector3d.CrossProduct(chord, Vector3d.ZAxis);
                if (!side.Unitize()) side = Vector3d.XAxis;
            }
            if (flip) side = -side;
            var s = new BridgeShape { A = a, B = b, NA = na, NB = nb, Dia = dia };
            for (int i = 0; i < 3; i++)
            {
                double t = (i + 1) / 4.0;
                // Parabola-like bow: full height in the middle
                s.Mid[i] = a + chord * t + side * (len * bend * 4 * t * (1 - t));
            }
            return s;
        }

        public double Length { get { return A.DistanceTo(B); } }

        public Point3d Handle(int i)
        {
            return i == 0 ? A : i == 4 ? B : Mid[i - 1];
        }

        BridgeShape Copy()
        {
            return new BridgeShape { A = A, B = B, NA = NA, NB = NB, Mid = (Point3d[])Mid.Clone(), Dia = Dia };
        }

        public BridgeShape WithEnd(bool first, Point3d p, Vector3d n)
        {
            var s = Copy();
            if (first) { s.A = p; s.NA = n; } else { s.B = p; s.NB = n; }
            return s;
        }

        public BridgeShape WithMid(int i, Point3d p)
        {
            var s = Copy();
            s.Mid[i] = p;
            return s;
        }

        // Mirror the bow to the other side of the A-B line
        public BridgeShape Flipped()
        {
            var s = Copy();
            var chord = B - A;
            double len2 = chord.SquareLength;
            for (int i = 0; i < 3; i++)
            {
                var d = Mid[i] - A;
                var along = A + chord * ((d * chord) / len2);
                s.Mid[i] = along - (Mid[i] - along);
            }
            return s;
        }

        // Gumball frame on the middle of the bow: X along the rod's ends, Z toward the bulge
        public Plane GumballFrame()
        {
            var x = B - A;
            var mid = A + x / 2;
            var z = Mid[1] - mid;
            z = z - x * ((z * x) / x.SquareLength);
            if (!z.Unitize()) z = Vector3d.CrossProduct(x, Vector3d.ZAxis);
            if (!z.Unitize()) z = Vector3d.ZAxis;
            return new Plane(Mid[1], x, Vector3d.CrossProduct(z, x));
        }

        // Result of a gumball drag: arrows move the bow, arcs turn it, scale grips change the thickness
        public BridgeShape Gumballed(Rhino.UI.Gumball.GumballMode mode, Transform t, Plane frame)
        {
            var s = Copy();
            var m = mode.ToString();
            if (m.StartsWith("Scale"))
            {
                var axis = m.EndsWith("Y") ? frame.YAxis : m.EndsWith("Z") ? frame.ZAxis : frame.XAxis;
                var v = axis;
                v.Transform(t);
                double f = v.Length;
                if (f > 0.05 && f < 20) s.Dia = Dia * f;
                return s;
            }
            for (int i = 0; i < 3; i++)
            {
                var p = Mid[i];
                p.Transform(t);
                s.Mid[i] = p;
            }
            return s;
        }

        public Brep Build(double dia, double tol)
        {
            if (Dia > 0) dia = Dia;
            double r = dia / 2;
            var pts = new List<Point3d> { A - NA * r, A };
            pts.AddRange(Mid);
            pts.Add(B);
            pts.Add(B - NB * r);
            return GP_Support.Pipe(Curve.CreateInterpolatedCurve(pts, 3), r, tol);
        }
    }

    // The bridge being bent: a purple solid with its handles, drawn all the time (not only while the mouse moves)
    class BridgeConduit : DisplayConduit
    {
        public BridgeShape Shape;
        public int Grabbed = -1;
        public double Dia, Tol;
        Brep m_brep;
        BridgeShape m_built;
        static readonly DisplayMaterial Purple = new DisplayMaterial(SColor.FromArgb(150, 100, 225), 0.15);

        public static void DrawHandles(DisplayPipeline d, BridgeShape s, int grabbed)
        {
            for (int i = 0; i < BridgeShape.HandleCount; i++)
            {
                var color = i == grabbed ? SColor.FromArgb(255, 220, 40) : (i == 0 || i == 4) ? SColor.FromArgb(230, 40, 40) : SColor.FromArgb(40, 200, 90);
                d.DrawPoint(s.Handle(i), PointStyle.RoundSimple, 10, color);
            }
        }

        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            var b = Current();
            if (b != null) e.IncludeBoundingBox(b.GetBoundingBox(false));
        }

        Brep Current()
        {
            if (Shape != m_built) { m_brep = Shape.Build(Dia, Tol); m_built = Shape; }
            return m_brep;
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            var b = Current();
            if (b != null) e.Display.DrawBrepShaded(b, Purple);
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            e.Display.EnableDepthTesting(false);
            DrawHandles(e.Display, Shape, Grabbed);
            e.Display.EnableDepthTesting(true);
        }
    }

    // Drags the gumball on a bridge; the bridge follows while dragging
    class SupportGumballGet : GetPoint
    {
        readonly Rhino.UI.Gumball.GumballDisplayConduit m_dc;
        readonly BridgeShape m_shape;
        readonly Plane m_frame;
        readonly double m_tol;

        public SupportGumballGet(Rhino.UI.Gumball.GumballDisplayConduit dc, BridgeShape shape, Plane frame, double tol)
        {
            m_dc = dc;
            m_shape = shape;
            m_frame = frame;
            m_tol = tol;
        }

        protected override void OnMouseDown(GetPointMouseEventArgs e)
        {
            if (m_dc.PickResult.Mode != Rhino.UI.Gumball.GumballMode.None) return;
            m_dc.PickResult.SetToDefault();
            var pick = new PickContext { View = e.Viewport.ParentView, PickStyle = PickStyle.PointPick };
            pick.SetPickTransform(e.Viewport.GetPickTransform(e.WindowPoint));
            Line line;
            e.Viewport.GetFrustumLine(e.WindowPoint.X, e.WindowPoint.Y, out line);
            pick.PickLine = line;
            pick.UpdateClippingPlanes();
            m_dc.PickGumball(pick, this);
        }

        protected override void OnMouseMove(GetPointMouseEventArgs e)
        {
            if (m_dc.PickResult.Mode == Rhino.UI.Gumball.GumballMode.None) return;
            m_dc.CheckShiftAndControlKeys();
            Line line;
            if (!e.Viewport.GetFrustumLine(e.WindowPoint.X, e.WindowPoint.Y, out line)) line = Line.Unset;
            if (m_dc.UpdateGumball(e.Point, line)) base.OnMouseMove(e);
        }

        protected override void OnDynamicDraw(GetPointDrawEventArgs e)
        {
            base.OnDynamicDraw(e);
            if (m_dc.PickResult.Mode == Rhino.UI.Gumball.GumballMode.None) return;
            var s = m_shape.Gumballed(m_dc.PickResult.Mode, m_dc.TotalTransform, m_frame);
            var b = s.Build(s.Dia, m_tol);
            if (b != null) e.Display.DrawBrepWires(b, SColor.FromArgb(255, 220, 40), 1);
        }
    }

    // While a handle is held, the bridge follows the cursor
    class HandleGetPoint : GetPoint
    {
        public BridgeShape Shape;
        public Func<Point3d, BridgeShape> Moved;
        public int Grabbed = -1;
        public double Dia, Tol;

        protected override void OnDynamicDraw(GetPointDrawEventArgs e)
        {
            base.OnDynamicDraw(e);
            if (Grabbed < 0 || Moved == null) return;
            var s = Moved(e.CurrentPoint);
            var b = s.Build(Dia, Tol);
            if (b != null) e.Display.DrawBrepWires(b, SColor.FromArgb(255, 220, 40), 1);
            BridgeConduit.DrawHandles(e.Display, s, Grabbed);
        }
    }

    // Casting / printing supports, as in the "U support / Airprongs" tools:
    // Bridge — a bent rod between two points on the part (two petals, two prongs),
    // Prong — a short rod out of one point along the surface normal. Both ends sink into the metal so they fuse.
    [Guid("6c1f0a52-8e3b-4d27-9b5e-2f7a41c9d803")]
    public class GP_Support : GoldCommand
    {
        static int s_mode = 0;
        static double s_dia = 0.8;
        static double s_bend = 0.3;
        static double s_length = 1.5;
        static bool s_flip = false;
        public static readonly string[] ModeNames = { "Перемычка (2 точки)", "Штырь (1 точка)" };

        public override string EnglishName { get { return "GP_Support"; } }

        // Bent rod between a and b; it bulges away from the metal (along the mean normal), sunk r into both ends
        public static Brep Bridge(Point3d a, Vector3d na, Point3d b, Vector3d nb, double dia, double bend, bool flip, double tol)
        {
            var s = BridgeShape.Initial(a, na, b, nb, dia, bend, flip);
            return s != null ? s.Build(dia, tol) : null;
        }

        public static Brep Prong(Point3d p, Vector3d n, double dia, double length, double tol)
        {
            var rail = new LineCurve(p - n * (dia / 2), p + n * length);
            return Pipe(rail, dia / 2, tol);
        }

        internal static Brep Pipe(Curve rail, double r, double tol)
        {
            if (rail == null) return null;
            var pipes = Brep.CreatePipe(rail, r, false, PipeCapMode.Round, true, tol, RhinoMath.ToRadians(1));
            return pipes != null && pipes.Length > 0 ? pipes[0] : null;
        }

        // Bend a bridge by its handles, like the purple stage in the video: click a handle (red ends slide on the part,
        // green ones move in the screen plane), move, click again. Enter keeps the bridge.
        static BridgeShape EditHandles(BridgeShape shape, PartSurface surface, double dia, double tol)
        {
            var conduit = new BridgeConduit { Shape = shape, Dia = dia, Tol = tol, Enabled = true };
            try
            {
                return EditLoop(shape, surface, dia, tol, conduit);
            }
            finally
            {
                conduit.Enabled = false;
                RhinoDoc.ActiveDoc.Views.Redraw();
            }
        }

        static BridgeShape EditLoop(BridgeShape shape, PartSurface surface, double dia, double tol, BridgeConduit conduit)
        {
            var initial = shape;
            var gumball = new Rhino.UI.Gumball.GumballObject();
            var dc = new Rhino.UI.Gumball.GumballDisplayConduit();
            try
            {
                while (true)
                {
                    conduit.Shape = shape;
                    conduit.Grabbed = -1;
                    var frame = shape.GumballFrame();
                    gumball.SetFromPlane(frame);
                    dc.SetBaseGumball(gumball);
                    dc.Enabled = true;
                    RhinoDoc.ActiveDoc.Views.Redraw();
                    var gp = new SupportGumballGet(dc, shape, frame, tol);
                    gp.SetCommandPrompt(string.Format("Гамбол: стрелки — изгиб, квадратики — толщина ({0:0.00} мм), дуги — поворот. Клик по красной/зелёной точке — ручка. Enter — готово",
                        shape.Dia * Util.ToMm(RhinoDoc.ActiveDoc)));
                    gp.AcceptNothing(true);
                    int optFlip = gp.AddOption("Flip");
                    int optReset = gp.AddOption("Reset");
                    var r = gp.Get(true);
                    dc.Enabled = false;
                    if (r == GetResult.Nothing || r == GetResult.Cancel) return shape;
                    if (r == GetResult.Option)
                    {
                        if (gp.OptionIndex() == optFlip) shape = shape.Flipped();
                        else if (gp.OptionIndex() == optReset) shape = initial;
                        continue;
                    }
                    if (r != GetResult.Point) return shape;
                    if (dc.PickResult.Mode != Rhino.UI.Gumball.GumballMode.None)
                    {
                        shape = shape.Gumballed(dc.PickResult.Mode, dc.TotalTransform, frame);
                        continue;
                    }
                    int k = Nearest(gp, shape, dia);
                    if (k < 0)
                    {
                        RhinoApp.WriteLine("Рядом с кликом нет ручки — тяните гамбол или кликните по точке на опоре.");
                        continue;
                    }
                    var grabbed = shape;
                    var mv = new HandleGetPoint { Shape = shape, Dia = shape.Dia, Tol = tol, Grabbed = k };
                    if (k == 0 || k == 4)
                    {
                        mv.Constrain(surface.Mesh, false);
                        mv.Moved = p =>
                        {
                            Point3d q; Vector3d n;
                            return surface.Frame(p, out q, out n) ? grabbed.WithEnd(k == 0, q, n) : grabbed;
                        };
                    }
                    else
                    {
                        var view = gp.View();
                        var normal = view != null ? view.ActiveViewport.CameraDirection : Vector3d.ZAxis;
                        mv.Constrain(new Plane(grabbed.Handle(k), normal), false);
                        mv.Moved = p => grabbed.WithMid(k - 1, p);
                    }
                    conduit.Grabbed = k;
                    RhinoDoc.ActiveDoc.Views.Redraw();
                    mv.SetCommandPrompt("Новое место ручки");
                    if (mv.Get() == GetResult.Point) shape = mv.Moved(mv.Point());
                }
            }
            finally
            {
                dc.Enabled = false;
                dc.Dispose();
                gumball.Dispose();
            }
        }

        // Handle under the click: by 3D distance (typed points) or within 15 pixels on screen
        static int Nearest(GetPoint gp, BridgeShape s, double dia)
        {
            int best = -1;
            double bestD = Math.Max(dia * 1.5, s.Length * 0.06);
            for (int i = 0; i < BridgeShape.HandleCount; i++)
            {
                double d = gp.Point().DistanceTo(s.Handle(i));
                if (d < bestD) { bestD = d; best = i; }
            }
            if (best >= 0) return best;
            var view = gp.View();
            if (view == null) return -1;
            var click = gp.Point2d();
            double bestPx = 15;
            for (int i = 0; i < BridgeShape.HandleCount; i++)
            {
                var sc = view.ActiveViewport.WorldToClient(s.Handle(i));
                double px = Math.Sqrt((sc.X - click.X) * (sc.X - click.X) + (sc.Y - click.Y) * (sc.Y - click.Y));
                if (px < bestPx) { bestPx = px; best = i; }
            }
            return best;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var modeOpt = s_mode;
            var dia = new OptionDouble(s_dia, 0.1, 10);
            var bend = new OptionDouble(s_bend, -1, 1);
            var length = new OptionDouble(s_length, 0.1, 50);
            var flip = new OptionToggle(s_flip, "No", "Yes");

            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("опоры", "Опоры для литья и печати");
                w.Section("Тип опоры");
                var fMode = w.Pills("Тип", ModeNames, s_mode);
                w.Section("Размеры, мм");
                var fDia = w.Number("Толщина опоры", s_dia, 0.1, 10, 2, 0.05, 0.3, 2);
                var fBend = w.Number("Изгиб перемычки (0 — прямая)", s_bend, -1, 1, 2, 0.05, 0, 0.8);
                var fLen = w.Number("Длина штыря", s_length, 0.1, 50, 2, 0.1, 0.3, 5);
                var fFlip = w.Toggle("Выгнуть перемычку в другую сторону", s_flip);
                w.OnInfo(() => fMode.Index == 0
                    ? "Дальше: кликайте две точки на детали — между ними встанет перемычка. Повторяйте, Enter — готово."
                    : "Дальше: кликайте точку на детали — из неё вырастет штырь по нормали. Повторяйте, Enter — готово.");
                if (!w.Run(doc, "ДАЛЕЕ")) return Result.Cancel;
                s_mode = fMode.Index; s_dia = fDia.Value; s_bend = fBend.Value; s_length = fLen.Value; s_flip = fFlip.Value;
                modeOpt = s_mode;
                dia = new OptionDouble(s_dia, 0.1, 10);
                bend = new OptionDouble(s_bend, -1, 1);
                length = new OptionDouble(s_length, 0.1, 50);
                flip = new OptionToggle(s_flip, "No", "Yes");
            }

            var parts = PartSurface.PickParts("Выберите деталь (все части, к которым ставятся опоры), Enter");
            if (parts == null) return Result.Cancel;
            var surface = PartSurface.From(parts);
            if (surface == null) return Result.Failure;
            doc.Objects.UnselectAll();
            doc.Views.Redraw();

            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = Util.EnsureLayer(doc, "GP_Supports", SColor.FromArgb(245, 205, 40));
            int made = 0;
            Point3d first = Point3d.Unset;
            Vector3d firstN = Vector3d.Unset;
            while (true)
            {
                s_mode = modeOpt; s_dia = dia.CurrentValue; s_bend = bend.CurrentValue; s_length = length.CurrentValue; s_flip = flip.CurrentValue;
                double d = s_dia / mm, L = s_length / mm;
                var gp = new PartGetPoint();
                gp.Constrain(surface.Mesh, false);
                gp.AcceptNothing(true);
                bool bridge = s_mode == 0;
                gp.SetCommandPrompt(bridge
                    ? (first.IsValid ? "Вторая точка перемычки" : "Первая точка перемычки (Enter — готово)")
                    : "Точка штыря (Enter — готово)");
                gp.AddOptionList("Mode", new[] { "Bridge", "Prong" }, s_mode);
                gp.AddOptionDouble("Diameter", ref dia);
                gp.AddOptionDouble("Bend", ref bend);
                gp.AddOptionDouble("Length", ref length);
                gp.AddOptionToggle("Flip", ref flip);
                var a0 = first;
                var an = firstN;
                gp.Preview = p =>
                {
                    Point3d q; Vector3d n;
                    if (!surface.Frame(p, out q, out n)) return null;
                    if (!bridge) return Prong(q, n, d, L, tol);
                    return a0.IsValid ? Bridge(a0, an, q, n, d, s_bend, s_flip, tol) : null;
                };
                var r = gp.Get();
                if (r == GetResult.Option)
                {
                    if (gp.Option().EnglishName == "Mode") { modeOpt = gp.Option().CurrentListOptionIndex; first = Point3d.Unset; }
                    continue;
                }
                if (r == GetResult.Nothing) break;
                if (r != GetResult.Point) return made > 0 ? Result.Success : Result.Cancel;

                Point3d pt; Vector3d nrm;
                if (!surface.Frame(gp.Point(), out pt, out nrm)) continue;
                Brep built = null;
                if (!bridge) built = Prong(pt, nrm, d, L, tol);
                else if (!first.IsValid) { first = pt; firstN = nrm; continue; }
                else
                {
                    var shape = BridgeShape.Initial(first, firstN, pt, nrm, d, s_bend, s_flip);
                    first = Point3d.Unset;
                    // In the normal (non-scripted) run the new bridge stays editable by its handles until Enter
                    if (shape != null && mode == RunMode.Interactive) shape = EditHandles(shape, surface, d, tol);
                    built = shape != null ? shape.Build(d, tol) : null;
                }
                if (built == null)
                {
                    RhinoApp.WriteLine("Опора не построилась: точки слишком близко.");
                    continue;
                }
                doc.Objects.AddBrep(built, attr);
                made++;
                doc.Views.Redraw();
            }
            RhinoApp.WriteLine(string.Format("Опор поставлено: {0} (слой GP_Supports).", made));
            return made > 0 ? Result.Success : Result.Nothing;
        }
    }

    // Casting sprues: click the feed points on the piece; each gets a tapered sprue to a common trunk under the piece
    [Guid("0e9b7d14-5a63-4f8c-8a1e-93c2d6b4f517")]
    public class GP_Sprue : GoldCommand
    {
        static double s_feed = 1.2;   // sprue diameter at the piece
        static double s_root = 1.8;   // sprue diameter at the trunk
        static double s_trunk = 3.5;  // trunk diameter
        static double s_gap = 4.0;    // from the lowest point of the piece to the top of the trunk
        static double s_trunkLen = 8.0;

        public override string EnglishName { get { return "GP_Sprue"; } }

        // Sprues and trunk for feed points (with outward normals) under a piece whose lowest CPlane height is known
        public static List<Brep> Build(List<Tuple<Point3d, Vector3d>> feeds, Plane cplane, double bottom, double mm, double tol)
        {
            var result = new List<Brep>();
            if (feeds.Count == 0) return result;
            // Trunk under the middle of the feed points, below the piece
            var center = new Point3d(feeds.Average(f => f.Item1.X), feeds.Average(f => f.Item1.Y), feeds.Average(f => f.Item1.Z));
            double u, v;
            cplane.ClosestParameter(center, out u, out v);
            var top = cplane.PointAt(u, v) + cplane.ZAxis * (bottom - s_gap / mm);
            var foot = top - cplane.ZAxis * (s_trunkLen / mm);
            var trunk = Brep.CreatePipe(new LineCurve(top, foot), s_trunk / mm / 2, false, PipeCapMode.Round, true, tol, RhinoMath.ToRadians(1));
            if (trunk != null) result.AddRange(trunk);
            foreach (var f in feeds)
            {
                var start = f.Item1 - f.Item2 * (s_feed / mm / 2);
                var end = top - cplane.ZAxis * (s_trunk / mm / 4);
                if (start.DistanceTo(end) < tol * 10) continue;
                var pipes = Brep.CreatePipe(new LineCurve(start, end), new[] { 0.0, 1.0 },
                    new[] { s_feed / mm / 2, s_root / mm / 2 }, true, PipeCapMode.Round, true, tol, RhinoMath.ToRadians(1));
                if (pipes != null) result.AddRange(pipes);
            }
            // One solid if the union works, otherwise the separate pieces
            if (result.Count > 1)
            {
                var union = Brep.CreateBooleanUnion(result, tol);
                if (union != null && union.Length > 0) return union.ToList();
            }
            return result;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("литники", "Литники для литья");
                w.Section("Литник у детали, мм");
                var fFeed = w.Number("Толщина у детали", s_feed, 0.3, 10, 2, 0.1, 0.5, 3);
                var fRoot = w.Number("Толщина у ствола", s_root, 0.3, 10, 2, 0.1, 0.5, 4);
                w.Section("Ствол, мм");
                var fTrunk = w.Number("Толщина ствола", s_trunk, 0.5, 20, 2, 0.1, 1, 8);
                var fGap = w.Number("Отступ ствола от детали", s_gap, 0, 50, 1, 0.5, 1, 15);
                var fLen = w.Number("Длина ствола", s_trunkLen, 1, 100, 1, 0.5, 2, 30);
                w.OnInfo(() => "Дальше: выберите деталь, кликните точки, куда подводить литники, Enter.\nСтвол встанет под деталью по CPlane.");
                if (!w.Run(doc, "ДАЛЕЕ")) return Result.Cancel;
                s_feed = fFeed.Value; s_root = fRoot.Value; s_trunk = fTrunk.Value; s_gap = fGap.Value; s_trunkLen = fLen.Value;
            }

            var parts = PartSurface.PickParts("Выберите деталь для литников, Enter");
            if (parts == null) return Result.Cancel;
            var surface = PartSurface.From(parts);
            if (surface == null) return Result.Failure;
            doc.Objects.UnselectAll();
            var cplane = Util.ActiveCPlane(doc);
            double bottom = double.MaxValue;
            foreach (Point3f p in surface.Mesh.Vertices)
            {
                double u, v;
                cplane.ClosestParameter(new Point3d(p), out u, out v);
                bottom = Math.Min(bottom, (new Point3d(p) - cplane.Origin) * cplane.ZAxis);
            }

            var feeds = new List<Tuple<Point3d, Vector3d>>();
            while (true)
            {
                var gp = new PartGetPoint();
                gp.Constrain(surface.Mesh, false);
                gp.AcceptNothing(true);
                gp.SetCommandPrompt(string.Format("Точка литника {0} (Enter — построить)", feeds.Count + 1));
                var r = gp.Get();
                if (r == GetResult.Nothing) break;
                if (r != GetResult.Point) return Result.Cancel;
                Point3d pt; Vector3d n;
                if (surface.Frame(gp.Point(), out pt, out n)) feeds.Add(Tuple.Create(pt, n));
            }
            if (feeds.Count == 0) return Result.Nothing;

            var breps = Build(feeds, cplane, bottom, mm, tol);
            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = Util.EnsureLayer(doc, "GP_Sprues", SColor.FromArgb(220, 90, 60));
            var ids = breps.Select(b => doc.Objects.AddBrep(b, attr)).Where(id => id != Guid.Empty).ToList();
            if (ids.Count > 1) doc.Groups.Add(ids);
            RhinoApp.WriteLine(string.Format("Литников: {0}, тел в модели: {1} (слой GP_Sprues).", feeds.Count, ids.Count));
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Shapes built from a gem's girdle outline: the outline is scaled about its center and moved along the gem axis,
    // so round, oval, pear and marquise stones all work
    static class GirdleSolids
    {
        public static Curve Ring(StoneOutline s, double scale, double height)
        {
            var c = s.Girdle.DuplicateCurve();
            c.Transform(Transform.Scale(s.Plane.Origin, scale));
            c.Transform(Transform.Translation(s.Plane.ZAxis * height));
            return c;
        }

        // Mean radius of the girdle
        public static double Radius(StoneOutline s) { return s.Girdle.GetLength() / (2 * Math.PI); }

        // The section search can land just under the girdle, on the pavilion slope, which makes seats too tight:
        // grow the outline to the stone's true widest ring and move it to the girdle height
        public static StoneOutline AtGirdle(StoneOutline s, RhinoObject stone)
        {
            var g = GirdleFinder.Find(stone);
            if (g == null) return s;
            var pl = s.Plane;
            var pts = s.Girdle.DivideEquidistant(s.Girdle.GetLength() / 400);
            if (pts == null || pts.Length == 0) return s;
            double widest = pts.Max(p => { var d = p - pl.Origin; return (d - pl.ZAxis * (d * pl.ZAxis)).Length; });
            if (widest <= 0) return s;
            var c = s.Girdle.DuplicateCurve();
            c.Transform(Transform.Scale(pl.Origin, g.Radius / widest));
            var lift = pl.ZAxis * ((g.Center - pl.Origin) * pl.ZAxis);
            c.Transform(Transform.Translation(lift));
            pl.Origin = pl.Origin + lift;
            return new StoneOutline { Girdle = c, Plane = pl, SourceId = s.SourceId };
        }

        // Straight loft through rings (scale, height), bottom to top, capped
        public static Brep Solid(StoneOutline s, IList<Tuple<double, double>> rings, double tol)
        {
            var curves = rings.Select(r => Ring(s, r.Item1, r.Item2)).ToList();
            var loft = Brep.CreateFromLoft(curves, Point3d.Unset, Point3d.Unset, LoftType.Straight, false);
            if (loft == null || loft.Length == 0) return null;
            var brep = loft[0].CapPlanarHoles(tol);
            if (brep == null) return null;
            if (brep.SolidOrientation == BrepSolidOrientation.Inward) brep.Flip();
            return brep;
        }
    }

    // Gem cutters: the stone's seat to subtract from metal — clearance around the girdle, room above for the crown,
    // a cone under the pavilion and a pilot hole
    [Guid("9a4e2c71-3b58-4d6f-b0c2-7e1d5f8a2b36")]
    public class GP_GemCutter : GoldCommand
    {
        static double s_clear = 0.05;
        static double s_top = 1.5;
        static double s_angle = 42;
        static double s_hole = 0.5;    // pilot hole width as a share of the girdle
        static double s_holeDepth = 2.0;

        public override string EnglishName { get { return "GP_GemCutter"; } }

        internal static Brep Cutter(StoneOutline s, double mm, double tol)
        {
            double R = GirdleSolids.Radius(s);
            if (R <= tol) return null;
            double sg = 1 + s_clear / mm / R;
            double sh = Math.Max(0.05, Math.Min(0.95, s_hole));
            double cone = R * (sg - sh) * Math.Tan(RhinoMath.ToRadians(s_angle));
            return GirdleSolids.Solid(s, new[]
            {
                Tuple.Create(sh, -cone - s_holeDepth / mm),
                Tuple.Create(sh, -cone),
                Tuple.Create(sg, 0.0),
                Tuple.Create(sg, s_top / mm),
            }, tol);
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var picked = PickStones(doc, "Выберите камни для каттеров (Enter — все камни со слоя Gems)");
            if (picked == null) return Result.Cancel;
            var live = LiveStones(doc, picked);
            Func<List<StoneOutline>> stonesNow = live.Get;
            var stones = picked;

            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("каттеры", "Каттеры под камни");
                w.Section("Гнездо, мм");
                var fClear = w.Number("Зазор вокруг рундиста", s_clear, 0, 1, 2, 0.01, 0, 0.3);
                var fTop = w.Number("Высота над рундистом", s_top, 0, 20, 2, 0.1, 0, 5);
                var fAngle = w.Number("Угол павильона, °", s_angle, 20, 70, 0, 1, 30, 55);
                w.Section("Отверстие снизу");
                var fHole = w.Number("Ширина (доля от камня)", s_hole, 0.05, 0.95, 2, 0.05, 0.2, 0.8);
                var fDepth = w.Number("Глубина, мм", s_holeDepth, 0, 20, 2, 0.1, 0, 6);
                Action pull = () => { s_clear = fClear.Value; s_top = fTop.Value; s_angle = fAngle.Value; s_hole = fHole.Value; s_holeDepth = fDepth.Value; };
                w.OnInfo(() => { pull(); return string.Format("Камней: {0}. Каттер вычитается из металла (BooleanDifference) — получится гнездо.", stonesNow().Count); });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    foreach (var s in stonesNow()) { var b = Cutter(s, mm, tol); if (b != null) set.Breps.Add(b); }
                    return set;
                });
                return w.RunLive(doc, () => { pull(); return MakeCutters(doc, stonesNow(), mm, tol); });
            }
            return MakeCutters(doc, stones, mm, tol);
        }

        static Result MakeCutters(RhinoDoc doc, List<StoneOutline> stones, double mm, double tol)
        {
            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = Util.EnsureLayer(doc, "GP_Cutters", SColor.FromArgb(230, 60, 70));
            int made = 0;
            foreach (var s in stones)
            {
                var b = Cutter(s, mm, tol);
                if (b != null && doc.Objects.AddBrep(b, attr) != Guid.Empty) made++;
            }
            RhinoApp.WriteLine(string.Format("Каттеров: {0} из {1} (слой GP_Cutters).", made, stones.Count));
            doc.Views.Redraw();
            return made > 0 ? Result.Success : Result.Failure;
        }

        // Outlines of picked stones, worked out again only when a stone is moved or edited
        internal static LiveCache<List<StoneOutline>> LiveStones(RhinoDoc doc, List<StoneOutline> picked)
        {
            return new LiveCache<List<StoneOutline>>(doc, picked.Select(s => s.SourceId), objs => Outlines(doc, objs));
        }

        static List<StoneOutline> Outlines(RhinoDoc doc, IEnumerable<RhinoObject> objects)
        {
            return objects.Select(o => { var s = ProngBuilder.Outline(doc, o); return s == null || o.Geometry is Curve ? s : GirdleSolids.AtGirdle(s, o); })
                .Where(s => s != null).ToList();
        }

        // Stones as girdle outlines; Enter takes every stone on gem layers
        internal static List<StoneOutline> PickStones(RhinoDoc doc, string prompt)
        {
            var go = new GetObject();
            go.SetCommandPrompt(prompt);
            go.GeometryFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.InstanceReference | ObjectType.Curve;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.AcceptNothing(true);
            var r = go.GetMultiple(1, 0);
            var objects = new List<RhinoObject>();
            if (r == GetResult.Object)
                for (int i = 0; i < go.ObjectCount; i++) objects.Add(go.Object(i).Object());
            else if (r == GetResult.Nothing)
                objects.AddRange(doc.Objects.Where(o => o.Visible && Util.IsGemObject(doc, o) && !(o.Geometry is Curve)));
            else return null;
            doc.Objects.UnselectAll();
            var stones = Outlines(doc, objects);
            if (stones.Count == 0)
            {
                RhinoApp.WriteLine("Камни не найдены.");
                return null;
            }
            return stones;
        }
    }

    // Bezel (rub-over) setting around a gem: a wall of any girdle shape with a seat ledge the stone rests on,
    // optionally narrowing toward the bottom like a cone bezel
    [Guid("4d7b1e93-62a8-4c05-9f3e-a85c2b19d6f4")]
    public class GP_Bezel : GoldCommand
    {
        static double s_wall = 0.5;
        static double s_above = 0.8;
        static double s_below = 1.6;
        static double s_seat = 0.35;
        static double s_seatDepth = 0.2;
        static double s_taper = 0.15;
        static double s_clear = 0.03;

        public override string EnglishName { get { return "GP_Bezel"; } }

        internal static Brep Bezel(StoneOutline s, double mm, double tol)
        {
            double R = GirdleSolids.Radius(s);
            if (R <= tol) return null;
            double so = 1 + (s_clear + s_wall) / mm / R;
            double sc = 1 + s_clear / mm / R;
            double ss = Math.Max(0.1, 1 - s_seat / mm / R);
            double below = s_below / mm, above = s_above / mm, ledge = Math.Min(s_seatDepth / mm, below * 0.9);
            var outer = GirdleSolids.Solid(s, new[]
            {
                Tuple.Create(Math.Max(ss + 0.02, so * (1 - s_taper)), -below),
                Tuple.Create(so, -ledge),
                Tuple.Create(so, above),
            }, tol);
            double eps = 0.2 / mm;
            var cutter = GirdleSolids.Solid(s, new[]
            {
                Tuple.Create(ss, -below - eps),
                Tuple.Create(ss, -ledge),
                Tuple.Create(sc, -ledge),
                Tuple.Create(sc, above + eps),
            }, tol);
            if (outer == null || cutter == null) return null;
            var diff = Brep.CreateBooleanDifference(outer, cutter, tol);
            return diff != null && diff.Length == 1 ? diff[0] : null;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var stones = GP_GemCutter.PickStones(doc, "Выберите камни для обхвата (Enter — все камни со слоя Gems)");
            if (stones == null) return Result.Cancel;
            Func<List<StoneOutline>> stonesNow = GP_GemCutter.LiveStones(doc, stones).Get;

            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("обхват", "Обхват (бизель) под камень");
                w.Section("Стенка, мм");
                var fWall = w.Number("Толщина стенки", s_wall, 0.1, 5, 2, 0.05, 0.2, 1.5);
                var fAbove = w.Number("Высота над рундистом", s_above, 0, 10, 2, 0.05, 0, 3);
                var fBelow = w.Number("Высота под рундистом", s_below, 0.2, 20, 2, 0.1, 0.3, 5);
                var fTaper = w.Number("Сужение книзу (0 — прямой)", s_taper, 0, 0.6, 2, 0.05, 0, 0.5);
                w.Section("Посадка камня, мм");
                var fSeat = w.Number("Ширина полочки", s_seat, 0.05, 3, 2, 0.05, 0.1, 1);
                var fSeatD = w.Number("Полочка ниже рундиста на", s_seatDepth, 0, 3, 2, 0.05, 0, 1);
                var fClear = w.Number("Зазор вокруг рундиста", s_clear, 0, 0.5, 2, 0.01, 0, 0.2);
                Action pull = () =>
                {
                    s_wall = fWall.Value; s_above = fAbove.Value; s_below = fBelow.Value; s_taper = fTaper.Value;
                    s_seat = fSeat.Value; s_seatDepth = fSeatD.Value; s_clear = fClear.Value;
                };
                w.OnInfo(() => { pull(); return string.Format("Камней: {0}. Форма обхвата повторяет рундист: круг, овал, груша, маркиз.", stonesNow().Count); });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    foreach (var s in stonesNow()) { var b = Bezel(s, mm, tol); if (b != null) set.Breps.Add(b); }
                    return set;
                });
                return w.RunLive(doc, () => { pull(); return MakeBezels(doc, stonesNow(), mm, tol); });
            }
            return MakeBezels(doc, stones, mm, tol);
        }

        static Result MakeBezels(RhinoDoc doc, List<StoneOutline> stones, double mm, double tol)
        {
            int made = 0;
            foreach (var s in stones)
            {
                var b = Bezel(s, mm, tol);
                if (b != null && doc.Objects.AddBrep(b) != Guid.Empty) made++;
            }
            RhinoApp.WriteLine(string.Format("Обхватов: {0} из {1}.", made, stones.Count));
            doc.Views.Redraw();
            return made > 0 ? Result.Success : Result.Failure;
        }
    }
}
