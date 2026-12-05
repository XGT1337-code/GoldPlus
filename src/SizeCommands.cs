using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Geometry.Morphs;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    static class RingSizes
    {
        public static readonly string[] Systems = { "RU", "EU", "US" };

        // RU = inner diameter, EU = inner circumference, US: d = 11.63 + 0.8128 * size
        public static double DiameterFromSize(int system, double size)
        {
            switch (system)
            {
                case 0: return size;
                case 1: return size / Math.PI;
                default: return 11.63 + 0.8128 * size;
            }
        }

        public static string Describe(double diameterMm)
        {
            return string.Format("Ø {0:0.00} мм | RU {0:0.0} | EU {1:0.0} | US {2:0.00}",
                diameterMm, diameterMm * Math.PI, (diameterMm - 11.63) / 0.8128);
        }
    }

    // Circle of the given ring size on the active CPlane
    [Guid("9924f74f-eb8b-48f1-938a-d18ae90fac66")]
    public class GP_RingSize : GoldCommand
    {
        static int s_system = 0;
        static double s_size = 17.0;

        public override string EnglishName { get { return "GP_RingSize"; } }

        static readonly double[][] SliderRanges = { new[] { 14.0, 24.0 }, new[] { 44.0, 76.0 }, new[] { 3.0, 14.0 } };

        // Window: system pills, size slider; the circle is shown at the CPlane origin while you choose
        internal static bool Window(RhinoDoc doc, ref int system, ref double size, out Plane plane)
        {
            plane = Util.ActiveCPlane(doc);
            var p0 = plane;
            var w = new GoldWindow("размер кольца", "Размер кольца");
            w.Section("Система размеров");
            var sys = w.Pills("Система", RingSizes.Systems, system);
            w.Section("Размер");
            var sz = w.Number("Размер", size, 0, 100, 2, 0.25, SliderRanges[system][0], SliderRanges[system][1]);
            int last = system;
            sys.Changed += () =>
            {
                // Same ring in the new system: keep the diameter, show it as the new system's number
                double d = RingSizes.DiameterFromSize(last, sz.Value);
                last = sys.Index;
                sz.Range(SliderRanges[last][0], SliderRanges[last][1]);
                sz.Value = Math.Round((last == 0 ? d : last == 1 ? d * Math.PI : (d - 11.63) / 0.8128) * 100) / 100;
            };
            w.OnInfo(() =>
            {
                double d = RingSizes.DiameterFromSize(sys.Index, sz.Value);
                return string.Format("Внутренний диаметр {0:0.00} мм, длина окружности {1:0.00} мм\nRU {0:0.0}   EU {1:0.0}   US {2:0.00}",
                    d, d * Math.PI, (d - 11.63) / 0.8128);
            });
            w.OnPreview(() =>
            {
                var set = new PreviewSet();
                double r = RingSizes.DiameterFromSize(sys.Index, sz.Value) / 2 / Util.ToMm(doc);
                set.Curves.Add(new ArcCurve(new Circle(p0, r)));
                set.Dots.Add(new TextDot(string.Format("Ø {0:0.00}", r * 2 * Util.ToMm(doc)), p0.Origin));
                return set;
            });
            if (!w.Run(doc)) return false;
            system = sys.Index;
            size = sz.Value;
            return true;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (mode == RunMode.Interactive)
            {
                Plane pl;
                if (!Window(doc, ref s_system, ref s_size, out pl)) return Result.Cancel;
                var gpc = new GetPoint();
                gpc.SetCommandPrompt("Центр кольца (Enter = начало CPlane)");
                gpc.AcceptNothing(true);
                var rr = gpc.Get();
                if (rr == GetResult.Point) pl.Origin = gpc.Point();
                else if (rr != GetResult.Nothing) return gpc.CommandResult();
                double dd = RingSizes.DiameterFromSize(s_system, s_size) / Util.ToMm(doc);
                doc.Objects.AddCircle(new Circle(pl, dd / 2));
                doc.Views.Redraw();
                return Result.Success;
            }

            var size = new OptionDouble(s_size, 0.0, 100.0);
            var gp = new GetPoint();
            while (true)
            {
                gp.ClearCommandOptions();
                gp.SetCommandPrompt(string.Format("Центр кольца (Enter = начало CPlane). {0}",
                    RingSizes.Describe(RingSizes.DiameterFromSize(s_system, size.CurrentValue))));
                gp.AcceptNothing(true);
                gp.AddOptionList("System", RingSizes.Systems, s_system);
                gp.AddOptionDouble("Size", ref size);
                var r = gp.Get();
                if (r == GetResult.Option)
                {
                    if (gp.Option().EnglishName == "System") s_system = gp.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r != GetResult.Point && r != GetResult.Nothing) return gp.CommandResult();

                var plane = Util.ActiveCPlane(doc);
                if (r == GetResult.Point) plane.Origin = gp.Point();
                double d = RingSizes.DiameterFromSize(s_system, size.CurrentValue) / Util.ToMm(doc);
                doc.Objects.AddCircle(new Circle(plane, d / 2));
                s_size = size.CurrentValue;
                RhinoApp.WriteLine(RingSizes.Describe(d * Util.ToMm(doc)));
                doc.Views.Redraw();
                return Result.Success;
            }
        }
    }

    // Report the ring size of a selected inner curve
    [Guid("fd7d94b2-6e97-43a8-8d91-0428a98102c8")]
    public class GP_RingSizeOf : GoldCommand
    {
        public override string EnglishName { get { return "GP_RingSizeOf"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            ObjRef objRef;
            var rc = RhinoGet.GetOneObject("Выберите внутреннюю кривую кольца", false,
                ObjectType.Curve | ObjectType.EdgeFilter, out objRef);
            if (rc != Result.Success) return rc;
            var crv = objRef.Curve();
            if (crv == null) return Result.Failure;
            if (!crv.IsClosed) RhinoApp.WriteLine("Внимание: кривая не замкнута, размер считается по её длине.");
            double d = crv.GetLength() * Util.ToMm(doc) / Math.PI;
            RhinoApp.WriteLine(RingSizes.Describe(d));
            if (mode == RunMode.Interactive)
                ReportWindow.Show("размер кольца", "Размер кольца",
                    string.Format("Внутренний диаметр  {0,8:0.00} мм\nДлина окружности    {1,8:0.00} мм\n\nRU (диаметр)        {0,8:0.0}\nEU (окружность)     {1,8:0.0}\nUS                  {2,8:0.00}",
                        d, d * Math.PI, (d - 11.63) / 0.8128),
                    crv.IsClosed ? null : "Кривая не замкнута — размер посчитан по её длине.");
            return Result.Success;
        }
    }

    // Resize a bracelet (or ring band) along its inner curve, keeping the cross-section thickness.
    // Uses Flow from the current inner curve to a scaled (or picked) target curve; gems and blocks move rigidly.
    [Guid("7ffd34e5-97e4-4ea3-b127-7f874eeec18a")]
    public class GP_BraceletResizer : GoldCommand
    {
        static int s_input = 0;
        static bool s_rigidGems = true;

        public override string EnglishName { get { return "GP_BraceletResizer"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var go = new GetObject();
            go.SetCommandPrompt("Выберите все объекты браслета (металл, камни, крапана)");
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.GetMultiple(1, 0);
            if (go.CommandResult() != Result.Success) return go.CommandResult();
            var ids = new List<Guid>();
            for (int i = 0; i < go.ObjectCount; i++) ids.Add(go.Object(i).ObjectId);
            doc.Objects.UnselectAll();

            ObjRef curveRef;
            var rc = RhinoGet.GetOneObject("Выберите внутреннюю кривую (текущий размер)", false,
                ObjectType.Curve | ObjectType.EdgeFilter, out curveRef);
            if (rc != Result.Success) return rc;
            var curveA = curveRef.Curve();
            if (curveA == null) return Result.Failure;
            curveA = curveA.DuplicateCurve();

            double mm = Util.ToMm(doc);
            double lenA = curveA.GetLength();
            double tol = doc.ModelAbsoluteTolerance;

            Plane plane;
            if (!curveA.TryGetPlane(out plane, tol * 10))
            {
                Plane fit;
                var pts = new List<Point3d>();
                foreach (var t in curveA.DivideByCount(64, true)) pts.Add(curveA.PointAt(t));
                Plane.FitPlaneToPoints(pts, out fit);
                plane = fit;
            }
            var amp = curveA.IsClosed ? AreaMassProperties.Compute(curveA) : null;
            plane.Origin = amp != null ? amp.Centroid : curveA.GetBoundingBox(true).Center;

            // Target size
            string[] inputs = { "InnerLength", "Diameter", "Percent" };
            var rigid = new OptionToggle(s_rigidGems, "No", "Yes");
            Curve curveB = null;
            if (mode == RunMode.Interactive)
            {
                // Window: how to give the new size, the value, gems without distortion; the new inner curve is previewed
                var w = new GoldWindow("размер браслета", "Новый размер браслета");
                w.Section("Как задать новый размер");
                var input = w.Pills("Ввод", new[] { "Длина", "Диаметр", "Процент" }, s_input);
                w.Section("Значение");
                var value = w.Number("Новое значение", 0, 0.1, 1000, 2, 0.5);
                var keep = w.Toggle("Камни и крапана переносить без искажения", s_rigidGems);
                Func<int, double> current = i => i == 0 ? lenA * mm : i == 1 ? lenA * mm / Math.PI : 100.0;
                value.Value = current(s_input);
                value.Range(current(s_input) * 0.7, current(s_input) * 1.3);
                input.Changed += () => { value.Value = current(input.Index); value.Range(current(input.Index) * 0.7, current(input.Index) * 1.3); };
                Func<double> factor = () =>
                    input.Index == 0 ? value.Value / (lenA * mm) : input.Index == 1 ? value.Value * Math.PI / (lenA * mm) : value.Value / 100.0;
                w.OnInfo(() => string.Format("Сейчас: длина {0:0.00} мм, Ø {1:0.00} мм\nСтанет: длина {2:0.00} мм, Ø {3:0.00} мм (×{4:0.000})",
                    lenA * mm, lenA * mm / Math.PI, lenA * mm * factor(), lenA * mm * factor() / Math.PI, factor()));
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    var c = curveA.DuplicateCurve();
                    double f = factor();
                    c.Transform(Transform.Scale(plane, f, f, 1));
                    set.Curves.Add(c);
                    return set;
                });
                var planeL = plane;
                return w.RunLive(doc, () =>
                {
                    s_input = input.Index;
                    s_rigidGems = keep.Value;
                    double fk = factor();
                    var cb = curveA.DuplicateCurve();
                    cb.Transform(Transform.Scale(planeL, fk, fk, 1));
                    return Resize(doc, ids, curveA, cb, planeL, mm, tol);
                }, "ИЗМЕНИТЬ");
            }
            while (curveB == null)
            {
                var gn = new GetNumber();
                double current = s_input == 0 ? lenA * mm : s_input == 1 ? lenA * mm / Math.PI : 100.0;
                gn.SetCommandPrompt(string.Format("Новый размер. Сейчас: длина {0:0.##} мм, Ø {1:0.##} мм",
                    lenA * mm, lenA * mm / Math.PI));
                gn.SetDefaultNumber(current);
                gn.AddOptionList("Input", inputs, s_input);
                gn.AddOptionToggle("RigidGems", ref rigid);
                int optCurve = gn.AddOption("TargetCurve");
                var r = gn.Get();
                if (r == GetResult.Option)
                {
                    if (gn.Option().EnglishName == "Input") s_input = gn.Option().CurrentListOptionIndex;
                    if (gn.Option().Index != optCurve) continue;
                    ObjRef targetRef;
                    rc = RhinoGet.GetOneObject("Выберите целевую кривую (новый размер)", false,
                        ObjectType.Curve | ObjectType.EdgeFilter, out targetRef);
                    if (rc != Result.Success) return rc;
                    curveB = targetRef.Curve().DuplicateCurve();
                    break;
                }
                if (r != GetResult.Number) return gn.CommandResult();
                double v = gn.Number();
                if (v <= 0) continue;
                double f = s_input == 0 ? v / (lenA * mm) : s_input == 1 ? v * Math.PI / (lenA * mm) : v / 100.0;
                curveB = curveA.DuplicateCurve();
                curveB.Transform(Transform.Scale(plane, f, f, 1));
                break;
            }
            s_rigidGems = rigid.CurrentValue;
            return Resize(doc, ids, curveA, curveB, plane, mm, tol);
        }

        static Result Resize(RhinoDoc doc, List<Guid> ids, Curve curveA, Curve curveB, Plane plane, double mm, double tol)
        {
            var morph = new FlowSpaceMorph(curveA, curveB, false);
            morph.PreserveStructure = false;
            morph.QuickPreview = false;
            morph.Tolerance = tol;

            double eps = 0.5 / mm;
            int done = 0, failed = 0;
            foreach (var id in ids)
            {
                var obj = doc.Objects.FindId(id);
                if (obj == null) continue;
                if (s_rigidGems && Util.IsGemObject(doc, obj))
                {
                    var c = obj.Geometry.GetBoundingBox(true).Center;
                    var p0 = morph.MorphPoint(c);
                    var px = morph.MorphPoint(c + plane.XAxis * eps);
                    var py = morph.MorphPoint(c + plane.YAxis * eps);
                    var xf = Transform.PlaneToPlane(new Plane(c, plane.XAxis, plane.YAxis), new Plane(p0, px - p0, py - p0));
                    doc.Objects.Transform(id, xf, true);
                    done++;
                    continue;
                }
                var g = obj.Geometry.Duplicate();
                var ext = g as Extrusion;
                if (ext != null) g = ext.ToBrep(true);
                if (SpaceMorph.IsMorphable(g) && morph.Morph(g) && Util.ReplaceGeometry(doc, id, g)) done++;
                else failed++;
            }

            RhinoApp.WriteLine(string.Format("Готово: {0} объектов. Новая длина {1:0.##} мм (Ø {2:0.##} мм).{3}",
                done, curveB.GetLength() * mm, curveB.GetLength() * mm / Math.PI,
                failed > 0 ? string.Format(" Не удалось изменить: {0}.", failed) : ""));
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
