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
    // Maps space around a base curve onto a target curve; the "up" direction follows the object's surface normal
    class CurveOnObjectMorph : SpaceMorph
    {
        readonly Curve m_src, m_dst;
        readonly GeometryBase m_surface;
        readonly Vector3d m_up;
        readonly bool m_flip; // use the opposite side of the surface as "up"
        readonly double m_scale, m_dstLen;

        public CurveOnObjectMorph(Curve src, Curve dst, GeometryBase surface, Vector3d up, bool stretch, bool flipNormal = false)
        {
            m_src = src;
            m_dst = dst;
            m_flip = flipNormal;
            m_surface = surface;
            m_up = up;
            m_dstLen = dst.GetLength();
            m_scale = stretch ? m_dstLen / src.GetLength() : 1.0;
        }

        static Plane Frame(Point3d origin, Vector3d tangent, Vector3d up)
        {
            tangent.Unitize();
            var n = up - tangent * (up * tangent);
            if (!n.Unitize())
            {
                n = tangent.IsParallelTo(Vector3d.ZAxis) != 0 ? Vector3d.XAxis : Vector3d.ZAxis;
                n = n - tangent * (n * tangent);
                n.Unitize();
            }
            return new Plane(origin, tangent, Vector3d.CrossProduct(n, tangent));
        }

        // Frame on the base curve near p and the length coordinate of p along it
        Plane SourceFrame(Point3d p, out double s)
        {
            double t;
            m_src.ClosestPoint(p, out t);
            var f = Frame(m_src.PointAt(t), m_src.TangentAt(t), m_up);
            s = m_src.GetLength(new Interval(m_src.Domain.Min, t)) + (p - f.Origin) * f.XAxis;
            return f;
        }

        Plane TargetFrame(double s)
        {
            double extra = 0;
            if (m_dst.IsClosed)
            {
                s %= m_dstLen;
                if (s < 0) s += m_dstLen;
            }
            else
            {
                double c = Math.Max(0, Math.Min(m_dstLen, s));
                extra = s - c;
                s = c;
            }
            double t;
            if (!m_dst.LengthParameter(s, out t)) t = s <= 0 ? m_dst.Domain.Min : m_dst.Domain.Max;
            var pt = m_dst.PointAt(t);
            var tan = m_dst.TangentAt(t);
            var up = m_up;
            Plane sf;
            if (m_surface != null && Util.SurfaceFrame(m_surface, pt, tan, out sf)) up = sf.ZAxis;
            if (m_flip) up = -up;
            var f = Frame(pt + tan * extra, tan, up);
            return f;
        }

        // Target frame at a length along the target curve: X = tangent, Y = across, Z = surface normal
        public Plane FrameAt(double s)
        {
            return TargetFrame(s);
        }

        public override Point3d MorphPoint(Point3d point)
        {
            double s;
            var f0 = SourceFrame(point, out s);
            var d = point - f0.Origin;
            var f1 = TargetFrame(s * m_scale);
            return f1.Origin + f1.YAxis * (d * f0.YAxis) + f1.ZAxis * (d * f0.ZAxis);
        }

        // Rigid move for gems: same local position, no deformation
        public Transform RigidAt(Point3d c)
        {
            double s;
            var f0 = SourceFrame(c, out s);
            var f1 = TargetFrame(s * m_scale);
            var from = new Plane(c, f0.XAxis, f0.YAxis);
            var to = new Plane(MorphPoint(c), f1.XAxis, f1.YAxis);
            return Transform.PlaneToPlane(from, to);
        }
    }

    // Flow objects from a base curve onto a curve that lies on an object; the pattern follows the surface normal
    [Guid("a07c2c56-e9f9-4e7a-abe7-a983de0a8564")]
    public class GP_FlowCurveOnObject : GoldCommand
    {
        static bool s_stretch = false;
        static bool s_copy = false;
        static bool s_rigidGems = true;

        public override string EnglishName { get { return "GP_FlowCurveOnObject"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var stretch = new OptionToggle(s_stretch, "No", "Yes");
            var copy = new OptionToggle(s_copy, "No", "Yes");
            var rigid = new OptionToggle(s_rigidGems, "No", "Yes");

            var go = new GetObject();
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Выберите объекты для перетекания");
                go.AddOptionToggle("Stretch", ref stretch);
                go.AddOptionToggle("Copy", ref copy);
                go.AddOptionToggle("RigidGems", ref rigid);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }
            s_stretch = stretch.CurrentValue;
            s_copy = copy.CurrentValue;
            s_rigidGems = rigid.CurrentValue;
            var objects = new List<RhinoObject>();
            for (int i = 0; i < go.ObjectCount; i++) objects.Add(go.Object(i).Object());
            doc.Objects.UnselectAll();

            ObjRef srcRef, dstRef;
            var rc = RhinoGet.GetOneObject("Базовая кривая (вдоль неё лежат объекты сейчас)", false,
                ObjectType.Curve | ObjectType.EdgeFilter, out srcRef);
            if (rc != Result.Success) return rc;
            // The picked base curve stays selected and would be taken again as the target
            doc.Objects.UnselectAll();
            rc = RhinoGet.GetOneObject("Целевая кривая на объекте", false,
                ObjectType.Curve | ObjectType.EdgeFilter, out dstRef);
            if (rc != Result.Success) return rc;
            doc.Objects.UnselectAll();

            GeometryBase surface = null;
            LiveRef surfRef = null;
            var gs = new GetObject();
            gs.SetCommandPrompt("Объект, по нормали которого ориентировать (Enter = по CPlane)");
            gs.GeometryFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD;
            gs.AcceptNothing(true);
            gs.EnablePreSelect(false, true);
            var gr = gs.Get();
            if (gr == GetResult.Object) { surface = Util.SnapTarget(gs.Object(0).Object()); surfRef = LiveRef.From(gs.Object(0)); }
            else if (gr != GetResult.Nothing) return gs.CommandResult();
            doc.Objects.UnselectAll();

            var up = Util.ActiveCPlane(doc).ZAxis;
            if (mode == RunMode.Interactive)
            {
                // Everything is read from the model again on each preview and on ПЕРЕНЕСТИ: the curves, the object
                // and the pattern may be moved or edited while the window is open
                var objRefs = LiveRef.From(objects);
                var srcL = LiveRef.From(srcRef);
                var dstL = LiveRef.From(dstRef);
                Func<GeometryBase> surfNow = () =>
                {
                    if (surfRef == null) return null;
                    var o = surfRef.Object(doc);
                    return o != null ? Util.SnapTarget(o) : null;
                };
                var w = new GoldWindow("перетекание по кривой", "Перетекание на кривую объекта");
                w.Section("Как переносить");
                var fStretch = w.Toggle("Растянуть узор на всю длину целевой кривой", s_stretch);
                var fCopy = w.Toggle("Оставить оригиналы (копия)", s_copy);
                var fRigid = w.Toggle("Камни и блоки без искажения", s_rigidGems);
                w.OnInfo(() =>
                {
                    var srcC = srcL.Curve(doc);
                    var dstC = dstL.Curve(doc);
                    if (srcC == null || dstC == null) return "Базовая или целевая кривая удалена.";
                    return string.Format("Объектов: {0}. Базовая {1:0.0} мм → целевая {2:0.0} мм.",
                        objRefs.Count, srcC.GetLength() * Util.ToMm(doc), dstC.GetLength() * Util.ToMm(doc));
                });
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    var srcC = srcL.Curve(doc);
                    var dstC = dstL.Curve(doc);
                    if (srcC == null || dstC == null) return set;
                    var pm = new CurveOnObjectMorph(srcC, dstC, surfNow(), up, fStretch.Value);
                    pm.PreserveStructure = false;
                    foreach (var obj in LiveRef.Objects(doc, objRefs))
                    {
                        var mesh = Util.ObjectMesh(obj, MeshingParameters.FastRenderMesh);
                        if (mesh == null) continue;
                        bool gem = fRigid.Value && Util.IsGemObject(doc, obj);
                        if (gem) mesh.Transform(pm.RigidAt(obj.Geometry.GetBoundingBox(true).Center));
                        else pm.Morph(mesh);
                        (gem ? set.Gems : set.Metal).Add(mesh);
                    }
                    return set;
                }, false);
                return w.RunLive(doc, () =>
                {
                    s_stretch = fStretch.Value;
                    s_copy = fCopy.Value;
                    s_rigidGems = fRigid.Value;
                    var srcC = srcL.Curve(doc);
                    var dstC = dstL.Curve(doc);
                    if (srcC == null || dstC == null) return Result.Failure;
                    return Apply(doc, LiveRef.Objects(doc, objRefs), srcC, dstC, surfNow(), up);
                }, "ПЕРЕНЕСТИ");
            }
            return Apply(doc, objects, srcRef.Curve().DuplicateCurve(), dstRef.Curve().DuplicateCurve(), surface, up);
        }

        static Result Apply(RhinoDoc doc, List<RhinoObject> objects, Curve src, Curve dst, GeometryBase surface, Vector3d up)
        {
            var morph = new CurveOnObjectMorph(src, dst, surface, up, s_stretch);
            morph.PreserveStructure = false;
            morph.QuickPreview = false;
            morph.Tolerance = doc.ModelAbsoluteTolerance;

            int done = 0, failed = 0;
            foreach (var obj in objects)
            {
                if (s_rigidGems && Util.IsGemObject(doc, obj))
                {
                    var xf = morph.RigidAt(obj.Geometry.GetBoundingBox(true).Center);
                    doc.Objects.Transform(obj.Id, xf, !s_copy);
                    done++;
                    continue;
                }
                var g = obj.Geometry.Duplicate();
                var ext = g as Extrusion;
                if (ext != null) g = ext.ToBrep(true);
                if (!SpaceMorph.IsMorphable(g) || !morph.Morph(g))
                {
                    failed++;
                    continue;
                }
                bool ok = s_copy ? doc.Objects.Add(g, obj.Attributes) != Guid.Empty : Util.ReplaceGeometry(doc, obj.Id, g);
                if (ok) done++;
                else failed++;
            }
            RhinoApp.WriteLine(failed > 0
                ? string.Format("Перенесено: {0}, не удалось: {1}.", done, failed)
                : string.Format("Перенесено: {0}.", done));
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
