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
    // Faceted gem solids from a girdle outline: pavilion to a culet, girdle band, crown, flat table
    static class GemShapes
    {
        public static readonly string[] Names = { "Круг", "Овал", "Груша", "Маркиз", "Принцесса", "Изумруд" };
        public static readonly string[] Keys = { "Round", "Oval", "Pear", "Marquise", "Princess", "Emerald" };
        // Length along the curve divided by width across it
        public static readonly double[] Ratio = { 1.0, 1.4, 1.5, 2.0, 1.0, 1.4 };

        // Girdle outline for width 1 (Y from -0.5 to 0.5), X along the length, counter-clockwise
        public static List<Point3d> Outline(int shape)
        {
            var pts = new List<Point3d>();
            const int n = 16;
            switch (shape)
            {
                case 1: // oval
                    for (int i = 0; i < n; i++)
                    {
                        double a = 2 * Math.PI * i / n;
                        pts.Add(new Point3d(0.7 * Math.Cos(a), 0.5 * Math.Sin(a), 0));
                    }
                    break;
                case 2: // pear: round back, point forward (+X)
                    for (int i = 0; i < n; i++)
                    {
                        double t = 2 * Math.PI * i / n;
                        pts.Add(new Point3d(0.75 * Math.Cos(t), 0.65 * Math.Sin(t) * Math.Sin(t / 2), 0));
                    }
                    break;
                case 3: // marquise: two arcs meeting in points at the ends
                    {
                        double R = 1.25, c = 0.75;
                        for (int i = 0; i < n / 2; i++)
                        {
                            double x = 1 - 2.0 * i / (n / 2);
                            pts.Add(new Point3d(x, -c + Math.Sqrt(R * R - x * x), 0));
                        }
                        for (int i = 0; i < n / 2; i++)
                        {
                            double x = -1 + 2.0 * i / (n / 2);
                            pts.Add(new Point3d(x, c - Math.Sqrt(R * R - x * x), 0));
                        }
                    }
                    break;
                case 4: // princess (square)
                    pts.AddRange(new[] { new Point3d(0.5, 0, 0), new Point3d(0.5, 0.5, 0), new Point3d(0, 0.5, 0), new Point3d(-0.5, 0.5, 0),
                        new Point3d(-0.5, 0, 0), new Point3d(-0.5, -0.5, 0), new Point3d(0, -0.5, 0), new Point3d(0.5, -0.5, 0) });
                    break;
                case 5: // emerald (rectangle with cut corners)
                    {
                        double a = 0.7, b = 0.5, k = 0.15;
                        pts.AddRange(new[] { new Point3d(a, 0, 0), new Point3d(a, b - k, 0), new Point3d(a - k, b, 0), new Point3d(-a + k, b, 0),
                            new Point3d(-a, b - k, 0), new Point3d(-a, -b + k, 0), new Point3d(-a + k, -b, 0), new Point3d(a - k, -b, 0), new Point3d(a, -b + k, 0) });
                    }
                    break;
                default: // round
                    for (int i = 0; i < n; i++)
                    {
                        double a = 2 * Math.PI * i / n;
                        pts.Add(new Point3d(0.5 * Math.Cos(a), 0.5 * Math.Sin(a), 0));
                    }
                    break;
            }
            return pts;
        }

        // Gem of the given width (model units) with the girdle at z = 0, table up
        public static Mesh GemMesh(int shape, double width)
        {
            var outline = Outline(shape).Select(p => new Point3d(p.X * width, p.Y * width, 0)).ToList();
            int n = outline.Count;
            double girdle = 0.02 * width, crown = 0.16 * width, pavilion = 0.43 * width;
            var m = new Mesh();
            int culet = m.Vertices.Add(0, 0, -pavilion);
            for (int i = 0; i < n; i++) m.Vertices.Add(outline[i]);                                  // 1..n
            for (int i = 0; i < n; i++) m.Vertices.Add(outline[i].X, outline[i].Y, girdle);           // n+1..2n
            for (int i = 0; i < n; i++) m.Vertices.Add(outline[i].X * 0.55, outline[i].Y * 0.55, crown); // 2n+1..3n
            int top = m.Vertices.Add(0, 0, crown);
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                m.Faces.AddFace(culet, 1 + j, 1 + i);
                m.Faces.AddFace(1 + i, 1 + j, n + 1 + j, n + 1 + i);
                m.Faces.AddFace(n + 1 + i, n + 1 + j, 2 * n + 1 + j, 2 * n + 1 + i);
                m.Faces.AddFace(2 * n + 1 + i, 2 * n + 1 + j, top);
            }
            m.Normals.ComputeNormals();
            m.Compact();
            if (m.SolidOrientation() < 0) m.Flip(true, true, true);
            return m;
        }

        public static Brep GemBrep(int shape, double width, double tol)
        {
            var b = Brep.CreateFromMesh(GemMesh(shape, width), true);
            if (b == null) return null;
            b.MergeCoplanarFaces(tol);
            return b;
        }

        public static void PaintTile(int shape, Graphics g, RectangleF r)
        {
            var unit = Outline(shape);
            GemPaint.Draw(g, r, GemPaint.Fit(unit, r));
        }
    }

    class GemsSettings
    {
        public int Shape = 0;
        public double Size = 1.5;       // width across the curve, mm
        public bool UseSize2 = false;
        public double Size2 = 1.0;      // size at the end (open curve) or opposite the start (closed curve)
        public double Gap = 0.15;       // between girdles, mm
        public double Offset = 0.0;     // girdle above the curve, mm
        public int Orient = 0;          // 0 outward from the curve, 1 CPlane Z, 2 normal of the picked object
        public bool Flip = false;
        public bool Prongs = false;
        public double ProngDia = 0.45;
        public bool Group = true;

        public GemsSettings Copy() { return (GemsSettings)MemberwiseClone(); }

        public string ToText()
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "Shape={0};Size={1};UseSize2={2};Size2={3};Gap={4};Offset={5};Orient={6};Flip={7};Prongs={8};ProngDia={9};Group={10}",
                Shape, Size, UseSize2 ? 1 : 0, Size2, Gap, Offset, Orient, Flip ? 1 : 0, Prongs ? 1 : 0, ProngDia, Group ? 1 : 0);
        }

        public static GemsSettings Parse(string text)
        {
            var s = new GemsSettings();
            if (string.IsNullOrEmpty(text)) return s;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var part in text.Split(';'))
            {
                var kv = part.Split('=');
                double v;
                if (kv.Length != 2 || !double.TryParse(kv[1], System.Globalization.NumberStyles.Float, inv, out v)) continue;
                switch (kv[0])
                {
                    case "Shape": s.Shape = (int)v; break;
                    case "Size": s.Size = v; break;
                    case "UseSize2": s.UseSize2 = v != 0; break;
                    case "Size2": s.Size2 = v; break;
                    case "Gap": s.Gap = v; break;
                    case "Offset": s.Offset = v; break;
                    case "Orient": s.Orient = (int)v; break;
                    case "Flip": s.Flip = v != 0; break;
                    case "Prongs": s.Prongs = v != 0; break;
                    case "ProngDia": s.ProngDia = v; break;
                    case "Group": s.Group = v != 0; break;
                }
            }
            return s;
        }
    }

    class GemPlacement
    {
        public Plane Frame;   // X along the curve, Z = table direction, origin = girdle center
        public double Size;   // mm
    }

    class GemsLayout
    {
        public List<GemPlacement> Gems = new List<GemPlacement>();
        public List<Brep> Prongs = new List<Brep>();
    }

    static class GemsOnCurve
    {
        static double SizeAt(GemsSettings st, double f, bool closed)
        {
            if (!st.UseSize2) return st.Size;
            double k = closed ? (1 - Math.Cos(2 * Math.PI * f)) / 2 : f;
            return st.Size + (st.Size2 - st.Size) * k;
        }

        static Plane FrameAt(Curve crv, double s, GemsSettings st, GeometryBase obj, Plane cplane, Plane curvePlane, bool planar, Point3d center, double mm)
        {
            double t;
            if (!crv.LengthParameter(s, out t)) t = s <= 0 ? crv.Domain.Min : crv.Domain.Max;
            var p = crv.PointAt(t);
            var tan = crv.TangentAt(t);
            Vector3d up;
            Plane sf;
            if (st.Orient == 2 && obj != null && Util.SurfaceFrame(obj, p, tan, out sf)) up = sf.ZAxis;
            else if (st.Orient == 0 && planar)
            {
                up = Vector3d.CrossProduct(tan, curvePlane.ZAxis);
                if (up * (p - center) < 0) up = -up;
            }
            else up = cplane.ZAxis;
            if (st.Flip) up = -up;
            up = up - tan * (up * tan);
            if (!up.Unitize()) up = cplane.ZAxis;
            var origin = p + up * (st.Offset / mm);
            return new Plane(origin, tan, Vector3d.CrossProduct(up, tan));
        }

        public static GemsLayout Build(RhinoDoc doc, Curve crv, GeometryBase obj, GemsSettings st)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var cplane = Util.ActiveCPlane(doc);
            Plane curvePlane;
            bool planar = crv.TryGetPlane(out curvePlane, tol * 10);
            var amp = crv.IsClosed && planar ? AreaMassProperties.Compute(crv) : null;
            var center = amp != null ? amp.Centroid : crv.GetBoundingBox(true).Center;
            double L = crv.GetLength();
            bool closed = crv.IsClosed;
            double ratio = GemShapes.Ratio[st.Shape];
            double gap = st.Gap / mm;
            Func<double, double> half = size => size / mm * ratio / 2;

            // Arc-length positions and sizes along the curve
            var pos = new List<double>();
            var sizes = new List<double>();
            double s = closed ? 0 : half(SizeAt(st, 0, false));
            while (pos.Count < 2000)
            {
                double size = SizeAt(st, s / L, closed);
                if (!closed && s + half(size) > L + tol) break;
                if (closed && pos.Count > 0 && s + half(size) > L - half(sizes[0]) - gap + tol) break;
                pos.Add(s);
                sizes.Add(size);
                double next = SizeAt(st, Math.Min(1, (s + 2 * half(size) + gap) / L), closed);
                s += half(size) + gap + half(next);
            }
            // Closed curves: spread the leftover so the last gem meets the first with the same gap
            if (closed && pos.Count > 1)
            {
                double used = sizes.Sum(z => 2 * half(z));
                double g2 = (L - used) / pos.Count;
                double acc = 0;
                for (int i = 0; i < pos.Count; i++)
                {
                    pos[i] = acc;
                    acc += half(sizes[i]) + g2 + (i + 1 < pos.Count ? half(sizes[i + 1]) : 0);
                }
                gap = g2;
            }

            var layout = new GemsLayout();
            for (int i = 0; i < pos.Count; i++)
                layout.Gems.Add(new GemPlacement { Frame = FrameAt(crv, pos[i], st, obj, cplane, curvePlane, planar, center, mm), Size = sizes[i] });

            if (st.Prongs)
            {
                int pairs = closed ? pos.Count : pos.Count - 1;
                for (int i = 0; i < pairs; i++)
                {
                    int j = (i + 1) % pos.Count;
                    double a = pos[i] + half(sizes[i]);
                    double mid = (a + gap / 2) % L;
                    var f = FrameAt(crv, mid, st, obj, cplane, curvePlane, planar, center, mm);
                    double avg = (sizes[i] + sizes[j]) / 2;
                    var pst = new ProngSettings { Dia = st.ProngDia, Height = avg * 0.2, Depth = avg * 0.55, Grip = 0.08, Lean = 0, Tip = 0 };
                    foreach (var side in new[] { f.YAxis, -f.YAxis })
                    {
                        var p = f.Origin + side * (avg / mm * 0.36);
                        var b = ProngBuilder.Prong(p, side, f.ZAxis, pst, mm, tol);
                        if (b != null) layout.Prongs.Add(b);
                    }
                }
            }
            return layout;
        }

        // Carats of the layout (diamond, 3.52 g/cm3)
        public static double Carats(RhinoDoc doc, GemsLayout layout, int shape)
        {
            double mm = Util.ToMm(doc);
            double ct = 0;
            foreach (var g in layout.Gems)
            {
                var m = GemShapes.GemMesh(shape, g.Size);
                var vmp = VolumeMassProperties.Compute(m);
                if (vmp != null) ct += Math.Abs(vmp.Volume) * 3.52 / 200.0;
            }
            return ct;
        }
    }

    class GemsPreview : Rhino.Display.DisplayConduit
    {
        readonly Rhino.Display.DisplayMaterial m_gem = new Rhino.Display.DisplayMaterial(SColor.FromArgb(185, 220, 255), 0.0);
        readonly Rhino.Display.DisplayMaterial m_metal = new Rhino.Display.DisplayMaterial(SColor.FromArgb(230, 180, 70), 0.0);
        List<Mesh> m_gems = new List<Mesh>();
        List<Brep> m_prongs = new List<Brep>();
        BoundingBox m_box = BoundingBox.Empty;

        public void Set(RhinoDoc doc, GemsLayout layout, int shape)
        {
            double mm = Util.ToMm(doc);
            var cache = new Dictionary<int, Mesh>();
            m_gems = new List<Mesh>();
            m_box = BoundingBox.Empty;
            foreach (var g in layout.Gems)
            {
                int key = (int)Math.Round(g.Size * 1000);
                Mesh baseMesh;
                if (!cache.TryGetValue(key, out baseMesh))
                {
                    baseMesh = GemShapes.GemMesh(shape, g.Size / mm);
                    cache[key] = baseMesh;
                }
                var m = baseMesh.DuplicateMesh();
                m.Transform(Transform.PlaneToPlane(Plane.WorldXY, g.Frame));
                m_gems.Add(m);
                m_box.Union(m.GetBoundingBox(false));
            }
            m_prongs = layout.Prongs;
            foreach (var b in m_prongs) m_box.Union(b.GetBoundingBox(false));
        }

        protected override void CalculateBoundingBox(Rhino.Display.CalculateBoundingBoxEventArgs e)
        {
            if (m_box.IsValid) e.IncludeBoundingBox(m_box);
        }

        protected override void PostDrawObjects(Rhino.Display.DrawEventArgs e)
        {
            foreach (var m in m_gems)
            {
                e.Display.DrawMeshShaded(m, m_gem);
            }
            foreach (var b in m_prongs) e.Display.DrawBrepShaded(b, m_metal);
        }
    }

    class GemsDialog : Dialog<bool>
    {
        readonly Func<GemsSettings, string> m_changed;
        readonly TileGroup m_shapes;
        readonly NumericStepper m_size = GoldUI.Stepper(1.5, 0.3, 20, 2, 0.05);
        readonly CheckBox m_useSize2 = GoldUI.Check("Размер 2 (переход)", false);
        readonly NumericStepper m_size2 = GoldUI.Stepper(1.0, 0.3, 20, 2, 0.05);
        readonly NumericStepper m_gap = GoldUI.Stepper(0.15, -1, 5, 2, 0.05);
        readonly NumericStepper m_offset = GoldUI.Stepper(0, -5, 5, 2, 0.05);
        readonly DropDown m_orient = new DropDown();
        readonly CheckBox m_flip = GoldUI.Check("Перевернуть (FLIP)", false);
        readonly CheckBox m_prongs = GoldUI.Check("Крапаны между камнями", false);
        readonly NumericStepper m_prongDia = GoldUI.Stepper(0.45, 0.1, 3, 2, 0.05);
        readonly CheckBox m_group = GoldUI.Check("Сгруппировать", true);
        readonly Label m_info = GoldUI.Info();
        bool m_mute;

        public GemsDialog(GemsSettings st, bool hasObject, Func<GemsSettings, string> changed)
        {
            m_changed = changed;
            GoldUI.Style(this, "GoldPlus — камни по кривой");

            m_shapes = new TileGroup(Enumerable.Range(0, GemShapes.Names.Length).Select(i =>
                new Tile(GemShapes.Names[i], (g, r) => GemShapes.PaintTile(i, g, r))), st.Shape);
            m_orient.Items.Add("Наружу от кривой");
            m_orient.Items.Add("По CPlane (вверх)");
            m_orient.Items.Add(hasObject ? "По нормали объекта" : "По нормали объекта (объект не выбран)");

            LoadSettings(st);

            var create = new GoldButton("СОЗДАТЬ", true, 150, 38);
            var cancel = new GoldButton("Отмена", false, 100, 38);
            create.Click += (s, e) => Close(true);
            cancel.Click += (s, e) => Close(false);

            var layout = new DynamicLayout { Spacing = new Size(10, 10) };
            layout.AddRow(GoldUI.Title("КАМНИ ПО КРИВОЙ"));
            layout.AddRow(GoldUI.Section("Огранка"));
            layout.AddRow(m_shapes.Row());
            layout.AddRow(GoldUI.Card(
                GoldUI.Pair("Размер, мм", m_size),
                GoldUI.CheckRow(m_useSize2),
                GoldUI.Pair("Размер 2, мм", m_size2)));
            layout.AddRow(GoldUI.Section("Расстановка"));
            layout.AddRow(GoldUI.Card(
                GoldUI.Pair("Зазор между камнями, мм", m_gap),
                GoldUI.Pair("Высота рундиста над кривой, мм", m_offset),
                GoldUI.Pair("Камни смотрят", m_orient),
                GoldUI.CheckRow(m_flip)));
            layout.AddRow(GoldUI.Section("Крапаны и группа"));
            layout.AddRow(GoldUI.Card(
                GoldUI.CheckRow(m_prongs),
                GoldUI.Pair("Диаметр крапана, мм", m_prongDia),
                GoldUI.CheckRow(m_group)));
            layout.AddRow(m_info);
            layout.AddRow(new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(null, cancel, create) } });
            Content = layout;

            m_shapes.Changed += (s, e) => Refresh();
            foreach (var ns in new[] { m_size, m_size2, m_gap, m_offset, m_prongDia }) ns.ValueChanged += (s, e) => Refresh();
            foreach (var cb in new[] { m_useSize2, m_flip, m_prongs, m_group }) cb.CheckedChanged += (s, e) => Refresh();
            m_orient.SelectedIndexChanged += (s, e) => Refresh();
            Refresh();
        }

        // Demo driver (recorded videos): set a control by its caption, press a button by its text
        internal static GemsDialog Current;

        public bool SetField(string caption, object value)
        {
            switch (caption)
            {
                case "Огранка": m_shapes.Index = Convert.ToInt32(value); break;
                case "Размер": m_size.Value = Convert.ToDouble(value); break;
                case "Размер 2": m_useSize2.Checked = true; m_size2.Value = Convert.ToDouble(value); break;
                case "Зазор": m_gap.Value = Convert.ToDouble(value); break;
                case "Высота": m_offset.Value = Convert.ToDouble(value); break;
                case "Камни смотрят": m_orient.SelectedIndex = Convert.ToInt32(value); break;
                case "FLIP": m_flip.Checked = Convert.ToBoolean(value); break;
                case "Крапаны": m_prongs.Checked = Convert.ToBoolean(value); break;
                case "Диаметр крапана": m_prongDia.Value = Convert.ToDouble(value); break;
                default: return false;
            }
            Refresh();
            return true;
        }

        public bool Press(string text)
        {
            if (text == "СОЗДАТЬ") Close(true);
            else if (text == "Отмена") Close(false);
            else return false;
            return true;
        }

        void LoadSettings(GemsSettings st)
        {
            m_mute = true;
            m_shapes.Index = st.Shape;
            m_size.Value = st.Size;
            m_useSize2.Checked = st.UseSize2;
            m_size2.Value = st.Size2;
            m_gap.Value = st.Gap;
            m_offset.Value = st.Offset;
            m_orient.SelectedIndex = st.Orient;
            m_flip.Checked = st.Flip;
            m_prongs.Checked = st.Prongs;
            m_prongDia.Value = st.ProngDia;
            m_group.Checked = st.Group;
            m_mute = false;
        }

        public GemsSettings Read()
        {
            return new GemsSettings
            {
                Shape = m_shapes.Index,
                Size = m_size.Value,
                UseSize2 = m_useSize2.Checked == true,
                Size2 = m_size2.Value,
                Gap = m_gap.Value,
                Offset = m_offset.Value,
                Orient = Math.Max(0, m_orient.SelectedIndex),
                Flip = m_flip.Checked == true,
                Prongs = m_prongs.Checked == true,
                ProngDia = m_prongDia.Value,
                Group = m_group.Checked == true,
            };
        }

        void Refresh()
        {
            if (m_mute) return;
            m_size2.Enabled = m_useSize2.Checked == true;
            m_prongDia.Enabled = m_prongs.Checked == true;
            m_info.Text = m_changed(Read());
        }
    }

    // Gems along a curve (round, oval, pear, marquise, princess, emerald) with optional size transition and prongs
    [Guid("182ec811-8045-4c71-9caf-fdb65a7ba224")]
    public class GP_GemsOnCurve : GoldCommand
    {
        public const string KeyObject = "GoldPlus.Object";
        static GemsSettings s_settings = new GemsSettings();

        public override string EnglishName { get { return "GP_GemsOnCurve"; } }

        internal static bool ShowDialog(RhinoDoc doc, Curve crv, GeometryBase obj, ref GemsSettings st)
        {
            var preview = new GemsPreview();
            Func<GemsSettings, string> changed = cur =>
            {
                var layout = GemsOnCurve.Build(doc, crv, obj, cur);
                preview.Set(doc, layout, cur.Shape);
                preview.Enabled = true;
                doc.Views.Redraw();
                double ct = GemsOnCurve.Carats(doc, layout, cur.Shape);
                return string.Format("Камней: {0}   ≈ {1:0.00} ct (бриллиант)   Крапанов: {2}   Длина кривой: {3:0.00} мм",
                    layout.Gems.Count, ct, layout.Prongs.Count, crv.GetLength() * Util.ToMm(doc));
            };
            var dlg = new GemsDialog(st, obj != null, changed);
            bool ok;
            try
            {
                GemsDialog.Current = dlg;
                ok = Rhino.UI.EtoExtensions.ShowSemiModal(dlg, doc, Rhino.UI.RhinoEtoApp.MainWindow); // views stay rotatable
            }
            finally
            {
                GemsDialog.Current = null;
                preview.Enabled = false;
                doc.Views.Redraw();
            }
            if (ok) st = dlg.Read();
            return ok;
        }

        // Gems as blocks on layer Gems (one block per cut and size), prongs on layer Prongs;
        // settings, curve and object ids stored on every piece for GP_Edit
        internal static int Commit(RhinoDoc doc, Curve crv, Guid curveId, GeometryBase obj, Guid objId, GemsSettings st)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var layout = GemsOnCurve.Build(doc, crv, obj, st);
            string set = Guid.NewGuid().ToString();
            Func<int, ObjectAttributes> attrs = layer =>
            {
                var a = doc.CreateDefaultAttributes();
                a.LayerIndex = layer;
                a.SetUserString(GP_ProngBuilder.KeyCommand, "GP_GemsOnCurve");
                a.SetUserString(GP_ProngBuilder.KeyParams, st.ToText());
                a.SetUserString(GP_ProngBuilder.KeyStone, curveId.ToString());
                if (objId != Guid.Empty) a.SetUserString(KeyObject, objId.ToString());
                a.SetUserString(GP_ProngBuilder.KeySet, set);
                return a;
            };
            var gemAttr = attrs(Util.EnsureLayer(doc, "Gems", SColor.FromArgb(120, 170, 240)));
            var prongAttr = attrs(Util.EnsureLayer(doc, "Prongs", SColor.FromArgb(212, 175, 55)));

            var ids = new List<Guid>();
            var defs = new Dictionary<string, int>();
            foreach (var g in layout.Gems)
            {
                string name = string.Format(System.Globalization.CultureInfo.InvariantCulture, "GP_Gem_{0}_{1:0.00}", GemShapes.Keys[st.Shape], g.Size);
                int def;
                if (!defs.TryGetValue(name, out def))
                {
                    var existing = doc.InstanceDefinitions.Find(name);
                    def = existing != null ? existing.Index
                        : doc.InstanceDefinitions.Add(name, string.Format("{0} {1:0.00} мм", GemShapes.Names[st.Shape], g.Size), Point3d.Origin,
                            new GeometryBase[] { GemShapes.GemBrep(st.Shape, g.Size / mm, tol) });
                    defs[name] = def;
                }
                if (def < 0) continue;
                ids.Add(doc.Objects.AddInstanceObject(def, Transform.PlaneToPlane(Plane.WorldXY, g.Frame), gemAttr));
            }
            foreach (var b in layout.Prongs) ids.Add(doc.Objects.AddBrep(b, prongAttr));
            ids = ids.Where(id => id != Guid.Empty).ToList();
            if (st.Group && ids.Count > 0) doc.Groups.Add(ids);
            return layout.Gems.Count;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            ObjRef crvRef;
            var rc = RhinoGet.GetOneObject("Кривая для камней", false, ObjectType.Curve | ObjectType.EdgeFilter, out crvRef);
            if (rc != Result.Success) return rc;
            var crv = crvRef.Curve();
            if (crv == null) return Result.Failure;
            crv = crv.DuplicateCurve();
            doc.Objects.UnselectAll();

            // Optional object: gems follow its surface normal
            GeometryBase obj = null;
            Guid objId = Guid.Empty;
            var go = new GetObject();
            go.SetCommandPrompt("Деталь, по нормали которой ставить камни (Enter — без неё)");
            go.GeometryFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.Surface;
            go.AcceptNothing(true);
            go.EnablePreSelect(false, true);
            var gr = go.Get();
            if (gr == GetResult.Object)
            {
                obj = Util.SnapTarget(go.Object(0).Object());
                objId = go.Object(0).ObjectId;
            }
            else if (gr != GetResult.Nothing) return go.CommandResult();
            doc.Objects.UnselectAll();

            var st = s_settings.Copy();
            if (obj != null && mode == RunMode.Interactive) st.Orient = 2;
            if (mode == RunMode.Interactive)
            {
                if (!ShowDialog(doc, crv, obj, ref st)) return Result.Cancel;
                s_settings = st.Copy();
            }

            int n = Commit(doc, crv, crvRef.ObjectId, obj, objId, st);
            RhinoApp.WriteLine("Камни по кривой: {0} шт. (слой Gems). Изменить потом — GP_Edit.", n);
            doc.Views.Redraw();
            return n > 0 ? Result.Success : Result.Failure;
        }

        // GP_Edit for a set built by this command: reopen the window and rebuild on the same curve
        internal static bool EditSet(RhinoDoc doc, RunMode mode, List<RhinoObject> members)
        {
            Guid crvId, objId;
            var first = members[0];
            var crvObj = Guid.TryParse(first.Attributes.GetUserString(GP_ProngBuilder.KeyStone), out crvId) ? doc.Objects.FindId(crvId) : null;
            var crv = crvObj != null ? crvObj.Geometry as Curve : null;
            if (crv == null)
            {
                RhinoApp.WriteLine("Кривая этих камней не найдена (удалена?).");
                return false;
            }
            var objObj = Guid.TryParse(first.Attributes.GetUserString(KeyObject), out objId) ? doc.Objects.FindId(objId) : null;
            var obj = objObj != null ? Util.SnapTarget(objObj) : null;
            var st = GemsSettings.Parse(first.Attributes.GetUserString(GP_ProngBuilder.KeyParams));

            if (mode == RunMode.Interactive)
            {
                foreach (var m in members) doc.Objects.Hide(m.Id, true);
                bool ok;
                try
                {
                    ok = ShowDialog(doc, crv.DuplicateCurve(), obj, ref st);
                }
                finally
                {
                    foreach (var m in members) doc.Objects.Show(m.Id, true);
                }
                if (!ok) return false;
            }
            else
            {
                // Command-line: -GP_Edit Size 2 Gap 0.2 Enter
                var size = new OptionDouble(st.Size, 0.3, 20);
                var gap = new OptionDouble(st.Gap, -1, 5);
                var prongs = new OptionToggle(st.Prongs, "No", "Yes");
                while (true)
                {
                    var gopt = new GetOption();
                    gopt.SetCommandPrompt("Камни по кривой (Enter — применить)");
                    gopt.AcceptNothing(true);
                    gopt.AddOptionDouble("Size", ref size);
                    gopt.AddOptionDouble("Gap", ref gap);
                    gopt.AddOptionToggle("Prongs", ref prongs);
                    gopt.AddOptionList("Shape", GemShapes.Keys, st.Shape);
                    var r = gopt.Get();
                    if (r == GetResult.Option)
                    {
                        if (gopt.Option().EnglishName == "Shape") st.Shape = gopt.Option().CurrentListOptionIndex;
                        continue;
                    }
                    if (r != GetResult.Nothing) return false;
                    break;
                }
                st.Size = size.CurrentValue;
                st.Gap = gap.CurrentValue;
                st.Prongs = prongs.CurrentValue;
            }
            foreach (var m in members) doc.Objects.Delete(m.Id, true);
            int n = Commit(doc, crv.DuplicateCurve(), crvId, obj, objObj != null ? objId : Guid.Empty, st);
            RhinoApp.WriteLine("Камни по кривой перестроены: {0} шт.", n);
            return true;
        }
    }
}
