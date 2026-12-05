using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    static class Wrap
    {
        public const ObjectType Filter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.InstanceReference;

        // Selection with an options loop; options are re-added each pass so their values stay current
        public static List<RhinoObject> Select(string prompt, Action<GetObject> addOptions, out Result result)
        {
            var go = new GetObject();
            go.GeometryFilter = Filter;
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
                addOptions(go);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                result = go.CommandResult();
                if (r != GetResult.Object) return list;
                for (int i = 0; i < go.ObjectCount; i++) list.Add(go.Object(i).Object());
                return list;
            }
        }

        public static Mesh Run(RhinoDoc doc, List<RhinoObject> objects, double edgeMm, double offsetMm, int smooth, bool fillHoles)
        {
            double mm = Util.ToMm(doc);
            var geoms = new List<GeometryBase>();
            foreach (var o in objects) geoms.AddRange(Util.WorldGeometry(o));

            var p = new ShrinkWrapParameters();
            p.TargetEdgeLength = edgeMm / mm;
            p.Offset = offsetMm / mm;
            p.SmoothingIterations = smooth;
            p.FillHolesInInputObjects = fillHoles;

            RhinoApp.SetCommandPrompt("Строю сетку, подождите...");
            return Mesh.ShrinkWrap(geoms, p, MeshingParameters.QualityRenderMesh);
        }

        // Height of the mesh bottom above the CPlane
        public static double BottomZ(Mesh mesh, Plane cplane)
        {
            return mesh.GetBoundingBox(Transform.PlaneToPlane(cplane, Plane.WorldXY)).Min.Z;
        }
    }

    // Watertight shrink-wrap mesh around the selection, standing on the CPlane, optionally with a flat cut base
    [Guid("c8d78c54-321b-49f4-8188-f64509ee82b0")]
    public class GP_CoverObject : GoldCommand
    {
        static double s_edge = 0.1;
        static double s_offset = 0.0;
        static int s_smooth = 1;
        static bool s_fillHoles = false;
        static bool s_onCPlane = true;
        static double s_flatBase = 0.0;
        static bool s_delete = false;

        public override string EnglishName { get { return "GP_CoverObject"; } }

        // Shrink-wrap mesh with the optional flat base, standing on the CPlane
        static Mesh Make(RhinoDoc doc, List<RhinoObject> objects)
        {
            var mesh = Wrap.Run(doc, objects, s_edge, s_offset, s_smooth, s_fillHoles);
            if (mesh == null || !mesh.IsValid) return null;
            double mm = Util.ToMm(doc);
            var cplane = Util.ActiveCPlane(doc);
            if (s_flatBase > 0)
            {
                // Cut everything below the given height above the bottom and cap the hole
                var cut = cplane;
                cut.Origin = cplane.Origin + cplane.ZAxis * (Wrap.BottomZ(mesh, cplane) + s_flatBase / mm);
                var pieces = mesh.Split(cut);
                if (pieces != null && pieces.Length > 1)
                {
                    var top = new Mesh();
                    foreach (var piece in pieces)
                        if (cut.DistanceTo(piece.GetBoundingBox(true).Center) > 0) top.Append(piece);
                    top.FillHoles();
                    top.Compact();
                    mesh = top;
                }
            }
            if (s_onCPlane) mesh.Translate(-cplane.ZAxis * Wrap.BottomZ(mesh, cplane));
            return mesh;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var edge = new OptionDouble(s_edge, 0.01, 10);
            var offset = new OptionDouble(s_offset, -10, 10);
            var smooth = new OptionInteger(s_smooth, 0, 20);
            var fill = new OptionToggle(s_fillHoles, "No", "Yes");
            var onCPlane = new OptionToggle(s_onCPlane, "No", "Yes");
            var flat = new OptionDouble(s_flatBase, 0, 100);
            var del = new OptionToggle(s_delete, "No", "Yes");

            Result rc;
            var objects = Wrap.Select("Выберите объекты для обтягивания сеткой", go =>
            {
                go.AddOptionDouble("EdgeLength", ref edge);
                go.AddOptionDouble("Offset", ref offset);
                go.AddOptionInteger("Smooth", ref smooth);
                go.AddOptionToggle("FillHoles", ref fill);
                go.AddOptionToggle("OnCPlane", ref onCPlane);
                go.AddOptionDouble("FlatBase", ref flat);
                go.AddOptionToggle("DeleteInput", ref del);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_edge = edge.CurrentValue;
            s_offset = offset.CurrentValue;
            s_smooth = smooth.CurrentValue;
            s_fillHoles = fill.CurrentValue;
            s_onCPlane = onCPlane.CurrentValue;
            s_flatBase = flat.CurrentValue;
            s_delete = del.CurrentValue;

            if (mode == RunMode.Interactive)
            {
                var refs = LiveRef.From(objects);
                var w = new GoldWindow("обтянуть сеткой", "Обтянуть сеткой");
                w.Section("Сетка");
                var fE = w.Number("Размер треугольника, мм (меньше — точнее)", s_edge, 0.01, 10, 2, 0.01, 0.03, 0.5);
                var fO = w.Number("Отступ наружу, мм", s_offset, -10, 10, 2, 0.05, -1, 1);
                var fS = w.Number("Сглаживание", s_smooth, 0, 20, 0, 1, 0, 10);
                var fF = w.Toggle("Закрыть дырки в объектах", s_fillHoles);
                w.Section("Основание");
                var fC = w.Toggle("Поставить на CPlane", s_onCPlane);
                var fB = w.Number("Срезать низ на, мм (0 — не срезать)", s_flatBase, 0, 100, 2, 0.1, 0, 5);
                var fDel = w.Toggle("Удалить исходные объекты", s_delete);
                Action pull = () =>
                {
                    s_edge = fE.Value; s_offset = fO.Value; s_smooth = fS.Int; s_fillHoles = fF.Value;
                    s_onCPlane = fC.Value; s_flatBase = fB.Value; s_delete = fDel.Value;
                };
                w.OnInfo(() => { pull(); return "Расчёт занимает время — жми «Предпросмотр», чтобы увидеть сетку."; });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    var m = Make(doc, LiveRef.Objects(doc, refs));
                    if (m != null) set.Metal.Add(m);
                    return set;
                }, false);
                return w.RunLive(doc, () => { pull(); return Cover(doc, LiveRef.Objects(doc, refs)); });
            }
            return Cover(doc, objects);
        }

        static Result Cover(RhinoDoc doc, List<RhinoObject> objects)
        {
            if (objects.Count == 0) return Result.Failure;
            var mesh = Make(doc, objects);
            if (mesh == null)
            {
                RhinoApp.WriteLine("ShrinkWrap не построил сетку. Попробуйте больше EdgeLength.");
                return Result.Failure;
            }
            double mm = Util.ToMm(doc);

            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = objects[0].Attributes.LayerIndex;
            doc.Objects.AddMesh(mesh, attr);
            if (s_delete)
                foreach (var o in objects) doc.Objects.Delete(o, true);

            RhinoApp.WriteLine("Сетка: {0} граней, замкнута: {1}{2}", mesh.Faces.Count, mesh.IsClosed ? "да" : "нет",
                mesh.IsClosed ? string.Format(", объём {0:0.###} мм³", mesh.Volume() * mm * mm * mm) : "");
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Inner cutter at a fixed wall thickness, to hollow heavy parts and save metal
    [Guid("4f9ba33b-9c61-4550-8767-d5c9bdd8d07a")]
    public class GP_ShellObject : GoldCommand
    {
        static double s_wall = 0.6;
        static double s_edge = 0.15;
        static int s_smooth = 2;

        public override string EnglishName { get { return "GP_ShellObject"; } }

        // Inner cutter: each part's own surface moved inward by the wall thickness.
        // (A shrink-wrap would close the finger hole of a ring and cut through the inner wall.)
        static Mesh Cutter(RhinoDoc doc, List<RhinoObject> objects, double wallMm, double edgeMm, int smooth)
        {
            double mm = Util.ToMm(doc);
            var mp = MeshingParameters.QualityRenderMesh;
            mp.MaximumEdgeLength = edgeMm / mm;
            var result = new Mesh();
            foreach (var o in objects)
            {
                var mesh = Util.ObjectMesh(o, mp);
                if (mesh == null || !mesh.IsClosed) continue;
                mesh.Weld(Math.PI);
                if (mesh.SolidOrientation() < 0) mesh.Flip(true, true, true);
                mesh.Normals.ComputeNormals();
                // The inward side is the one that makes the mesh smaller
                double vol = Math.Abs(mesh.Volume());
                Mesh inner = null;
                foreach (var d in new[] { -wallMm / mm, wallMm / mm })
                {
                    var m = mesh.Offset(d);
                    if (m == null || !m.IsClosed) continue;
                    double v = Math.Abs(m.Volume());
                    if (v > 0 && v < vol * 0.98) { inner = m; break; }
                }
                // Too thin for this wall: no inward offset
                if (inner == null) continue;
                for (int i = 0; i < smooth; i++) inner.Smooth(0.3, true, true, true, false, SmoothingCoordinateSystem.World);
                inner.Normals.ComputeNormals();
                result.Append(inner);
            }
            return result.Vertices.Count > 0 ? result : null;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var wall = new OptionDouble(s_wall, 0.1, 20);
            var edge = new OptionDouble(s_edge, 0.02, 10);
            var smooth = new OptionInteger(s_smooth, 0, 20);

            Result rc;
            var objects = Wrap.Select("Выберите металл, из которого сделать облегчение", go =>
            {
                go.AddOptionDouble("Wall", ref wall);
                go.AddOptionDouble("EdgeLength", ref edge);
                go.AddOptionInteger("Smooth", ref smooth);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_wall = wall.CurrentValue;
            s_edge = edge.CurrentValue;
            s_smooth = smooth.CurrentValue;

            if (mode == RunMode.Interactive)
            {
                double mmw = Util.ToMm(doc);
                var refs = LiveRef.From(objects);
                var w = new GoldWindow("облегчение", "Облегчение детали");
                w.Section("Каттер");
                var fW = w.Number("Толщина стенки, мм", s_wall, 0.1, 20, 2, 0.05, 0.3, 2);
                var fE = w.Number("Размер треугольника, мм", s_edge, 0.02, 10, 2, 0.01, 0.05, 0.5);
                var fS = w.Number("Сглаживание", s_smooth, 0, 20, 0, 1, 0, 10);
                Mesh last = null;
                w.OnInfo(() =>
                {
                    s_wall = fW.Value; s_edge = fE.Value; s_smooth = fS.Int;
                    if (last == null || !last.IsClosed) return "Жми «Предпросмотр» — покажу каттер (красный) и сколько металла уйдёт.";
                    double v = last.Volume() * mmw * mmw * mmw;
                    return string.Format("Каттер {0:0.0} мм³. Экономия: Au 750 {1:0.00} г • Au 585 {2:0.00} г • Ag 925 {3:0.00} г • Pt 950 {4:0.00} г",
                        v, v * 15.5 / 1000, v * 13.1 / 1000, v * 10.36 / 1000, v * 20.7 / 1000);
                });
                w.OnPreview(() =>
                {
                    s_wall = fW.Value; s_edge = fE.Value; s_smooth = fS.Int;
                    var set = new PreviewSet();
                    last = Cutter(doc, LiveRef.Objects(doc, refs), s_wall, s_edge, s_smooth);
                    if (last != null && last.Vertices.Count > 0) set.Marked.Add(last);
                    return set;
                }, false);
                return w.RunLive(doc, () => MakeShell(doc, LiveRef.Objects(doc, refs)));
            }
            return MakeShell(doc, objects);
        }

        static Result MakeShell(RhinoDoc doc, List<RhinoObject> objects)
        {
            var cutter = Cutter(doc, objects, s_wall, s_edge, s_smooth);
            if (cutter == null || !cutter.IsValid || cutter.Vertices.Count == 0)
            {
                RhinoApp.WriteLine("Каттер не получился: деталь тоньше двух стенок ({0:0.##} мм) или EdgeLength слишком большой.", 2 * s_wall);
                return Result.Failure;
            }

            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = Util.EnsureLayer(doc, "GP_Cutters", Color.FromArgb(220, 60, 60));
            doc.Objects.AddMesh(cutter, attr);

            double mm = Util.ToMm(doc);
            if (cutter.IsClosed)
            {
                double v = cutter.Volume() * mm * mm * mm;
                RhinoApp.WriteLine(string.Format("Каттер: {0:0.###} мм³. Экономия: Au 750 {1:0.00} г, Au 585 {2:0.00} г, Ag 925 {3:0.00} г, Pt 950 {4:0.00} г.",
                    v, v * 15.5 / 1000, v * 13.1 / 1000, v * 10.36 / 1000, v * 20.7 / 1000));
            }
            RhinoApp.WriteLine("Каттер на слое GP_Cutters. Проверьте, что он не задевает посадки камней и отверстия, затем BooleanDifference.");
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
