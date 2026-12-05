using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using Command = Rhino.Commands.Command;
using SColor = System.Drawing.Color;

namespace GoldPlus
{
    // Position-based physics: particles with gravity, distance links (chains, ropes),
    // collisions with each other, with collider meshes and with the floor plane
    class PhysicsWorld
    {
        public Point3d[] P, Prev, P0;
        public double[] InvMass, Radius;
        public int[] Owner;               // particle -> body (collisions inside a chain skip close neighbours)
        public int[] Order;               // position inside its chain/rope
        public readonly List<int[]> Links = new List<int[]>();
        public readonly List<double> Rest = new List<double>();
        public readonly List<Mesh> Colliders = new List<Mesh>();
        public bool Floor;
        public double FloorZ;
        public double Gravity = 9810;     // mm/s²
        public double Damping = 0.995;
        public double Friction = 0.5;
        public int Steps;

        const double Dt = 1.0 / 120;

        public void Init(List<Point3d> pts, List<double> radius, List<int> owner, List<int> order, List<bool> fixedPt, double mm)
        {
            int n = pts.Count;
            P = pts.ToArray();
            Prev = pts.ToArray();
            P0 = pts.ToArray();
            Radius = radius.ToArray();
            Owner = owner.ToArray();
            Order = order.ToArray();
            InvMass = fixedPt.Select(f => f ? 0.0 : 1.0).ToArray();
            Gravity = 9810 / mm;
            Steps = 0;
        }

        public void Reset()
        {
            for (int i = 0; i < P.Length; i++)
            {
                P[i] = P0[i];
                Prev[i] = P0[i];
            }
            Steps = 0;
        }

        public double Step(int iterations = 8)
        {
            var g = new Vector3d(0, 0, -Gravity * Dt * Dt);
            for (int i = 0; i < P.Length; i++)
            {
                if (InvMass[i] == 0) continue;
                var v = (P[i] - Prev[i]) * Damping;
                Prev[i] = P[i];
                P[i] = P[i] + v + g;
            }
            for (int it = 0; it < iterations; it++)
            {
                SolveLinks();
                SolveContacts();
                SolveColliders();
            }
            Steps++;
            double maxV = 0;
            for (int i = 0; i < P.Length; i++) if (InvMass[i] > 0) maxV = Math.Max(maxV, P[i].DistanceTo(Prev[i]));
            return maxV / Dt;
        }

        void SolveLinks()
        {
            for (int k = 0; k < Links.Count; k++)
            {
                int a = Links[k][0], b = Links[k][1];
                double w = InvMass[a] + InvMass[b];
                if (w == 0) continue;
                var d = P[b] - P[a];
                double len = d.Length;
                if (len < 1e-12) continue;
                var corr = d * ((len - Rest[k]) / len / w);
                P[a] += corr * InvMass[a];
                P[b] -= corr * InvMass[b];
            }
        }

        // Particle-particle contacts with a spatial hash
        void SolveContacts()
        {
            double cell = Radius.Max() * 2;
            if (cell <= 0) return;
            var grid = new Dictionary<long, List<int>>();
            Func<double, long> c = x => (long)Math.Floor(x / cell);
            for (int i = 0; i < P.Length; i++)
            {
                long key = Key(c(P[i].X), c(P[i].Y), c(P[i].Z));
                List<int> list;
                if (!grid.TryGetValue(key, out list)) grid[key] = list = new List<int>();
                list.Add(i);
            }
            for (int i = 0; i < P.Length; i++)
            {
                long cx = c(P[i].X), cy = c(P[i].Y), cz = c(P[i].Z);
                for (long dx = -1; dx <= 1; dx++)
                    for (long dy = -1; dy <= 1; dy++)
                        for (long dz = -1; dz <= 1; dz++)
                        {
                            List<int> list;
                            if (!grid.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out list)) continue;
                            foreach (int j in list)
                            {
                                if (j <= i) continue;
                                if (Owner[i] == Owner[j] && Math.Abs(Order[i] - Order[j]) <= 2) continue;
                                double w = InvMass[i] + InvMass[j];
                                if (w == 0) continue;
                                var d = P[j] - P[i];
                                double len = d.Length, min = Radius[i] + Radius[j];
                                if (len >= min || len < 1e-12) continue;
                                var corr = d * ((len - min) / len / w);
                                P[i] += corr * InvMass[i];
                                P[j] -= corr * InvMass[j];
                            }
                        }
            }
        }

        static long Key(long x, long y, long z)
        {
            return (x * 73856093) ^ (y * 19349663) ^ (z * 83492791);
        }

        // Keep particles on the side of the collider they came from, slide with friction
        void SolveColliders()
        {
            for (int i = 0; i < P.Length; i++)
            {
                if (InvMass[i] == 0) continue;
                double r = Radius[i];
                foreach (var m in Colliders)
                {
                    Point3d q;
                    Vector3d n;
                    if (m.ClosestPoint(P[i], out q, out n, r * 4) < 0) continue;
                    if (!n.Unitize()) continue;
                    double side = (Prev[i] - q) * n >= 0 ? 1 : -1;
                    double dist = (P[i] - q) * n * side;
                    if (dist >= r) continue;
                    P[i] = P[i] + n * side * (r - dist);
                    Rub(i, n);
                }
                if (Floor && P[i].Z - r < FloorZ)
                {
                    P[i] = new Point3d(P[i].X, P[i].Y, FloorZ + r);
                    Rub(i, Vector3d.ZAxis);
                }
            }
        }

        void Rub(int i, Vector3d n)
        {
            var v = P[i] - Prev[i];
            var tangential = v - n * (v * n);
            Prev[i] = Prev[i] + tangential * Friction;
        }
    }

    // What a simulated object is made of and how to turn particles back into its new placement
    class SimBody
    {
        public RhinoObject Source;
        public int Kind;                 // 0 rigid (one particle), 1 chain of blocks, 2 rope curve
        public List<int> Particles = new List<int>();
        public List<RhinoObject> Links = new List<RhinoObject>();   // chain: the block instances in order
        public List<Vector3d> Dir0 = new List<Vector3d>();
        public bool Closed;
        public Mesh Display;             // rigid body look, in world coordinates at the start
        public List<Mesh> LinkDisplay = new List<Mesh>();
    }

    class SimPreview : Rhino.Display.DisplayConduit
    {
        public PhysicsWorld World;
        public List<SimBody> Bodies;
        readonly Rhino.Display.DisplayMaterial m_mat = new Rhino.Display.DisplayMaterial(SColor.FromArgb(235, 190, 90), 0.0);
        readonly Rhino.Display.DisplayMaterial m_fixed = new Rhino.Display.DisplayMaterial(SColor.FromArgb(120, 200, 140), 0.0);

        protected override void CalculateBoundingBox(Rhino.Display.CalculateBoundingBoxEventArgs e)
        {
            var box = new BoundingBox(World.P);
            box.Inflate(World.Radius.Max() * 4);
            e.IncludeBoundingBox(box);
        }

        protected override void PostDrawObjects(Rhino.Display.DrawEventArgs e)
        {
            foreach (var b in Bodies)
            {
                if (b.Kind == 0)
                {
                    int i = b.Particles[0];
                    var m = b.Display.DuplicateMesh();
                    m.Translate(World.P[i] - World.P0[i]);
                    e.Display.DrawMeshShaded(m, World.InvMass[i] == 0 ? m_fixed : m_mat);
                }
                else if (b.Kind == 1)
                {
                    for (int k = 0; k < b.Particles.Count; k++)
                    {
                        var m = b.LinkDisplay[k].DuplicateMesh();
                        m.Transform(Simulation.LinkTransform(World, b, k));
                        e.Display.DrawMeshShaded(m, World.InvMass[b.Particles[k]] == 0 ? m_fixed : m_mat);
                    }
                }
                else
                {
                    var pts = b.Particles.Select(i => World.P[i]).ToList();
                    if (b.Closed) pts.Add(pts[0]);
                    e.Display.DrawPolyline(pts, SColor.FromArgb(235, 190, 90), 3);
                }
            }
        }
    }

    static class Simulation
    {
        // Rotation that turns the link's starting direction into its current one, around its moved center
        public static Transform LinkTransform(PhysicsWorld w, SimBody b, int k)
        {
            int i = b.Particles[k];
            var dir = Direction(w.P, b, k);
            var rot = Transform.Rotation(b.Dir0[k], dir, w.P0[i]);
            return Transform.Translation(w.P[i] - w.P0[i]) * rot;
        }

        public static Vector3d Direction(Point3d[] P, SimBody b, int k)
        {
            int n = b.Particles.Count;
            int a = k > 0 ? k - 1 : (b.Closed ? n - 1 : k);
            int c = k < n - 1 ? k + 1 : (b.Closed ? 0 : k);
            var d = P[b.Particles[c]] - P[b.Particles[a]];
            if (!d.Unitize()) d = Vector3d.XAxis;
            return d;
        }

        static double MedianDim(BoundingBox box, int which)
        {
            var dims = new[] { box.Diagonal.X, box.Diagonal.Y, box.Diagonal.Z }.OrderBy(x => x).ToArray();
            return dims[which];
        }

        // Turns the selection into bodies and particles: chains (3+ blocks of one definition in one group),
        // ropes (curves), and rigid bodies (everything else, one particle each)
        public static PhysicsWorld Build(RhinoDoc doc, List<RhinoObject> objects, HashSet<Guid> anchors,
            List<BoundingBox> anchorBoxes, double ropeStep, double ropeThickness, out List<SimBody> bodies)
        {
            double mm = Util.ToMm(doc);
            bodies = new List<SimBody>();
            var pts = new List<Point3d>();
            var rad = new List<double>();
            var owner = new List<int>();
            var order = new List<int>();
            var fixedPt = new List<bool>();
            var world = new PhysicsWorld();
            Func<Point3d, RhinoObject, bool> isFixed = (p, o) =>
                anchors.Contains(o.Id) || anchorBoxes.Any(bx => bx.Contains(p));

            // Chains
            var used = new HashSet<Guid>();
            var instances = objects.OfType<InstanceObject>().ToList();
            var clusters = instances.GroupBy(o => o.InstanceDefinition.Index + "|" +
                string.Join(",", o.Attributes.GetGroupList() ?? new int[0])).Where(g => g.Count() >= 3);
            foreach (var cl in clusters)
            {
                var links = cl.ToList();
                var centers = links.ToDictionary(o => o.Id, o => o.Geometry.GetBoundingBox(true).Center);
                var mid = new Point3d(centers.Values.Average(p => p.X), centers.Values.Average(p => p.Y), centers.Values.Average(p => p.Z));
                var start = links.OrderByDescending(o => centers[o.Id].DistanceTo(mid)).First();
                var ordered = new List<InstanceObject> { start };
                var left = new HashSet<InstanceObject>(links);
                left.Remove(start);
                while (left.Count > 0)
                {
                    var last = centers[ordered[ordered.Count - 1].Id];
                    var next = left.OrderBy(o => centers[o.Id].DistanceTo(last)).First();
                    ordered.Add(next);
                    left.Remove(next);
                }
                var steps = new List<double>();
                for (int k = 1; k < ordered.Count; k++) steps.Add(centers[ordered[k].Id].DistanceTo(centers[ordered[k - 1].Id]));
                double median = steps.OrderBy(x => x).ElementAt(steps.Count / 2);
                var defBox = BoundingBox.Empty;
                foreach (var g in ordered[0].InstanceDefinition.GetObjects()) defBox.Union(g.Geometry.GetBoundingBox(true));
                double r = MedianDim(defBox, 1) / 2 * 0.9;

                var body = new SimBody { Source = ordered[0], Kind = 1 };
                body.Closed = centers[ordered[ordered.Count - 1].Id].DistanceTo(centers[ordered[0].Id]) < median * 1.6;
                int bodyIndex = bodies.Count;
                for (int k = 0; k < ordered.Count; k++)
                {
                    var o = ordered[k];
                    body.Particles.Add(pts.Count);
                    body.Links.Add(o);
                    pts.Add(centers[o.Id]);
                    rad.Add(r);
                    owner.Add(bodyIndex);
                    order.Add(k);
                    fixedPt.Add(isFixed(centers[o.Id], o));
                    var lm = Util.ObjectMesh(o, MeshingParameters.FastRenderMesh);
                    body.LinkDisplay.Add(lm ?? new Mesh());
                    used.Add(o.Id);
                }
                int count = body.Particles.Count;
                for (int k = 0; k + 1 < count; k++) world.Links.Add(new[] { body.Particles[k], body.Particles[k + 1] });
                if (body.Closed) world.Links.Add(new[] { body.Particles[count - 1], body.Particles[0] });
                bodies.Add(body);
            }

            foreach (var o in objects)
            {
                if (used.Contains(o.Id)) continue;
                var crv = o.Geometry as Curve;
                int bodyIndex = bodies.Count;
                if (crv != null)
                {
                    // Rope: particles every ropeStep along the curve
                    var body = new SimBody { Source = o, Kind = 2, Closed = crv.IsClosed };
                    int n = (int)Math.Max(4, Math.Min(400, crv.GetLength() / (ropeStep / mm)));
                    var ts = crv.DivideByCount(n, !crv.IsClosed);
                    if (ts == null) continue;
                    for (int k = 0; k < ts.Length; k++)
                    {
                        var p = crv.PointAt(ts[k]);
                        body.Particles.Add(pts.Count);
                        pts.Add(p);
                        rad.Add(ropeThickness / mm / 2);
                        owner.Add(bodyIndex);
                        order.Add(k);
                        fixedPt.Add(isFixed(p, o));
                    }
                    bodies.Add(body);
                    continue;
                }
                var mesh = Util.ObjectMesh(o, MeshingParameters.FastRenderMesh);
                if (mesh == null) continue;
                var box = o.Geometry.GetBoundingBox(true);
                var rb = new SimBody { Source = o, Kind = 0, Display = mesh };
                rb.Particles.Add(pts.Count);
                pts.Add(box.Center);
                rad.Add(MedianDim(box, 1) / 2);
                owner.Add(bodyIndex);
                order.Add(0);
                fixedPt.Add(isFixed(box.Center, o));
                bodies.Add(rb);
            }

            world.Init(pts, rad, owner, order, fixedPt, mm);
            // Ropes: link consecutive particles with their starting distances
            foreach (var b in bodies.Where(b => b.Kind == 2))
            {
                int count = b.Particles.Count;
                for (int k = 0; k + 1 < count; k++) world.Links.Add(new[] { b.Particles[k], b.Particles[k + 1] });
                if (b.Closed) world.Links.Add(new[] { b.Particles[count - 1], b.Particles[0] });
            }
            foreach (var l in world.Links) world.Rest.Add(world.P0[l[0]].DistanceTo(world.P0[l[1]]));
            foreach (var b in bodies.Where(b => b.Kind == 1))
                for (int k = 0; k < b.Particles.Count; k++) b.Dir0.Add(Direction(world.P0, b, k));
            return world;
        }

        // Writes the result into the document
        public static int Apply(RhinoDoc doc, PhysicsWorld w, List<SimBody> bodies)
        {
            int changed = 0;
            foreach (var b in bodies)
            {
                if (b.Kind == 0)
                {
                    int i = b.Particles[0];
                    if (w.P[i].DistanceTo(w.P0[i]) < 1e-9) continue;
                    doc.Objects.Transform(b.Source.Id, Transform.Translation(w.P[i] - w.P0[i]), true);
                    changed++;
                }
                else if (b.Kind == 1)
                {
                    for (int k = 0; k < b.Links.Count; k++) doc.Objects.Transform(b.Links[k].Id, LinkTransform(w, b, k), true);
                    changed++;
                }
                else
                {
                    var pts = b.Particles.Select(i => w.P[i]).ToList();
                    var crv = Util.Interpolate(pts, b.Closed);
                    if (crv != null && doc.Objects.Replace(b.Source.Id, crv)) changed++;
                }
            }
            return changed;
        }
    }

    // Small always-on-top control window while the simulation runs (the command waits for Enter/Esc meanwhile)
    class SimPanel : Form
    {
        public bool Cancelled;
        readonly Label m_status = GoldUI.Info();
        readonly GoldButton m_play;
        readonly CheckBox m_floor;
        bool m_running;

        public SimPanel(bool floor, Action<bool> setRunning, Action reset, Action<bool> setFloor, Action finish)
        {
            Title = "GoldPlus — симуляция";
            BackgroundColor = GoldUI.Bg;
            Padding = new Padding(12);
            Resizable = false;
            Topmost = true;
            Maximizable = false;
            Minimizable = false;
            ShowInTaskbar = false;

            m_play = new GoldButton("▶  Старт", true, 140, 36);
            var reset2 = new GoldButton("⟲  Сброс", false, 100, 36);
            var apply = new GoldButton("Применить", true, 140, 34);
            var cancel = new GoldButton("Отмена", false, 100, 34);
            m_floor = GoldUI.Check("Пол (плоскость XY)", floor);
            m_status.Width = 260;

            m_play.Click += (s, e) =>
            {
                m_running = !m_running;
                setRunning(m_running);
            };
            reset2.Click += (s, e) => reset();
            m_floor.CheckedChanged += (s, e) => setFloor(m_floor.Checked == true);
            apply.Click += (s, e) => finish();
            cancel.Click += (s, e) => { Cancelled = true; finish(); };
            Closed += (s, e) => { if (!m_done) { Cancelled = true; finish(); } };

            var layout = new DynamicLayout { Spacing = new Size(8, 10) };
            layout.AddRow(GoldUI.Title("СИМУЛЯЦИЯ"));
            layout.AddRow(new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(m_play, reset2, null) } });
            layout.AddRow(GoldUI.CheckRow(m_floor));
            layout.AddRow(m_status);
            layout.AddRow(new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(apply, cancel, null) } });
            Content = layout;
        }

        bool m_done;
        public void Done() { m_done = true; }

        public void Status(string text) { m_status.Text = text; }
    }

    // Physics like GG "Simulation Mesh Body": objects fall, chains and ropes hang, everything collides with
    // the chosen bodies (dish, bust, ring…) and the floor; anchors stay in place.
    [Guid("32595794-6963-4be9-bea4-dd8df8a69381")]
    public class GP_Simulation : GoldCommand
    {
        static bool s_floor = true;
        static int s_steps = 600;
        static double s_ropeStep = 1.0;
        static double s_ropeThickness = 0.8;

        public override string EnglishName { get { return "GP_Simulation"; } }

        static List<RhinoObject> PickOptional(RhinoDoc doc, string prompt, ObjectType filter)
        {
            doc.Objects.UnselectAll();
            var go = new GetObject();
            go.SetCommandPrompt(prompt);
            go.GeometryFilter = filter;
            go.GroupSelect = true;
            go.AcceptNothing(true);
            go.EnablePreSelect(false, true);
            var list = new List<RhinoObject>();
            var r = go.GetMultiple(1, 0);
            if (r == GetResult.Object)
                for (int i = 0; i < go.ObjectCount; i++) list.Add(go.Object(i).Object());
            else if (r != GetResult.Nothing) return null;
            doc.Objects.UnselectAll();
            return list;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var floor = new OptionToggle(s_floor, "Off", "On");
            var steps = new OptionInteger(s_steps, 1, 100000);
            var ropeStep = new OptionDouble(s_ropeStep, 0.05, 50);
            var ropeThick = new OptionDouble(s_ropeThickness, 0.05, 50);
            Result rc;
            var dynamic = Pick.Objects("Что падает/висит: шарики, камни, цепочки (блоки звеньев), кривые-верёвки", ObjectType.AnyObject, go =>
            {
                go.AddOptionToggle("PlaneXY", ref floor);
                go.AddOptionDouble("RopeStep", ref ropeStep);
                go.AddOptionDouble("RopeThickness", ref ropeThick);
                go.AddOptionInteger("Steps", ref steps);
            }, out rc);
            if (rc != Result.Success) return rc;
            s_floor = floor.CurrentValue;
            s_steps = steps.CurrentValue;
            s_ropeStep = ropeStep.CurrentValue;
            s_ropeThickness = ropeThick.CurrentValue;

            var colliders = PickOptional(doc, "Тела, о которые всё бьётся: чаша, бюст, кольцо (Enter — без них)",
                ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.Surface);
            if (colliders == null) return Result.Cancel;
            var anchors = PickOptional(doc, "Якоря — что держится на месте: звенья, шарики, или деталь-крючок (Enter — без якорей)", ObjectType.AnyObject);
            if (anchors == null) return Result.Cancel;

            var dynIds = new HashSet<Guid>(dynamic.Select(o => o.Id));
            var anchorIds = new HashSet<Guid>(anchors.Where(a => dynIds.Contains(a.Id)).Select(a => a.Id));
            var anchorBoxes = anchors.Where(a => !dynIds.Contains(a.Id)).Select(a => a.Geometry.GetBoundingBox(true)).ToList();
            List<SimBody> bodies;
            var world = Simulation.Build(doc, dynamic.Where(o => !colliders.Any(c => c.Id == o.Id)).ToList(),
                anchorIds, anchorBoxes, s_ropeStep, s_ropeThickness, out bodies);
            if (world.P == null || world.P.Length == 0)
            {
                RhinoApp.WriteLine("Нечего симулировать.");
                return Result.Nothing;
            }
            foreach (var c in colliders)
            {
                var m = Util.ObjectMesh(c, MeshingParameters.QualityRenderMesh);
                if (m != null)
                {
                    m.FaceNormals.ComputeFaceNormals();
                    world.Colliders.Add(m);
                }
            }
            world.Floor = s_floor;
            world.FloorZ = 0;

            int chains = bodies.Count(b => b.Kind == 1), ropes = bodies.Count(b => b.Kind == 2), rigid = bodies.Count(b => b.Kind == 0);
            string summary = string.Format("Цепочек: {0}, верёвок: {1}, тел: {2}, частиц: {3}, якорей: {4}",
                chains, ropes, rigid, world.P.Length, world.InvMass.Count(m => m == 0));
            RhinoApp.WriteLine(summary);

            if (mode != RunMode.Interactive)
            {
                // Scripted: run the given number of steps, still drawing the motion so it can be watched
                var live = new SimPreview { World = world, Bodies = bodies, Enabled = true };
                var hidden = bodies.SelectMany(b => b.Kind == 1 ? b.Links.Select(l => l.Id) : new[] { b.Source.Id }).ToList();
                foreach (var id in hidden) doc.Objects.Hide(id, true);
                try
                {
                    for (int i = 0; i < s_steps; i++)
                    {
                        world.Step();
                        if (i % 6 == 0)
                        {
                            doc.Views.Redraw();
                            RhinoApp.Wait(); // let the screen (and recordings) see the motion
                        }
                    }
                }
                finally
                {
                    live.Enabled = false;
                    foreach (var id in hidden) doc.Objects.Show(id, true);
                }
                int n = Simulation.Apply(doc, world, bodies);
                RhinoApp.WriteLine("Симуляция: {0} шагов, обновлено объектов: {1}", s_steps, n);
                doc.Views.Redraw();
                return Result.Success;
            }

            // Interactive: live animation in the viewport, small control window, Enter = apply, Esc = cancel
            var preview = new SimPreview { World = world, Bodies = bodies, Enabled = true };
            var hide = bodies.SelectMany(b => b.Kind == 1 ? b.Links.Select(l => l.Id) : new[] { b.Source.Id }).ToList();
            foreach (var id in hide) doc.Objects.Hide(id, true);
            bool running = false;
            var timer = new UITimer { Interval = 0.03 };
            SimPanel panel = null;
            timer.Elapsed += (s, e) =>
            {
                if (!running) return;
                double v = 0;
                for (int k = 0; k < 3; k++) v = world.Step();
                if (panel != null) panel.Status(string.Format("{0}\nШаг {1}, скорость {2:0.0} мм/с", summary, world.Steps, v * Util.ToMm(doc)));
                doc.Views.Redraw();
            };
            Action finish = () =>
            {
                if (panel != null) panel.Done();
                RhinoApp.SendKeystrokes("", true);
            };
            panel = new SimPanel(s_floor,
                on => { running = on; },
                () => { world.Reset(); doc.Views.Redraw(); },
                on => { world.Floor = on; s_floor = on; },
                finish);
            panel.Status(summary + "\nНажми «Старт». Вид можно крутить во время симуляции.");
            panel.Owner = Rhino.UI.RhinoEtoApp.MainWindow;
            panel.Show();
            timer.Start();

            bool apply = false;
            try
            {
                var gopt = new GetOption();
                gopt.SetCommandPrompt("Симуляция: окно «GoldPlus — симуляция». Enter — применить, Esc — отмена");
                gopt.AcceptNothing(true);
                int optPlay = gopt.AddOption("Play");
                int optReset = gopt.AddOption("Reset");
                while (true)
                {
                    var r = gopt.Get();
                    if (r == GetResult.Option)
                    {
                        if (gopt.Option().Index == optPlay) running = !running;
                        else if (gopt.Option().Index == optReset) world.Reset();
                        doc.Views.Redraw();
                        continue;
                    }
                    apply = r == GetResult.Nothing && !panel.Cancelled;
                    break;
                }
            }
            finally
            {
                timer.Stop();
                preview.Enabled = false;
                panel.Done();
                if (panel.Visible) panel.Close();
                foreach (var id in hide) doc.Objects.Show(id, true);
            }
            if (!apply)
            {
                doc.Views.Redraw();
                return Result.Cancel;
            }
            int changed = Simulation.Apply(doc, world, bodies);
            RhinoApp.WriteLine("Симуляция применена: обновлено объектов {0}.", changed);
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
