using System;
using System.Collections.Generic;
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
    static class Pick
    {
        // Objects with an options loop (options re-added each pass so values stay current)
        public static List<RhinoObject> Objects(string prompt, ObjectType filter, Action<GetObject> addOptions, out Result result)
        {
            var go = new GetObject();
            go.GeometryFilter = filter;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            var list = new List<RhinoObject>();
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt(prompt);
                if (addOptions != null) addOptions(go);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                result = go.CommandResult();
                if (r != GetResult.Object) return list;
                for (int i = 0; i < go.ObjectCount; i++) list.Add(go.Object(i).Object());
                return list;
            }
        }

        // Several target surfaces/meshes joined into one mesh
        public static Mesh TargetMesh(RhinoDoc doc, string prompt, out Result result)
        {
            doc.Objects.UnselectAll();
            var targets = Objects(prompt, ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.Surface, null, out result);
            if (result != Result.Success) return null;
            var mesh = new Mesh();
            foreach (var t in targets)
            {
                var m = Util.ObjectMesh(t, MeshingParameters.QualityRenderMesh);
                if (m != null) mesh.Append(m);
            }
            doc.Objects.UnselectAll();
            mesh.Normals.ComputeNormals();
            mesh.FaceNormals.ComputeFaceNormals();
            return mesh.Vertices.Count > 0 ? mesh : null;
        }
    }

    // Drop objects straight down (CPlane -Z) until they touch the surface/mesh below; optionally tilt to the surface
    [Guid("38212619-5735-4705-a278-10eb0bd61aba")]
    public class GP_DropToSurface : GoldCommand
    {
        static bool s_each = true;
        static bool s_align = false;

        public override string EnglishName { get { return "GP_DropToSurface"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var each = new OptionToggle(s_each, "Together", "Each");
            var align = new OptionToggle(s_align, "No", "Yes");
            Result rc;
            var objects = Pick.Objects("Что уронить", ObjectType.AnyObject, go =>
            {
                go.AddOptionToggle("Mode", ref each);
                go.AddOptionToggle("AlignToNormal", ref align);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_each = each.CurrentValue;
            s_align = align.CurrentValue;
            var ids = new List<Guid>();
            foreach (var o in objects) ids.Add(o.Id);

            var target = Pick.TargetMesh(doc, "На какие поверхности или сетки", out rc);
            if (target == null) return rc == Result.Success ? Result.Failure : rc;

            var down = -Util.ActiveCPlane(doc).ZAxis;
            // Where every group lands: (ids, transform); groups that miss the surface are left out
            Func<bool, bool, List<Tuple<List<Guid>, Transform>>> plan = (each0, align0) =>
            {
                var groups = new List<List<Guid>>();
                if (each0) foreach (var id in ids) groups.Add(new List<Guid> { id });
                else groups.Add(ids);
                var res = new List<Tuple<List<Guid>, Transform>>();
                foreach (var group in groups)
                {
                    double best = double.MaxValue;
                    Point3d contact = Point3d.Unset;
                    foreach (var id in group)
                    {
                        var obj = doc.Objects.FindId(id);
                        if (obj == null) continue;
                        foreach (var p in Samples(obj))
                        {
                            double t = Intersection.MeshRay(target, new Ray3d(p, down));
                            if (t >= 0 && t < best)
                            {
                                best = t;
                                contact = p + down * t;
                            }
                        }
                    }
                    if (!contact.IsValid) continue;
                    var xf = Transform.Translation(down * best);
                    if (align0)
                    {
                        Point3d cp;
                        Vector3d n;
                        if (target.ClosestPoint(contact, out cp, out n, 0) >= 0 && n.Unitize())
                        {
                            if (n * down > 0) n = -n;
                            xf = Transform.Rotation(-down, n, contact) * xf;
                        }
                    }
                    res.Add(Tuple.Create(group, xf));
                }
                return res;
            };

            Func<Result> apply = () =>
            {
                var planned = plan(s_each, s_align);
                foreach (var g in planned)
                    foreach (var id in g.Item1) doc.Objects.Transform(id, g.Item2, true);
                int moved = planned.Count, missed = (s_each ? ids.Count : 1) - planned.Count;
                RhinoApp.WriteLine(missed > 0
                    ? string.Format("Опущено: {0}. Под {1} объектами поверхности нет.", moved, missed)
                    : string.Format("Опущено: {0}.", moved));
                doc.Views.Redraw();
                return Result.Success;
            };

            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("уронить на поверхность", "Уронить на поверхность");
                w.Section("Как ронять");
                var how = w.Pills("Объекты", new[] { "Каждый отдельно", "Все вместе" }, s_each ? 0 : 1);
                var al = w.Toggle("Наклонить по поверхности", s_align);
                w.OnInfo(() =>
                {
                    var pl = plan(how.Index == 0, al.Value);
                    int total0 = how.Index == 0 ? ids.Count : 1;
                    return pl.Count < total0 ? string.Format("Упадёт: {0}, под {1} поверхности нет.", pl.Count, total0 - pl.Count)
                                             : string.Format("Упадёт: {0}.", pl.Count);
                });
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    foreach (var g in plan(how.Index == 0, al.Value))
                        foreach (var id in g.Item1)
                        {
                            var o = doc.Objects.FindId(id);
                            var m = o != null ? Util.ObjectMesh(o, MeshingParameters.FastRenderMesh) : null;
                            if (m == null) continue;
                            m.Transform(g.Item2);
                            (Util.IsGemObject(doc, o) ? set.Gems : set.Metal).Add(m);
                        }
                    return set;
                });
                return w.RunLive(doc, () => { s_each = how.Index == 0; s_align = al.Value; return apply(); }, "УРОНИТЬ");
            }
            return apply();
        }

        static List<Point3d> Samples(RhinoObject obj)
        {
            var crv = obj.Geometry as Curve;
            if (crv != null)
            {
                var pts = new List<Point3d>();
                foreach (var t in crv.DivideByCount(200, true)) pts.Add(crv.PointAt(t));
                return pts;
            }
            var pt = obj.Geometry as Point;
            if (pt != null) return new List<Point3d> { pt.Location };
            var mesh = Util.ObjectMesh(obj, MeshingParameters.FastRenderMesh);
            return mesh != null ? Util.SampleVertices(mesh, 3000) : new List<Point3d>();
        }
    }

    // Random scatter of copies over one or many surfaces/meshes, oriented to the normal, with minimum spacing
    [Guid("c920b8ea-d54e-422b-b512-ca336408bb6f")]
    public class GP_Scatter : GoldCommand
    {
        static int s_count = 50;
        static double s_minDist = 1.0;
        static bool s_rotate = true;
        static double s_scaleMin = 1.0;
        static double s_scaleMax = 1.0;
        static double s_offset = 0.0;
        static int s_seed = 1;

        public override string EnglishName { get { return "GP_Scatter"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var count = new OptionInteger(s_count, 1, 100000);
            var minDist = new OptionDouble(s_minDist, 0, 1000);
            var rotate = new OptionToggle(s_rotate, "No", "Yes");
            var scaleMin = new OptionDouble(s_scaleMin, 0.01, 100);
            var scaleMax = new OptionDouble(s_scaleMax, 0.01, 100);
            var offset = new OptionDouble(s_offset, -100, 100);
            var seed = new OptionInteger(s_seed, 0, int.MaxValue);
            Result rc;
            var sources = Pick.Objects("Что раскидать (низ объекта по CPlane встанет на поверхность)", ObjectType.AnyObject, go =>
            {
                go.AddOptionInteger("Count", ref count);
                go.AddOptionDouble("MinDistance", ref minDist);
                go.AddOptionToggle("RandomRotate", ref rotate);
                go.AddOptionDouble("ScaleMin", ref scaleMin);
                go.AddOptionDouble("ScaleMax", ref scaleMax);
                go.AddOptionDouble("Offset", ref offset);
                go.AddOptionInteger("Seed", ref seed);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_count = count.CurrentValue;
            s_minDist = minDist.CurrentValue;
            s_rotate = rotate.CurrentValue;
            s_scaleMin = Math.Min(scaleMin.CurrentValue, scaleMax.CurrentValue);
            s_scaleMax = Math.Max(scaleMin.CurrentValue, scaleMax.CurrentValue);
            s_offset = offset.CurrentValue;
            s_seed = seed.CurrentValue;
            var ids = new List<Guid>();
            foreach (var o in sources) ids.Add(o.Id);

            var target = Pick.TargetMesh(doc, "На какие поверхности или сетки раскидать", out rc);
            if (target == null) return rc == Result.Success ? Result.Failure : rc;
            target.Faces.ConvertQuadsToTriangles();
            target.FaceNormals.ComputeFaceNormals();

            // Source base: bottom center of the selection in CPlane coordinates
            double mm = Util.ToMm(doc);
            var cplane = Util.ActiveCPlane(doc);
            var toLocal = Transform.PlaneToPlane(cplane, Plane.WorldXY);
            var local = BoundingBox.Empty;
            foreach (var o in sources) local.Union(o.Geometry.GetBoundingBox(toLocal));
            var src = new Plane(cplane.PointAt(local.Center.X, local.Center.Y, local.Min.Z), cplane.XAxis, cplane.YAxis);

            // Area-weighted face picking
            var cumulative = new double[target.Faces.Count];
            double total = 0;
            for (int i = 0; i < target.Faces.Count; i++)
            {
                var f = target.Faces[i];
                var a = target.Vertices[f.A];
                var b = target.Vertices[f.B];
                var c = target.Vertices[f.C];
                total += 0.5 * Vector3d.CrossProduct(new Vector3d(b - a), new Vector3d(c - a)).Length;
                cumulative[i] = total;
            }
            if (total <= 0) return Result.Failure;

            // Copies' transforms for the current settings (same seed gives the same layout)
            Func<List<Transform>> layout = () =>
            {
                var res = new List<Transform>();
                var rnd = new Random(s_seed);
                var pts = new List<Point3d>();
                double minD = s_minDist / mm;
                int attempts = 0;
                while (pts.Count < s_count && attempts < s_count * 50)
                {
                    attempts++;
                    double pickArea = rnd.NextDouble() * total;
                    int fi = Array.BinarySearch(cumulative, pickArea);
                    if (fi < 0) fi = ~fi;
                    fi = Math.Min(fi, target.Faces.Count - 1);
                    var face = target.Faces[fi];
                    double u = rnd.NextDouble(), v = rnd.NextDouble();
                    if (u + v > 1) { u = 1 - u; v = 1 - v; }
                    var pa = new Point3d(target.Vertices[face.A]);
                    var pb = new Point3d(target.Vertices[face.B]);
                    var pc = new Point3d(target.Vertices[face.C]);
                    var p = pa + (pb - pa) * u + (pc - pa) * v;
                    bool tooClose = false;
                    foreach (var q in pts)
                        if (q.DistanceTo(p) < minD) { tooClose = true; break; }
                    if (tooClose) continue;
                    pts.Add(p);
                    var n = new Vector3d(target.FaceNormals[fi]);
                    n.Unitize();
                    var dst = new Plane(p + n * (s_offset / mm), n);
                    if (s_rotate) dst.Rotate(rnd.NextDouble() * 2 * Math.PI, dst.ZAxis);
                    double sc = s_scaleMin + rnd.NextDouble() * (s_scaleMax - s_scaleMin);
                    res.Add(Transform.PlaneToPlane(src, dst) * Transform.Scale(src.Origin, sc));
                }
                return res;
            };

            if (mode == RunMode.Interactive)
            {
                var srcMeshes = sources.Select(o => Util.ObjectMesh(o, MeshingParameters.FastRenderMesh)).Where(m => m != null).ToList();
                var w = new GoldWindow("раскидать", "Раскидать по поверхности");
                w.Section("Сколько и как плотно");
                var fCount = w.Number("Количество копий", s_count, 1, 100000, 0, 1, 1, 300);
                var fDist = w.Number("Мин. расстояние между ними, мм", s_minDist, 0, 1000, 2, 0.1, 0, 5);
                w.Section("Разнообразие");
                var fRot = w.Toggle("Случайный поворот", s_rotate);
                var fMin = w.Number("Масштаб от", s_scaleMin, 0.01, 100, 2, 0.05, 0.3, 2);
                var fMax = w.Number("Масштаб до", s_scaleMax, 0.01, 100, 2, 0.05, 0.3, 2);
                var fOff = w.Number("Приподнять над поверхностью, мм", s_offset, -100, 100, 2, 0.05, -1, 1);
                Action pull = () =>
                {
                    s_count = fCount.Int; s_minDist = fDist.Value; s_rotate = fRot.Value;
                    s_scaleMin = Math.Min(fMin.Value, fMax.Value); s_scaleMax = Math.Max(fMin.Value, fMax.Value); s_offset = fOff.Value;
                };
                w.Button("🎲  Перемешать", () => { s_seed++; });
                w.OnInfo(() => { pull(); int n = layout().Count; return n < s_count ? string.Format("Поместилось {0} из {1} — уменьши расстояние.", n, s_count) : string.Format("Копий: {0}.", n); });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    foreach (var xf in layout())
                        foreach (var m0 in srcMeshes)
                        {
                            var m = m0.DuplicateMesh();
                            m.Transform(xf);
                            set.Metal.Add(m);
                        }
                    return set;
                });
                return w.RunLive(doc, () => { pull(); return Place(doc, layout(), ids); }, "РАСКИДАТЬ");
            }
            return Place(doc, layout(), ids);
        }

        static Result Place(RhinoDoc doc, List<Transform> placed, List<Guid> ids)
        {
            foreach (var xf in placed)
                foreach (var id in ids) doc.Objects.Transform(id, xf, false);
            RhinoApp.WriteLine(placed.Count < s_count
                ? string.Format("Размещено {0} из {1}: места при MinDistance {2:0.##} мм не хватило.", placed.Count, s_count, s_minDist)
                : string.Format("Размещено копий: {0}.", placed.Count));
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Rotate every object around its own center (fixed or random angle)
    [Guid("dff1fd6e-82c6-433d-9ae5-ba2f92d70006")]
    public class GP_RotateEach : GoldCommand
    {
        static int s_axis = 2;
        static double s_angle = 90;
        static bool s_random = false;
        static int s_seed = 1;

        public override string EnglishName { get { return "GP_RotateEach"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            string[] axes = { "X", "Y", "Z" };
            var angle = new OptionDouble(s_angle, -360, 360);
            var random = new OptionToggle(s_random, "No", "Yes");
            var seed = new OptionInteger(s_seed, 0, int.MaxValue);
            var go = new GetObject();
            go.GroupSelect = false;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Объекты для поворота каждого вокруг своего центра");
                go.AddOptionList("Axis", axes, s_axis);
                go.AddOptionDouble("Angle", ref angle);
                go.AddOptionToggle("Random", ref random);
                go.AddOptionInteger("Seed", ref seed);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option)
                {
                    if (go.Option().EnglishName == "Axis") s_axis = go.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }
            s_angle = angle.CurrentValue;
            s_random = random.CurrentValue;
            s_seed = seed.CurrentValue;

            var cplane = Util.ActiveCPlane(doc);
            var objs = new List<RhinoObject>();
            for (int i = 0; i < go.ObjectCount; i++) objs.Add(go.Object(i).Object());
            Func<List<Transform>> turns = () =>
            {
                var axis0 = s_axis == 0 ? cplane.XAxis : s_axis == 1 ? cplane.YAxis : cplane.ZAxis;
                var rnd0 = new Random(s_seed);
                return objs.Select(o =>
                {
                    double a0 = s_random ? (rnd0.NextDouble() * 2 - 1) * s_angle : s_angle;
                    return Transform.Rotation(RhinoMath.ToRadians(a0), axis0, o.Geometry.GetBoundingBox(true).Center);
                }).ToList();
            };
            if (mode == RunMode.Interactive)
            {
                var meshes = objs.Select(o => Util.ObjectMesh(o, MeshingParameters.FastRenderMesh)).ToList();
                var w = new GoldWindow("повернуть каждый", "Повернуть каждый вокруг своего центра");
                w.Section("Поворот");
                var fAxis = w.Pills("Ось", axes, s_axis);
                var fAng = w.Number("Угол, °", s_angle, -360, 360, 1, 5, -180, 180);
                var fRnd = w.Toggle("Случайно, до этого угла в обе стороны", s_random);
                w.Button("🎲  Перемешать", () => { s_seed++; });
                Action pull = () => { s_axis = fAxis.Index; s_angle = fAng.Value; s_random = fRnd.Value; };
                w.OnInfo(() => { pull(); return string.Format("Объектов: {0}.", objs.Count); });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    var xs = turns();
                    for (int i = 0; i < meshes.Count; i++)
                    {
                        if (meshes[i] == null) continue;
                        var m = meshes[i].DuplicateMesh();
                        m.Transform(xs[i]);
                        set.Metal.Add(m);
                    }
                    return set;
                });
                foreach (var o in objs) doc.Objects.Hide(o.Id, true);
                bool ok;
                try { ok = w.Run(doc, "ПОВЕРНУТЬ"); }
                finally { foreach (var o in objs) doc.Objects.Show(o.Id, true); }
                if (!ok) return Result.Cancel;
                pull();
            }
            var all = turns();
            for (int i = 0; i < objs.Count; i++) doc.Objects.Transform(objs[i].Id, all[i], true);
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Scale every object around its own center or bottom (fixed or random factor)
    [Guid("3014a9f6-93f3-4110-a1d1-ec972f3706b6")]
    public class GP_ScaleEach : GoldCommand
    {
        static double s_min = 0.8;
        static double s_max = 1.2;
        static bool s_random = false;
        static bool s_bottom = false;
        static int s_seed = 1;

        public override string EnglishName { get { return "GP_ScaleEach"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var min = new OptionDouble(s_min, 0.001, 1000);
            var max = new OptionDouble(s_max, 0.001, 1000);
            var random = new OptionToggle(s_random, "No", "Yes");
            var pivot = new OptionToggle(s_bottom, "Center", "Bottom");
            var seed = new OptionInteger(s_seed, 0, int.MaxValue);
            var go = new GetObject();
            go.GroupSelect = false;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Объекты для масштаба каждого (Factor = ScaleMin, если Random=No)");
                go.AddOptionDouble("ScaleMin", ref min);
                go.AddOptionDouble("ScaleMax", ref max);
                go.AddOptionToggle("Random", ref random);
                go.AddOptionToggle("Pivot", ref pivot);
                go.AddOptionInteger("Seed", ref seed);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }
            s_min = min.CurrentValue;
            s_max = max.CurrentValue;
            s_random = random.CurrentValue;
            s_bottom = pivot.CurrentValue;
            s_seed = seed.CurrentValue;

            var cplane = Util.ActiveCPlane(doc);
            var toLocal = Transform.PlaneToPlane(cplane, Plane.WorldXY);
            var objs = new List<RhinoObject>();
            for (int i = 0; i < go.ObjectCount; i++) objs.Add(go.Object(i).Object());
            Func<List<Transform>> scales = () =>
            {
                var rnd0 = new Random(s_seed);
                return objs.Select(o =>
                {
                    double f = s_random ? s_min + rnd0.NextDouble() * (s_max - s_min) : s_min;
                    Point3d pivotPt;
                    if (s_bottom)
                    {
                        var lb = o.Geometry.GetBoundingBox(toLocal);
                        pivotPt = cplane.PointAt(lb.Center.X, lb.Center.Y, lb.Min.Z);
                    }
                    else pivotPt = o.Geometry.GetBoundingBox(true).Center;
                    return Transform.Scale(pivotPt, f);
                }).ToList();
            };
            if (mode == RunMode.Interactive)
            {
                var meshes = objs.Select(o => Util.ObjectMesh(o, MeshingParameters.FastRenderMesh)).ToList();
                var w = new GoldWindow("масштаб каждого", "Масштаб каждого объекта");
                w.Section("Масштаб");
                var fMin = w.Number("Коэффициент (или «от»)", s_min, 0.001, 1000, 2, 0.05, 0.3, 3);
                var fRnd = w.Toggle("Случайно в диапазоне", s_random);
                var fMax = w.Number("До (для случайного)", s_max, 0.001, 1000, 2, 0.05, 0.3, 3);
                var fPiv = w.Pills("Точка опоры", new[] { "Центр", "Низ" }, s_bottom ? 1 : 0);
                w.Button("🎲  Перемешать", () => { s_seed++; });
                Action pull = () => { s_min = fMin.Value; s_max = fMax.Value; s_random = fRnd.Value; s_bottom = fPiv.Index == 1; fMax.Enabled = fRnd.Value; };
                w.OnInfo(() => { pull(); return string.Format("Объектов: {0}.", objs.Count); });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    var xs = scales();
                    for (int i = 0; i < meshes.Count; i++)
                    {
                        if (meshes[i] == null) continue;
                        var m = meshes[i].DuplicateMesh();
                        m.Transform(xs[i]);
                        set.Metal.Add(m);
                    }
                    return set;
                });
                foreach (var o in objs) doc.Objects.Hide(o.Id, true);
                bool ok;
                try { ok = w.Run(doc, "МАСШТАБ"); }
                finally { foreach (var o in objs) doc.Objects.Show(o.Id, true); }
                if (!ok) return Result.Cancel;
                pull();
            }
            var all = scales();
            for (int i = 0; i < objs.Count; i++) doc.Objects.Transform(objs[i].Id, all[i], true);
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
