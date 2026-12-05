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
    static class SmartCurve
    {
        static bool s_closed = false;

        public static Curve Build(List<Point3d> pts, bool closed, double tol)
        {
            var clean = new List<Point3d>();
            foreach (var p in pts)
                if (clean.Count == 0 || clean[clean.Count - 1].DistanceTo(p) > tol) clean.Add(p);
            if (clean.Count < 2) return null;
            if (clean.Count == 2) return new LineCurve(clean[0], clean[1]);
            return Util.Interpolate(clean, closed);
        }

        // Resample the curve, pull every sample onto the object and refit a smooth curve through them
        public static Curve PullTo(Curve crv, GeometryBase target, bool closed, double mm, double tol)
        {
            int n = Math.Max(16, Math.Min(400, (int)(crv.GetLength() * mm / 0.3)));
            var pts = new List<Point3d>();
            foreach (var t in crv.DivideByCount(n, true))
                pts.Add(Util.ClosestPoint(target, crv.PointAt(t)));
            if (closed && pts.Count > 1 && pts[0].DistanceTo(pts[pts.Count - 1]) < tol) pts.RemoveAt(pts.Count - 1);
            var dense = Build(pts, closed, tol);
            if (dense == null) return crv;
            var fit = dense.Fit(3, tol, RhinoMath.ToRadians(1.0));
            return fit ?? dense;
        }

        class Getter : GetPoint
        {
            public List<Point3d> Points = new List<Point3d>();
            public bool Closed;
            public double Tol;

            protected override void OnDynamicDraw(GetPointDrawEventArgs e)
            {
                var pts = new List<Point3d>(Points);
                pts.Add(e.CurrentPoint);
                var c = Build(pts, Closed, Tol);
                if (c != null) e.Display.DrawCurve(c, System.Drawing.Color.DeepSkyBlue, 2);
                foreach (var p in Points) e.Display.DrawPoint(p, System.Drawing.Color.DeepSkyBlue);
                base.OnDynamicDraw(e);
            }
        }

        public static Result Run(RhinoDoc doc, bool askObject)
        {
            double tol = doc.ModelAbsoluteTolerance;
            double mm = Util.ToMm(doc);
            GeometryBase target = null;
            var closed = new OptionToggle(s_closed, "No", "Yes");
            var gp = new Getter();
            gp.Tol = tol;

            while (true)
            {
                if (askObject && target == null)
                {
                    ObjRef objRef;
                    var rc = RhinoGet.GetOneObject("Выберите объект, по которому рисовать кривую", false,
                        ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD, out objRef);
                    if (rc != Result.Success) return rc;
                    target = Util.SnapTarget(objRef.Object());
                    doc.Objects.UnselectAll();
                    if (target == null) return Result.Failure;
                    var mesh = target as Mesh;
                    if (mesh != null) gp.Constrain(mesh, false);
                    else gp.Constrain((Brep)target, -1, -1, false);
                }

                gp.ClearCommandOptions();
                gp.SetCommandPrompt(gp.Points.Count < 2
                    ? "Точка кривой"
                    : "Следующая точка (Enter = готово)");
                gp.AcceptNothing(gp.Points.Count >= 2);
                gp.Closed = closed.CurrentValue;
                gp.AddOptionToggle("Closed", ref closed);
                int optUndo = gp.Points.Count > 0 ? gp.AddOption("Undo") : -1;
                int optObject = !askObject ? gp.AddOption("OnObject") : -1;
                var r = gp.Get();

                if (r == GetResult.Point)
                {
                    gp.Points.Add(gp.Point());
                    continue;
                }
                if (r == GetResult.Option)
                {
                    int idx = gp.Option().Index;
                    if (idx == optUndo) gp.Points.RemoveAt(gp.Points.Count - 1);
                    else if (idx == optObject) askObject = true;
                    continue;
                }
                if (r != GetResult.Nothing) return gp.CommandResult();
                break;
            }

            s_closed = closed.CurrentValue;
            var crv = Build(gp.Points, s_closed, tol);
            if (crv == null) return Result.Failure;
            if (target != null) crv = PullTo(crv, target, s_closed, mm, tol);
            doc.Objects.AddCurve(crv);
            RhinoApp.WriteLine("Длина кривой: {0:0.###} мм", crv.GetLength() * mm);
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Smooth interpolated curve with live preview; Undo removes the last point
    [Guid("cbe7f84a-aeb4-4d1e-8601-1006bf6cf33f")]
    public class GP_SmartCurve : GoldCommand
    {
        public override string EnglishName { get { return "GP_SmartCurve"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            return SmartCurve.Run(doc, false);
        }
    }

    // Same curve, but snapped to a surface, polysurface, SubD or mesh and pulled onto it
    [Guid("6e6f6e5d-654b-4fe0-9280-98d90d76fc82")]
    public class GP_SmartCurveOnObject : GoldCommand
    {
        public override string EnglishName { get { return "GP_SmartCurveOnObject"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            return SmartCurve.Run(doc, true);
        }
    }
}
