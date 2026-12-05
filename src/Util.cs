using System;
using System.Collections.Generic;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace GoldPlus
{
    static class Util
    {
        // Model units -> millimeters
        public static double ToMm(RhinoDoc doc)
        {
            return RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Millimeters);
        }

        public static Plane ActiveCPlane(RhinoDoc doc)
        {
            var view = doc.Views.ActiveView;
            return view != null ? view.ActiveViewport.ConstructionPlane() : Plane.WorldXY;
        }

        // Gem layers: anything with "gem", "stone" or "камн" in the layer path (Gems, GG_Gems, ...)
        public static bool IsGemLayer(RhinoDoc doc, int layerIndex)
        {
            var layer = doc.Layers.FindIndex(layerIndex);
            if (layer == null) return false;
            string n = layer.FullPath.ToLowerInvariant();
            return n.Contains("gem") || n.Contains("stone") || n.Contains("камн") || n.Contains("камен");
        }

        public static bool IsGemObject(RhinoDoc doc, RhinoObject obj)
        {
            return obj is InstanceObject || IsGemLayer(doc, obj.Attributes.LayerIndex);
        }

        // Object geometry in world coordinates; block instances are exploded
        public static List<GeometryBase> WorldGeometry(RhinoObject obj)
        {
            var list = new List<GeometryBase>();
            var inst = obj as InstanceObject;
            if (inst != null)
            {
                RhinoObject[] pieces;
                ObjectAttributes[] attrs;
                Transform[] xforms;
                inst.Explode(true, out pieces, out attrs, out xforms);
                for (int i = 0; i < pieces.Length; i++)
                {
                    if (pieces[i] == null || pieces[i].Geometry == null) continue;
                    var g = pieces[i].Geometry.Duplicate();
                    g.Transform(xforms[i]);
                    list.Add(g);
                }
            }
            else if (obj.Geometry != null)
            {
                list.Add(obj.Geometry);
            }
            return list;
        }

        // Volume of closed geometry; returns false if something is open or not a solid
        public static bool TryVolume(List<GeometryBase> geoms, out double volume, out Point3d centroid)
        {
            volume = 0;
            centroid = Point3d.Unset;
            var sum = Vector3d.Zero;
            bool ok = true;
            foreach (var g in geoms)
            {
                VolumeMassProperties vmp = null;
                var mesh = g as Mesh;
                if (mesh != null)
                {
                    if (mesh.IsClosed) vmp = VolumeMassProperties.Compute(mesh);
                }
                else
                {
                    var brep = Brep.TryConvertBrep(g);
                    if (brep != null && brep.IsSolid) vmp = VolumeMassProperties.Compute(brep);
                }
                if (vmp == null)
                {
                    ok = false;
                    continue;
                }
                double v = Math.Abs(vmp.Volume);
                volume += v;
                sum += new Vector3d(vmp.Centroid) * v;
            }
            if (volume > 0) centroid = new Point3d(sum / volume);
            return ok && volume > 0;
        }

        // Gem diameter estimate: twice the farthest vertex from the centroid (girdle edge for round cuts)
        public static double GemDiameter(List<GeometryBase> geoms, Point3d c)
        {
            double best = 0;
            foreach (var g in geoms)
            {
                var mesh = g as Mesh;
                if (mesh != null)
                {
                    foreach (Point3f p in mesh.Vertices)
                        best = Math.Max(best, c.DistanceTo(new Point3d(p)));
                    continue;
                }
                var brep = Brep.TryConvertBrep(g);
                if (brep == null) continue;
                foreach (var v in brep.Vertices)
                    best = Math.Max(best, c.DistanceTo(v.Location));
            }
            return 2 * best;
        }

        public static BoundingBox WorldBox(RhinoDoc doc, IEnumerable<Guid> ids)
        {
            var box = BoundingBox.Empty;
            foreach (var id in ids)
            {
                var obj = doc.Objects.FindId(id);
                if (obj != null) box.Union(obj.Geometry.GetBoundingBox(true));
            }
            return box;
        }

        // Brep or mesh that points can snap to and that has normals
        // Closed bodies come back with normals pointing outward (revolved/imported solids can be inside-out),
        // so "along the normal" always means "away from the metal"
        public static GeometryBase SnapTarget(RhinoObject obj)
        {
            var mesh = obj.Geometry as Mesh;
            if (mesh != null)
            {
                if (!mesh.IsClosed || mesh.SolidOrientation() >= 0) return mesh;
                var m = mesh.DuplicateMesh();
                m.Flip(true, true, true);
                return m;
            }
            var brep = Brep.TryConvertBrep(obj.Geometry);
            if (brep == null || !brep.IsSolid || brep.SolidOrientation != BrepSolidOrientation.Inward) return brep;
            var b = brep.DuplicateBrep();
            b.Flip();
            return b;
        }

        public static Point3d ClosestPoint(GeometryBase target, Point3d p)
        {
            var mesh = target as Mesh;
            if (mesh != null) return mesh.ClosestPoint(p);
            return ((Brep)target).ClosestPoint(p);
        }

        // Frame on a brep/mesh: Z = surface normal, X = xHint projected onto the tangent plane
        public static bool SurfaceFrame(GeometryBase target, Point3d p, Vector3d xHint, out Plane frame)
        {
            frame = Plane.Unset;
            Point3d cp;
            Vector3d n;
            var mesh = target as Mesh;
            if (mesh != null)
            {
                var mp = mesh.ClosestMeshPoint(p, 0);
                if (mp == null) return false;
                cp = mp.Point;
                n = mesh.NormalAt(mp);
            }
            else
            {
                ComponentIndex ci;
                double s, t;
                if (!((Brep)target).ClosestPoint(p, out cp, out ci, out s, out t, 0, out n)) return false;
            }
            if (!n.Unitize()) return false;
            var x = xHint - n * (xHint * n);
            if (!x.Unitize())
            {
                x = Vector3d.CrossProduct(n, Vector3d.ZAxis);
                if (!x.Unitize()) x = Vector3d.XAxis;
            }
            frame = new Plane(cp, x, Vector3d.CrossProduct(n, x));
            return true;
        }

        // Smooth curve through points; closed = seamless loop. Rhino closes a periodic interpolation only when
        // the last point repeats the first, otherwise the last span is missing and the "loop" stays open.
        public static Curve Interpolate(IList<Point3d> points, bool closed)
        {
            var pts = new List<Point3d>(points);
            if (!closed) return Curve.CreateInterpolatedCurve(pts, 3, CurveKnotStyle.Chord);
            if (pts[0].DistanceTo(pts[pts.Count - 1]) > RhinoMath.ZeroTolerance) pts.Add(pts[0]);
            return Curve.CreateInterpolatedCurve(pts, 3, CurveKnotStyle.ChordPeriodic);
        }

        public static Mesh ToMesh(GeometryBase g, MeshingParameters mp)
        {
            var mesh = g as Mesh;
            if (mesh != null) return mesh.DuplicateMesh();
            var subd = g as SubD;
            if (subd != null) return Mesh.CreateFromSubD(subd, 3);
            var brep = Brep.TryConvertBrep(g);
            if (brep == null) return null;
            var parts = Mesh.CreateFromBrep(brep, mp);
            if (parts == null || parts.Length == 0) return null;
            var joined = new Mesh();
            foreach (var p in parts) joined.Append(p);
            return joined;
        }

        // Whole object (blocks exploded) as one mesh in world coordinates, normals ready
        public static Mesh ObjectMesh(RhinoObject obj, MeshingParameters mp)
        {
            var mesh = new Mesh();
            foreach (var g in WorldGeometry(obj))
            {
                var m = ToMesh(g, mp);
                if (m != null) mesh.Append(m);
            }
            if (mesh.Vertices.Count == 0) return null;
            mesh.Normals.ComputeNormals();
            mesh.FaceNormals.ComputeFaceNormals();
            return mesh;
        }

        // Sample of at most maxCount mesh vertices
        public static List<Point3d> SampleVertices(Mesh mesh, int maxCount)
        {
            var pts = new List<Point3d>();
            int step = Math.Max(1, mesh.Vertices.Count / Math.Max(1, maxCount));
            for (int i = 0; i < mesh.Vertices.Count; i += step) pts.Add(new Point3d(mesh.Vertices[i]));
            return pts;
        }

        public static int EnsureLayer(RhinoDoc doc, string name, System.Drawing.Color color)
        {
            int idx = doc.Layers.FindByFullPath(name, -1);
            if (idx >= 0) return idx;
            var layer = new Layer();
            layer.Name = name;
            layer.Color = color;
            return doc.Layers.Add(layer);
        }

        public static bool ReplaceGeometry(RhinoDoc doc, Guid id, GeometryBase g)
        {
            var brep = g as Brep;
            if (brep != null) return doc.Objects.Replace(id, brep);
            var mesh = g as Mesh;
            if (mesh != null) return doc.Objects.Replace(id, mesh);
            var curve = g as Curve;
            if (curve != null) return doc.Objects.Replace(id, curve);
            var subd = g as SubD;
            if (subd != null) return doc.Objects.Replace(id, subd);
            var pt = g as Point;
            if (pt != null) return doc.Objects.Replace(id, pt.Location);
            return false;
        }
    }

    // An object (or a brep edge) the user picked, read again from the model on every use:
    // with live windows it may have been moved or edited after it was picked
    class LiveRef
    {
        public Guid Id;
        public ComponentIndex Ci = ComponentIndex.Unset;

        public static LiveRef From(ObjRef r)
        {
            return new LiveRef { Id = r.ObjectId, Ci = r.GeometryComponentIndex };
        }

        public static LiveRef From(RhinoObject o)
        {
            return new LiveRef { Id = o.Id };
        }

        public static List<LiveRef> From(IEnumerable<RhinoObject> objects)
        {
            var list = new List<LiveRef>();
            foreach (var o in objects) list.Add(From(o));
            return list;
        }

        public RhinoObject Object(RhinoDoc doc)
        {
            return doc.Objects.FindId(Id);
        }

        public Curve Curve(RhinoDoc doc)
        {
            var obj = Object(doc);
            if (obj == null) return null;
            if (Ci.ComponentIndexType == ComponentIndexType.BrepEdge)
            {
                var brep = Brep.TryConvertBrep(obj.Geometry);
                return brep != null && Ci.Index < brep.Edges.Count ? brep.Edges[Ci.Index].DuplicateCurve() : null;
            }
            var c = obj.Geometry as Curve;
            return c != null ? c.DuplicateCurve() : null;
        }

        public static List<RhinoObject> Objects(RhinoDoc doc, IEnumerable<LiveRef> refs)
        {
            var list = new List<RhinoObject>();
            foreach (var r in refs)
            {
                var o = r.Object(doc);
                if (o != null && !o.IsDeleted) list.Add(o);
            }
            return list;
        }
    }

    // Something worked out from picked objects (stone outlines, curves...), redone only when one of them changes
    class LiveCache<T>
    {
        readonly RhinoDoc m_doc;
        readonly List<Guid> m_ids;
        readonly Func<List<RhinoObject>, T> m_make;
        uint[] m_serials;
        T m_value;

        public LiveCache(RhinoDoc doc, IEnumerable<Guid> ids, Func<List<RhinoObject>, T> make)
        {
            m_doc = doc;
            m_ids = new List<Guid>(ids);
            m_make = make;
        }

        public T Get()
        {
            var objs = new List<RhinoObject>();
            var serials = new uint[m_ids.Count];
            for (int i = 0; i < m_ids.Count; i++)
            {
                var o = m_doc.Objects.FindId(m_ids[i]);
                serials[i] = o != null && !o.IsDeleted ? o.RuntimeSerialNumber : 0;
                if (serials[i] != 0) objs.Add(o);
            }
            bool same = m_serials != null && m_serials.Length == serials.Length;
            for (int i = 0; same && i < serials.Length; i++) same = serials[i] == m_serials[i];
            if (!same)
            {
                m_value = m_make(objs);
                m_serials = serials;
            }
            return m_value;
        }
    }

    static class Materials
    {
        // Approximate densities, g/cm3 (= mg/mm3)
        public static readonly string[] MetalNames =
        {
            "Gold 999 (24K)", "Gold 750 (18K)", "Gold 585 (14K)", "Gold 375 (9K)",
            "Silver 925", "Platinum 950", "Palladium 950", "Brass", "Bronze", "Casting wax"
        };
        public static readonly double[] MetalDensity = { 19.32, 15.5, 13.1, 11.2, 10.36, 20.7, 12.1, 8.5, 8.8, 1.0 };

        public static readonly string[] StoneNames =
        {
            "Diamond", "Ruby", "Sapphire", "Emerald", "CubicZirconia", "Moissanite", "Topaz", "Amethyst", "Garnet"
        };
        public static readonly double[] StoneDensity = { 3.52, 4.0, 4.0, 2.72, 5.7, 3.21, 3.53, 2.65, 3.9 };
    }
}
