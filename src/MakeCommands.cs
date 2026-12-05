using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    static class Blocks
    {
        public static int Define(RhinoDoc doc, string baseName, string description, IEnumerable<GeometryBase> geometry)
        {
            string name = doc.InstanceDefinitions.GetUnusedInstanceDefinitionName(baseName);
            return doc.InstanceDefinitions.Add(name, description, Point3d.Origin, geometry);
        }

        // Frame on a curve at parameter t: X = tangent, Z = CPlane "up" made perpendicular to it
        public static Plane CurveFrame(Curve crv, double t, Vector3d up)
        {
            var x = crv.TangentAt(t);
            var z = up - x * (up * x);
            if (!z.Unitize())
            {
                z = Vector3d.CrossProduct(x, Vector3d.XAxis);
                if (!z.Unitize()) z = Vector3d.CrossProduct(x, Vector3d.YAxis);
                z.Unitize();
            }
            return new Plane(crv.PointAt(t), x, Vector3d.CrossProduct(z, x));
        }

        // Points along the curve with the given chord spacing; closed curves get a whole (optionally even) count
        public static List<Point3d> Spaced(Curve crv, double spacing, bool even, out List<double> parms)
        {
            parms = new List<double>();
            var pts = new List<Point3d>();
            double len = crv.GetLength();
            if (crv.IsClosed)
            {
                int n = Math.Max(even ? 2 : 1, (int)Math.Round(len / spacing));
                if (even && n % 2 == 1) n++;
                var ts = crv.DivideByCount(n, true);
                if (ts == null) return pts;
                parms.AddRange(ts);
            }
            else
            {
                var p = crv.DivideEquidistant(spacing);
                if (p == null) return pts;
                foreach (var q in p)
                {
                    double t;
                    crv.ClosestPoint(q, out t);
                    parms.Add(t);
                }
            }
            foreach (var t in parms) pts.Add(crv.PointAt(t));
            return pts;
        }
    }

    // Cable chain along a curve: oval or round links, each next one turned by Twist (90° = classic interlocking chain)
    [Guid("84b04434-fed6-427b-a0f9-77d55dcaffd3")]
    public class GP_ChainBuilder : GoldCommand
    {
        static double s_length = 6.0;
        static double s_width = 4.0;
        static double s_wire = 1.0;
        static double s_twist = 90;

        public override string EnglishName { get { return "GP_ChainBuilder"; } }

        static Curve LinkCenterline(double length, double width)
        {
            if (width >= length - 1e-9) return new ArcCurve(new Circle(Plane.WorldXY, length / 2));
            double r = width / 2, s = (length - width) / 2;
            var pc = new PolyCurve();
            pc.Append(new Line(new Point3d(-s, -r, 0), new Point3d(s, -r, 0)));
            pc.Append(new Arc(new Point3d(s, -r, 0), new Point3d(s + r, 0, 0), new Point3d(s, r, 0)));
            pc.Append(new Line(new Point3d(s, r, 0), new Point3d(-s, r, 0)));
            pc.Append(new Arc(new Point3d(-s, r, 0), new Point3d(-s - r, 0, 0), new Point3d(-s, -r, 0)));
            return pc;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var length = new OptionDouble(s_length, 0.5, 200);
            var width = new OptionDouble(s_width, 0.5, 200);
            var wire = new OptionDouble(s_wire, 0.1, 50);
            var twist = new OptionDouble(s_twist, -180, 180);
            Result rc;
            var curves = Pick.Objects("Кривые для цепочки (размеры звена — наружные, в мм)", ObjectType.Curve, go =>
            {
                go.AddOptionDouble("LinkLength", ref length);
                go.AddOptionDouble("LinkWidth", ref width);
                go.AddOptionDouble("Wire", ref wire);
                go.AddOptionDouble("Twist", ref twist);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_length = length.CurrentValue;
            s_width = width.CurrentValue;
            s_wire = wire.CurrentValue;
            s_twist = twist.CurrentValue;
            // The paths as they are in the model now (they may be edited while the window is open)
            var pathRefs = LiveRef.From(curves);
            Func<List<Curve>> paths = () => pathRefs.Select(r => r.Curve(doc)).Where(c => c != null).ToList();
            if (mode == RunMode.Interactive)
            {
                double mmw = Util.ToMm(doc);
                var upw = Util.ActiveCPlane(doc).ZAxis;
                var win = new GoldWindow("цепочка", "Цепочка по кривой");
                win.Section("Звено, наружные размеры, мм");
                var shape = win.Pills("Форма звена", new[] { "Овал", "Круглое" }, Math.Abs(s_width - s_length) < 1e-6 ? 1 : 0);
                var fLen = win.Number("Длина звена", s_length, 0.5, 200, 2, 0.1, 1.5, 15);
                var fWid = win.Number("Ширина звена", s_width, 0.5, 200, 2, 0.1, 1, 12);
                var fWire = win.Number("Толщина проволоки", s_wire, 0.1, 50, 2, 0.05, 0.2, 3);
                win.Section("Сцепка");
                var fTwist = win.Number("Поворот каждого следующего звена, °", s_twist, -180, 180, 0, 5, -90, 90);
                Func<Brep[]> link = () =>
                {
                    double lw = shape.Index == 1 ? fLen.Value : fWid.Value;
                    if (fWire.Value * 2 >= Math.Min(fLen.Value, lw)) return null;
                    return Brep.CreatePipe(LinkCenterline((fLen.Value - fWire.Value) / mmw, (lw - fWire.Value) / mmw), fWire.Value / mmw / 2,
                        false, PipeCapMode.None, true, doc.ModelAbsoluteTolerance, doc.ModelAngleToleranceRadians);
                };
                Func<List<Transform>> places = () =>
                {
                    var list = new List<Transform>();
                    double pitch2 = (fLen.Value - fWire.Value) / mmw;
                    bool even = Math.Abs(Math.Abs(fTwist.Value) - 90) < 1e-6;
                    foreach (var crv in paths())
                    {
                        List<double> ps;
                        Blocks.Spaced(crv, pitch2, even, out ps);
                        for (int i = 0; i < ps.Count; i++)
                        {
                            var fr = Blocks.CurveFrame(crv, ps[i], upw);
                            fr.Rotate(RhinoMath.ToRadians(fTwist.Value * i), fr.XAxis);
                            list.Add(Transform.PlaneToPlane(Plane.WorldXY, fr));
                        }
                    }
                    return list;
                };
                win.OnInfo(() =>
                {
                    var l = link();
                    if (l == null) return "⚠ Проволока слишком толстая: внутри звена не остаётся места.";
                    double lv = l.Sum(b => { var vm = VolumeMassProperties.Compute(b); return vm != null ? Math.Abs(vm.Volume) : 0; });
                    int n = places().Count;
                    double vv = lv * n * mmw * mmw * mmw;
                    return string.Format("Звеньев: {0}. Вес: Au 750 {1:0.00} г • Au 585 {2:0.00} г • Ag 925 {3:0.00} г",
                        n, vv * 15.5 / 1000, vv * 13.1 / 1000, vv * 10.36 / 1000);
                });
                win.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    var l = link();
                    if (l == null) return set;
                    var mesh = new Mesh();
                    foreach (var b in l) foreach (var m in Mesh.CreateFromBrep(b, MeshingParameters.FastRenderMesh) ?? new Mesh[0]) mesh.Append(m);
                    foreach (var xf in places())
                    {
                        var m = mesh.DuplicateMesh();
                        m.Transform(xf);
                        set.Metal.Add(m);
                    }
                    return set;
                });
                return win.RunLive(doc, () =>
                {
                    s_length = fLen.Value;
                    s_width = shape.Index == 1 ? fLen.Value : fWid.Value;
                    s_wire = fWire.Value;
                    s_twist = fTwist.Value;
                    return Make(doc, paths());
                });
            }
            return Make(doc, paths());
        }

        static Result Make(RhinoDoc doc, List<Curve> paths)
        {
            if (s_wire * 2 >= Math.Min(s_length, s_width))
            {
                RhinoApp.WriteLine("Проволока слишком толстая для такого звена: внутри звена не остаётся места.");
                return Result.Failure;
            }

            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            double w = s_wire / mm;
            double lc = (s_length - s_wire) / mm; // centerline size of the link
            double wc = (s_width - s_wire) / mm;
            var pipes = Brep.CreatePipe(LinkCenterline(lc, wc), w / 2, false, PipeCapMode.None, true, tol, doc.ModelAngleToleranceRadians);
            if (pipes == null || pipes.Length == 0) return Result.Failure;
            int def = Blocks.Define(doc, "GP_ChainLink", string.Format("{0}x{1} мм, проволока {2} мм", s_length, s_width, s_wire), pipes);
            if (def < 0) return Result.Failure;

            // Interlocked links: center-to-center distance equals the centerline length of a link
            double pitch = lc;
            var up = Util.ActiveCPlane(doc).ZAxis;
            int total = 0;
            foreach (var crv in paths)
            {
                List<double> parms;
                Blocks.Spaced(crv, pitch, Math.Abs(s_twist - 90) < 1e-6 || Math.Abs(s_twist + 90) < 1e-6, out parms);
                var ids = new List<Guid>();
                for (int i = 0; i < parms.Count; i++)
                {
                    var frame = Blocks.CurveFrame(crv, parms[i], up);
                    frame.Rotate(RhinoMath.ToRadians(s_twist * i), frame.XAxis);
                    ids.Add(doc.Objects.AddInstanceObject(def, Transform.PlaneToPlane(Plane.WorldXY, frame)));
                }
                if (ids.Count > 0) doc.Groups.Add(ids);
                total += ids.Count;
            }

            double vol = 0;
            foreach (var b in pipes)
            {
                var vmp = VolumeMassProperties.Compute(b);
                if (vmp != null) vol += Math.Abs(vmp.Volume);
            }
            double v = vol * total * mm * mm * mm;
            RhinoApp.WriteLine(string.Format("Звеньев: {0} (блок, шаг {1:0.##} мм). Вес: Au 750 {2:0.00} г, Au 585 {3:0.00} г, Ag 925 {4:0.00} г.",
                total, pitch * mm, v * 15.5 / 1000, v * 13.1 / 1000, v * 10.36 / 1000));
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Milgrain: a row of beads along curves (edges of bezels, shanks, halos)
    [Guid("c22d243d-6c91-4f23-9a99-ea2624de37e5")]
    public class GP_Milgrain : GoldCommand
    {
        static double s_diameter = 0.5;
        static double s_overlap = 0.05;

        public override string EnglishName { get { return "GP_Milgrain"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var diameter = new OptionDouble(s_diameter, 0.05, 20);
            var overlap = new OptionDouble(s_overlap, -10, 10);
            var go = new GetObject();
            go.GeometryFilter = ObjectType.Curve | ObjectType.EdgeFilter;
            go.SubObjectSelect = true;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Кривые или рёбра для мильгрейна (Overlap < 0 — зазор между шариками)");
                go.AddOptionDouble("Diameter", ref diameter);
                go.AddOptionDouble("Overlap", ref overlap);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }
            s_diameter = diameter.CurrentValue;
            s_overlap = overlap.CurrentValue;
            if (mode == RunMode.Interactive)
            {
                double mmw = Util.ToMm(doc);
                var refs = new List<LiveRef>();
                for (int i = 0; i < go.ObjectCount; i++) refs.Add(LiveRef.From(go.Object(i)));
                Func<List<Curve>> liveCurves = () => refs.Select(r => r.Curve(doc)).Where(c => c != null).ToList();
                var w = new GoldWindow("мильгрейн", "Мильгрейн");
                w.Section("Шарики, мм");
                var fDia = w.Number("Диаметр шарика", s_diameter, 0.05, 20, 2, 0.05, 0.2, 1.5);
                var fOver = w.Number("Перекрытие (меньше 0 — зазор)", s_overlap, -10, 10, 2, 0.01, -0.3, 0.3);
                Func<List<Point3d>> centers = () =>
                {
                    var pts = new List<Point3d>();
                    double dd = fDia.Value / mmw, st = (fDia.Value - fOver.Value) / mmw;
                    if (st <= doc.ModelAbsoluteTolerance) return pts;
                    foreach (var c0 in liveCurves())
                    {
                        var c = c0;
                        if (!c.IsClosed)
                        {
                            double len = c.GetLength(), t0, t1;
                            if (len <= dd || !c.LengthParameter(dd / 2, out t0) || !c.LengthParameter(len - dd / 2, out t1)) continue;
                            c = c.Trim(t0, t1);
                            if (c == null) continue;
                        }
                        List<double> ps;
                        Blocks.Spaced(c, st, false, out ps);
                        foreach (var t in ps) pts.Add(c.PointAt(t));
                    }
                    return pts;
                };
                w.OnInfo(() => fDia.Value - fOver.Value <= 0 ? "⚠ Перекрытие должно быть меньше диаметра." : string.Format("Шариков: {0}", centers().Count));
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    var ball = Mesh.CreateFromSphere(new Sphere(Point3d.Origin, fDia.Value / mmw / 2), 16, 10);
                    foreach (var c in centers())
                    {
                        var m = ball.DuplicateMesh();
                        m.Translate(c - Point3d.Origin);
                        set.Metal.Add(m);
                    }
                    return set;
                });
                return w.RunLive(doc, () => { s_diameter = fDia.Value; s_overlap = fOver.Value; return Beads(doc, liveCurves()); });
            }
            var picked = new List<Curve>();
            for (int i = 0; i < go.ObjectCount; i++) { var c = go.Object(i).Curve(); if (c != null) picked.Add(c.DuplicateCurve()); }
            return Beads(doc, picked);
        }

        static Result Beads(RhinoDoc doc, List<Curve> curves)
        {
            double mm = Util.ToMm(doc);
            double d = s_diameter / mm;
            double step = (s_diameter - s_overlap) / mm;
            if (step <= doc.ModelAbsoluteTolerance)
            {
                RhinoApp.WriteLine("Overlap должен быть меньше диаметра.");
                return Result.Failure;
            }

            var sphere = Brep.CreateFromSphere(new Sphere(Point3d.Origin, d / 2));
            int def = Blocks.Define(doc, "GP_Milgrain", string.Format("Шарик {0} мм", s_diameter), new[] { sphere });
            if (def < 0) return Result.Failure;

            int total = 0;
            foreach (var picked in curves)
            {
                var crv = picked.DuplicateCurve();
                // Open curves: beads stay inside the ends
                if (!crv.IsClosed)
                {
                    double len = crv.GetLength();
                    if (len <= d) continue;
                    double t0, t1;
                    if (!crv.LengthParameter(d / 2, out t0) || !crv.LengthParameter(len - d / 2, out t1)) continue;
                    crv = crv.Trim(t0, t1);
                    if (crv == null) continue;
                }
                List<double> parms;
                Blocks.Spaced(crv, step, false, out parms);
                var ids = new List<Guid>();
                foreach (var t in parms)
                {
                    ids.Add(doc.Objects.AddInstanceObject(def, Transform.Translation(crv.PointAt(t) - Point3d.Origin)));
                }
                if (ids.Count > 0) doc.Groups.Add(ids);
                total += ids.Count;
            }
            RhinoApp.WriteLine("Шариков: {0} (блок GP_Milgrain, по группе на кривую).", total);
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Engraving that follows a curve on the ring (inside the band, along a shank, around a bangle)
    [Guid("aa5794e2-80d9-4d50-a4c1-a9b59cd87f91")]
    public class GP_RingEngrave : GoldCommand
    {
        static bool s_flipSide = false;
        static bool s_reverse = false;

        public override string EnglishName { get { return "GP_RingEngrave"; } }

        // Length along the path of the picked text center, -1 when cancelled
        static double PickCenter(Curve path)
        {
            var gp = new GetPoint();
            gp.SetCommandPrompt("Центр надписи на кривой");
            gp.Constrain(path, false);
            if (gp.Get() != GetResult.Point) return -1;
            double tc;
            path.ClosestPoint(gp.Point(), out tc);
            return path.GetLength(new Interval(path.Domain.Min, tc));
        }

        // Letters built flat (X along the curve, Y across, Z into the metal) and bent onto the path
        static List<Brep> Bent(RhinoDoc doc, Curve path, GeometryBase target, double s0)
        {
            double mm = Util.ToMm(doc);
            var ds = GP_TextObject.Style(doc);
            var te = TextEntity.Create(GP_TextObject.s_text, Plane.WorldXY, ds, false, 0, 0);
            var letters = te.CreatePolySurfaces(ds, (GP_TextObject.s_depth + GP_TextObject.Overlap) / mm, 1.0, 0.0);
            if (letters == null || letters.Length == 0) return null;
            var box = BoundingBox.Empty;
            foreach (var b in letters) box.Union(b.GetBoundingBox(true));
            double zFrom = GP_TextObject.s_mode == 0 ? -GP_TextObject.s_depth / mm : -GP_TextObject.Overlap / mm;
            var place = Transform.Translation(s0 - box.Center.X, -box.Center.Y, zFrom - box.Min.Z);

            var srcLine = new LineCurve(Point3d.Origin, new Point3d(path.GetLength(), 0, 0));
            var morph = new CurveOnObjectMorph(srcLine, path, target, Vector3d.ZAxis, false, s_flipSide);

            // Letters stand upright relative to the CPlane by default (their "up" maps to the frame Y axis);
            // Reverse turns them 180 degrees on top of that
            bool upsideDown = morph.FrameAt(s0).YAxis * Util.ActiveCPlane(doc).ZAxis < -0.3;
            if (upsideDown != s_reverse) place = Transform.Rotation(Math.PI, Vector3d.ZAxis, new Point3d(s0, 0, 0)) * place;
            foreach (var b in letters) b.Transform(place);
            morph.PreserveStructure = false;
            morph.QuickPreview = false;
            morph.Tolerance = doc.ModelAbsoluteTolerance;
            var bent = new List<Brep>();
            foreach (var b in letters)
            {
                var dup = b.DuplicateBrep();
                if (morph.Morph(dup)) bent.Add(dup);
            }
            return bent;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            ObjRef ringRef, curveRef;
            var rc = RhinoGet.GetOneObject("Кольцо (деталь, на которой гравировать)", false,
                ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh, out ringRef);
            if (rc != Result.Success) return rc;
            var ring = ringRef.Object();
            var target = Util.SnapTarget(ring);
            if (target == null) return Result.Failure;
            doc.Objects.UnselectAll();
            rc = RhinoGet.GetOneObject("Кривая на поверхности, вдоль которой пойдёт текст (например, середина внутренней стороны)", false,
                ObjectType.Curve | ObjectType.EdgeFilter, out curveRef);
            if (rc != Result.Success) return rc;
            var path = curveRef.Curve().DuplicateCurve();
            doc.Objects.UnselectAll();

            string[] modes = { "Engrave", "Emboss" };
            double s0;
            List<Brep> bent;
            if (mode == RunMode.Interactive)
            {
                // Point first, then a window with the text settings; the bent letters are shown on the ring
                s0 = PickCenter(path);
                if (s0 < 0) return Result.Cancel;
                var w = new GoldWindow("гравировка", "Гравировка по кривой");
                w.Section("Надпись");
                var text = w.Text("Текст", GP_TextObject.s_text);
                var fonts = Rhino.DocObjects.Font.AvailableFontFaceNames().OrderBy(f => f).ToList();
                var font = w.Drop("Шрифт", fonts, Math.Max(0, fonts.IndexOf(GP_TextObject.s_font)));
                w.Section("Размеры, мм");
                var height = w.Number("Высота букв", GP_TextObject.s_height, 0.05, 100, 2, 0.1, 0.3, 4);
                var depth = w.Number("Глубина", GP_TextObject.s_depth, 0.01, 100, 2, 0.05, 0.05, 1);
                w.Section("Как резать");
                var how = w.Pills("Тип", new[] { "Гравировка", "Рельеф" }, GP_TextObject.s_mode);
                var boolean = w.Toggle("Сразу вырезать / приплавить к кольцу", GP_TextObject.s_boolean);
                var flip = w.Toggle("Другая сторона поверхности (FlipSide)", s_flipSide);
                var reverse = w.Toggle("Перевернуть надпись (Reverse)", s_reverse);
                Action pull = () =>
                {
                    if (!string.IsNullOrWhiteSpace(text.Value)) GP_TextObject.s_text = text.Value;
                    GP_TextObject.s_font = font.Text;
                    GP_TextObject.s_height = height.Value;
                    GP_TextObject.s_depth = depth.Value;
                    GP_TextObject.s_mode = how.Index;
                    GP_TextObject.s_boolean = boolean.Value;
                    s_flipSide = flip.Value;
                    s_reverse = reverse.Value;
                };
                w.OnInfo(() => { pull(); return "Буквы изгибаются вдоль кривой и уходят в металл по нормали поверхности."; });
                // Ring and curve are read from the model again: they may be moved or edited while the window is open
                var ringL = LiveRef.From(ringRef);
                var pathL = LiveRef.From(curveRef);
                double at = s0;
                Func<RhinoObject> ringNow = () => ringL.Object(doc);
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    var r = ringNow();
                    var pth = pathL.Curve(doc);
                    if (r == null || pth == null) return set;
                    var b = Bent(doc, pth, Util.SnapTarget(r), at);
                    if (b != null) set.Breps.AddRange(b);
                    return set;
                });
                return w.RunLive(doc, () =>
                {
                    pull();
                    var r = ringNow();
                    var pth = pathL.Curve(doc);
                    if (r == null || pth == null) return Result.Failure;
                    var tgt = Util.SnapTarget(r);
                    return Finish(doc, r, tgt, Bent(doc, pth, tgt, at));
                });
            }
            else
            {
                var height = new OptionDouble(GP_TextObject.s_height, 0.05, 100);
                var depth = new OptionDouble(GP_TextObject.s_depth, 0.01, 100);
                var boolean = new OptionToggle(GP_TextObject.s_boolean, "No", "Yes");
                var flip = new OptionToggle(s_flipSide, "No", "Yes");
                var reverse = new OptionToggle(s_reverse, "No", "Yes");
                while (true)
                {
                    var gs = new GetString();
                    gs.SetCommandPrompt(string.Format("Текст (шрифт {0})", GP_TextObject.s_font));
                    gs.SetDefaultString(GP_TextObject.s_text);
                    gs.AcceptNothing(true);
                    gs.AddOptionDouble("Height", ref height);
                    gs.AddOptionDouble("Depth", ref depth);
                    gs.AddOptionList("Mode", modes, GP_TextObject.s_mode);
                    gs.AddOptionToggle("Boolean", ref boolean);
                    gs.AddOptionToggle("FlipSide", ref flip);
                    gs.AddOptionToggle("Reverse", ref reverse);
                    int optFont = gs.AddOption("Font");
                    var r = gs.GetLiteralString();
                    if (r == GetResult.Option)
                    {
                        if (gs.Option().EnglishName == "Mode") GP_TextObject.s_mode = gs.Option().CurrentListOptionIndex;
                        if (gs.Option().Index == optFont) GP_TextObject.PickFont();
                        continue;
                    }
                    if (r == GetResult.String && !string.IsNullOrWhiteSpace(gs.StringResult())) GP_TextObject.s_text = gs.StringResult();
                    else if (r != GetResult.Nothing && r != GetResult.String) return gs.CommandResult();
                    break;
                }
                GP_TextObject.s_height = height.CurrentValue;
                GP_TextObject.s_depth = depth.CurrentValue;
                GP_TextObject.s_boolean = boolean.CurrentValue;
                s_flipSide = flip.CurrentValue;
                s_reverse = reverse.CurrentValue;
                s0 = PickCenter(path);
                if (s0 < 0) return Result.Cancel;
                bent = Bent(doc, path, target, s0);
            }
            return Finish(doc, ring, target, bent);
        }

        static Result Finish(RhinoDoc doc, RhinoObject ring, GeometryBase target, List<Brep> bent)
        {
            if (bent == null || bent.Count == 0)
            {
                RhinoApp.WriteLine("Не удалось изогнуть буквы по кривой.");
                return Result.Failure;
            }

            if (GP_TextObject.s_boolean && GP_TextObject.Combine(doc, ring, target, bent.ToArray()))
            {
                doc.Views.Redraw();
                return Result.Success;
            }
            if (GP_TextObject.s_boolean) RhinoApp.WriteLine("Булева операция не удалась, буквы добавлены отдельными телами.");
            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = ring.Attributes.LayerIndex;
            var ids = bent.Select(b => doc.Objects.AddBrep(b, attr)).ToList();
            doc.Groups.Add(ids);
            RhinoApp.WriteLine("Гравировка \"{0}\" добавлена ({1} букв). Если буквы ушли не в ту сторону — FlipSide, если читаются задом наперёд — Reverse.",
                GP_TextObject.s_text, ids.Count);
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
