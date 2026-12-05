using System;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    // Ring size circle plus a straight line of its length (the blank for a band).
    // With Thickness > 0 the line is the neutral-axis length pi*(d + t), i.e. the real strip length before bending.
    [Guid("8a3320b5-6737-4eb5-a5df-aa53aacdda76")]
    public class GP_RingBlank : GoldCommand
    {
        static int s_system = 0;
        static double s_size = 17.0;
        static double s_thickness = 0.0;

        public override string EnglishName { get { return "GP_RingBlank"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            var size = new OptionDouble(s_size, 0, 100);
            var thick = new OptionDouble(s_thickness, 0, 20);
            var gp = new GetPoint();
            Plane plane = Util.ActiveCPlane(doc);
            double d; // inner diameter, model units
            Curve existing = null;

            if (mode == RunMode.Interactive)
            {
                // Window: size and metal thickness; the circle and the straight blank are shown while choosing
                var p0 = plane;
                var w = new GoldWindow("заготовка шинки", "Заготовка шинки");
                w.Section("Размер кольца");
                var sys = w.Pills("Система", RingSizes.Systems, s_system);
                var sz = w.Number("Размер", s_size, 0, 100, 2, 0.25, 10, 80);
                w.Section("Металл");
                var th = w.Number("Толщина шинки, мм", s_thickness, 0, 20, 2, 0.1, 0, 3);
                w.Note("С толщиной длина считается по средней линии: π × (диаметр + толщина) — это длина полосы до сгибания.");
                Func<double> dia = () => RingSizes.DiameterFromSize(sys.Index, sz.Value);
                w.OnInfo(() => string.Format("Ø {0:0.00} мм • окружность {1:0.00} мм • заготовка {2:0.00} мм",
                    dia(), dia() * Math.PI, Math.PI * (dia() + th.Value)));
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    double di = dia() / mm, tt = th.Value / mm, bl = Math.PI * (di + tt);
                    set.Curves.Add(new ArcCurve(new Circle(p0, di / 2)));
                    var midp = p0.Origin - p0.YAxis * (di / 2 + tt + 3 / mm);
                    set.Curves.Add(new LineCurve(midp - p0.XAxis * bl / 2, midp + p0.XAxis * bl / 2));
                    set.Dots.Add(new TextDot(string.Format("{0:0.00} мм", bl * mm), midp));
                    return set;
                });
                if (!w.Run(doc)) return Result.Cancel;
                s_system = sys.Index;
                size = new OptionDouble(sz.Value, 0, 100);
                thick = new OptionDouble(th.Value, 0, 20);
                gp.SetCommandPrompt("Центр кольца (Enter = начало CPlane)");
                gp.AcceptNothing(true);
                var rr = gp.Get();
                if (rr == GetResult.Point) plane.Origin = gp.Point();
                else if (rr != GetResult.Nothing) return gp.CommandResult();
            }

            while (mode != RunMode.Interactive)
            {
                gp.ClearCommandOptions();
                d = RingSizes.DiameterFromSize(s_system, size.CurrentValue);
                gp.SetCommandPrompt(string.Format("Центр кольца (Enter = начало CPlane). {0}", RingSizes.Describe(d)));
                gp.AcceptNothing(true);
                gp.AddOptionList("System", RingSizes.Systems, s_system);
                gp.AddOptionDouble("Size", ref size);
                gp.AddOptionDouble("Thickness", ref thick);
                int optCurve = gp.AddOption("FromCurve");
                var r = gp.Get();
                if (r == GetResult.Option)
                {
                    if (gp.Option().EnglishName == "System") s_system = gp.Option().CurrentListOptionIndex;
                    if (gp.Option().Index != optCurve) continue;
                    ObjRef objRef;
                    var rc = RhinoGet.GetOneObject("Выберите окружность или кривую кольца", false,
                        ObjectType.Curve | ObjectType.EdgeFilter, out objRef);
                    if (rc != Result.Success) return rc;
                    existing = objRef.Curve();
                    break;
                }
                if (r == GetResult.Point) plane.Origin = gp.Point();
                else if (r != GetResult.Nothing) return gp.CommandResult();
                break;
            }
            s_size = size.CurrentValue;
            s_thickness = thick.CurrentValue;

            double t = s_thickness / mm;
            if (existing != null)
            {
                // Line goes under the curve's center, in the active CPlane directions
                d = existing.GetLength() / Math.PI;
                plane.Origin = existing.GetBoundingBox(true).Center;
            }
            else
            {
                d = RingSizes.DiameterFromSize(s_system, s_size) / mm;
                doc.Objects.AddCircle(new Circle(plane, d / 2));
            }

            double inner = Math.PI * d;
            double blank = Math.PI * (d + t);
            var mid = plane.Origin - plane.YAxis * (d / 2 + t + 3 / mm);
            var a = mid - plane.XAxis * blank / 2;
            var b = mid + plane.XAxis * blank / 2;
            doc.Objects.AddLine(a, b);
            doc.Objects.AddTextDot(string.Format("{0:0.##} мм", blank * mm), mid);

            RhinoApp.WriteLine(RingSizes.Describe(d * mm));
            if (t > 0)
                RhinoApp.WriteLine(string.Format("Внутренняя длина {0:0.##} мм. Заготовка при толщине {1:0.##} мм: {2:0.##} мм (по средней линии).",
                    inner * mm, s_thickness, blank * mm));
            else
                RhinoApp.WriteLine("Длина окружности: {0:0.##} мм", inner * mm);
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
