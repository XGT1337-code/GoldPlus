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
using Rhino.Geometry.Intersect;
using Rhino.Input;
using Rhino.Input.Custom;
using Command = Rhino.Commands.Command;
using Color = System.Drawing.Color;

namespace GoldPlus
{
    // Port of prong_builder.py v1: any number of prongs (3–64) around a stone of any outline
    // (round, oval, pear, marquise), e.g. 12 prongs for a Georgian setting.
    class ProngSettings
    {
        public int Count = 12;
        public double Dia = 0.80;     // mm
        public double Height = 1.00;  // above the girdle
        public double Depth = 1.50;   // below the girdle
        public double Grip = 0.20;    // how far the prong overlaps the stone
        public double Lean = 5.0;     // tilt of the top toward the stone center, degrees
        public double Phase = 0.0;    // shift along the outline, 0..1 of one step
        public int Tip = 0;           // 0 round, 1 claw, 2 flat
        public bool ByAngle = false;  // false = equal spacing along the outline, true = equal angles

        public ProngSettings Copy()
        {
            return (ProngSettings)MemberwiseClone();
        }

        // Saved on every prong (user string), so GP_Edit can reopen the window with the same values
        public string ToText()
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "Count={0};Dia={1};Height={2};Depth={3};Grip={4};Lean={5};Phase={6};Tip={7};ByAngle={8}",
                Count, Dia, Height, Depth, Grip, Lean, Phase, Tip, ByAngle ? 1 : 0);
        }

        public static ProngSettings Parse(string text)
        {
            var s = new ProngSettings();
            if (string.IsNullOrEmpty(text)) return s;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var part in text.Split(';'))
            {
                var kv = part.Split('=');
                if (kv.Length != 2) continue;
                double v;
                if (!double.TryParse(kv[1], System.Globalization.NumberStyles.Float, inv, out v)) continue;
                switch (kv[0])
                {
                    case "Count": s.Count = (int)v; break;
                    case "Dia": s.Dia = v; break;
                    case "Height": s.Height = v; break;
                    case "Depth": s.Depth = v; break;
                    case "Grip": s.Grip = v; break;
                    case "Lean": s.Lean = v; break;
                    case "Phase": s.Phase = v; break;
                    case "Tip": s.Tip = (int)v; break;
                    case "ByAngle": s.ByAngle = v != 0; break;
                }
            }
            return s;
        }

        // Same values in a History record (ids 1..9; id 0 is the stone)
        public void Write(HistoryRecord h)
        {
            h.SetInt(1, Count);
            h.SetDouble(2, Dia);
            h.SetDouble(3, Height);
            h.SetDouble(4, Depth);
            h.SetDouble(5, Grip);
            h.SetDouble(6, Lean);
            h.SetDouble(7, Phase);
            h.SetInt(8, Tip);
            h.SetBool(9, ByAngle);
        }

        public static ProngSettings Read(ReplayHistoryData h)
        {
            var s = new ProngSettings();
            h.TryGetInt(1, out s.Count);
            h.TryGetDouble(2, out s.Dia);
            h.TryGetDouble(3, out s.Height);
            h.TryGetDouble(4, out s.Depth);
            h.TryGetDouble(5, out s.Grip);
            h.TryGetDouble(6, out s.Lean);
            h.TryGetDouble(7, out s.Phase);
            h.TryGetInt(8, out s.Tip);
            h.TryGetBool(9, out s.ByAngle);
            return s;
        }
    }

    // Girdle outline of one stone in its own plane (Z = table direction)
    class StoneOutline
    {
        public Curve Girdle;
        public Plane Plane;
        public Guid SourceId; // the stone (or girdle curve) the prongs belong to
    }

    static class ProngBuilder
    {
        public static readonly string[] TipNames = { "Круглый", "Острый (коготь)", "Плоский" };

        public static readonly Tuple<string, ProngSettings>[] Presets =
        {
            Tuple.Create("Грузинская ×12", new ProngSettings { Count = 12, Dia = 0.70, Tip = 1, Lean = 6.0, Grip = 0.20, Phase = 0.0 }),
            Tuple.Create("Классика ×4", new ProngSettings { Count = 4, Dia = 1.00, Tip = 0, Lean = 3.0, Grip = 0.25, Phase = 0.5 }),
            Tuple.Create("Классика ×6", new ProngSettings { Count = 6, Dia = 0.90, Tip = 0, Lean = 3.0, Grip = 0.25, Phase = 0.0 }),
        };

        static Curve LongestClosed(IEnumerable<Curve> curves, double tol)
        {
            if (curves == null) return null;
            var joined = Curve.JoinCurves(curves.Where(c => c != null), tol * 2);
            return joined == null ? null : joined.Where(c => c.IsClosed).OrderByDescending(c => c.GetLength()).FirstOrDefault();
        }

        static Curve Section(List<GeometryBase> geoms, Plane plane, double tol)
        {
            var curves = new List<Curve>();
            foreach (var g in geoms)
            {
                var mesh = g as Mesh;
                if (mesh != null)
                {
                    var cs = Mesh.CreateContourCurves(mesh, plane, tol);
                    if (cs != null) curves.AddRange(cs);
                    continue;
                }
                var brep = Brep.TryConvertBrep(g);
                if (brep == null) continue;
                var bs = Brep.CreateContourCurves(brep, plane);
                if (bs != null) curves.AddRange(bs);
            }
            return LongestClosed(curves, tol);
        }

        // Girdle = the longest closed section perpendicular to the stone axis, searched around the widest ring
        public static StoneOutline Outline(RhinoDoc doc, RhinoObject obj)
        {
            double tol = doc.ModelAbsoluteTolerance;
            var cplane = Util.ActiveCPlane(doc);
            var crv = obj.Geometry as Curve;
            if (crv != null)
            {
                if (!crv.IsClosed) return null;
                Plane pl;
                if (!crv.TryGetPlane(out pl, tol * 10)) return null;
                if (pl.ZAxis * cplane.ZAxis < 0) pl.Flip();
                var amp = AreaMassProperties.Compute(crv);
                if (amp != null) pl.Origin = amp.Centroid;
                return new StoneOutline { Girdle = crv.DuplicateCurve(), Plane = Oriented(pl, cplane), SourceId = obj.Id };
            }

            var g = GirdleFinder.Find(obj);
            if (g == null) return null;
            var geoms = Util.WorldGeometry(obj);
            var plane = Oriented(new Plane(g.Center, g.Up), cplane);
            Curve best = null;
            double bestLen = 0;
            double span = g.Radius * 0.3;
            for (int i = -12; i <= 12; i++)
            {
                var p = plane;
                p.Origin = plane.Origin + plane.ZAxis * (span * i / 12.0);
                var c = Section(geoms, p, tol);
                if (c == null) continue;
                double len = c.GetLength();
                if (len > bestLen)
                {
                    best = c;
                    bestLen = len;
                    plane.Origin = p.Origin;
                }
            }
            if (best == null) return null;
            var a = AreaMassProperties.Compute(best);
            if (a != null) plane.Origin = a.Centroid;
            return new StoneOutline { Girdle = best, Plane = plane, SourceId = obj.Id };
        }

        // X axis of the stone plane follows the CPlane X, so "equal angles" start from a predictable side
        static Plane Oriented(Plane pl, Plane cplane)
        {
            var x = cplane.XAxis - pl.ZAxis * (cplane.XAxis * pl.ZAxis);
            if (!x.Unitize()) return pl;
            return new Plane(pl.Origin, x, Vector3d.CrossProduct(pl.ZAxis, x));
        }

        // Points on the girdle with outward directions in the stone plane
        public static List<Tuple<Point3d, Vector3d>> Stations(StoneOutline s, ProngSettings st, double tol)
        {
            var girdle = s.Girdle;
            var center = s.Plane.Origin;
            var up = s.Plane.ZAxis;
            var parms = new List<double>();
            if (st.ByAngle)
            {
                double R = girdle.GetBoundingBox(true).Diagonal.Length * 2 + 1;
                for (int i = 0; i < st.Count; i++)
                {
                    double a = 2 * Math.PI * (i + st.Phase) / st.Count;
                    var dir = s.Plane.XAxis * Math.Cos(a) + s.Plane.YAxis * Math.Sin(a);
                    var ray = new LineCurve(center, center + dir * R);
                    var events = Intersection.CurveCurve(girdle, ray, tol, tol);
                    if (events == null || events.Count == 0) continue;
                    var far = events.OrderByDescending(ev => ev.PointA.DistanceTo(center)).First();
                    parms.Add(far.ParameterA);
                }
            }
            else
            {
                double total = girdle.GetLength();
                double step = total / st.Count;
                for (int i = 0; i < st.Count; i++)
                {
                    double len = ((i + st.Phase) * step) % total;
                    double t;
                    if (girdle.LengthParameter(len, out t)) parms.Add(t);
                }
            }

            var list = new List<Tuple<Point3d, Vector3d>>();
            foreach (var t in parms)
            {
                var p = girdle.PointAt(t);
                var n = Vector3d.CrossProduct(girdle.TangentAt(t), up);
                n = n - up * (n * up);
                if (!n.Unitize()) continue;
                if ((p - center) * n < 0) n = -n;
                list.Add(Tuple.Create(p, n));
            }
            return list;
        }

        // One prong as a body of revolution: cylinder plus tip, leaning toward the stone center
        public static Brep Prong(Point3d p, Vector3d n, Vector3d up, ProngSettings st, double mm, double tol)
        {
            double r = st.Dia / 2 / mm;
            var b = p + n * (r - st.Grip / mm);
            var bottom = b - up * (st.Depth / mm);
            double shift = st.Height / mm * Math.Tan(RhinoMath.ToRadians(st.Lean));
            var top = b + up * (st.Height / mm) - n * shift;

            var axis = top - bottom;
            double L = axis.Length;
            if (L < tol * 10 || !axis.Unitize()) return null;
            var radial = n - axis * (n * axis);
            if (!radial.Unitize())
            {
                radial = Vector3d.CrossProduct(axis, Vector3d.XAxis);
                radial.Unitize();
            }
            Func<double, double, Point3d> P = (x, y) => bottom + radial * x + axis * y;

            double tipLen = st.Tip == 0 ? r : st.Tip == 1 ? r * 1.8 : 0;
            tipLen = Math.Min(tipLen, L * 0.6);
            var segs = new List<Curve>
            {
                new LineCurve(P(0, 0), P(r, 0)),
                new LineCurve(P(r, 0), P(r, L - tipLen)),
            };
            if (st.Tip == 0)
            {
                double c45 = Math.Sqrt(0.5);
                segs.Add(new ArcCurve(new Arc(P(r, L - tipLen), P(r * c45, L - tipLen + tipLen * c45), P(0, L))));
            }
            else if (st.Tip == 1) segs.Add(new LineCurve(P(r, L - tipLen), P(0, L)));
            else segs.Add(new LineCurve(P(r, L), P(0, L)));

            var joined = Curve.JoinCurves(segs, tol);
            if (joined == null || joined.Length == 0) return null;
            var rev = RevSurface.Create(joined[0], new Line(bottom, top));
            if (rev == null) return null;
            var brep = Brep.CreateFromRevSurface(rev, false, false);
            if (brep != null) brep.Faces.SplitKinkyFaces();
            return brep;
        }

        public static List<List<Brep>> BuildAll(List<StoneOutline> stones, ProngSettings st, double mm, double tol)
        {
            var all = new List<List<Brep>>();
            foreach (var s in stones)
            {
                var breps = new List<Brep>();
                foreach (var station in Stations(s, st, tol))
                {
                    var b = Prong(station.Item1, station.Item2, s.Plane.ZAxis, st, mm, tol);
                    if (b != null) breps.Add(b);
                }
                all.Add(breps);
            }
            return all;
        }
    }

    // Live preview drawn over the model, nothing is added to the document until "Создать"
    class ProngPreview : Rhino.Display.DisplayConduit
    {
        readonly Rhino.Display.DisplayMaterial m_material = new Rhino.Display.DisplayMaterial(Color.FromArgb(255, 140, 0), 0.2);
        List<Brep> m_breps = new List<Brep>();
        BoundingBox m_box = BoundingBox.Empty;

        public void Set(IEnumerable<Brep> breps)
        {
            m_breps = breps.ToList();
            m_box = BoundingBox.Empty;
            foreach (var b in m_breps) m_box.Union(b.GetBoundingBox(false));
        }

        protected override void CalculateBoundingBox(Rhino.Display.CalculateBoundingBoxEventArgs e)
        {
            if (m_box.IsValid) e.IncludeBoundingBox(m_box);
        }

        protected override void PostDrawObjects(Rhino.Display.DrawEventArgs e)
        {
            foreach (var b in m_breps)
            {
                e.Display.DrawBrepShaded(b, m_material);
                e.Display.DrawBrepWires(b, Color.FromArgb(180, 90, 0), 1);
            }
        }
    }

    class ProngDialog : Dialog<bool>
    {
        readonly List<StoneOutline> m_stones;
        readonly Action<ProngSettings> m_changed;
        readonly double m_mm;
        bool m_mute;

        readonly NumericStepper m_count, m_dia, m_height, m_depth, m_grip, m_lean;
        readonly Slider m_phase = new Slider { MinValue = 0, MaxValue = 100, Width = 150 };
        readonly Label m_phaseLabel = GoldUI.Caption("");
        readonly TileGroup m_tip;
        readonly DropDown m_mode = new DropDown();
        readonly CheckBox m_preview = GoldUI.Check("Живой предпросмотр", true);
        readonly Label m_info = GoldUI.Info();

        // Prong silhouette for the tip tiles: round, claw, flat
        static void PaintTip(int tip, Graphics g, RectangleF r)
        {
            float w = r.Width * 0.34f, x = r.X + (r.Width - w) / 2, bottom = r.Bottom, top = r.Y + (tip == 1 ? w * 1.3f : tip == 0 ? w / 2 : 0);
            var path = new GraphicsPath();
            path.AddLine(x, bottom, x, top);
            if (tip == 0) path.AddArc(x, r.Y, w, w, 180, 180);
            else if (tip == 1) path.AddLine(x, top, x + w / 2, r.Y);
            else path.AddLine(x, top, x + w, top);
            if (tip == 1) path.AddLine(x + w / 2, r.Y, x + w, top);
            path.AddLine(x + w, top, x + w, bottom);
            path.CloseFigure();
            g.FillPath(new LinearGradientBrush(Eto.Drawing.Color.FromArgb(255, 236, 170, 255), GoldUI.GoldDark,
                new PointF(x, 0), new PointF(x + w, 0)), path);
            g.DrawPath(new Pen(Eto.Drawing.Color.FromArgb(110, 74, 10, 255), 1), path);
        }

        public ProngDialog(List<StoneOutline> stones, int skipped, ProngSettings st, double mm, Action<ProngSettings> changed)
        {
            m_stones = stones;
            m_changed = changed;
            m_mm = mm;
            GoldUI.Style(this, "GoldPlus — крапаны");

            m_count = GoldUI.Stepper(st.Count, 3, 64, 0, 1);
            m_dia = GoldUI.Stepper(st.Dia, 0.1, 5.0, 2, 0.05);
            m_height = GoldUI.Stepper(st.Height, 0.0, 10.0, 2, 0.1);
            m_depth = GoldUI.Stepper(st.Depth, 0.0, 20.0, 2, 0.1);
            m_grip = GoldUI.Stepper(st.Grip, -2.0, 2.0, 2, 0.05);
            m_lean = GoldUI.Stepper(st.Lean, -30.0, 45.0, 1, 1.0);
            m_phase.Value = (int)Math.Round(st.Phase * 100);
            m_tip = new TileGroup(Enumerable.Range(0, ProngBuilder.TipNames.Length).Select(i =>
                new Tile(ProngBuilder.TipNames[i].Split(' ')[0], (g, r) => PaintTip(i, g, r), 54)), st.Tip);
            m_mode.Items.Add("Равные расстояния по контуру");
            m_mode.Items.Add("Равные углы от центра");
            m_mode.SelectedIndex = st.ByAngle ? 1 : 0;

            var top = string.Format("Камней выбрано: {0}", stones.Count);
            if (skipped > 0) top += string.Format("   (пропущено: {0} — не нашёл рундист)", skipped);

            var presets = new StackLayout { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var p in ProngBuilder.Presets)
            {
                var b = new GoldButton(p.Item1, false, 128, 30);
                var values = p.Item2;
                b.Click += (s, e) => Apply(values);
                presets.Items.Add(b);
            }

            var create = new GoldButton("СОЗДАТЬ", true, 150, 38);
            var cancel = new GoldButton("Отмена", false, 100, 38);
            create.Click += (s, e) => Close(true);
            cancel.Click += (s, e) => Close(false);

            var layout = new DynamicLayout { Spacing = new Size(10, 10) };
            layout.AddRow(GoldUI.Title("КРАПАНЫ"));
            layout.AddRow(GoldUI.Caption(top));
            layout.AddRow(GoldUI.Section("Пресеты"));
            layout.AddRow(presets);
            layout.AddRow(GoldUI.Section("Расстановка"));
            layout.AddRow(GoldUI.Card(
                GoldUI.Pair("Количество (3–64)", m_count),
                new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(new TableCell(GoldUI.Caption("Сдвиг по кругу"), true), m_phase, m_phaseLabel) } },
                GoldUI.Pair("Как расставлять", m_mode)));
            layout.AddRow(GoldUI.Section("Форма крапана, мм"));
            layout.AddRow(GoldUI.Card(
                GoldUI.Pair("Диаметр", m_dia),
                GoldUI.Pair("Высота над рундистом", m_height),
                GoldUI.Pair("Глубина под рундистом", m_depth),
                GoldUI.Pair("Захват камня", m_grip),
                GoldUI.Pair("Наклон к центру, °", m_lean)));
            layout.AddRow(GoldUI.Section("Кончик"));
            layout.AddRow(m_tip.Row());
            layout.AddRow(GoldUI.CheckRow(m_preview));
            layout.AddRow(m_info);
            layout.AddRow(new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(null, cancel, create) } });
            Content = layout;

            foreach (var ns in new[] { m_count, m_dia, m_height, m_depth, m_grip, m_lean })
                ns.ValueChanged += (s, e) => Refresh();
            m_phase.ValueChanged += (s, e) => Refresh();
            m_tip.Changed += (s, e) => Refresh();
            m_mode.SelectedIndexChanged += (s, e) => Refresh();
            m_preview.CheckedChanged += (s, e) => Refresh();
            Refresh();
        }

        // Demo driver (recorded videos)
        internal static ProngDialog Current;

        public bool SetField(string caption, object value)
        {
            switch (caption)
            {
                case "Количество": m_count.Value = Convert.ToDouble(value); break;
                case "Диаметр": m_dia.Value = Convert.ToDouble(value); break;
                case "Высота": m_height.Value = Convert.ToDouble(value); break;
                case "Захват": m_grip.Value = Convert.ToDouble(value); break;
                case "Наклон": m_lean.Value = Convert.ToDouble(value); break;
                case "Сдвиг": m_phase.Value = (int)Math.Round(Convert.ToDouble(value) * 100); break;
                case "Кончик": m_tip.Index = Convert.ToInt32(value); break;
                case "Как расставлять": m_mode.SelectedIndex = Convert.ToInt32(value); break;
                default: return false;
            }
            Refresh();
            return true;
        }

        public bool Press(string text)
        {
            foreach (var p in ProngBuilder.Presets)
                if (p.Item1 == text) { Apply(p.Item2); return true; }
            if (text == "СОЗДАТЬ") Close(true);
            else if (text == "Отмена") Close(false);
            else return false;
            return true;
        }

        public bool PreviewOn { get { return m_preview.Checked == true; } }

        public ProngSettings Read()
        {
            return new ProngSettings
            {
                Count = (int)m_count.Value,
                Dia = m_dia.Value,
                Height = m_height.Value,
                Depth = m_depth.Value,
                Grip = m_grip.Value,
                Lean = m_lean.Value,
                Phase = m_phase.Value / 100.0,
                Tip = m_tip.Index,
                ByAngle = m_mode.SelectedIndex == 1,
            };
        }

        void Apply(ProngSettings p)
        {
            m_mute = true;
            m_count.Value = p.Count;
            m_dia.Value = p.Dia;
            m_grip.Value = p.Grip;
            m_lean.Value = p.Lean;
            m_tip.Index = p.Tip;
            m_phase.Value = (int)Math.Round(p.Phase * 100);
            m_mute = false;
            Refresh();
        }

        void Refresh()
        {
            if (m_mute) return;
            var st = Read();
            m_phaseLabel.Text = string.Format("{0}%", m_phase.Value);
            double total = m_stones[0].Girdle.GetLength() * m_mm;
            double step = total / st.Count;
            double gap = step - st.Dia;
            m_info.Text = string.Format("Первый камень: периметр {0:0.00} мм, {1} {2:0.00}, зазор между крапанами {3:0.00}",
                total, st.ByAngle ? "средний шаг" : "шаг", step, gap)
                + (gap < 0.15 ? "\n! Крапаны почти касаются — уменьши диаметр или количество." : "");
            m_changed(st);
        }
    }

    [Guid("d34aa3c7-8a0c-4556-9a61-1d03e05bb54b")]
    public class GP_ProngBuilder : GoldCommand
    {
        const int HistoryVersion = 1;
        public const string KeyCommand = "GoldPlus.Command";
        public const string KeyParams = "GoldPlus.Params";
        public const string KeyStone = "GoldPlus.Stone";
        public const string KeySet = "GoldPlus.Set";

        static ProngSettings s_settings = new ProngSettings();
        static bool s_history = true;

        public GP_ProngBuilder()
        {
            Instance = this;
        }

        public static GP_ProngBuilder Instance { get; private set; }

        public override string EnglishName { get { return "GP_ProngBuilder"; } }

        // Window with live preview; false when cancelled
        internal static bool ShowDialog(RhinoDoc doc, List<StoneOutline> stones, int skipped, ref ProngSettings st)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            var preview = new ProngPreview();
            ProngDialog dlg = null;
            Action<ProngSettings> changed = cur =>
            {
                bool on = dlg == null || dlg.PreviewOn;
                preview.Set(on ? ProngBuilder.BuildAll(stones, cur, mm, tol).SelectMany(x => x) : new Brep[0]);
                preview.Enabled = on;
                doc.Views.Redraw();
            };
            dlg = new ProngDialog(stones, skipped, st, mm, changed);
            bool ok;
            try
            {
                ProngDialog.Current = dlg;
                ok = Rhino.UI.EtoExtensions.ShowSemiModal(dlg, doc, Rhino.UI.RhinoEtoApp.MainWindow); // views stay rotatable
            }
            finally
            {
                ProngDialog.Current = null;
                preview.Enabled = false;
                doc.Views.Redraw();
            }
            if (ok) st = dlg.Read();
            return ok;
        }

        // Adds the prongs: a group per stone, settings and stone id stored on every prong (for GP_Edit),
        // and a History record per stone so the prongs follow when the stone is moved or resized
        internal static int Commit(RhinoDoc doc, List<StoneOutline> stones, ProngSettings st, bool history)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;
            int layer = Util.EnsureLayer(doc, "Prongs", Color.FromArgb(212, 175, 55));
            bool wasRecording = Rhino.ApplicationSettings.HistorySettings.RecordingEnabled;
            if (history) Rhino.ApplicationSettings.HistorySettings.RecordingEnabled = true;
            int count = 0;
            try
            {
                foreach (var s in stones)
                {
                    var breps = ProngBuilder.BuildAll(new List<StoneOutline> { s }, st, mm, tol)[0];
                    if (breps.Count == 0) continue;
                    HistoryRecord record = null;
                    if (history && doc.Objects.FindId(s.SourceId) != null)
                    {
                        record = new HistoryRecord(Instance, HistoryVersion);
                        record.SetObjRef(0, new ObjRef(doc, s.SourceId));
                        st.Write(record);
                    }
                    var attr = doc.CreateDefaultAttributes();
                    attr.LayerIndex = layer;
                    attr.SetUserString(KeyCommand, "GP_ProngBuilder");
                    attr.SetUserString(KeyParams, st.ToText());
                    attr.SetUserString(KeyStone, s.SourceId.ToString());
                    attr.SetUserString(KeySet, Guid.NewGuid().ToString());
                    var ids = breps.Select(b => doc.Objects.AddBrep(b, attr, record, false)).Where(id => id != Guid.Empty).ToList();
                    if (ids.Count > 0) doc.Groups.Add(ids);
                    count += ids.Count;
                }
            }
            finally
            {
                Rhino.ApplicationSettings.HistorySettings.RecordingEnabled = wasRecording;
            }
            return count;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var history = new OptionToggle(s_history, "No", "Yes");
            var go = new GetObject();
            go.GeometryFilter = Wrap.Filter | ObjectType.Curve | ObjectType.Surface;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.AcceptNothing(true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            var objects = new List<RhinoObject>();
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Камни или их контуры (рундист). Enter — все камни со слоя Gems");
                go.AddOptionToggle("History", ref history);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                if (r == GetResult.Nothing) objects = Gems.ObjectsOnGemLayers(doc);
                else if (r == GetResult.Object)
                    for (int i = 0; i < go.ObjectCount; i++) objects.Add(go.Object(i).Object());
                else return go.CommandResult();
                break;
            }
            s_history = history.CurrentValue;

            var stones = new List<StoneOutline>();
            int skipped = 0;
            foreach (var o in objects)
            {
                var s = ProngBuilder.Outline(doc, o);
                if (s != null) stones.Add(s);
                else skipped++;
            }
            if (stones.Count == 0)
            {
                RhinoApp.WriteLine("Prong Builder: не нашёл рундист ни у одного объекта. Кривая должна быть замкнутой и плоской.");
                return Result.Nothing;
            }
            doc.Objects.UnselectAll();

            // Scripted runs (-GP_ProngBuilder) build with the last settings, without the window
            var st = s_settings.Copy();
            if (mode == RunMode.Interactive)
            {
                if (!ShowDialog(doc, stones, skipped, ref st)) return Result.Cancel;
                s_settings = st.Copy();
            }

            int count = Commit(doc, stones, st, s_history);
            RhinoApp.WriteLine("Prong Builder: создано крапанов — {0} (слой Prongs, группа на каждый камень){1}", count,
                s_history ? ". Связаны с камнем: двигаете или меняете камень — крапаны перестраиваются. Изменить настройки — GP_Edit" : "");
            doc.Views.Redraw();
            return count > 0 ? Result.Success : Result.Failure;
        }

        // The stone changed: rebuild its prongs with the settings stored in the record
        protected override bool ReplayHistory(ReplayHistoryData replay)
        {
            var stoneRef = replay.GetRhinoObjRef(0);
            if (stoneRef == null || stoneRef.Object() == null) return false;
            var outline = ProngBuilder.Outline(replay.Document, stoneRef.Object());
            if (outline == null) return false;
            var st = ProngSettings.Read(replay);
            var breps = ProngBuilder.BuildAll(new List<StoneOutline> { outline }, st,
                Util.ToMm(replay.Document), replay.Document.ModelAbsoluteTolerance)[0];
            var results = replay.Results;
            if (breps.Count == 0 || results.Length == 0) return false;
            // Each result is one prong; extra prongs (if the outline gave more stations) are appended
            for (int i = 0; i < breps.Count; i++)
            {
                var result = i < results.Length ? results[i] : replay.AppendHistoryResult();
                var attr = result.ExistingObject != null ? result.ExistingObject.Attributes : (results[0].ExistingObject != null ? results[0].ExistingObject.Attributes : null);
                result.UpdateToBrep(breps[i], attr);
            }
            return true;
        }
    }
}
