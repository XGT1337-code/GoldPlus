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
    // Point-to-point correspondence between a source and a target of the same structure:
    // two meshes with the same faces (a mesh and its Squish result, or a copy that was deformed),
    // or two single-face surfaces (mapped by normalized u,v).
    interface ISurfaceMap
    {
        // Frame on the source closest to p and the matching frame on the target (Z = normal, X = matching tangent)
        bool Frames(Point3d p, out Plane source, out Plane target);
    }

    static class SurfaceMaps
    {
        public static Plane FrameFrom(Point3d origin, Vector3d normal, Vector3d tangent)
        {
            normal.Unitize();
            var x = tangent - normal * (tangent * normal);
            if (!x.Unitize()) return new Plane(origin, normal);
            return new Plane(origin, x, Vector3d.CrossProduct(normal, x));
        }

        // Null with a reason when the two objects cannot be matched
        public static ISurfaceMap Create(RhinoObject source, RhinoObject target, out string error)
        {
            error = null;
            var sb = Brep.TryConvertBrep(source.Geometry);
            var tb = Brep.TryConvertBrep(target.Geometry);
            if (sb != null && tb != null && !(source.Geometry is Mesh) && !(target.Geometry is Mesh))
            {
                if (sb.Faces.Count == 1 && tb.Faces.Count == 1) return new SurfaceMap(sb.Faces[0], tb.Faces[0]);
                error = "Для поверхностей нужны одиночные поверхности (не полиповерхности). Или используйте сетки.";
                return null;
            }
            var sm = source.Geometry as Mesh;
            var tm = target.Geometry as Mesh;
            if (sm == null || tm == null)
            {
                error = "Исходник и цель должны быть обе сетками или обе поверхностями.";
                return null;
            }
            if (sm.Faces.Count != tm.Faces.Count || sm.Vertices.Count != tm.Vertices.Count)
            {
                error = string.Format("У сеток разное строение ({0} и {1} граней). Цель должна быть копией исходной сетки (или результатом Squish).",
                    sm.Faces.Count, tm.Faces.Count);
                return null;
            }
            return new MeshMap(sm, tm);
        }
    }

    class MeshMap : ISurfaceMap
    {
        readonly Mesh m_s, m_t;

        public MeshMap(Mesh source, Mesh target)
        {
            m_s = source.DuplicateMesh();
            m_t = target.DuplicateMesh();
            m_s.Normals.ComputeNormals();
            m_t.Normals.ComputeNormals();
        }

        public bool Frames(Point3d p, out Plane source, out Plane target)
        {
            source = target = Plane.Unset;
            var mp = m_s.ClosestMeshPoint(p, 0);
            if (mp == null || mp.FaceIndex < 0) return false;
            int fi = mp.FaceIndex;
            var t = mp.T;
            var f = m_s.Faces[fi];
            var ts = new Vector3d(m_s.Vertices[f.B] - m_s.Vertices[f.A]);
            var tt = new Vector3d(m_t.Vertices[f.B] - m_t.Vertices[f.A]);
            source = SurfaceMaps.FrameFrom(mp.Point, m_s.NormalAt(mp), ts);
            target = SurfaceMaps.FrameFrom(m_t.PointAt(fi, t[0], t[1], t[2], t[3]), m_t.NormalAt(fi, t[0], t[1], t[2], t[3]), tt);
            return source.IsValid && target.IsValid;
        }
    }

    class SurfaceMap : ISurfaceMap
    {
        readonly Surface m_s, m_t;

        public SurfaceMap(Surface source, Surface target)
        {
            m_s = source;
            m_t = target;
        }

        public bool Frames(Point3d p, out Plane source, out Plane target)
        {
            source = target = Plane.Unset;
            double u, v;
            if (!m_s.ClosestPoint(p, out u, out v)) return false;
            double nu = m_s.Domain(0).NormalizedParameterAt(u);
            double nv = m_s.Domain(1).NormalizedParameterAt(v);
            Plane fs, ft;
            if (!m_s.FrameAt(u, v, out fs)) return false;
            if (!m_t.FrameAt(m_t.Domain(0).ParameterAt(nu), m_t.Domain(1).ParameterAt(nv), out ft)) return false;
            source = fs;
            target = ft;
            return true;
        }
    }

    // Every point keeps its position relative to the closest source frame and lands in the matching target frame
    class SurfaceMapMorph : SpaceMorph
    {
        readonly ISurfaceMap m_map;

        public SurfaceMapMorph(ISurfaceMap map)
        {
            m_map = map;
        }

        public override Point3d MorphPoint(Point3d point)
        {
            Plane fs, ft;
            if (!m_map.Frames(point, out fs, out ft)) return point;
            Point3d local;
            fs.RemapToPlaneSpace(point, out local);
            return ft.PointAt(local.X, local.Y, local.Z);
        }

        public Transform RigidAt(Point3d c)
        {
            Plane fs, ft;
            if (!m_map.Frames(c, out fs, out ft)) return Transform.Identity;
            return Transform.PlaneToPlane(fs, ft);
        }
    }

    // Like the "flow from mesh to mesh" in GG: objects laid out on a simple (flat) mesh or surface are carried onto
    // the real curved one. With History on, moving or editing an original — or the meshes — updates the copy.
    [Guid("595721e3-104b-417e-bb4f-9420f34721d9")]
    public class GP_FlowMesh : GoldCommand
    {
        const int HistoryVersion = 1;
        const int IdSource = 0, IdTarget = 1, IdInput = 2, IdRigid = 3;
        static bool s_rigidGems = true;
        static bool s_history = true;

        public override string EnglishName { get { return "GP_FlowMesh"; } }

        // Flowed copy of one object: a rigidly moved block, or morphed geometry
        static GeometryBase Flow(RhinoDoc doc, RhinoObject obj, SurfaceMapMorph morph, bool rigid)
        {
            var inst = obj as InstanceObject;
            if (inst != null)
            {
                var xf = morph.RigidAt(obj.Geometry.GetBoundingBox(true).Center);
                return new InstanceReferenceGeometry(inst.InstanceDefinition.Id, xf * inst.InstanceXform);
            }
            var g = obj.Geometry.Duplicate();
            if (rigid && Util.IsGemObject(doc, obj))
            {
                g.Transform(morph.RigidAt(g.GetBoundingBox(true).Center));
                return g;
            }
            var ext = g as Extrusion;
            if (ext != null) g = ext.ToBrep(true);
            var crv = g as Curve;
            if (crv != null) g = Dense(crv, Util.ToMm(doc));
            if (!SpaceMorph.IsMorphable(g)) return null;
            return morph.Morph(g) ? g : null;
        }

        // Lines and polylines have too few points to bend; add knots (same shape) every ~0.5 mm
        static Curve Dense(Curve c, double mm)
        {
            var nc = c.ToNurbsCurve();
            if (nc == null) return c;
            if (nc.Degree < 3) nc.IncreaseDegree(3);
            int n = (int)Math.Min(400, Math.Max(16, nc.GetLength() * mm / 0.5));
            var ts = nc.DivideByCount(n, false);
            if (ts != null)
                foreach (var t in ts) nc.Knots.InsertKnot(t);
            return nc;
        }

        static SurfaceMapMorph Morph(RhinoDoc doc, RhinoObject source, RhinoObject target, out string error)
        {
            var map = SurfaceMaps.Create(source, target, out error);
            if (map == null) return null;
            var morph = new SurfaceMapMorph(map);
            morph.PreserveStructure = false;
            morph.QuickPreview = false;
            morph.Tolerance = doc.ModelAbsoluteTolerance;
            return morph;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var rigid = new OptionToggle(s_rigidGems, "No", "Yes");
            var history = new OptionToggle(s_history, "No", "Yes");
            Result rc;
            var inputs = Pick.Objects("Объекты на исходной (простой) сетке или поверхности", ObjectType.AnyObject, go =>
            {
                go.AddOptionToggle("RigidGems", ref rigid);
                go.AddOptionToggle("History", ref history);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_rigidGems = rigid.CurrentValue;
            s_history = history.CurrentValue;
            doc.Objects.UnselectAll();

            ObjRef srcRef, dstRef;
            rc = RhinoGet.GetOneObject("Исходная сетка или поверхность (на которой лежат объекты)", false,
                ObjectType.Mesh | ObjectType.Surface, out srcRef);
            if (rc != Result.Success) return rc;
            doc.Objects.UnselectAll();
            rc = RhinoGet.GetOneObject("Целевая сетка или поверхность (куда перенести)", false,
                ObjectType.Mesh | ObjectType.Surface, out dstRef);
            if (rc != Result.Success) return rc;
            doc.Objects.UnselectAll();

            string error;
            var morph = Morph(doc, srcRef.Object(), dstRef.Object(), out error);
            if (morph == null)
            {
                RhinoApp.WriteLine(error);
                return Result.Failure;
            }

            if (mode == RunMode.Interactive)
            {
                // Window: gems rigid or bent, keep the link (History); the carried copies are previewed
                var w = new GoldWindow("перенос по сетке", "Перенос с сетки на сетку");
                w.Section("Как переносить");
                var fRigid = w.Toggle("Камни и блоки без искажения", s_rigidGems);
                var fHist = w.Toggle("Связать с оригиналом (History): двигаешь оригинал — копия едет", s_history);
                w.OnInfo(() => string.Format("Объектов: {0}. Оригиналы остаются на исходной сетке.", inputs.Count));
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    foreach (var obj in inputs)
                    {
                        if (obj.Id == srcRef.ObjectId || obj.Id == dstRef.ObjectId) continue;
                        var m = Util.ObjectMesh(obj, MeshingParameters.FastRenderMesh);
                        if (m == null) continue;
                        bool gem = obj is InstanceObject || (fRigid.Value && Util.IsGemObject(doc, obj));
                        if (gem) m.Transform(morph.RigidAt(obj.Geometry.GetBoundingBox(true).Center));
                        else morph.Morph(m);
                        (gem ? set.Gems : set.Metal).Add(m);
                    }
                    return set;
                });
                if (!w.Run(doc, "ПЕРЕНЕСТИ")) return Result.Cancel;
                s_rigidGems = fRigid.Value;
                s_history = fHist.Value;
            }

            // History is recorded only while recording is on; switch it on for this command if asked
            bool wasRecording = Rhino.ApplicationSettings.HistorySettings.RecordingEnabled;
            if (s_history) Rhino.ApplicationSettings.HistorySettings.RecordingEnabled = true;
            int done = 0, failed = 0;
            try
            {
                foreach (var obj in inputs)
                {
                    if (obj.Id == srcRef.ObjectId || obj.Id == dstRef.ObjectId) continue;
                    var g = Flow(doc, obj, morph, s_rigidGems);
                    if (g == null)
                    {
                        failed++;
                        continue;
                    }
                    HistoryRecord record = null;
                    if (s_history)
                    {
                        record = new HistoryRecord(this, HistoryVersion);
                        record.SetObjRef(IdSource, new ObjRef(doc, srcRef.ObjectId));
                        record.SetObjRef(IdTarget, new ObjRef(doc, dstRef.ObjectId));
                        record.SetObjRef(IdInput, new ObjRef(doc, obj.Id));
                        record.SetBool(IdRigid, s_rigidGems);
                    }
                    var attr = obj.Attributes.Duplicate();
                    attr.RemoveFromAllGroups();
                    var inst = g as InstanceReferenceGeometry;
                    Guid id = inst != null
                        ? doc.Objects.AddInstanceObject(doc.InstanceDefinitions.FindId(inst.ParentIdefId).Index, inst.Xform, attr, record, false)
                        : doc.Objects.Add(g, attr, record, false);
                    if (id != Guid.Empty) done++;
                    else failed++;
                }
            }
            finally
            {
                Rhino.ApplicationSettings.HistorySettings.RecordingEnabled = wasRecording;
            }

            RhinoApp.WriteLine(string.Format("Перенесено объектов: {0}{1}.{2}", done,
                failed > 0 ? string.Format(", не удалось: {0}", failed) : "",
                s_history ? " History записана: двигайте оригиналы на исходной сетке — копии обновятся." : ""));
            doc.Views.Redraw();
            return done > 0 ? Result.Success : Result.Failure;
        }

        protected override bool ReplayHistory(ReplayHistoryData replay)
        {
            var src = replay.GetRhinoObjRef(IdSource);
            var dst = replay.GetRhinoObjRef(IdTarget);
            var input = replay.GetRhinoObjRef(IdInput);
            bool rigid;
            if (src == null || dst == null || input == null || !replay.TryGetBool(IdRigid, out rigid)) return false;
            if (src.Object() == null || dst.Object() == null || input.Object() == null) return false;

            string error;
            var morph = Morph(replay.Document, src.Object(), dst.Object(), out error);
            if (morph == null) return false;
            var g = Flow(replay.Document, input.Object(), morph, rigid);
            if (g == null || replay.Results.Length == 0) return false;

            var result = replay.Results[0];
            var attr = result.ExistingObject != null ? result.ExistingObject.Attributes : null;
            var brep = g as Brep;
            if (brep != null) return result.UpdateToBrep(brep, attr);
            var mesh = g as Mesh;
            if (mesh != null) return result.UpdateToMesh(mesh, attr);
            var curve = g as Curve;
            if (curve != null) return result.UpdateToCurve(curve, attr);
            var subd = g as SubD;
            if (subd != null) return result.UpdateToSubD(subd, attr);
            var inst = g as InstanceReferenceGeometry;
            if (inst != null) return result.UpdateToInstanceReferenceGeometry(inst, attr);
            var pt = g as Point;
            if (pt != null) return result.UpdateToPoint(pt.Location, attr);
            var ext = g as Extrusion;
            if (ext != null) return result.UpdateToExtrusion(ext, attr);
            return false;
        }
    }
}
