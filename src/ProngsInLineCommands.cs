using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using SColor = System.Drawing.Color;

namespace GoldPlus
{
    // One stone of the row: center and axis at the girdle, girdle radius, the stone object
    class RowStone
    {
        public Point3d C;
        public Vector3d Up;
        public double R;
        public Guid Id;
    }

    // A place for a prong in the automatic layout
    class ProngSlot
    {
        public Point3d P;
        public Vector3d Up;
        public Vector3d U;     // along the row (outward at the ends)
        public Vector3d V;     // across the row
        public Vector3d In;    // toward the stone(s) it holds, on the girdle plane (zero on the row line)
        public int Kind;       // 0 shared by two stones, 1 a stone's own prong at a gap, 2 at an end of the row
        public int Side;       // +1 / -1 side of the row, 0 on the row line
        public int Group;      // gap number (Kind 0, 1) or end number (Kind 2)
        public int Stone = -1; // the stone of an own prong or an end prong
        public Plane Mirror;   // through the row line: the partner on the other side is the mirror image
    }

    // Prongs along a row of stones, like "Prongs in Line" in RhinoGold / Matrix
    static class ProngsInLine
    {
        // Layout
        public static bool Double = false;      // every stone its own prongs at each gap (two per gap and side)
        public static bool BothSides = true;    // prongs on both sides of the row
        public static bool Flip = false;        // one side only: the other side
        public static double DoubleAngle = 40;  // own prongs: angle from the row line, degrees
        public static bool Ends = true;
        public static int EndCount = 2;         // 1 straight out, 2 a pair, 3 a pair and one in the middle
        public static double EndAngle = 40;
        // Prong, mm
        public static double Dia = 0.8, Height = 0.5, Depth = 1.0, Grip = 0.15;
        public static int Head = 0;
        public static readonly string[] HeadNames = { "Круглая", "Шарик", "Плоская", "Острая" };
        public static double Taper = 0;         // the bottom is this much thinner (0..0.7)
        public static double Lean = 0;          // tips lean over the stone, degrees
        public static double MinGap = 0.1;      // smallest clear gap between two prongs: they never run into each other
        // Extras
        public static bool Rail = false;        // a rod under each side of the row through the prong bottoms
        public static double RailDia = 0.6;
        public static bool Seat = false;        // cut each prong where the stone sits in it
        public static bool Union = false;       // one solid instead of a group

        // Settings that change which prongs exist (hand edits are kept only while these stay the same)
        public static string LayoutKey()
        {
            return string.Join("|", Double, BothSides, Flip, Ends, EndCount);
        }

        // Stones in row order: start from one end of the longest span and walk to the nearest neighbor
        public static List<RowStone> Order(List<RowStone> stones)
        {
            if (stones.Count < 3) return stones.ToList();
            RowStone a = stones[0];
            double best = -1;
            foreach (var p in stones)
                foreach (var q in stones)
                {
                    double d = p.C.DistanceTo(q.C);
                    if (d > best) { best = d; a = p; }
                }
            var rest = stones.Where(s => s != a).ToList();
            var row = new List<RowStone> { a };
            while (rest.Count > 0)
            {
                var last = row[row.Count - 1];
                var next = rest.OrderBy(s => s.C.DistanceTo(last.C)).First();
                row.Add(next);
                rest.Remove(next);
            }
            return row;
        }

        static Vector3d Flat(Vector3d v, Vector3d up)
        {
            return v - up * (v * up);
        }

        static Vector3d Perp(Vector3d up)
        {
            var x = Vector3d.CrossProduct(up, Vector3d.ZAxis);
            if (!x.Unitize()) x = Vector3d.XAxis;
            return x;
        }

        // Prong places on the girdle level
        public static List<ProngSlot> Positions(List<RowStone> row, double mm)
        {
            var list = new List<ProngSlot>();
            double pr = Dia / mm / 2, grip = Grip / mm;
            if (row.Count == 0) return list;
            if (row.Count == 1)
            {
                // A single stone: four prongs around it
                var s = row[0];
                var x = Perp(s.Up);
                var y = Vector3d.CrossProduct(s.Up, x);
                double r = s.R + pr - grip;
                for (int k = 0; k < 4; k++)
                {
                    double t = Math.PI / 4 + k * Math.PI / 2;
                    var dir = x * Math.Cos(t) + y * Math.Sin(t);
                    list.Add(new ProngSlot
                    {
                        P = s.C + dir * r, Up = s.Up, U = x * Math.Sign(Math.Cos(t)), V = y, In = -dir, Kind = 2,
                        Side = Math.Sin(t) > 0 ? 1 : -1, Group = Math.Cos(t) > 0 ? 1 : 0, Stone = 0, Mirror = new Plane(s.C, y)
                    });
                }
                return Filter(list);
            }
            for (int i = 0; i + 1 < row.Count; i++)
            {
                var s1 = row[i];
                var s2 = row[i + 1];
                var up = s1.Up + s2.Up;
                if (!up.Unitize()) up = s1.Up;
                var u = Flat(s2.C - s1.C, up);
                double d = u.Length;
                if (!u.Unitize()) continue;
                var v = Vector3d.CrossProduct(up, u);
                var mirror = new Plane(s1.C, v);
                if (Double)
                {
                    // Each stone holds itself: a prong of stone 1 toward stone 2 and one of stone 2 toward stone 1
                    double A = RhinoMath.ToRadians(DoubleAngle);
                    foreach (int side in new[] { 1, -1 })
                    {
                        var d1 = u * Math.Cos(A) + v * (Math.Sin(A) * side);
                        var d2 = -u * Math.Cos(A) + v * (Math.Sin(A) * side);
                        list.Add(new ProngSlot { P = s1.C + d1 * (s1.R + pr - grip), Up = up, U = u, V = v, In = -d1, Kind = 1, Side = side, Group = i, Stone = i, Mirror = mirror });
                        list.Add(new ProngSlot { P = s2.C + d2 * (s2.R + pr - grip), Up = up, U = u, V = v, In = -d2, Kind = 1, Side = side, Group = i, Stone = i + 1, Mirror = mirror });
                    }
                    continue;
                }
                // Shared: a point at distance R1 from stone 1 and R2 from stone 2, the prong overlaps both girdles by Grip
                double R1 = s1.R + pr - grip, R2 = s2.R + pr - grip;
                double a = (R1 * R1 - R2 * R2 + d * d) / (2 * d);
                double h2 = R1 * R1 - a * a;
                if (h2 <= 0)
                {
                    // Stones too far apart for one prong to reach both: one prong in the middle of the gap
                    list.Add(new ProngSlot { P = s1.C + u * (d / 2), Up = up, U = u, V = v, In = Vector3d.Zero, Kind = 0, Side = 0, Group = i, Mirror = mirror });
                    continue;
                }
                double h = Math.Sqrt(h2);
                var basePt = s1.C + u * a;
                foreach (int side in new[] { 1, -1 })
                    list.Add(new ProngSlot { P = basePt + v * (h * side), Up = up, U = u, V = v, In = -v * side, Kind = 0, Side = side, Group = i, Mirror = mirror });
            }
            if (Ends)
            {
                AddEnd(list, row[0], row[1], 0, 0, pr, grip);
                AddEnd(list, row[row.Count - 1], row[row.Count - 2], 1, row.Count - 1, pr, grip);
            }
            return Filter(list);
        }

        static void AddEnd(List<ProngSlot> list, RowStone end, RowStone inner, int group, int stone, double pr, double grip)
        {
            var up = end.Up;
            var u = Flat(end.C - inner.C, up);
            if (!u.Unitize()) return;
            var v = Vector3d.CrossProduct(up, u);
            double t = RhinoMath.ToRadians(EndAngle), r = end.R + pr - grip;
            var mirror = new Plane(end.C, v);
            if (EndCount == 1 || EndCount >= 3)
                list.Add(new ProngSlot { P = end.C + u * r, Up = up, U = u, V = v, In = -u, Kind = 2, Side = 0, Group = group, Stone = stone, Mirror = mirror });
            if (EndCount >= 2)
                foreach (int side in new[] { 1, -1 })
                {
                    var dir = u * Math.Cos(t) + v * (Math.Sin(t) * side);
                    list.Add(new ProngSlot { P = end.C + dir * r, Up = up, U = u, V = v, In = -dir, Kind = 2, Side = side, Group = group, Stone = stone, Mirror = mirror });
                }
        }

        static List<ProngSlot> Filter(List<ProngSlot> list)
        {
            if (BothSides) return list;
            int keep = Flip ? -1 : 1;
            return list.Where(s => s.Side == 0 || s.Side == keep).ToList();
        }

        // The prong's axis: up, tilted by Lean toward the stone it holds
        public static Vector3d Axis(Vector3d up, Vector3d inward)
        {
            if (Math.Abs(Lean) < 1e-6 || inward.IsTiny()) return up;
            double l = RhinoMath.ToRadians(Lean);
            var a = up * Math.Cos(l) + inward * Math.Sin(l);
            a.Unitize();
            return a;
        }

        // Half-profile of the prong in the plane (radius along X, height along the axis Z), from the bottom tip to the top tip
        static Curve Profile(Plane pl, double mm, double tol)
        {
            double pr = Dia / mm / 2, rb = Math.Max(pr * (1 - Taper), pr * 0.2);
            double H = Height / mm, D = Depth / mm, eps = Math.Max(tol * 10, pr * 0.05);
            Func<double, double, Point3d> P = (r, z) => pl.Origin + pl.XAxis * r + pl.ZAxis * z;
            double c45 = Math.Sqrt(0.5);
            double zb = -D + rb;
            var parts = new List<Curve>();
            parts.Add(new ArcCurve(new Arc(P(0, zb - rb), P(rb * c45, zb - rb * c45), P(rb, zb))));
            switch (Head)
            {
                case 1:
                    {
                        // Ball: a sphere 1.35 times the prong on top of it
                        double Rb = pr * 1.35;
                        double zc = Math.Max(zb + eps + Rb, H - Rb);
                        double zs = zc - Math.Sqrt(Rb * Rb - pr * pr);
                        parts.Add(new LineCurve(P(rb, zb), P(pr, zs)));
                        parts.Add(new ArcCurve(new Arc(P(pr, zs), P(Rb, zc), P(0, zc + Rb))));
                        break;
                    }
                case 2:
                    {
                        double zt = Math.Max(zb + eps, H);
                        parts.Add(new LineCurve(P(rb, zb), P(pr, zt)));
                        parts.Add(new LineCurve(P(pr, zt), P(0, zt)));
                        break;
                    }
                case 3:
                    {
                        double tip = Math.Max(zb + eps + pr * 1.6, H);
                        double zt = tip - pr * 1.6;
                        parts.Add(new LineCurve(P(rb, zb), P(pr, zt)));
                        parts.Add(new LineCurve(P(pr, zt), P(0, tip)));
                        break;
                    }
                default:
                    {
                        double zt = Math.Max(zb + eps, H - pr);
                        parts.Add(new LineCurve(P(rb, zb), P(pr, zt)));
                        parts.Add(new ArcCurve(new Arc(P(pr, zt), P(pr * c45, zt + pr * c45), P(0, zt + pr))));
                        break;
                    }
            }
            var joined = Curve.JoinCurves(parts, tol * 2);
            return joined != null && joined.Length > 0 ? joined[0] : null;
        }

        static RevSurface Revolved(Point3d p, Vector3d axis, double mm, double tol)
        {
            var pl = new Plane(p, axis);
            var prof = Profile(pl, mm, tol);
            if (prof == null) return null;
            return RevSurface.Create(prof, new Line(p - axis, p + axis));
        }

        public static Brep Prong(Point3d p, Vector3d axis, double mm, double tol)
        {
            var rev = Revolved(p, axis, mm, tol);
            return rev != null ? Brep.CreateFromRevSurface(rev, false, false) : null;
        }

        public static Mesh PreviewMesh(Point3d p, Vector3d axis, double mm, double tol)
        {
            var rev = Revolved(p, axis, mm, tol);
            return rev != null ? Mesh.CreateFromSurface(rev, MeshingParameters.FastRenderMesh) : null;
        }

        // Center of the prong's bottom rounding (where the rail goes through)
        public static Point3d Bottom(Point3d p, Vector3d axis, double mm)
        {
            double pr = Dia / mm / 2, rb = Math.Max(pr * (1 - Taper), pr * 0.2);
            return p - axis * Math.Max(0, Depth / mm - rb);
        }

        // How far a prong at p reaches over the nearest stone's girdle (mm); the hold on that stone
        public static double Hold(List<RowStone> row, Point3d p, double mm)
        {
            double pr = Dia / mm / 2;
            double best = double.MaxValue;
            foreach (var s in row)
            {
                var d = Flat(p - s.C, s.Up);
                best = Math.Min(best, d.Length - s.R);
            }
            return (pr - best) * mm;
        }
    }

    // One prong while editing: its slot in the automatic layout and where it stands now
    class ProngSpot
    {
        public int Index;
        public ProngSlot Slot;
        public Point3d P;
        public Vector3d Up { get { return Slot.Up; } }
        public Vector3d Axis { get { return ProngsInLine.Axis(Slot.Up, Slot.In); } }
    }

    // Prongs being edited by hand: automatic places plus the ones moved or removed with the mouse
    class ProngsEdit
    {
        public List<RowStone> Row;
        public double Mm, Tol;
        public Dictionary<int, Point3d> Moved = new Dictionary<int, Point3d>();
        public HashSet<int> Deleted = new HashSet<int>();
        public int Active = -1;
        public bool MirrorMoves = true;     // a moved prong's partner on the other side of the row follows, mirrored
        public bool AllAlike = false;       // a move is repeated on every prong of the same kind
        public bool ShowAllGrip = false;
        public int Finish;                  // 1 make the prongs, 2 cancel (from the panel buttons)
        string m_key;

        public List<ProngSlot> Auto() { return ProngsInLine.Positions(Row, Mm); }

        public List<ProngSpot> Spots()
        {
            var auto = Auto();
            string key = ProngsInLine.LayoutKey() + "|" + auto.Count;
            if (key != m_key)
            {
                // Another layout (double, sides, ends): hand edits no longer match it
                if (m_key != null) Reset();
                m_key = key;
            }
            var list = new List<ProngSpot>();
            for (int i = 0; i < auto.Count; i++)
            {
                if (Deleted.Contains(i)) continue;
                Point3d p;
                if (!Moved.TryGetValue(i, out p)) p = auto[i].P;
                list.Add(new ProngSpot { Index = i, Slot = auto[i], P = p });
            }
            KeepApart(list);
            return list;
        }

        // Prongs closer than Dia + MinGap are pushed apart on their girdle plane (small stones, thick prongs,
        // a prong dragged onto another). Two automatic prongs move half each; a prong moved by hand stops at its neighbor
        void KeepApart(List<ProngSpot> list)
        {
            double need = (ProngsInLine.Dia + ProngsInLine.MinGap) / Mm;
            for (int it = 0; it < 50; it++)
            {
                bool any = false;
                for (int i = 0; i < list.Count; i++)
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        var d = list[i].P - list[j].P;
                        d = d - list[i].Up * (d * list[i].Up);
                        double len = d.Length;
                        if (len >= need - 1e-7) continue;
                        any = true;
                        if (len < 1e-9) d = Outward(list[i]);
                        else d = d / len;
                        double push = need - len + 1e-6;
                        bool mi = Moved.ContainsKey(list[i].Index), mj = Moved.ContainsKey(list[j].Index);
                        double wi = mi == mj ? 0.5 : (mi ? 1.0 : 0.0);
                        list[i].P = list[i].P + d * (push * wi);
                        list[j].P = list[j].P - d * (push * (1 - wi));
                    }
                if (!any) break;
            }
        }

        // Puts prong `index` at q; with MirrorMoves its partner follows mirrored, with AllAlike every prong of the
        // same kind gets the same move in its own frame (along the row, across it)
        public void Move(int index, Point3d q)
        {
            var auto = Auto();
            if (index < 0 || index >= auto.Count) return;
            var me = auto[index];
            Moved[index] = q;
            var d = q - me.P;
            int ms = me.Side == 0 ? 1 : me.Side;
            double x = d * me.U, y = d * me.V * ms, z = d * me.Up;
            for (int j = 0; j < auto.Count; j++)
            {
                if (j == index) continue;
                var o = auto[j];
                if (o.Kind != me.Kind) continue;
                bool partner = o.Group == me.Group && o.Stone == me.Stone && o.Side == -me.Side && me.Side != 0;
                if (AllAlike)
                {
                    if (!MirrorMoves && o.Side != me.Side) continue;
                    int os = o.Side == 0 ? 1 : o.Side;
                    Moved[j] = o.P + o.U * x + o.V * (y * os) + o.Up * z;
                }
                else if (MirrorMoves && partner)
                {
                    var m = q;
                    m.Transform(Transform.Mirror(me.Mirror));
                    Moved[j] = m;
                }
            }
        }

        public void Delete(int index)
        {
            var auto = Auto();
            if (index < 0 || index >= auto.Count) return;
            Deleted.Add(index);
            var me = auto[index];
            if (MirrorMoves && me.Side != 0)
                for (int j = 0; j < auto.Count; j++)
                {
                    var o = auto[j];
                    if (o.Kind == me.Kind && o.Group == me.Group && o.Stone == me.Stone && o.Side == -me.Side) Deleted.Add(j);
                }
            if (Active == index) Active = -1;
        }

        public ProngSpot ActiveSpot(List<ProngSpot> spots)
        {
            foreach (var s in spots) if (s.Index == Active) return s;
            return spots.Count > 0 ? spots[0] : null;
        }

        public void Reset()
        {
            Moved.Clear();
            Deleted.Clear();
        }

        // Away from the stones the prong holds, on the girdle plane: where the thickness handle sits
        public Vector3d Outward(ProngSpot s)
        {
            var v = -s.Slot.In;
            if (v.Unitize()) return v;
            v = Vector3d.Zero;
            foreach (var st in Row.OrderBy(x => x.C.DistanceTo(s.P)).Take(2))
            {
                var d = s.P - st.C;
                d = d - s.Up * (d * s.Up);
                double len = d.Length;
                if (len < 1e-9) continue;
                v += d / (len * len);
            }
            if (!v.Unitize()) v = s.Slot.V;
            return v;
        }

        // Size handles stand a bit off the prong, so they do not cover its yellow point
        public const double HandleGap = 0.6;
        public Point3d DiaHandle(ProngSpot s) { return s.P + Outward(s) * ((ProngsInLine.Dia / 2 + HandleGap) / Mm); }
        public Point3d HeightHandle(ProngSpot s) { return s.P + s.Axis * ((ProngsInLine.Height + HandleGap) / Mm); }
        public Point3d DepthHandle(ProngSpot s) { return s.P - s.Axis * ((ProngsInLine.Depth + HandleGap) / Mm); }

        public Mesh PreviewMesh(ProngSpot s) { return ProngsInLine.PreviewMesh(s.P, s.Axis, Mm, Tol); }

        // Smallest hold on a stone among the prongs, and which prong it is
        public double MinHold(List<ProngSpot> spots, out int which)
        {
            which = -1;
            double best = double.MaxValue;
            foreach (var s in spots)
            {
                double h = ProngsInLine.Hold(Row, s.P, Mm);
                if (h < best) { best = h; which = s.Index; }
            }
            return best;
        }

        // The final solids: prongs (seats cut, rails added, united as asked)
        public List<Brep> Build(RhinoDoc doc, List<ProngSpot> spots)
        {
            var prongs = spots.Select(s => ProngsInLine.Prong(s.P, s.Axis, Mm, Tol)).Where(b => b != null).ToList();
            var parts = new List<Brep>(prongs);
            if (ProngsInLine.Rail) parts.AddRange(Rails(spots));
            if (ProngsInLine.Union && parts.Count > 1)
            {
                var u = Brep.CreateBooleanUnion(parts, Tol);
                if (u != null && u.Length > 0) parts = u.ToList();
            }
            if (ProngsInLine.Seat) parts = CutSeats(doc, parts);
            return parts;
        }

        // A rod under each side of the row through the prong bottoms. Between two prongs that hold the same stone
        // it bends around that stone (an arc outside the girdle), so it never goes through the stone's pavilion
        public List<Brep> Rails(List<ProngSpot> spots)
        {
            var res = new List<Brep>();
            if (Row.Count == 0) return res;
            var dir = Row[Row.Count - 1].C - Row[0].C;
            if (!dir.Unitize()) dir = Vector3d.XAxis;
            var origin = Row[0].C;
            double pr = ProngsInLine.Dia / Mm / 2;
            foreach (int side in new[] { 1, -1 })
            {
                var pts = spots.Where(s => s.Slot.Side == side)
                    .Select(s => ProngsInLine.Bottom(s.P, s.Axis, Mm))
                    .OrderBy(p => (p - origin) * dir).ToList();
                if (pts.Count < 2) continue;
                var segs = new List<Curve>();
                for (int i = 0; i + 1 < pts.Count; i++)
                {
                    var a = pts[i];
                    var b = pts[i + 1];
                    Curve seg = null;
                    foreach (var st in Row)
                    {
                        // The stone's center at the rail's depth
                        var c = st.C + st.Up * ((a - st.C) * st.Up);
                        double ra = a.DistanceTo(c), rb = b.DistanceTo(c), lim = st.R + pr + 0.25 / Mm;
                        if (ra > lim || rb > lim) continue;
                        var mid = (a - c) + (b - c);
                        if (!mid.Unitize()) continue;
                        var arc = new Arc(a, c + mid * ((ra + rb) / 2), b);
                        if (arc.IsValid) seg = new ArcCurve(arc);
                        break;
                    }
                    segs.Add(seg ?? new LineCurve(a, b));
                }
                var joined = Curve.JoinCurves(segs, Tol * 2);
                if (joined == null) continue;
                foreach (var crv in joined)
                {
                    var pipe = GP_Support.Pipe(crv, ProngsInLine.RailDia / Mm / 2, Tol);
                    if (pipe != null) res.Add(pipe);
                }
            }
            return res;
        }

        // Each part minus the stones near it: the stone sits in a seat instead of inside the metal
        List<Brep> CutSeats(RhinoDoc doc, List<Brep> parts)
        {
            var stones = new List<Brep>();
            foreach (var s in Row)
            {
                var obj = doc.Objects.FindId(s.Id);
                var b = obj != null ? Brep.TryConvertBrep(obj.Geometry) : null;
                if (b != null && b.IsSolid) stones.Add(b);
            }
            if (stones.Count == 0) return parts;
            var res = new List<Brep>();
            foreach (var p in parts)
            {
                var box = p.GetBoundingBox(false);
                var near = stones.Where(st => { var bb = st.GetBoundingBox(false); bb.Inflate(Tol); return BoxesTouch(box, bb); }).ToList();
                Brep[] cut = near.Count > 0 ? Brep.CreateBooleanDifference(new[] { p }, near, Tol) : null;
                if (cut != null && cut.Length > 0) res.AddRange(cut);
                else res.Add(p);
            }
            return res;
        }

        static bool BoxesTouch(BoundingBox a, BoundingBox b)
        {
            return a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y && a.Min.Z <= b.Max.Z && b.Min.Z <= a.Max.Z;
        }
    }

    // The prongs and their handles: yellow — move a prong, blue — thickness, green — height, purple — depth
    class ProngsLiveConduit : DisplayConduit
    {
        public ProngsEdit Edit;
        public List<ProngSpot> Spots = new List<ProngSpot>();
        public int HeldIndex = -1;
        public int HeldKind = -1;
        List<Mesh> m_meshes = new List<Mesh>();
        List<Brep> m_rails = new List<Brep>();
        static readonly DisplayMaterial Gray = new DisplayMaterial(SColor.FromArgb(190, 190, 195), 0);
        static readonly DisplayMaterial Gold = new DisplayMaterial(SColor.FromArgb(235, 200, 70), 0);
        public static readonly SColor Yellow = SColor.FromArgb(255, 215, 0);
        public static readonly SColor Blue = SColor.FromArgb(30, 110, 255);
        public static readonly SColor Green = SColor.FromArgb(20, 190, 60);
        public static readonly SColor Purple = SColor.FromArgb(170, 60, 220);
        public static readonly SColor Red = SColor.FromArgb(230, 30, 30);

        public void Set(List<ProngSpot> spots)
        {
            Spots = spots;
            m_meshes = spots.Select(s => Edit.PreviewMesh(s)).ToList();
            m_rails = ProngsInLine.Rail ? Edit.Rails(spots) : new List<Brep>();
        }

        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            foreach (var m in m_meshes) if (m != null) e.IncludeBoundingBox(m.GetBoundingBox(false));
            foreach (var b in m_rails) e.IncludeBoundingBox(b.GetBoundingBox(false));
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            for (int i = 0; i < m_meshes.Count && i < Spots.Count; i++)
                if (m_meshes[i] != null) e.Display.DrawMeshShaded(m_meshes[i], Spots[i].Index == HeldIndex ? Gold : Gray);
            foreach (var b in m_rails) e.Display.DrawBrepShaded(b, Gray);
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            e.Display.EnableDepthTesting(false);
            var act = Edit.ActiveSpot(Spots);
            foreach (var s in Spots)
            {
                bool held = s.Index == HeldIndex && HeldKind == 0;
                bool active = act != null && s.Index == act.Index;
                e.Display.DrawPoint(s.P, PointStyle.RoundSimple, held ? 12 : (active ? 10 : 8), held ? SColor.FromArgb(255, 245, 120) : Yellow);
                if (Edit.ShowAllGrip && !held)
                {
                    double hold = ProngsInLine.Hold(Edit.Row, s.P, Edit.Mm);
                    var at = e.Viewport.WorldToClient(Edit.HeightHandle(s));
                    e.Display.Draw2dText(hold.ToString("0.00"), hold < 0.05 ? Red : Blue, new Point2d(at.X + 8, at.Y - 8), false, 14);
                }
            }
            if (act != null)
            {
                e.Display.DrawPoint(Edit.DiaHandle(act), PointStyle.RoundSimple, HeldKind == 1 ? 12 : 9, Blue);
                e.Display.DrawPoint(Edit.HeightHandle(act), PointStyle.RoundSimple, HeldKind == 2 ? 12 : 9, Green);
                e.Display.DrawPoint(Edit.DepthHandle(act), PointStyle.RoundSimple, HeldKind == 3 ? 12 : 9, Purple);
            }
            // While dragging: the number that is being changed, next to the prong
            ProngSpot h = Spots.FirstOrDefault(s => s.Index == HeldIndex);
            if (h != null && HeldKind >= 0)
            {
                string text;
                SColor color;
                if (HeldKind == 0)
                {
                    double hold = ProngsInLine.Hold(Edit.Row, h.P, Edit.Mm);
                    text = hold.ToString("0.00");
                    color = hold < 0.05 ? Red : Blue;
                }
                else if (HeldKind == 1) { text = "Ø " + ProngsInLine.Dia.ToString("0.00"); color = Blue; }
                else if (HeldKind == 2) { text = "высота " + ProngsInLine.Height.ToString("0.00"); color = Green; }
                else { text = "глубина " + ProngsInLine.Depth.ToString("0.00"); color = Purple; }
                var at = e.Viewport.WorldToClient(Edit.HeightHandle(h));
                e.Display.Draw2dText(text, color, new Point2d(at.X + 18, at.Y - 18), false, 30);
            }
            e.Display.EnableDepthTesting(true);
        }
    }

    // Press on a handle, drag with the button held, let go: the prongs change while the mouse moves
    class ProngsDragGet : GetPoint
    {
        public ProngsEdit Edit;
        public ProngsLiveConduit Conduit;
        public Action Changed;
        public int Kind = -1;
        public int Index = -1;
        public bool Moved;
        ProngSpot m_grab;

        // Handle under the cursor (within 14 pixels): the nearest one wins, a prong's yellow point on a tie
        public static void Pick(ProngsEdit edit, List<ProngSpot> spots, RhinoViewport vp, System.Drawing.Point wp,
            out int kind, out ProngSpot spot)
        {
            kind = -1;
            spot = null;
            double best = 14;
            Func<Point3d, double> px = p =>
            {
                var s = vp.WorldToClient(p);
                return Math.Sqrt((s.X - wp.X) * (s.X - wp.X) + (s.Y - wp.Y) * (s.Y - wp.Y));
            };
            var act = edit.ActiveSpot(spots);
            if (act != null)
            {
                var hs = new[] { edit.DiaHandle(act), edit.HeightHandle(act), edit.DepthHandle(act) };
                for (int k = 0; k < 3; k++)
                {
                    double d = px(hs[k]) + 2;
                    if (d < best) { best = d; kind = k + 1; spot = act; }
                }
            }
            foreach (var s in spots)
            {
                double d = px(s.P);
                if (d < best) { best = d; kind = 0; spot = s; }
            }
        }

        protected override void OnMouseDown(GetPointMouseEventArgs e)
        {
            base.OnMouseDown(e);
            Pick(Edit, Conduit.Spots, e.Viewport, e.WindowPoint, out Kind, out m_grab);
            if (Kind < 0) return;
            Index = m_grab.Index;
            if (Kind == 0) Edit.Active = Index;
            Conduit.HeldIndex = Index;
            Conduit.HeldKind = Kind;
            e.Viewport.ParentView.Redraw();
        }

        protected override void OnMouseMove(GetPointMouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Kind < 0 || !e.LeftButtonDown) return;
            Line line;
            if (!e.Viewport.GetFrustumLine(e.WindowPoint.X, e.WindowPoint.Y, out line)) return;
            if (!Apply(line)) return;
            Moved = true;
            Conduit.Set(Edit.Spots());
            if (Changed != null) Changed();
            e.Viewport.ParentView.Redraw();
        }

        // The prong or the size follows the mouse ray
        public bool Apply(Line ray)
        {
            if (m_grab == null) return false;
            double mm = Edit.Mm;
            if (Kind == 0 || Kind == 1)
            {
                double t;
                if (!Rhino.Geometry.Intersect.Intersection.LinePlane(ray, new Plane(m_grab.P, m_grab.Up), out t)) return false;
                var q = ray.PointAt(t);
                if (Kind == 0) Edit.Move(Index, q);
                else ProngsInLine.Dia = Math.Round(Math.Max(0.2, Math.Min(5, 2 * (q.DistanceTo(m_grab.P) * mm - ProngsEdit.HandleGap))), 2);
                return true;
            }
            var ax = m_grab.Axis;
            var axis = new Line(m_grab.P - ax * 1000, m_grab.P + ax * 1000);
            double a, b;
            if (!Rhino.Geometry.Intersect.Intersection.LineLine(axis, ray, out a, out b)) return false;
            double h = (axis.PointAt(a) - m_grab.P) * ax * mm;
            if (Kind == 2) ProngsInLine.Height = Math.Round(Math.Max(0, Math.Min(5, h - ProngsEdit.HandleGap)), 2);
            else ProngsInLine.Depth = Math.Round(Math.Max(0, Math.Min(10, -h - ProngsEdit.HandleGap)), 2);
            return true;
        }
    }

    [Guid("b27e4c90-1d6a-4f35-8e2b-7c94a0d3f612")]
    public class GP_ProngsInLine : GoldCommand
    {
        public override string EnglishName { get { return "GP_ProngsInLine"; } }

        // The prongs being edited by hand right now (tests look at it)
        internal static ProngsEdit Current;

        static List<RowStone> Stones(List<StoneOutline> outlines)
        {
            return outlines.Select(s => new RowStone { C = s.Plane.Origin, Up = s.Plane.ZAxis, R = GirdleSolids.Radius(s), Id = s.SourceId }).ToList();
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var outlines = GP_GemCutter.PickStones(doc, "Выберите камни ряда (Enter — все камни со слоя Gems)");
            if (outlines == null) return Result.Cancel;
            var row = ProngsInLine.Order(Stones(outlines));
            var edit = new ProngsEdit { Row = row, Mm = mm, Tol = tol };

            List<ProngSpot> spots = mode == RunMode.Interactive ? EditByHand(doc, edit) : edit.Spots();
            if (spots == null) return Result.Cancel;

            var attr = doc.CreateDefaultAttributes();
            attr.LayerIndex = Util.EnsureLayer(doc, "Prongs", SColor.FromArgb(212, 175, 55));
            var ids = new List<Guid>();
            foreach (var b in edit.Build(doc, spots)) ids.Add(doc.Objects.AddBrep(b, attr));
            if (ids.Count > 1) doc.Groups.Add(ids);
            RhinoApp.WriteLine(string.Format("Крапанов в линию: {0} на {1} камней, объектов: {2} (слой Prongs).", spots.Count, row.Count, ids.Count));
            doc.Views.Redraw();
            return ids.Count > 0 ? Result.Success : Result.Failure;
        }

        // The panel on the right: every setting as a field or a check box. Changes show on the prongs at once
        static GoldWindow Panel(ProngsEdit edit, Action changed)
        {
            var w = new GoldWindow("крапаны в линию", "Крапаны в линию");
            w.Section("Расстановка");
            var fDouble = w.Pills("Крапаны между камнями", new[] { "Общие", "Двойные" }, ProngsInLine.Double ? 1 : 0);
            w.Note("Общие — один крапан держит два камня. Двойные — у каждого камня свои крапаны с обеих сторон.");
            var fAngle2 = w.Number("Угол двойных крапанов, °", ProngsInLine.DoubleAngle, 10, 80, 0, 1, 15, 75);
            var fBoth = w.Toggle("С обеих сторон ряда", ProngsInLine.BothSides);
            var fFlip = w.Toggle("Другая сторона (когда с одной)", ProngsInLine.Flip);
            var fEnds = w.Toggle("Крапаны на концах ряда", ProngsInLine.Ends);
            var fEndCount = w.Pills("Крапанов на конце", new[] { "1", "2", "3" }, ProngsInLine.EndCount - 1);
            var fEndAngle = w.Number("Угол крапанов на концах, °", ProngsInLine.EndAngle, 0, 90, 0, 1, 0, 80);
            w.Section("Крапан, мм");
            var fDia = w.Number("Диаметр крапана", ProngsInLine.Dia, 0.2, 5, 2, 0.05, 0.3, 1.5);
            var fHeight = w.Number("Высота над рундистом", ProngsInLine.Height, 0, 5, 2, 0.05, 0, 1.5);
            var fDepth = w.Number("Глубина под рундистом", ProngsInLine.Depth, 0, 10, 2, 0.1, 0.2, 3);
            var fGrip = w.Number("Захват камня", ProngsInLine.Grip, 0, 1, 2, 0.01, 0, 0.4);
            var fHead = w.Pills("Головка", ProngsInLine.HeadNames, ProngsInLine.Head);
            var fTaper = w.Number("Сужение книзу (0 — ровный)", ProngsInLine.Taper, 0, 0.7, 2, 0.05, 0, 0.7);
            var fLean = w.Number("Наклон на камень, °", ProngsInLine.Lean, -20, 30, 0, 1, -10, 25);
            var fGap = w.Number("Мин. зазор между крапанами", ProngsInLine.MinGap, 0, 2, 2, 0.05, 0, 0.5);
            w.Section("Дополнительно");
            var fRail = w.Toggle("Нижняя планка (соединить крапаны снизу)", ProngsInLine.Rail);
            var fRailDia = w.Number("Толщина планки", ProngsInLine.RailDia, 0.2, 3, 2, 0.05, 0.3, 1.5);
            var fSeat = w.Toggle("Вырезать посадку под камень", ProngsInLine.Seat);
            var fUnion = w.Toggle("Объединить в одно тело", ProngsInLine.Union);
            w.Section("Мышью");
            var fMirror = w.Toggle("Симметрично: пара с другой стороны повторяет", edit.MirrorMoves);
            var fAll = w.Toggle("Двигать все такие же крапаны сразу", edit.AllAlike);
            var fGrips = w.Toggle("Показывать захват у всех крапанов", edit.ShowAllGrip);
            w.Note("Жёлтая точка — тянуть крапан. Синяя — толщина, зелёная — высота, фиолетовая — глубина (у всех сразу).");
            w.Button("Удалить выбранный крапан", () => { edit.Delete(edit.Active < 0 ? 0 : edit.Active); changed(); });
            w.Button("Сбросить ручные правки", () => { edit.Reset(); changed(); });
            w.Changed += () =>
            {
                ProngsInLine.Double = fDouble.Index == 1;
                ProngsInLine.DoubleAngle = fAngle2.Value;
                ProngsInLine.BothSides = fBoth.Value;
                ProngsInLine.Flip = fFlip.Value;
                ProngsInLine.Ends = fEnds.Value;
                ProngsInLine.EndCount = fEndCount.Index + 1;
                ProngsInLine.EndAngle = fEndAngle.Value;
                ProngsInLine.Dia = fDia.Value;
                ProngsInLine.Height = fHeight.Value;
                ProngsInLine.Depth = fDepth.Value;
                ProngsInLine.Grip = fGrip.Value;
                ProngsInLine.Head = fHead.Index;
                ProngsInLine.Taper = fTaper.Value;
                ProngsInLine.Lean = fLean.Value;
                ProngsInLine.MinGap = fGap.Value;
                ProngsInLine.Rail = fRail.Value;
                ProngsInLine.RailDia = fRailDia.Value;
                ProngsInLine.Seat = fSeat.Value;
                ProngsInLine.Union = fUnion.Value;
                edit.MirrorMoves = fMirror.Value;
                edit.AllAlike = fAll.Value;
                edit.ShowAllGrip = fGrips.Value;
                fAngle2.Enabled = ProngsInLine.Double;
                fFlip.Enabled = !ProngsInLine.BothSides;
                fEndAngle.Enabled = ProngsInLine.Ends && ProngsInLine.EndCount >= 2;
                fRailDia.Enabled = ProngsInLine.Rail;
                changed();
            };
            w.OnInfo(() =>
            {
                var spots = edit.Spots();
                int weak;
                double hold = edit.MinHold(spots, out weak);
                string text = string.Format("Камней: {0}, крапанов: {1}. Меньше всего держит: {2:0.00} мм", edit.Row.Count, spots.Count, hold);
                if (hold < 0.05) text += "\nОсторожно: есть крапан, который почти не держит камень (красное число).";
                if (edit.Moved.Count > 0 || edit.Deleted.Count > 0)
                    text += string.Format("\nРучных правок: сдвинуто {0}, удалено {1}.", edit.Moved.Count, edit.Deleted.Count);
                return text;
            });
            return w;
        }

        // The prongs stand on the stones right away and are pulled by hand; the panel on the right holds every setting.
        // СОЗДАТЬ or Enter — make the prongs, Отмена or Esc — cancel.
        static List<ProngSpot> EditByHand(RhinoDoc doc, ProngsEdit edit)
        {
            var conduit = new ProngsLiveConduit { Edit = edit };
            GoldWindow panel = null;
            Action changed = () =>
            {
                conduit.Set(edit.Spots());
                doc.Views.Redraw();
            };
            Action refreshPanel = () => { if (panel != null) panel.RequestRefresh(); };
            conduit.Set(edit.Spots());
            conduit.Enabled = true;
            Current = edit;
            edit.Finish = 0;
            if (GoldWindow.LiveEnabled)
            {
                panel = Panel(edit, changed);
                panel.ShowTool(doc, "СОЗДАТЬ", () => { edit.Finish = 1; RhinoApp.SendKeystrokes("", true); },
                    "Отмена", () => { if (edit.Finish == 0) { edit.Finish = 2; RhinoApp.SendKeystrokes("", true); } });
            }
            try
            {
                while (true)
                {
                    conduit.HeldIndex = -1;
                    conduit.HeldKind = -1;
                    conduit.Set(edit.Spots());
                    doc.Views.Redraw();
                    var gp = new ProngsDragGet { Edit = edit, Conduit = conduit, Changed = refreshPanel };
                    gp.SetCommandPrompt("Тяните мышкой: жёлтая — крапан, синяя — толщина, зелёная — высота, фиолетовая — глубина. Enter — создать");
                    gp.AcceptNothing(true);
                    gp.PermitObjectSnap(false);
                    var tDouble = new OptionToggle(ProngsInLine.Double, "No", "Yes");
                    var tBoth = new OptionToggle(ProngsInLine.BothSides, "No", "Yes");
                    var oDia = new OptionDouble(ProngsInLine.Dia, 0.2, 5);
                    var oHeight = new OptionDouble(ProngsInLine.Height, 0, 5);
                    gp.AddOptionToggle("Double", ref tDouble);
                    gp.AddOptionToggle("BothSides", ref tBoth);
                    gp.AddOptionDouble("Diameter", ref oDia);
                    gp.AddOptionDouble("Height", ref oHeight);
                    int optDelete = gp.AddOption("Delete");
                    int optReset = gp.AddOption("Reset");
                    var r = gp.Get(true);
                    if (edit.Finish == 2) return null;
                    if (edit.Finish == 1 || r == GetResult.Nothing) return edit.Spots();
                    if (r == GetResult.Option)
                    {
                        if (gp.OptionIndex() == optDelete) edit.Delete(edit.Active < 0 ? 0 : edit.Active);
                        else if (gp.OptionIndex() == optReset) edit.Reset();
                        else if (panel != null)
                        {
                            // Typed in the command line: the panel shows the new values (and applies them)
                            panel.SetField("Крапаны между камнями", tDouble.CurrentValue ? 1 : 0);
                            panel.SetField("С обеих сторон ряда", tBoth.CurrentValue);
                            panel.SetField("Диаметр крапана", oDia.CurrentValue);
                            panel.SetField("Высота над рундистом", oHeight.CurrentValue);
                        }
                        else
                        {
                            ProngsInLine.Double = tDouble.CurrentValue;
                            ProngsInLine.BothSides = tBoth.CurrentValue;
                            ProngsInLine.Dia = oDia.CurrentValue;
                            ProngsInLine.Height = oHeight.CurrentValue;
                        }
                        refreshPanel();
                        continue;
                    }
                    if (r != GetResult.Point) return null;
                    if (gp.Kind >= 1 && panel != null)
                    {
                        // A size was dragged: the panel numbers follow
                        panel.SetField("Диаметр крапана", ProngsInLine.Dia);
                        panel.SetField("Высота над рундистом", ProngsInLine.Height);
                        panel.SetField("Глубина под рундистом", ProngsInLine.Depth);
                    }
                    if (gp.Moved && gp.Kind == 0)
                    {
                        var s = edit.Spots().FirstOrDefault(x => x.Index == gp.Index);
                        if (s != null) RhinoApp.WriteLine(string.Format("Захват камня: {0:0.00} мм", ProngsInLine.Hold(edit.Row, s.P, edit.Mm)));
                    }
                    else if (!gp.Moved && gp.Kind == 0) edit.Active = gp.Index;
                    refreshPanel();
                }
            }
            finally
            {
                Current = null;
                if (panel != null)
                {
                    if (edit.Finish == 0) edit.Finish = 3;
                    panel.CloseTool();
                }
                conduit.Enabled = false;
                doc.Views.Redraw();
            }
        }
    }
}
