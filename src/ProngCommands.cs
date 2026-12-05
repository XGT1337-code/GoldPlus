using System;
using System.Collections.Generic;
using System.Drawing;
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
    class Girdle
    {
        public Point3d Center; // center of the girdle ring
        public Vector3d Up;    // gem axis, pointing to the table
        public double Radius;
    }

    static class GirdleFinder
    {
        // Gem axis from principal moments: gems are wider than tall, so the table axis has the largest moment
        // (round, oval, pear, marquise alike; works for tilted stones too)
        public static Girdle Find(RhinoObject obj)
        {
            VolumeMassProperties vmp = null;
            var pts = new List<Point3d>();
            foreach (var g in Util.WorldGeometry(obj))
            {
                var mesh = g as Mesh;
                if (mesh != null)
                {
                    if (vmp == null && mesh.IsClosed) vmp = VolumeMassProperties.Compute(mesh, true, true, true, true);
                    foreach (Point3f p in mesh.Vertices) pts.Add(new Point3d(p));
                    continue;
                }
                var brep = Brep.TryConvertBrep(g);
                if (brep == null) continue;
                if (vmp == null && brep.IsSolid) vmp = VolumeMassProperties.Compute(brep, true, true, true, true);
                foreach (var v in brep.Vertices) pts.Add(v.Location);
                // Smooth girdles have few vertices; edge samples make sure the widest ring is found
                foreach (var e in brep.Edges)
                {
                    var ts = e.DivideByCount(8, true);
                    if (ts != null) foreach (var t in ts) pts.Add(e.PointAt(t));
                }
            }
            if (vmp == null || pts.Count < 3) return null;

            double m1, m2, m3;
            Vector3d a1, a2, a3;
            vmp.CentroidCoordinatesPrincipalMomentsOfInertia(out m1, out a1, out m2, out a2, out m3, out a3);
            var axis = a1;
            double best = m1;
            if (m2 > best) { axis = a2; best = m2; }
            if (m3 > best) axis = a3;
            axis.Unitize();
            var c = vmp.Centroid;

            // Girdle = the widest ring around the axis
            double maxR = 0;
            foreach (var p in pts)
            {
                var d = p - c;
                maxR = Math.Max(maxR, (d - axis * (d * axis)).Length);
            }
            double sumH = 0, minH = double.MaxValue, maxH = double.MinValue;
            int n = 0;
            foreach (var p in pts)
            {
                var d = p - c;
                double h = d * axis;
                minH = Math.Min(minH, h);
                maxH = Math.Max(maxH, h);
                if ((d - axis * h).Length >= 0.97 * maxR)
                {
                    sumH += h;
                    n++;
                }
            }
            double girdleH = n > 0 ? sumH / n : 0;

            var gi = new Girdle();
            gi.Center = c + axis * girdleH;
            gi.Radius = maxR;
            // The pavilion is the longer side; the table points the other way
            gi.Up = maxH - girdleH > girdleH - minH ? -axis : axis;
            return gi;
        }
    }

    // Guide points for prongs: the middle of the gap between neighboring gems (pairs)
    // and the point equally distant from three neighbors (pave triangles). Snap prongs to them with Osnap Point.
    [Guid("88bda5ac-403e-494f-9271-fd3f3c35b923")]
    public class GP_ProngGuides : GoldCommand
    {
        static int s_mode = 0;
        static double s_maxGap = 0.8;
        static bool s_lines = true;
        static bool s_clear = true;

        const string LayerName = "GP_ProngGuides";

        public override string EnglishName { get { return "GP_ProngGuides"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            string[] modes = { "Pairs", "Triples", "Both" };
            var maxGap = new OptionDouble(s_maxGap, 0, 20);
            var lines = new OptionToggle(s_lines, "No", "Yes");
            var clear = new OptionToggle(s_clear, "No", "Yes");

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
                go.AddOptionList("Mode", modes, s_mode);
                go.AddOptionDouble("MaxGap", ref maxGap);
                go.AddOptionToggle("Lines", ref lines);
                go.AddOptionToggle("ClearOld", ref clear);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option)
                {
                    if (go.Option().EnglishName == "Mode") s_mode = go.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r == GetResult.Nothing) objects = Gems.ObjectsOnGemLayers(doc);
                else if (r == GetResult.Object)
                    for (int i = 0; i < go.ObjectCount; i++) objects.Add(go.Object(i).Object());
                else return go.CommandResult();
                break;
            }
            s_maxGap = maxGap.CurrentValue;
            s_lines = lines.CurrentValue;
            s_clear = clear.CurrentValue;
            doc.Objects.UnselectAll();

            var gems = objects.Select(GirdleFinder.Find).Where(g => g != null).ToList();
            // Stones and metal as they are in the model now (worked out again only when they change)
            var gemsLive = new LiveCache<List<Girdle>>(doc, objects.Select(o => o.Id), objs => objs.Select(GirdleFinder.Find).Where(g => g != null).ToList());
            if (gems.Count < 2)
            {
                RhinoApp.WriteLine("Нужно минимум два замкнутых камня.");
                return Result.Nothing;
            }

            // Optional metal surface: points are pulled onto it and get a short normal line (prong direction)
            GeometryBase surface = null;
            var gs = new GetObject();
            gs.SetCommandPrompt("Поверхность металла, чтобы положить точки на неё (Enter = на уровне рундиста)");
            gs.GeometryFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD;
            gs.AcceptNothing(true);
            gs.EnablePreSelect(false, true);
            var sr = gs.Get();
            LiveCache<GeometryBase> surfLive = null;
            if (sr == GetResult.Object)
            {
                surface = Util.SnapTarget(gs.Object(0).Object());
                surfLive = new LiveCache<GeometryBase>(doc, new[] { gs.Object(0).ObjectId }, objs => objs.Count > 0 ? Util.SnapTarget(objs[0]) : null);
            }
            else if (sr != GetResult.Nothing) return gs.CommandResult();
            doc.Objects.UnselectAll();

            double mm = Util.ToMm(doc);

            if (mode == RunMode.Interactive)
            {
                // Window: which points, how far stones may be apart; points and guide lines are shown live
                var w = new GoldWindow("точки под крапана", "Точки под крапана");
                w.Section("Какие точки");
                var kind = w.Pills("Точки", new[] { "Между двумя", "Между тремя", "Все" }, s_mode);
                w.Section("Соседи");
                var gapF = w.Number("Макс. зазор между камнями, мм", s_maxGap, 0, 20, 2, 0.05, 0, 2);
                var linesF = w.Toggle("Линии-направляющие к центрам камней", s_lines);
                var clearF = w.Toggle("Удалить старые точки", s_clear);
                Func<GeometryBase> surfNow = () => surfLive != null ? surfLive.Get() : null;
                w.OnInfo(() =>
                {
                    var r = Compute(gemsLive.Get(), kind.Index, gapF.Value / mm, surfNow(), mm);
                    return string.Format("Камней: {0}, соседних пар: {1}, точек под крапана: {2}.\nСлой {3}; ставь крапана привязкой Point.",
                        gemsLive.Get().Count, r.Pairs, r.Points.Count, LayerName);
                });
                w.OnPreview(() =>
                {
                    var r = Compute(gemsLive.Get(), kind.Index, gapF.Value / mm, surfNow(), mm);
                    var set = new PreviewSet();
                    foreach (var pt in r.Points) set.Points.Add(pt.Item1);
                    if (linesF.Value) foreach (var l in r.Lines) set.Curves.Add(new LineCurve(l));
                    return set;
                });
                return w.RunLive(doc, () =>
                {
                    s_mode = kind.Index;
                    s_maxGap = gapF.Value;
                    s_lines = linesF.Value;
                    s_clear = clearF.Value;
                    return Place(doc, gemsLive.Get(), surfNow(), mm);
                }, "ПОСТАВИТЬ ТОЧКИ");
            }
            return Place(doc, gems, surface, mm);
        }

        static Result Place(RhinoDoc doc, List<Girdle> gems, GeometryBase surface, double mm)
        {
            var res = Compute(gems, s_mode, s_maxGap / mm, surface, mm);
            int layer = Util.EnsureLayer(doc, LayerName, Color.FromArgb(230, 0, 160));
            if (s_clear)
            {
                var old = doc.Layers.FindIndex(layer);
                foreach (var o in doc.Objects.FindByLayer(old) ?? new RhinoObject[0]) doc.Objects.Delete(o, true);
            }
            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = layer;
            foreach (var pt in res.Points)
            {
                doc.Objects.AddPoint(pt.Item1, attr);
                doc.Objects.AddLine(pt.Item1, pt.Item1 + pt.Item2 * (0.5 / mm), attr);
            }
            if (s_lines) foreach (var l in res.Lines) doc.Objects.AddLine(l, attr);

            RhinoApp.WriteLine(string.Format("Камней: {0}, соседних пар: {1}, точек под крапана: {2}. Слой {3}, привязка Osnap Point.",
                gems.Count, res.Pairs, res.Points.Count, LayerName));
            doc.Views.Redraw();
            return Result.Success;
        }

        class Guides
        {
            public readonly List<Tuple<Point3d, Vector3d>> Points = new List<Tuple<Point3d, Vector3d>>();
            public readonly List<Line> Lines = new List<Line>();
            public int Pairs;
        }

        // Prong points: middle of the gap of neighbouring pairs and/or the equal-gap point of triangles
        static Guides Compute(List<Girdle> gems, int mode, double gapLimit, GeometryBase surface, double mm)
        {
            var res = new Guides();
            int count = gems.Count;
            var near = new bool[count, count];
            var pairs = new List<int[]>();
            for (int i = 0; i < count; i++)
                for (int j = i + 1; j < count; j++)
                {
                    double gap = gems[i].Center.DistanceTo(gems[j].Center) - gems[i].Radius - gems[j].Radius;
                    if (gap > gapLimit) continue;
                    near[i, j] = near[j, i] = true;
                    pairs.Add(new[] { i, j });
                }
            res.Pairs = pairs.Count;

            if (mode != 1)
                foreach (var p in pairs)
                {
                    var a = gems[p[0]];
                    var b = gems[p[1]];
                    var u = b.Center - a.Center;
                    double dist = u.Length;
                    u.Unitize();
                    double gap = dist - a.Radius - b.Radius;
                    var up = a.Up + b.Up;
                    up.Unitize();
                    res.Points.Add(OnSurface(a.Center + u * (a.Radius + gap / 2), up, surface));
                    res.Lines.Add(new Line(a.Center, b.Center));
                }

            if (mode != 0)
                for (int i = 0; i < count; i++)
                    for (int j = i + 1; j < count; j++)
                    {
                        if (!near[i, j]) continue;
                        for (int k = j + 1; k < count; k++)
                        {
                            if (!near[i, k] || !near[j, k]) continue;
                            var tri = new[] { gems[i], gems[j], gems[k] };
                            var pt = EqualGapPoint(tri);
                            var up = tri[0].Up + tri[1].Up + tri[2].Up;
                            up.Unitize();
                            res.Points.Add(OnSurface(pt, up, surface));
                            foreach (var g in tri) res.Lines.Add(new Line(pt, g.Center));
                        }
                    }
            return res;
        }

        static Tuple<Point3d, Vector3d> OnSurface(Point3d pt, Vector3d up, GeometryBase surface)
        {
            if (surface != null)
            {
                Plane frame;
                if (Util.SurfaceFrame(surface, pt, Vector3d.XAxis, out frame)) return Tuple.Create(frame.Origin, frame.ZAxis);
            }
            return Tuple.Create(pt, up);
        }

        // Point in the plane of three girdle centers with the same gap to all three stones
        static Point3d EqualGapPoint(Girdle[] g)
        {
            var plane = new Plane(g[0].Center, g[1].Center, g[2].Center);
            var p = new Point3d((g[0].Center.X + g[1].Center.X + g[2].Center.X) / 3,
                                (g[0].Center.Y + g[1].Center.Y + g[2].Center.Y) / 3,
                                (g[0].Center.Z + g[1].Center.Z + g[2].Center.Z) / 3);
            for (int it = 0; it < 100; it++)
            {
                var gaps = g.Select(x => p.DistanceTo(x.Center) - x.Radius).ToArray();
                double mean = gaps.Average();
                var step = Vector3d.Zero;
                for (int i = 0; i < 3; i++)
                {
                    var dir = p - g[i].Center;
                    dir.Unitize();
                    step -= dir * (gaps[i] - mean);
                }
                p = plane.ClosestPoint(p + step * 0.5);
                if (step.Length < 1e-6) break;
            }
            return p;
        }
    }
}
