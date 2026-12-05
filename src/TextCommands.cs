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
    // 3D text placed on a surface/mesh along its normal: engraving or embossing, optional boolean with the object
    [Guid("e46ac1da-e8bf-46fc-ab44-7b6092b5765d")]
    public class GP_TextObject : GoldCommand
    {
        internal static string s_text = "LOVE";
        internal static string s_font = "Arial";
        internal static double s_height = 1.5;
        internal static double s_depth = 0.3;
        internal static int s_mode = 0;
        internal static bool s_boolean = false;
        static double s_rotation = 0;

        internal const double Overlap = 0.1; // mm the letters go past the surface so booleans are clean

        public override string EnglishName { get { return "GP_TextObject"; } }

        class Placer : GetPoint
        {
            public GeometryBase Target;
            public Curve[] Outline;

            protected override void OnDynamicDraw(GetPointDrawEventArgs e)
            {
                Plane frame;
                if (Util.SurfaceFrame(Target, e.CurrentPoint, e.Viewport.CameraX, out frame))
                {
                    frame.Rotate(RhinoMath.ToRadians(s_rotation), frame.ZAxis);
                    var xf = Transform.PlaneToPlane(Plane.WorldXY, frame);
                    foreach (var c in Outline)
                    {
                        var d = c.DuplicateCurve();
                        d.Transform(xf);
                        e.Display.DrawCurve(d, System.Drawing.Color.OrangeRed, 2);
                    }
                }
                base.OnDynamicDraw(e);
            }
        }

        internal static DimensionStyle Style(RhinoDoc doc)
        {
            var ds = new DimensionStyle();
            ds.Font = new Rhino.DocObjects.Font(s_font);
            ds.TextHeight = s_height / Util.ToMm(doc);
            return ds;
        }

        // Shift that centers the text around the origin in XY
        internal static Transform CenterXY(IEnumerable<GeometryBase> geoms)
        {
            var box = BoundingBox.Empty;
            foreach (var g in geoms) box.Union(g.GetBoundingBox(true));
            return Transform.Translation(-box.Center.X, -box.Center.Y, 0);
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            ObjRef objRef;
            var rc = RhinoGet.GetOneObject("Выберите объект для текста", false,
                ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD, out objRef);
            if (rc != Result.Success) return rc;
            var obj = objRef.Object();
            var target = Util.SnapTarget(obj);
            if (target == null) return Result.Failure;
            doc.Objects.UnselectAll();

            if (mode == RunMode.Interactive)
            {
                var pick = new GetPoint();
                pick.SetCommandPrompt("Точка на объекте для центра текста");
                var tm = target as Mesh;
                if (tm != null) pick.Constrain(tm, false);
                else pick.Constrain((Brep)target, -1, -1, false);
                if (pick.Get() != GetResult.Point) return pick.CommandResult();
                var view0 = doc.Views.ActiveView;
                var xHint0 = view0 != null ? view0.ActiveViewport.CameraX : Vector3d.XAxis;
                Plane baseFrame;
                if (!Util.SurfaceFrame(target, pick.Point(), xHint0, out baseFrame)) return Result.Failure;

                var w = new GoldWindow("текст", "Объёмный текст");
                w.Section("Надпись");
                var text = w.Text("Текст", s_text);
                var fonts = Rhino.DocObjects.Font.AvailableFontFaceNames().OrderBy(f => f).ToList();
                var font = w.Drop("Шрифт", fonts, Math.Max(0, fonts.IndexOf(s_font)));
                w.Section("Размеры");
                var fH = w.Number("Высота букв, мм", s_height, 0.05, 100, 2, 0.1, 0.3, 6);
                var fD = w.Number("Глубина, мм", s_depth, 0.01, 100, 2, 0.05, 0.05, 1.5);
                var fR = w.Number("Поворот, °", s_rotation, -360, 360, 0, 5, -180, 180);
                w.Section("Как резать");
                var how = w.Pills("Тип", new[] { "Гравировка", "Рельеф" }, s_mode);
                var fB = w.Toggle("Сразу вырезать / приплавить к объекту", s_boolean);
                Action pull = () =>
                {
                    if (!string.IsNullOrWhiteSpace(text.Value)) s_text = text.Value;
                    s_font = font.Text; s_height = fH.Value; s_depth = fD.Value; s_rotation = fR.Value; s_mode = how.Index; s_boolean = fB.Value;
                };
                Func<Brep[]> placed = () =>
                {
                    pull();
                    var ls = Letters(doc);
                    if (ls == null) return null;
                    var fr = baseFrame;
                    fr.Rotate(RhinoMath.ToRadians(s_rotation), fr.ZAxis);
                    var xf = Transform.PlaneToPlane(Plane.WorldXY, fr);
                    foreach (var b in ls) b.Transform(xf);
                    return ls;
                };
                w.OnInfo(() => { pull(); return "Буквы стоят по нормали поверхности в выбранной точке."; });
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    var ls = placed();
                    if (ls != null) set.Breps.AddRange(ls);
                    return set;
                });
                var objL = LiveRef.From(objRef);
                return w.RunLive(doc, () =>
                {
                    var done = placed();
                    if (done == null || done.Length == 0)
                    {
                        RhinoApp.WriteLine("Не удалось построить текст шрифтом {0}.", s_font);
                        return Result.Failure;
                    }
                    // The object as it is now (it may have been edited while the window was open)
                    var now = objL.Object(doc);
                    if (now == null) return Result.Failure;
                    return Finish(doc, now, Util.SnapTarget(now), done);
                });
            }

            // Text and settings
            string[] modes = { "Engrave", "Emboss" };
            var height = new OptionDouble(s_height, 0.05, 100);
            var depth = new OptionDouble(s_depth, 0.01, 100);
            var boolean = new OptionToggle(s_boolean, "No", "Yes");
            while (true)
            {
                var gs = new GetString();
                gs.SetCommandPrompt(string.Format("Текст (шрифт {0})", s_font));
                gs.SetDefaultString(s_text);
                gs.AcceptNothing(true);
                gs.AddOptionDouble("Height", ref height);
                gs.AddOptionDouble("Depth", ref depth);
                gs.AddOptionList("Mode", modes, s_mode);
                gs.AddOptionToggle("Boolean", ref boolean);
                int optFont = gs.AddOption("Font");
                var r = gs.GetLiteralString();
                if (r == GetResult.Option)
                {
                    if (gs.Option().EnglishName == "Mode") s_mode = gs.Option().CurrentListOptionIndex;
                    if (gs.Option().Index == optFont) PickFont();
                    continue;
                }
                if (r == GetResult.String && !string.IsNullOrWhiteSpace(gs.StringResult())) s_text = gs.StringResult();
                else if (r != GetResult.Nothing && r != GetResult.String) return gs.CommandResult();
                break;
            }
            s_height = height.CurrentValue;
            s_depth = depth.CurrentValue;
            s_boolean = boolean.CurrentValue;

            double mm = Util.ToMm(doc);
            var ds = Style(doc);
            var te = TextEntity.Create(s_text, Plane.WorldXY, ds, false, 0, 0);
            var outline = te.CreateCurves(ds, false, 1.0, 0.0);
            double total = (s_depth + Overlap) / mm;
            var letters = te.CreatePolySurfaces(ds, total, 1.0, 0.0);
            if (outline == null || outline.Length == 0 || letters == null || letters.Length == 0)
            {
                RhinoApp.WriteLine("Не удалось построить текст шрифтом {0}.", s_font);
                return Result.Failure;
            }
            var center = CenterXY(outline);
            foreach (var c in outline) c.Transform(center);

            // Letters span Z [-depth, +overlap] for engraving, [-overlap, +depth] for embossing
            var box = BoundingBox.Empty;
            foreach (var b in letters) box.Union(b.GetBoundingBox(true));
            double zFrom = s_mode == 0 ? -s_depth / mm : -Overlap / mm;
            var lift = Transform.Translation(0, 0, zFrom - box.Min.Z);
            foreach (var b in letters)
            {
                b.Transform(center);
                b.Transform(lift);
            }

            // Placement on the object
            var gp = new Placer();
            gp.Target = target;
            gp.Outline = outline;
            var mesh = target as Mesh;
            if (mesh != null) gp.Constrain(mesh, false);
            else gp.Constrain((Brep)target, -1, -1, false);
            var rotation = new OptionDouble(s_rotation, -360, 360);
            Plane frame = Plane.Unset;
            while (true)
            {
                gp.ClearCommandOptions();
                gp.SetCommandPrompt("Точка на объекте для центра текста");
                gp.AddOptionDouble("Rotation", ref rotation);
                var r = gp.Get();
                s_rotation = rotation.CurrentValue;
                if (r == GetResult.Option) continue;
                if (r != GetResult.Point) return gp.CommandResult();
                var view = doc.Views.ActiveView;
                var xHint = view != null ? view.ActiveViewport.CameraX : Vector3d.XAxis;
                if (!Util.SurfaceFrame(target, gp.Point(), xHint, out frame)) return Result.Failure;
                frame.Rotate(RhinoMath.ToRadians(s_rotation), frame.ZAxis);
                break;
            }

            var place = Transform.PlaneToPlane(Plane.WorldXY, frame);
            foreach (var b in letters) b.Transform(place);

            return Finish(doc, obj, target, letters);
        }

        static Result Finish(RhinoDoc doc, RhinoObject obj, GeometryBase target, Brep[] letters)
        {
            if (s_boolean && Combine(doc, obj, target, letters))
            {
                doc.Views.Redraw();
                return Result.Success;
            }
            if (s_boolean) RhinoApp.WriteLine("Булева операция не удалась, буквы добавлены отдельными телами.");

            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = obj.Attributes.LayerIndex;
            var ids = letters.Select(b => doc.Objects.AddBrep(b, attr)).ToList();
            int group = doc.Groups.Add(ids);
            RhinoApp.WriteLine("Текст \"{0}\" добавлен ({1} букв, группа {2}).", s_text, ids.Count, group);
            doc.Views.Redraw();
            return Result.Success;
        }

        // Letters on WorldXY centered at the origin; Z spans [-depth, +overlap] (engrave) or [-overlap, +depth] (emboss)
        static Brep[] Letters(RhinoDoc doc)
        {
            double mm = Util.ToMm(doc);
            var ds = Style(doc);
            var te = TextEntity.Create(s_text, Plane.WorldXY, ds, false, 0, 0);
            var outline = te.CreateCurves(ds, false, 1.0, 0.0);
            var letters = te.CreatePolySurfaces(ds, (s_depth + Overlap) / mm, 1.0, 0.0);
            if (outline == null || outline.Length == 0 || letters == null || letters.Length == 0) return null;
            var center = CenterXY(outline);
            var box = BoundingBox.Empty;
            foreach (var b in letters) box.Union(b.GetBoundingBox(true));
            double zFrom = s_mode == 0 ? -s_depth / mm : -Overlap / mm;
            var lift = Transform.Translation(0, 0, zFrom - box.Min.Z);
            foreach (var b in letters)
            {
                b.Transform(center);
                b.Transform(lift);
            }
            return letters;
        }

        internal static void PickFont()
        {
            var gs = new GetString();
            gs.SetCommandPrompt("Имя шрифта");
            gs.SetDefaultString(s_font);
            if (gs.GetLiteralString() != GetResult.String) return;
            string name = gs.StringResult().Trim();
            var match = Rhino.DocObjects.Font.AvailableFontFaceNames()
                .FirstOrDefault(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                match = Rhino.DocObjects.Font.AvailableFontFaceNames()
                    .FirstOrDefault(f => f.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            if (match == null) RhinoApp.WriteLine("Шрифт \"{0}\" не найден.", name);
            else s_font = match;
        }

        // Engrave = difference, emboss = union; works on breps and meshes
        internal static bool Combine(RhinoDoc doc, RhinoObject obj, GeometryBase target, Brep[] letters)
        {
            double tol = doc.ModelAbsoluteTolerance;
            if (obj.Geometry is SubD) return false; // replacing would turn the SubD into a polysurface
            var brep = target as Brep;
            if (brep != null)
            {
                Brep[] res = s_mode == 0
                    ? Brep.CreateBooleanDifference(new[] { brep }, letters, tol)
                    : Brep.CreateBooleanUnion(letters.Concat(new[] { brep }), tol);
                if (res == null || res.Length == 0) return false;
                doc.Objects.Replace(obj.Id, res[0]);
                for (int i = 1; i < res.Length; i++) doc.Objects.AddBrep(res[i], obj.Attributes);
                return true;
            }

            var mesh = (Mesh)target;
            var mp = MeshingParameters.QualityRenderMesh;
            var letterMeshes = new List<Mesh>();
            foreach (var b in letters) letterMeshes.AddRange(Mesh.CreateFromBrep(b, mp) ?? new Mesh[0]);
            Mesh[] meshes = s_mode == 0
                ? Mesh.CreateBooleanDifference(new[] { mesh }, letterMeshes)
                : Mesh.CreateBooleanUnion(letterMeshes.Concat(new[] { mesh }));
            if (meshes == null || meshes.Length == 0) return false;
            doc.Objects.Replace(obj.Id, meshes[0]);
            for (int i = 1; i < meshes.Length; i++) doc.Objects.AddMesh(meshes[i], obj.Attributes);
            return true;
        }
    }
}
