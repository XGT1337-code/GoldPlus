using System;
using System.Collections.Generic;
using Color = System.Drawing.Color;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    static class Marks
    {
        // Attributes for helper geometry on a layer, with an explicit object color
        public static ObjectAttributes Attr(RhinoDoc doc, string layer, Color layerColor, Color? color = null)
        {
            var a = doc.CreateDefaultAttributes();
            a.LayerIndex = Util.EnsureLayer(doc, layer, layerColor);
            if (color.HasValue)
            {
                a.ColorSource = ObjectColorSource.ColorFromObject;
                a.ObjectColor = color.Value;
            }
            return a;
        }

        public static void ClearLayer(RhinoDoc doc, string layer)
        {
            int idx = doc.Layers.FindByFullPath(layer, -1);
            if (idx < 0) return;
            var objs = doc.Objects.FindByLayer(doc.Layers.FindIndex(idx));
            if (objs == null) return;
            foreach (var o in objs) doc.Objects.Delete(o, true);
        }

        // Ray from p into the material (against the outward normal); returns the wall thickness or -1
        public static double WallAt(Mesh mesh, Point3d p, Vector3d outward, double eps)
        {
            var dir = -outward;
            dir.Unitize();
            double t = Intersection.MeshRay(mesh, new Ray3d(p + dir * eps, dir));
            return t < 0 ? -1 : t + eps;
        }

        // Outward direction at p: flip the normal if a small step along it lands inside the closed mesh
        public static Vector3d Outward(Mesh mesh, Point3d p, Vector3d n, double eps, double tol)
        {
            n.Unitize();
            return mesh.IsClosed && mesh.IsPointInside(p + n * eps, tol, false) ? -n : n;
        }
    }

    // Exact wall thickness at picked points: ThicknessAnalysis only shows colors, this prints the number
    [Guid("6798fa52-fbad-48b9-91c3-7b1385f39ea6")]
    public class GP_ThicknessAt : GoldCommand
    {
        static double s_min = 0.6;

        public override string EnglishName { get { return "GP_ThicknessAt"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            ObjRef objRef;
            var rc = RhinoGet.GetOneObject("Выберите деталь для замера толщины", false,
                ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD, out objRef);
            if (rc != Result.Success) return rc;
            var obj = objRef.Object();
            var target = Util.SnapTarget(obj);
            var mesh = Util.ObjectMesh(obj, MeshingParameters.QualityRenderMesh);
            if (target == null || mesh == null) return Result.Failure;
            doc.Objects.UnselectAll();

            double mm = Util.ToMm(doc);
            double eps = 0.005 / mm;
            var min = new OptionDouble(s_min, 0, 50);
            var gp = new GetPoint();
            var m = target as Mesh;
            if (m != null) gp.Constrain(m, false);
            else gp.Constrain((Brep)target, -1, -1, false);
            int count = 0;
            while (true)
            {
                gp.ClearCommandOptions();
                gp.SetCommandPrompt("Точка на поверхности (Enter = готово)");
                gp.AcceptNothing(true);
                gp.AddOptionDouble("MinThickness", ref min);
                var r = gp.Get();
                s_min = min.CurrentValue;
                if (r == GetResult.Option) continue;
                if (r != GetResult.Point) break;

                Plane frame;
                if (!Util.SurfaceFrame(target, gp.Point(), Vector3d.XAxis, out frame)) continue;
                var p = frame.Origin;
                var outward = Marks.Outward(mesh, p, frame.ZAxis, 0.02 / mm, doc.ModelAbsoluteTolerance);
                double t = Marks.WallAt(mesh, p, outward, eps);
                if (t < 0)
                {
                    RhinoApp.WriteLine("Противоположная стенка не найдена.");
                    continue;
                }
                var q = Util.ClosestPoint(target, p - outward * t);
                double th = p.DistanceTo(q) * mm;
                bool thin = th < s_min;
                var attr = Marks.Attr(doc, "GP_Thickness", Color.DarkOrange, thin ? Color.Red : Color.FromArgb(0, 150, 80));
                doc.Objects.AddLine(p, q, attr);
                doc.Objects.AddTextDot(string.Format("{0:0.00}", th), p, attr);
                RhinoApp.WriteLine("Толщина: {0:0.000} мм{1}", th, thin ? string.Format("  < {0:0.##} мм!", s_min) : "");
                count++;
                doc.Views.Redraw();
            }
            return count > 0 ? Result.Success : Result.Nothing;
        }
    }

    // Finds every place thinner than the minimum (for casting / printing) and marks it with points
    [Guid("2bd75864-5668-4ac5-ab1c-4c309c9399d6")]
    public class GP_ThinSpots : GoldCommand
    {
        static double s_min = 0.6;
        static int s_samples = 6000;

        public override string EnglishName { get { return "GP_ThinSpots"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var min = new OptionDouble(s_min, 0.01, 50);
            var samples = new OptionInteger(s_samples, 100, 200000);
            Result rc;
            var objects = Wrap.Select("Выберите детали для поиска тонких мест", go =>
            {
                go.AddOptionDouble("MinThickness", ref min);
                go.AddOptionInteger("Samples", ref samples);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_min = min.CurrentValue;
            s_samples = samples.CurrentValue;

            double mm = Util.ToMm(doc);
            double eps = 0.005 / mm;
            var refs = LiveRef.From(objects);
            // Points thinner than the minimum and their thickness (the parts as they are in the model now)
            Func<List<Tuple<Point3d, double>>> scan = () =>
            {
                var found = new List<Tuple<Point3d, double>>();
                foreach (var obj in LiveRef.Objects(doc, refs))
                {
                    var mesh = Util.ObjectMesh(obj, MeshingParameters.QualityRenderMesh);
                    if (mesh == null) continue;
                    // Inward-facing meshes have a negative signed volume
                    var vmp = mesh.IsClosed ? VolumeMassProperties.Compute(mesh, true, false, false, false) : null;
                    double sign = vmp != null && vmp.Volume < 0 ? -1 : 1;
                    int step = Math.Max(1, mesh.Vertices.Count / s_samples);
                    for (int i = 0; i < mesh.Vertices.Count; i += step)
                    {
                        var pt = new Point3d(mesh.Vertices[i]);
                        var n = new Vector3d(mesh.Normals[i]) * sign;
                        double t = Marks.WallAt(mesh, pt, n, eps);
                        if (t < 0) continue;
                        double th = t * mm;
                        if (th < s_min) found.Add(Tuple.Create(pt, th));
                    }
                }
                return found;
            };

            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("тонкие места", "Найти тонкие места");
                w.Section("Порог");
                var fMin = w.Number("Тоньше чем, мм", s_min, 0.01, 50, 2, 0.05, 0.2, 1.5);
                var fSam = w.Number("Точек проверки", s_samples, 100, 200000, 0, 500, 1000, 30000);
                List<Tuple<Point3d, double>> last = null;
                w.OnInfo(() =>
                {
                    s_min = fMin.Value; s_samples = fSam.Int;
                    if (last == null) return "Жми «Предпросмотр» — тонкие места загорятся красными точками.";
                    return last.Count == 0 ? string.Format("Тоньше {0:0.##} мм ничего нет.", s_min)
                        : string.Format("Тонких точек: {0}. Самое тонкое: {1:0.00} мм.", last.Count, last.Min(x => x.Item2));
                });
                w.OnPreview(() =>
                {
                    s_min = fMin.Value; s_samples = fSam.Int;
                    last = scan();
                    var set = new PreviewSet();
                    foreach (var x in last) set.Points.Add(x.Item1);
                    if (last.Count > 0)
                    {
                        var worst0 = last.OrderBy(x => x.Item2).First();
                        set.Dots.Add(new TextDot(string.Format("min {0:0.00}", worst0.Item2), worst0.Item1));
                    }
                    return set;
                }, false);
                return w.RunLive(doc, () => { s_min = fMin.Value; s_samples = fSam.Int; return MarkThin(doc, scan); }, "ОТМЕТИТЬ");
            }
            return MarkThin(doc, scan);
        }

        static Result MarkThin(RhinoDoc doc, Func<List<Tuple<Point3d, double>>> scan)
        {
            Marks.ClearLayer(doc, "GP_ThinSpots");
            var attr = Marks.Attr(doc, "GP_ThinSpots", Color.Red);
            var spots = scan();
            int thinCount = spots.Count;
            double worst = thinCount > 0 ? spots.Min(x => x.Item2) : double.MaxValue;
            Point3d worstPt = thinCount > 0 ? spots.OrderBy(x => x.Item2).First().Item1 : Point3d.Unset;
            foreach (var x in spots) doc.Objects.AddPoint(x.Item1, attr);

            if (thinCount == 0)
                RhinoApp.WriteLine("Тонких мест тоньше {0:0.##} мм не найдено.", s_min);
            else
            {
                doc.Objects.AddTextDot(string.Format("min {0:0.00}", worst), worstPt, attr);
                RhinoApp.WriteLine(string.Format("Тонких точек: {0} (слой GP_ThinSpots). Самое тонкое место: {1:0.000} мм.", thinCount, worst));
            }
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Minimum distance between two objects (curves, surfaces, solids, meshes, blocks), drawn as a line with the value
    [Guid("1c985cf3-e41d-4ce7-9bda-5f458a606c84")]
    public class GP_ClosestDistance : GoldCommand
    {
        public override string EnglishName { get { return "GP_ClosestDistance"; } }

        static List<Point3d> Samples(RhinoObject obj)
        {
            var crv = obj.Geometry as Curve;
            if (crv != null) return crv.DivideByCount(400, true).Select(crv.PointAt).ToList();
            var pt = obj.Geometry as Point;
            if (pt != null) return new List<Point3d> { pt.Location };
            var mesh = Util.ObjectMesh(obj, MeshingParameters.QualityRenderMesh);
            return mesh != null ? Util.SampleVertices(mesh, 4000) : new List<Point3d>();
        }

        static Func<Point3d, Point3d> Closest(RhinoObject obj)
        {
            var crv = obj.Geometry as Curve;
            if (crv != null) return p => { double t; crv.ClosestPoint(p, out t); return crv.PointAt(t); };
            var pt = obj.Geometry as Point;
            if (pt != null) return p => pt.Location;
            GeometryBase target = obj is InstanceObject ? Util.ObjectMesh(obj, MeshingParameters.QualityRenderMesh) : Util.SnapTarget(obj);
            return p => Util.ClosestPoint(target, p);
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var go = new GetObject();
            go.SetCommandPrompt("Выберите два объекта");
            go.EnablePreSelect(true, true);
            go.GetMultiple(2, 2);
            if (go.CommandResult() != Result.Success) return go.CommandResult();
            var a = go.Object(0).Object();
            var b = go.Object(1).Object();
            var ca = Closest(a);
            var cb = Closest(b);

            // Coarse: every sample of one object against the other, both ways
            Point3d bestA = Point3d.Unset, bestB = Point3d.Unset;
            double best = double.MaxValue;
            foreach (var p in Samples(a))
            {
                var q = cb(p);
                double d = p.DistanceTo(q);
                if (d < best) { best = d; bestA = p; bestB = q; }
            }
            foreach (var q in Samples(b))
            {
                var p = ca(q);
                double d = p.DistanceTo(q);
                if (d < best) { best = d; bestA = p; bestB = q; }
            }
            if (!bestA.IsValid) return Result.Failure;

            // Refine by alternating closest points on the real geometry
            for (int i = 0; i < 30; i++)
            {
                var nb = cb(bestA);
                var na = ca(nb);
                double d = na.DistanceTo(nb);
                if (d >= best - 1e-9) break;
                best = d;
                bestA = na;
                bestB = nb;
            }

            double mm = Util.ToMm(doc);
            var attr = Marks.Attr(doc, "GP_Measure", Color.FromArgb(30, 120, 220));
            if (best > doc.ModelAbsoluteTolerance) doc.Objects.AddLine(bestA, bestB, attr);
            doc.Objects.AddTextDot(string.Format("{0:0.000}", best * mm), (bestA + bestB) / 2, attr);
            RhinoApp.WriteLine(best <= doc.ModelAbsoluteTolerance
                ? "Объекты касаются или пересекаются."
                : string.Format("Минимальное расстояние: {0:0.0000} мм", best * mm));
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Gems that overlap or sit closer than the minimum gap
    [Guid("8eae12fa-a024-4548-9ec0-eb3d5945f170")]
    public class GP_GemCollision : GoldCommand
    {
        static double s_minGap = 0.1;

        public override string EnglishName { get { return "GP_GemCollision"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var minGap = new OptionDouble(s_minGap, 0, 5);
            var go = new GetObject();
            go.GeometryFilter = Wrap.Filter;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.AcceptNothing(true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            var objects = new List<RhinoObject>();
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Выберите камни (Enter = все объекты на слоях Gems)");
                go.AddOptionDouble("MinGap", ref minGap);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                if (r == GetResult.Nothing) objects = Gems.ObjectsOnGemLayers(doc);
                else if (r == GetResult.Object)
                    for (int i = 0; i < go.ObjectCount; i++) objects.Add(go.Object(i).Object());
                else return go.CommandResult();
                break;
            }
            s_minGap = minGap.CurrentValue;
            doc.Objects.UnselectAll();

            // Stones as they are in the model now (worked out again only when a stone changes)
            var cache = new LiveCache<Tuple<List<Tuple<RhinoObject, Girdle>>, List<Mesh>>>(doc, objects.Select(o => o.Id), objs =>
            {
                var found = new List<Tuple<RhinoObject, Girdle>>();
                foreach (var o in objs)
                {
                    var g = GirdleFinder.Find(o);
                    if (g != null) found.Add(Tuple.Create(o, g));
                }
                return Tuple.Create(found, found.Select(g => Util.ObjectMesh(g.Item1, MeshingParameters.FastRenderMesh)).ToList());
            });

            double mm = Util.ToMm(doc);
            if (mode == RunMode.Interactive)
            {
                // Window: drag the minimum gap; problem stones turn red in the viewport right away
                var w = new GoldWindow("проверка камней", "Проверка камней");
                w.Section("Минимальный зазор");
                var gapF = w.Number("Зазор между камнями не меньше, мм", s_minGap, 0, 5, 2, 0.01, 0, 0.5);
                Func<List<Tuple<int, int, double>>> bad = () => Pairs(cache.Get().Item1, gapF.Value, mm);
                w.OnInfo(() =>
                {
                    var b = bad();
                    int n = cache.Get().Item1.Count;
                    return b.Count == 0
                        ? string.Format("Проверено камней: {0}. Всё чисто.", n)
                        : string.Format("Проверено камней: {0}. Пересекаются: {1} пар, слишком близко: {2} пар.",
                            n, b.Count(x => x.Item3 < 0), b.Count(x => x.Item3 >= 0));
                });
                w.OnPreview(() =>
                {
                    var gems = cache.Get().Item1;
                    var meshes = cache.Get().Item2;
                    var set = new PreviewSet();
                    var marked = new HashSet<int>();
                    foreach (var x in bad())
                    {
                        marked.Add(x.Item1);
                        marked.Add(x.Item2);
                        var a = gems[x.Item1].Item2.Center;
                        var b = gems[x.Item2].Item2.Center;
                        set.Curves.Add(new LineCurve(a, b));
                        set.Dots.Add(new TextDot(string.Format("{0:0.00}", x.Item3), (a + b) / 2));
                    }
                    for (int i = 0; i < meshes.Count; i++)
                        if (meshes[i] != null) (marked.Contains(i) ? set.Marked : set.Gems).Add(meshes[i]);
                    return set;
                });
                return w.RunLive(doc, () => { s_minGap = gapF.Value; return Mark(doc, cache.Get().Item1, mm); }, "ОТМЕТИТЬ");
            }
            return Mark(doc, cache.Get().Item1, mm);
        }

        // Pairs of stones closer than the gap: indices and the gap in mm (negative = overlap)
        static List<Tuple<int, int, double>> Pairs(List<Tuple<RhinoObject, Girdle>> gems, double minGap, double mm)
        {
            var list = new List<Tuple<int, int, double>>();
            for (int i = 0; i < gems.Count; i++)
                for (int j = i + 1; j < gems.Count; j++)
                {
                    var a = gems[i].Item2;
                    var b = gems[j].Item2;
                    double gap = (a.Center.DistanceTo(b.Center) - a.Radius - b.Radius) * mm;
                    if (gap < minGap) list.Add(Tuple.Create(i, j, gap));
                }
            return list;
        }

        static Result Mark(RhinoDoc doc, List<Tuple<RhinoObject, Girdle>> gems, double mm)
        {
            Marks.ClearLayer(doc, "GP_GemCheck");
            var red = Marks.Attr(doc, "GP_GemCheck", Color.Red, Color.Red);
            var orange = Marks.Attr(doc, "GP_GemCheck", Color.Red, Color.DarkOrange);
            var flagged = new HashSet<Guid>();
            int overlaps = 0, tight = 0;
            foreach (var x in Pairs(gems, s_minGap, mm))
            {
                var a = gems[x.Item1].Item2;
                var b = gems[x.Item2].Item2;
                bool overlap = x.Item3 < 0;
                if (overlap) overlaps++;
                else tight++;
                var attr = overlap ? red : orange;
                doc.Objects.AddLine(a.Center, b.Center, attr);
                doc.Objects.AddTextDot(string.Format("{0:0.00}", x.Item3), (a.Center + b.Center) / 2, attr);
                flagged.Add(gems[x.Item1].Item1.Id);
                flagged.Add(gems[x.Item2].Item1.Id);
            }
            foreach (var id in flagged) doc.Objects.Select(id);

            RhinoApp.WriteLine(flagged.Count == 0
                ? string.Format("Проверено камней: {0}. Пересечений и зазоров меньше {1:0.##} мм нет.", gems.Count, s_minGap)
                : string.Format("Проверено камней: {0}. Пересекаются: {1} пар, слишком близко: {2} пар. Проблемные камни выделены, отметки на слое GP_GemCheck.",
                    gems.Count, overlaps, tight));
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Select objects similar to a sample: same volume (solids), area (surfaces) or length (curves) within a tolerance
    [Guid("6be2c7e5-35dc-4d30-aa28-eeba84a42ed1")]
    public class GP_SelectSimilar : GoldCommand
    {
        static double s_tolerance = 1.0;
        static bool s_sameLayer = false;

        public override string EnglishName { get { return "GP_SelectSimilar"; } }

        // Kind (0 curve, 1 volume, 2 area) and size of an object
        static bool Measure(RhinoObject o, out int kind, out double value)
        {
            kind = -1;
            value = 0;
            var crv = o.Geometry as Curve;
            if (crv != null)
            {
                kind = 0;
                value = crv.GetLength();
                return true;
            }
            var geoms = Util.WorldGeometry(o);
            double v;
            Point3d c;
            if (Util.TryVolume(geoms, out v, out c))
            {
                kind = 1;
                value = v;
                return true;
            }
            double area = 0;
            foreach (var g in geoms)
            {
                var mesh = g as Mesh;
                AreaMassProperties amp = null;
                if (mesh != null) amp = AreaMassProperties.Compute(mesh);
                else
                {
                    var brep = Brep.TryConvertBrep(g);
                    if (brep != null) amp = AreaMassProperties.Compute(brep);
                }
                if (amp != null) area += amp.Area;
            }
            if (area <= 0) return false;
            kind = 2;
            value = area;
            return true;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var tol = new OptionDouble(s_tolerance, 0, 100);
            var sameLayer = new OptionToggle(s_sameLayer, "No", "Yes");
            var go = new GetObject();
            go.EnablePreSelect(true, true);
            ObjRef sampleRef = null;
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Объект-образец");
                go.AddOptionDouble("TolerancePercent", ref tol);
                go.AddOptionToggle("SameLayer", ref sameLayer);
                var r = go.Get();
                if (r == GetResult.Option) continue;
                if (r != GetResult.Object) return go.CommandResult();
                sampleRef = go.Object(0);
                break;
            }
            s_tolerance = tol.CurrentValue;
            s_sameLayer = sameLayer.CurrentValue;

            var sample = sampleRef.Object();
            int kind;
            double value;
            if (!Measure(sample, out kind, out value))
            {
                RhinoApp.WriteLine("У образца нельзя измерить объём, площадь или длину.");
                return Result.Failure;
            }

            var settings = new ObjectEnumeratorSettings();
            settings.NormalObjects = true;
            settings.HiddenObjects = false;
            settings.LockedObjects = false;
            // Measure every candidate once; the window only filters
            var measured = new List<Tuple<RhinoObject, double>>();
            foreach (var o in doc.Objects.GetObjectList(settings))
            {
                int k;
                double v;
                if (Measure(o, out k, out v) && k == kind) measured.Add(Tuple.Create(o, v));
            }
            Func<List<RhinoObject>> matches = () => measured
                .Where(x => (!s_sameLayer || x.Item1.Attributes.LayerIndex == sample.Attributes.LayerIndex)
                    && Math.Abs(x.Item2 - value) <= s_tolerance / 100.0 * value + doc.ModelAbsoluteTolerance)
                .Select(x => x.Item1).ToList();

            if (mode == RunMode.Interactive)
            {
                var meshes = new Dictionary<Guid, Mesh>();
                var w = new GoldWindow("выбрать похожие", "Выбрать похожие");
                w.Section("Насколько похожие");
                var fTol = w.Number("Допуск, %", s_tolerance, 0, 100, 1, 0.5, 0, 20);
                var fLayer = w.Toggle("Только на том же слое", s_sameLayer);
                string[] what0 = { "длине", "объёму", "площади" };
                w.OnInfo(() => { s_tolerance = fTol.Value; s_sameLayer = fLayer.Value; return string.Format("Похожих по {0}: {1}", what0[kind], matches().Count); });
                w.OnPreview(() =>
                {
                    s_tolerance = fTol.Value; s_sameLayer = fLayer.Value;
                    var set = new PreviewSet();
                    foreach (var o in matches())
                    {
                        var crv = o.Geometry as Curve;
                        if (crv != null) { set.Curves.Add(crv); continue; }
                        Mesh m;
                        if (!meshes.TryGetValue(o.Id, out m)) meshes[o.Id] = m = Util.ObjectMesh(o, MeshingParameters.FastRenderMesh);
                        if (m != null) set.Marked.Add(m);
                    }
                    return set;
                });
                return w.RunLive(doc, () => SelectAll(doc, matches(), kind), "ВЫБРАТЬ");
            }
            return SelectAll(doc, matches(), kind);
        }

        static Result SelectAll(RhinoDoc doc, List<RhinoObject> found, int kind)
        {
            int n = 0;
            // By id: with a live window the objects may have been replaced (moved) since they were measured
            foreach (var o in found) if (doc.Objects.Select(o.Id)) n++;
            string[] what = { "длиной", "объёмом", "площадью" };
            RhinoApp.WriteLine("Выбрано объектов с похожим {0}: {1}", what[kind], n);
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
