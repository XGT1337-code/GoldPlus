using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    // Parametric ring shank whose side shoulders rise up (cathedral) toward an open top for the head.
    // Ring lies in the Front plane (world XZ, finger axis = Y), top at +Z, like most jewelry setups.
    // The shank is rebuilt live while options change; Enter keeps it, Esc removes it.
    [Guid("801a99ad-3338-424a-8d7d-6fadeb1bae60")]
    public class GP_SideCathedralRing : GoldCommand
    {
        static int s_system = 0;
        static double s_size = 17.0;
        static double s_widthBottom = 2.0;
        static double s_widthTop = 2.6;
        static double s_thickBottom = 1.5;
        static double s_thickTop = 1.8;
        static double s_rise = 2.5;
        static double s_span = 55;
        static double s_gap = 30;

        const int Sections = 72;
        const int ProfilePoints = 24;

        public override string EnglishName { get { return "GP_SideCathedralRing"; } }

        static double Smooth(double k)
        {
            k = Math.Max(0, Math.Min(1, k));
            return k * k * (3 - 2 * k);
        }

        // Rounded-rectangle (superellipse) section at angle phi from the bottom of the ring
        static Curve Section(double R, double phi, double mm)
        {
            double s = (1 - Math.Cos(phi)) / 2;
            double end = Math.PI - RhinoMath.ToRadians(s_gap) / 2;
            double span = RhinoMath.ToRadians(Math.Max(s_span, 1));
            double rise = s_rise * Smooth(1 - (end - Math.Abs(phi)) / span);
            double t = (s_thickBottom + (s_thickTop - s_thickBottom) * s + rise) / mm;
            double w = (s_widthBottom + (s_widthTop - s_widthBottom) * s) / mm;

            var radial = new Vector3d(Math.Sin(phi), 0, -Math.Cos(phi));
            var c = Point3d.Origin + radial * (R + t / 2);
            var pts = new List<Point3d>();
            for (int i = 0; i < ProfilePoints; i++)
            {
                double a = 2 * Math.PI * i / ProfilePoints;
                double ca = Math.Cos(a), sa = Math.Sin(a);
                double u = Math.Sign(ca) * Math.Sqrt(Math.Abs(ca)) * t / 2;
                double v = Math.Sign(sa) * Math.Sqrt(Math.Abs(sa)) * w / 2;
                pts.Add(c + radial * u + Vector3d.YAxis * v);
            }
            return Util.Interpolate(pts, true);
        }

        static Brep Build(double mm, double tol)
        {
            double R = RingSizes.DiameterFromSize(s_system, s_size) / 2 / mm;
            bool closed = s_gap <= 0;
            double end = Math.PI - RhinoMath.ToRadians(Math.Max(s_gap, 0)) / 2;
            var sections = new List<Curve>();
            int n = closed ? Sections : Sections + 1;
            for (int i = 0; i < n; i++)
            {
                double phi = closed ? 2 * Math.PI * i / Sections : -end + 2 * end * i / Sections;
                sections.Add(Section(R, phi, mm));
            }
            var loft = Brep.CreateFromLoft(sections, Point3d.Unset, Point3d.Unset, LoftType.Normal, closed);
            if (loft == null || loft.Length == 0) return null;
            var brep = loft[0];
            if (!closed)
            {
                var capped = brep.CapPlanarHoles(tol);
                if (capped != null) brep = capped;
            }
            if (brep.SolidOrientation == BrepSolidOrientation.Inward) brep.Flip();
            return brep;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var size = new OptionDouble(s_size, 0, 100);
            var wB = new OptionDouble(s_widthBottom, 0.3, 30);
            var wT = new OptionDouble(s_widthTop, 0.3, 30);
            var tB = new OptionDouble(s_thickBottom, 0.3, 20);
            var tT = new OptionDouble(s_thickTop, 0.3, 20);
            var rise = new OptionDouble(s_rise, 0, 30);
            var span = new OptionDouble(s_span, 1, 170);
            var gap = new OptionDouble(s_gap, 0, 120);

            if (mode == RunMode.Interactive)
            {
                // Window with sliders; the shank is rebuilt in the viewport on every change
                var w = new GoldWindow("кафедрал", "Шинка «кафедрал»");
                w.Section("Размер кольца");
                var sys = w.Pills("Система", RingSizes.Systems, s_system);
                var fSize = w.Number("Размер", s_size, 0, 100, 2, 0.25, 10, 80);
                w.Section("Шинка, мм");
                var fWB = w.Number("Ширина внизу", s_widthBottom, 0.3, 30, 2, 0.1, 1, 6);
                var fWT = w.Number("Ширина вверху", s_widthTop, 0.3, 30, 2, 0.1, 1, 6);
                var fTB = w.Number("Толщина внизу", s_thickBottom, 0.3, 20, 2, 0.1, 0.8, 4);
                var fTT = w.Number("Толщина вверху", s_thickTop, 0.3, 20, 2, 0.1, 0.8, 4);
                w.Section("Плечи (кафедрал)");
                var fRise = w.Number("Подъём плеч, мм", s_rise, 0, 30, 2, 0.1, 0, 8);
                var fSpan = w.Number("Длина подъёма, °", s_span, 1, 170, 0, 1, 10, 120);
                var fGap = w.Number("Разрыв сверху под касту, °", s_gap, 0, 120, 0, 1, 0, 90);
                Action pull = () =>
                {
                    s_system = sys.Index; s_size = fSize.Value; s_widthBottom = fWB.Value; s_widthTop = fWT.Value;
                    s_thickBottom = fTB.Value; s_thickTop = fTT.Value; s_rise = fRise.Value; s_span = fSpan.Value; s_gap = fGap.Value;
                };
                w.OnInfo(() =>
                {
                    pull();
                    return RingSizes.Describe(RingSizes.DiameterFromSize(s_system, s_size)) + "\nКольцо в виде Front (ось пальца — Y), верх по +Z.";
                });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    var b = Build(mm, tol);
                    if (b != null) set.Breps.Add(b);
                    return set;
                });
                return w.RunLive(doc, () =>
                {
                    pull();
                    var made = Build(mm, tol);
                    if (made == null)
                    {
                        RhinoApp.WriteLine("Шинка не построилась, проверьте параметры.");
                        return Result.Failure;
                    }
                    doc.Objects.AddBrep(made);
                    doc.Views.Redraw();
                    return Result.Success;
                });
            }

            Guid id = Guid.Empty;
            while (true)
            {
                s_size = size.CurrentValue;
                s_widthBottom = wB.CurrentValue;
                s_widthTop = wT.CurrentValue;
                s_thickBottom = tB.CurrentValue;
                s_thickTop = tT.CurrentValue;
                s_rise = rise.CurrentValue;
                s_span = span.CurrentValue;
                s_gap = gap.CurrentValue;

                var brep = Build(mm, tol);
                if (brep == null) RhinoApp.WriteLine("Шинка не построилась, проверьте параметры.");
                else if (id == Guid.Empty) id = doc.Objects.AddBrep(brep);
                else doc.Objects.Replace(id, brep);
                doc.Views.Redraw();

                var gopt = new GetOption();
                gopt.SetCommandPrompt(string.Format("Шинка: {0} (Enter = готово)",
                    RingSizes.Describe(RingSizes.DiameterFromSize(s_system, s_size))));
                gopt.AcceptNothing(true);
                gopt.AddOptionList("System", RingSizes.Systems, s_system);
                gopt.AddOptionDouble("Size", ref size);
                gopt.AddOptionDouble("WidthBottom", ref wB);
                gopt.AddOptionDouble("WidthTop", ref wT);
                gopt.AddOptionDouble("ThickBottom", ref tB);
                gopt.AddOptionDouble("ThickTop", ref tT);
                gopt.AddOptionDouble("Rise", ref rise);
                gopt.AddOptionDouble("RiseSpan", ref span);
                gopt.AddOptionDouble("TopGap", ref gap);
                var r = gopt.Get();
                if (r == GetResult.Option)
                {
                    if (gopt.Option().EnglishName == "System") s_system = gopt.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r == GetResult.Nothing) break;
                if (id != Guid.Empty) doc.Objects.Delete(id, true);
                doc.Views.Redraw();
                return Result.Cancel;
            }
            return id != Guid.Empty ? Result.Success : Result.Failure;
        }
    }
}
