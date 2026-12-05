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
    // Twisted rope (cord) of N strands along a curve; on closed curves the twist joins seamlessly
    [Guid("5a58fceb-862c-4d90-b4d6-852498c4c71b")]
    public class GP_RopeBuilder : GoldCommand
    {
        static int s_strands = 3;
        static double s_diameter = 1.5;
        static double s_pitch = 4.0;
        static bool s_leftTwist = false;
        static bool s_core = true; // fills the channel between strands, so the rope is solid inside

        public override string EnglishName { get { return "GP_RopeBuilder"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var strands = new OptionInteger(s_strands, 2, 12);
            var diameter = new OptionDouble(s_diameter, 0.1, 50);
            var pitch = new OptionDouble(s_pitch, 0.1, 500);
            var twist = new OptionToggle(s_leftTwist, "Right", "Left");
            var core = new OptionToggle(s_core, "No", "Yes");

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
                go.SetCommandPrompt("Выберите кривые для жгута");
                go.AddOptionInteger("Strands", ref strands);
                go.AddOptionDouble("Diameter", ref diameter);
                go.AddOptionDouble("Pitch", ref pitch);
                go.AddOptionToggle("Twist", ref twist);
                go.AddOptionToggle("Core", ref core);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }
            s_strands = strands.CurrentValue;
            s_diameter = diameter.CurrentValue;
            s_pitch = pitch.CurrentValue;
            s_leftTwist = twist.CurrentValue;
            s_core = core.CurrentValue;

            if (mode == RunMode.Interactive)
            {
                var refs = new List<LiveRef>();
                for (int i = 0; i < go.ObjectCount; i++) refs.Add(LiveRef.From(go.Object(i)));
                Func<List<Curve>> livePaths = () => refs.Select(r => r.Curve(doc)).Where(c => c != null).ToList();
                var w = new GoldWindow("жгут", "Витой жгут");
                w.Section("Пряди");
                var fN = w.Number("Количество прядей", s_strands, 2, 12, 0, 1, 2, 8);
                var fD = w.Number("Диаметр жгута, мм", s_diameter, 0.1, 50, 2, 0.1, 0.3, 5);
                var fP = w.Number("Шаг витка, мм", s_pitch, 0.1, 500, 2, 0.1, 0.5, 15);
                w.Section("Навивка");
                var fDir = w.Pills("Направление", new[] { "Правая", "Левая" }, s_leftTwist ? 1 : 0);
                var fCore = w.Toggle("Центральная жила (заполняет середину)", s_core);
                Action pull = () =>
                {
                    s_strands = fN.Int; s_diameter = fD.Value; s_pitch = fP.Value; s_leftTwist = fDir.Index == 1; s_core = fCore.Value;
                };
                w.OnInfo(() => { pull(); return string.Format("Кривых: {0}. Прядей: {1}. Пряди сливаются в одно тело, концы срезаются ровно; на замкнутой кривой витки сходятся без шва.", refs.Count, s_strands); });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    foreach (var path in livePaths())
                        foreach (var st in Strands(doc, path))
                        {
                            var m = Mesh.CreateFromCurvePipe(st.Item1, st.Item2, 8, 0, path.IsClosed ? MeshPipeCapStyle.None : MeshPipeCapStyle.Dome, false, null);
                            if (m != null) set.Metal.Add(m);
                        }
                    return set;
                });
                return w.RunLive(doc, () => { pull(); return MakeAll(doc, livePaths()); });
            }

            var picked = new List<Curve>();
            for (int i = 0; i < go.ObjectCount; i++) { var c = go.Object(i).Curve(); if (c != null) picked.Add(c.DuplicateCurve()); }
            return MakeAll(doc, picked);
        }

        Result MakeAll(RhinoDoc doc, List<Curve> paths)
        {
            int made = 0;
            for (int i = 0; i < paths.Count; i++)
            {
                var ids = Build(doc, paths[i]);
                if (ids.Count == 0)
                {
                    RhinoApp.WriteLine("Жгут по кривой {0} не построился.", i + 1);
                    continue;
                }
                doc.Groups.Add(ids);
                made++;
            }
            doc.Views.Redraw();
            return made > 0 ? Result.Success : Result.Failure;
        }

        // One solid rope: strands and core fused, open ends cut flat across the path and capped
        List<Guid> Build(RhinoDoc doc, Curve path)
        {
            double tol = doc.ModelAbsoluteTolerance;
            bool closed = path.IsClosed;
            var pieces = new List<Brep>();
            foreach (var st in Strands(doc, path))
            {
                var pipe = Pipe(st.Item1, st.Item2, closed, tol, doc.ModelAngleToleranceRadians);
                if (pipe != null) pieces.Add(pipe);
            }
            if (pieces.Count == 0) return new List<Guid>();

            var rope = pieces.Count > 1 ? Brep.CreateBooleanUnion(pieces, tol) : pieces.ToArray();
            if (rope == null || rope.Length == 0)
            {
                RhinoApp.WriteLine("Пряди не слились в одно тело — оставляю их отдельными (сгруппированы).");
                rope = pieces.ToArray();
            }
            else if (rope.Length > 1)
            {
                // Union of twisted strands can leave thin slivers where three strands meet; they are not part of the rope
                Func<Brep, double> volume = b => { var v = VolumeMassProperties.Compute(b); return v != null ? Math.Abs(v.Volume) : 0; };
                double biggest = rope.Max(volume);
                rope = rope.Where(b => volume(b) >= biggest * 0.02).ToArray();
            }
            if (!closed) rope = rope.Select(b => CutEnds(b, path, tol)).ToArray();

            var ids = new List<Guid>();
            foreach (var b in rope) ids.Add(doc.Objects.AddBrep(b));
            return ids;
        }

        // Closed solid pipe. A pipe along a closed rail stays open where the rail starts and ends,
        // so closed rails are piped in two halves and the halves joined.
        static Brep Pipe(Curve rail, double radius, bool closed, double tol, double angTol)
        {
            if (!closed)
            {
                var open = Brep.CreatePipe(rail, radius, false, PipeCapMode.Round, true, tol, angTol);
                return open != null && open.Length > 0 ? open[0] : null;
            }
            var halves = rail.Split(new[] { rail.Domain.Min, rail.Domain.Mid });
            if (halves == null || halves.Length != 2) return null;
            var parts = new List<Brep>();
            foreach (var h in halves)
            {
                var p = Brep.CreatePipe(h, radius, false, PipeCapMode.None, false, tol, angTol);
                if (p == null || p.Length == 0) return null;
                parts.AddRange(p);
            }
            var joined = Brep.JoinBreps(parts, tol);
            return joined != null && joined.Length == 1 ? joined[0] : null;
        }

        // Removes the round strand caps beyond both path ends: flat end faces across the path, capped shut
        static Brep CutEnds(Brep brep, Curve path, double tol)
        {
            var ends = new[]
            {
                new Plane(path.PointAtStart, -path.TangentAtStart),
                new Plane(path.PointAtEnd, path.TangentAtEnd)
            };
            var result = brep;
            foreach (var plane in ends)
            {
                // Brep.Trim drops the part in front of the plane (on the side its normal points to)
                var kept = result.Trim(plane, tol);
                if (kept == null || kept.Length != 1) return brep;
                var capped = kept[0].CapPlanarHoles(tol);
                if (capped == null || !capped.IsSolid) return brep;
                result = capped;
            }
            if (result.SolidOrientation == BrepSolidOrientation.Inward) result.Flip();
            return result;
        }

        // Strand rails (and the core) with their pipe radius
        static List<Tuple<Curve, double>> Strands(RhinoDoc doc, Curve path)
        {
            var result = new List<Tuple<Curve, double>>();
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            int n = s_strands;
            double L = path.GetLength();
            bool closed = path.IsClosed;

            // Strand radius so that n strands around the center fit the requested diameter
            double sinA = Math.Sin(Math.PI / n);
            double r = s_diameter / 2 / mm / (1 + 1 / sinA);
            double rc = r / sinA * 0.92; // slight overlap so the strands fuse when cast

            double p = s_pitch / mm;
            if (closed) p = L / Math.Max(1, Math.Round(L / p)); // whole number of turns on closed curves
            double dir = s_leftTwist ? -1 : 1;

            int m = (int)Math.Min(4000, Math.Max(64, L / p * 32));
            var lengths = new List<double>();
            var parms = new List<double>();
            for (int i = 0; i <= m; i++)
            {
                double s = L * i / m;
                double t;
                if (!path.LengthParameter(s, out t)) t = i == 0 ? path.Domain.Min : path.Domain.Max;
                lengths.Add(s);
                parms.Add(t);
            }
            var frames = path.GetPerpendicularFrames(parms);
            if (frames == null || frames.Length != parms.Count) return result;

            // On closed curves the perpendicular frames drift; spread the end-to-start mismatch over the length
            double mismatch = 0;
            if (closed)
            {
                var a = frames[frames.Length - 1];
                var b = frames[0];
                mismatch = Math.Atan2(Vector3d.CrossProduct(a.XAxis, b.XAxis) * a.ZAxis, a.XAxis * b.XAxis);
            }

            int count = closed ? m : m + 1;
            for (int k = 0; k < n; k++)
            {
                var pts = new List<Point3d>();
                for (int i = 0; i < count; i++)
                {
                    double s = lengths[i];
                    double th = dir * 2 * Math.PI * s / p + 2 * Math.PI * k / n + mismatch * s / L;
                    var f = frames[i];
                    pts.Add(f.Origin + rc * (Math.Cos(th) * f.XAxis + Math.Sin(th) * f.YAxis));
                }
                var rail = Util.Interpolate(pts, closed);
                if (rail != null) result.Add(Tuple.Create(rail, r));
            }
            // Core reaches half a strand radius into the strands, so it fuses with them and fills the middle
            if (s_core) result.Add(Tuple.Create(path, rc - r * 0.5));
            return result;
        }

    }
}
