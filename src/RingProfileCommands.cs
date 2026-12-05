using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.Commands;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using Command = Rhino.Commands.Command;

namespace GoldPlus
{
    // One shank cross-section. Unit coordinates: u = -1..1 across the width (along the finger),
    // v = 0..1 through the thickness (0 = finger side). Top/Bottom are v(u); Breaks are u values with sharp corners.
    class RingProfile
    {
        public string Name;        // short, for the tile
        public string Full;        // full name for the info line and tooltip
        public string Group;
        public Func<double, double> Top;
        public double[] TopBreaks = new double[0];
        public Func<double, double> Bottom;   // null: the inner side comes from the "Внутри" choice
        public double[] BottomBreaks = new double[0];
    }

    static class RingProfiles
    {
        public static readonly string[] InnerNames = { "Плоско", "Комфорт", "Комфорт+" };
        static readonly double[] InnerDepth = { 0, 0.12, 0.25 };
        public static readonly List<RingProfile> All = Make();

        // Every shape with every inner side (special shapes have their own inner side)
        public static int Count { get { return All.Count(p => p.Bottom == null) * InnerNames.Length + All.Count(p => p.Bottom != null); } }

        static RingProfile P(string group, string name, string full, Func<double, double> top, params double[] breaks)
        {
            return new RingProfile { Group = group, Name = name, Full = full, Top = top, TopBreaks = breaks };
        }

        static double Sq(double x) { return x * x; }
        static double Clamp01(double x) { return Math.Max(0, Math.Min(1, x)); }

        // Superellipse dome with edge height e
        static Func<double, double> Dome(double p, double e)
        {
            return u => e + (1 - e) * Math.Pow(Math.Max(0, 1 - Math.Pow(Math.Abs(u), p)), 1 / p);
        }

        // Flat top whose edges are rounded over the last r of the half width
        static Func<double, double> Flat(double r, double drop)
        {
            return u =>
            {
                double a = Math.Abs(u);
                if (r <= 0 || a <= 1 - r) return 1;
                double k = (a - (1 - r)) / r;
                return 1 - drop * (1 - Math.Sqrt(Math.Max(0, 1 - k * k)));
            };
        }

        // Flat top with a straight chamfer of width b (in u) and depth d (in v)
        static Func<double, double> Bevel(double b, double d)
        {
            return u => Math.Abs(u) <= 1 - b ? 1 : 1 - d * (Math.Abs(u) - (1 - b)) / b;
        }

        // Round bump of half width w centered at c
        static double Bump(double u, double c, double w)
        {
            double k = (u - c) / w;
            return Math.Abs(k) >= 1 ? 0 : Math.Sqrt(1 - k * k);
        }

        // Level hi on the outer part (|u| >= edge), lo in the middle, joined by a short slanted wall
        // (an exactly vertical step breaks the curve)
        static Func<double, double> Step(double edge, double hi, double lo)
        {
            const double wall = 0.06;
            return u =>
            {
                double a = Math.Abs(u);
                if (a >= edge) return hi;
                if (a <= edge - wall) return lo;
                return lo + (hi - lo) * (a - (edge - wall)) / wall;
            };
        }

        static double[] StepBreaks(double edge) { return new[] { -edge, -(edge - 0.06), edge - 0.06, edge }; }

        static List<RingProfile> Make()
        {
            var list = new List<RingProfile>();
            // Domes
            list.Add(P("Купол", "Полукруг", "Полукруг (D-профиль)", Dome(2, 0.2)));
            list.Add(P("Купол", "Тонкий край", "Полукруг с тонким краем", Dome(2, 0.05)));
            list.Add(P("Купол", "Высокий край", "Полукруг с высоким краем", Dome(2, 0.45)));
            list.Add(P("Купол", "Пологий", "Пологий купол (парабола)", u => 0.3 + 0.7 * (1 - u * u)));
            list.Add(P("Купол", "Подушка", "Подушка", Dome(3, 0.3)));
            list.Add(P("Купол", "Подушка пл.", "Плоская подушка", Dome(5, 0.45)));
            list.Add(P("Купол", "Острый", "Остроконечный купол", Dome(1.4, 0.15)));
            // Flat
            list.Add(P("Плоские", "Плоский", "Плоский (прямоугольник)", Flat(0, 0), -1, 1));
            list.Add(P("Плоские", "Мягкий", "Плоский, мягкий край", Flat(0.12, 0.25)));
            list.Add(P("Плоские", "Скруглённый", "Плоский скруглённый", Flat(0.3, 0.45)));
            list.Add(P("Плоские", "Полукр. край", "Плоский с полукруглым краем", Flat(0.6, 0.6)));
            list.Add(P("Плоские", "Фаска", "Плоский с малой фаской", Bevel(0.15, 0.3), -0.85, 0.85));
            list.Add(P("Плоские", "Фаска бол.", "Плоский с большой фаской", Bevel(0.35, 0.5), -0.65, 0.65));
            list.Add(P("Плоские", "Две фаски", "Двойная фаска", u =>
            {
                double a = Math.Abs(u);
                return a <= 0.55 ? 1 : a <= 0.8 ? 1 - 0.25 * (a - 0.55) / 0.25 : 0.75 - 0.35 * (a - 0.8) / 0.2;
            }, -0.8, -0.55, 0.55, 0.8));
            // Knife edge
            list.Add(P("Нож", "Нож", "Нож (острое ребро)", u => 0.3 + 0.7 * (1 - Math.Abs(u)), 0));
            list.Add(P("Нож", "Нож пологий", "Пологий нож", u => 0.55 + 0.45 * (1 - Math.Abs(u)), 0));
            list.Add(P("Нож", "Нож выпукл.", "Выпуклый нож", u => 0.25 + 0.75 * Math.Pow(1 - Math.Abs(u), 0.6), 0));
            list.Add(P("Нож", "Нож вогн.", "Вогнутый нож", u => 0.25 + 0.75 * Math.Pow(1 - Math.Abs(u), 1.8), 0));
            // Concave
            list.Add(P("Вогнутые", "Вогнутый", "Вогнутый", u => 1 - 0.2 * (1 - u * u)));
            list.Add(P("Вогнутые", "Вогн. глуб.", "Глубоко вогнутый", u => 1 - 0.4 * (1 - u * u)));
            list.Add(P("Вогнутые", "Вогн. борт", "Вогнутый со скруглёнными бортами",
                u => Math.Min(1 - 0.3 * (1 - u * u), Flat(0.2, 0.35)(u))));
            // Relief
            list.Add(P("Рельеф", "Два купола", "Двойной купол", u => 0.35 + 0.65 * Bump(Math.Abs(u), 0.5, 0.5), 0));
            list.Add(P("Рельеф", "Три ребра", "Три ребра", u =>
                0.35 + 0.65 * Math.Max(Bump(u, 0, 1.0 / 3), Math.Max(Bump(u, -2.0 / 3, 1.0 / 3), Bump(u, 2.0 / 3, 1.0 / 3))),
                -1.0 / 3, 1.0 / 3));
            list.Add(P("Рельеф", "Ребро", "Плоский с ребром по центру", u => 0.7 + 0.3 * Bump(u, 0, 0.3), -0.3, 0.3));
            list.Add(P("Рельеф", "Канавка V", "Узкая V-канавка", u => Math.Abs(u) >= 0.15 ? 1 : 0.7 + 0.3 * Math.Abs(u) / 0.15, -0.15, 0, 0.15));
            list.Add(P("Рельеф", "V широкая", "Широкая V-канавка", u => Math.Abs(u) >= 0.35 ? 1 : 0.65 + 0.35 * Math.Abs(u) / 0.35, -0.35, 0, 0.35));
            list.Add(P("Рельеф", "Канавка U", "U-канавка", u => 1 - 0.3 * Bump(u, 0, 0.25), -0.25, 0.25));
            list.Add(P("Рельеф", "Две канавки", "Две канавки", u => 1 - 0.3 * Bump(Math.Abs(u), 0.45, 0.15), -0.6, -0.3, 0.3, 0.6));
            list.Add(P("Рельеф", "Три канавки", "Три канавки", u =>
                1 - 0.3 * Math.Max(Bump(u, 0, 0.12), Bump(Math.Abs(u), 0.55, 0.12)), -0.67, -0.43, -0.12, 0.12, 0.43, 0.67));
            list.Add(P("Рельеф", "Ступенька", "Ступенька по краям", Step(0.71, 0.7, 1), StepBreaks(0.71)));
            list.Add(P("Рельеф", "Две ступ.", "Двойная ступенька", u => Math.Min(Step(0.46, 0.8, 1)(u), Step(0.81, 0.6, 1)(u)),
                StepBreaks(0.46).Concat(StepBreaks(0.81)).ToArray()));
            list.Add(P("Рельеф", "Волна", "Волна", u => 0.7 + 0.3 * Sq(Math.Cos(u * Math.PI * 1.5))));
            list.Add(P("Рельеф", "Трапеция", "Трапеция", u => Math.Abs(u) <= 0.3 ? 1 : 1 - 0.6 * (Math.Abs(u) - 0.3) / 0.7, -0.3, 0.3));
            // Channel for channel-set stones
            list.Add(P("Канал", "Канал", "Канал под дорожку камней", Step(0.65, 1, 0.55), StepBreaks(0.65)));
            list.Add(P("Канал", "Канал шир.", "Широкий канал, тонкие борта", Step(0.8, 1, 0.55), StepBreaks(0.8)));
            list.Add(P("Канал", "Канал глуб.", "Глубокий канал", Step(0.65, 1, 0.35), StepBreaks(0.65)));
            list.Add(P("Канал", "Канал скругл.", "Канал со скруглёнными бортами",
                u => Math.Min(Step(0.65, 1, 0.55)(u), Flat(0.2, 0.3)(u)), StepBreaks(0.65)));
            // Asymmetric
            list.Add(P("Косые", "Скос", "Скос", u => 0.55 + 0.45 * (u + 1) / 2, -1, 1));
            list.Add(P("Косые", "Полукупол", "Половина купола", u => u >= 0 ? 0.2 + 0.8 * Math.Sqrt(Math.Max(0, 1 - u * u)) : 1, 0));
            list.Add(P("Косые", "Купол+плоск.", "Половина плоская, половина купол",
                u => u <= 0 ? 1 : 0.4 + 0.6 * Math.Sqrt(Math.Max(0, 1 - u * u))));

            // Special shapes with their own inner side
            Func<double, double> half = u => 0.5 * Math.Sqrt(Math.Max(0, 1 - u * u));
            list.Add(new RingProfile { Group = "Особые", Name = "Круг", Full = "Круглая проволока", Top = u => 0.5 + half(u), Bottom = u => 0.5 - half(u) });
            list.Add(new RingProfile { Group = "Особые", Name = "Линза", Full = "Линза", Top = u => 0.5 + 0.5 * (1 - u * u), Bottom = u => 0.5 - 0.5 * (1 - u * u) });
            list.Add(new RingProfile { Group = "Особые", Name = "Ромб", Full = "Ромб", Top = u => 1 - 0.5 * Math.Abs(u), TopBreaks = new[] { 0.0 },
                Bottom = u => 0.5 * Math.Abs(u), BottomBreaks = new[] { 0.0 } });
            Func<double, double> hexB = u => Math.Abs(u) <= 0.5 ? 0 : (Math.Abs(u) - 0.5);
            list.Add(new RingProfile { Group = "Особые", Name = "Шестигран.", Full = "Шестигранник", Top = u => 1 - hexB(u), TopBreaks = new[] { -0.5, 0.5 },
                Bottom = hexB, BottomBreaks = new[] { -0.5, 0.5 } });
            Func<double, double> octB = u => 0.3 * Clamp01((Math.Abs(u) - 0.4) / 0.6);
            list.Add(new RingProfile { Group = "Особые", Name = "Восьмигран.", Full = "Восьмигранник", Top = u => 1 - octB(u), TopBreaks = new[] { -0.4, 0.4 },
                Bottom = octB, BottomBreaks = new[] { -0.4, 0.4 } });
            list.Add(new RingProfile { Group = "Особые", Name = "Капля", Full = "Капля (круг внутри, острый верх)", Top = u => 0.5 + 0.5 * (1 - Math.Abs(u)),
                TopBreaks = new[] { 0.0 }, Bottom = u => 0.5 - half(u) });
            return list;
        }

        // Closed outline as smooth pieces (corners between them), in unit coordinates
        public static List<List<Point2d>> Pieces(RingProfile p, int inner, int samples = 14)
        {
            double c = InnerDepth[Math.Max(0, Math.Min(InnerDepth.Length - 1, inner))];
            Func<double, double> bottom, top;
            double[] bb, tb;
            if (p.Bottom != null)
            {
                bottom = p.Bottom; top = p.Top; bb = p.BottomBreaks; tb = p.TopBreaks;
            }
            else
            {
                // Comfort fit: the inside bulges toward the finger; the top is lifted so the edges keep some metal
                bottom = u => c * u * u;
                top = u => c + (1 - c) * p.Top(u);
                bb = new double[0];
                tb = p.TopBreaks;
            }
            var pieces = new List<List<Point2d>>();
            Action<Func<double, double>, double[], bool> run = (f, breaks, reverse) =>
            {
                var cuts = new List<double> { -1 };
                cuts.AddRange(breaks.Where(x => x > -1 + 1e-9 && x < 1 - 1e-9).OrderBy(x => x));
                cuts.Add(1);
                var segs = new List<List<Point2d>>();
                for (int i = 0; i + 1 < cuts.Count; i++)
                {
                    double a = cuts[i], b = cuts[i + 1];
                    var seg = new List<Point2d>();
                    for (int k = 0; k <= samples; k++)
                    {
                        // Denser near the ends of each piece, where shapes turn fastest
                        double u = (a + b) / 2 - (b - a) / 2 * Math.Cos(Math.PI * k / samples);
                        seg.Add(new Point2d(u, f(u)));
                    }
                    segs.Add(seg);
                }
                if (reverse)
                {
                    segs.Reverse();
                    foreach (var s in segs) s.Reverse();
                }
                pieces.AddRange(segs);
            };
            run(bottom, bb, false);
            if (top(1) - bottom(1) > 1e-3) pieces.Add(new List<Point2d> { new Point2d(1, bottom(1)), new Point2d(1, top(1)) });
            run(top, tb, true);
            if (top(-1) - bottom(-1) > 1e-3) pieces.Add(new List<Point2d> { new Point2d(-1, top(-1)), new Point2d(-1, bottom(-1)) });
            return pieces;
        }

        // Profile curve at the bottom of a ring of inner radius R lying in the Front plane (finger axis = world Y)
        public static Curve RingCurve(RingProfile p, int inner, double R, double width, double thick, double tol)
        {
            var curves = new List<Curve>();
            foreach (var piece in Pieces(p, inner))
            {
                var pts = piece.Select(q => new Point3d(0, q.X * width / 2, -(R + q.Y * thick))).ToList();
                if (pts.Count == 2) curves.Add(new LineCurve(pts[0], pts[1]));
                else curves.Add(Curve.CreateInterpolatedCurve(pts, 3));
            }
            var joined = Curve.JoinCurves(curves, tol);
            if (joined == null || joined.Length != 1 || !joined[0].IsClosed) return null;
            return joined[0];
        }

        public static Brep Ring(RingProfile p, int inner, double R, double width, double thick, double tol, out Curve profile)
        {
            profile = RingCurve(p, inner, R, width, thick, tol);
            if (profile == null) return null;
            var rev = RevSurface.Create(profile, new Line(Point3d.Origin, new Point3d(0, 1, 0)));
            if (rev == null) return null;
            var brep = Brep.CreateFromRevSurface(rev, false, false);
            if (brep == null) return null;
            brep.Faces.SplitKinkyFaces(RhinoMath.DefaultAngleTolerance, true);
            if (brep.SolidOrientation == BrepSolidOrientation.Inward) brep.Flip();
            return brep;
        }

        // Picture for a tile: filled gold section, finger side down
        public static void Paint(Graphics g, RectangleF r, RingProfile p, int inner)
        {
            float h = r.Height * 0.62f;
            float y0 = r.Y + (r.Height + h) / 2;
            var path = new GraphicsPath();
            bool first = true;
            foreach (var piece in Pieces(p, inner, 8))
                foreach (var q in piece)
                {
                    var pt = new PointF(r.X + (float)(q.X + 1) / 2 * r.Width, y0 - (float)q.Y * h);
                    if (first) { path.MoveTo(pt); first = false; }
                    else path.LineTo(pt);
                }
            path.CloseFigure();
            g.FillPath(new LinearGradientBrush(Color.FromArgb(255, 226, 150, 255), Color.FromArgb(176, 122, 30, 255),
                new PointF(r.X, r.Y), new PointF(r.X, r.Bottom)), path);
            g.DrawPath(new Pen(Color.FromArgb(110, 74, 10, 255), 1f), path);
            // Finger side marker
            g.DrawLine(new Pen(Color.FromArgb(90, 150, 150, 162), 1f), r.X, y0 + 3, r.Right, y0 + 3);
        }
    }

    // Grid of profile tiles with group filter; Index is the profile number in RingProfiles.All
    class ProfileField : Field
    {
        readonly List<Tile> m_tiles = new List<Tile>();
        readonly Scrollable m_scroll = new Scrollable { Height = 290, Border = BorderType.None, BackgroundColor = GoldUI.Bg };
        readonly Pills m_groups;
        readonly string[] m_groupNames;
        int m_index;
        public int Inner;

        public ProfileField(string caption, int index)
        {
            Caption = caption;
            m_index = Math.Max(0, Math.Min(RingProfiles.All.Count - 1, index));
            for (int i = 0; i < RingProfiles.All.Count; i++)
            {
                int k = i;
                var p = RingProfiles.All[i];
                var t = new Tile(p.Name, (g, r) => RingProfiles.Paint(g, r, p, Inner), 76);
                t.ToolTip = p.Full;
                t.Click += (s, e) => { Index = k; };
                m_tiles.Add(t);
            }
            m_groupNames = new[] { "Все" }.Concat(RingProfiles.All.Select(p => p.Group).Distinct()).ToArray();
            m_groups = new Pills(m_groupNames, 0);
            m_groups.Changed += Fill;
            Fill();
            var layout = new DynamicLayout { Spacing = new Size(6, 6) };
            layout.AddRow(m_groups);
            layout.AddRow(m_scroll);
            Control = layout;
            Index = m_index;
        }

        void Fill()
        {
            string group = m_groupNames[m_groups.Index];
            var shown = Enumerable.Range(0, m_tiles.Count).Where(i => group == "Все" || RingProfiles.All[i].Group == group).ToList();
            var table = new TableLayout { Spacing = new Size(6, 6), BackgroundColor = GoldUI.Bg };
            const int columns = 7;
            for (int row = 0; row * columns < shown.Count; row++)
            {
                var tr = new TableRow();
                for (int col = 0; col < columns; col++)
                {
                    int n = row * columns + col;
                    tr.Cells.Add(n < shown.Count ? new TableCell(m_tiles[shown[n]]) : new TableCell(null));
                }
                tr.Cells.Add(new TableCell(null, true));
                table.Rows.Add(tr);
            }
            table.Rows.Add(new TableRow { ScaleHeight = true });
            m_scroll.Content = table;
        }

        public int Index
        {
            get { return m_index; }
            set
            {
                m_index = Math.Max(0, Math.Min(m_tiles.Count - 1, value));
                for (int i = 0; i < m_tiles.Count; i++) m_tiles[i].Selected = i == m_index;
                Raise();
            }
        }

        public void Repaint() { foreach (var t in m_tiles) t.Invalidate(); }

        public override void Set(object value) { Index = Convert.ToInt32(value); }
    }

    // Ring shank from a library profile: pick a section, size, width and thickness; the ring is a revolved solid
    [Guid("3f6d2a71-90c4-4b8e-a5d2-6e1f0b7c9a43")]
    public class GP_RingProfile : GoldCommand
    {
        static int s_system = 0;
        static double s_size = 17.0;
        static int s_profile = 0;
        static int s_inner = 1;
        static double s_width = 3.0;
        static double s_thick = 1.8;
        static bool s_addCurve = false;

        public override string EnglishName { get { return "GP_RingProfile"; } }

        static Brep Build(double mm, double tol, out Curve profile)
        {
            double R = RingSizes.DiameterFromSize(s_system, s_size) / 2 / mm;
            return RingProfiles.Ring(RingProfiles.All[s_profile], s_inner, R, s_width / mm, s_thick / mm, tol, out profile);
        }

        static string Describe(Brep brep, double mm)
        {
            var p = RingProfiles.All[s_profile];
            string name = p.Full + (p.Bottom == null ? ", внутри: " + RingProfiles.InnerNames[s_inner].ToLowerInvariant() : "");
            string weight = "";
            var vmp = brep != null ? VolumeMassProperties.Compute(brep) : null;
            if (vmp != null)
            {
                double mm3 = Math.Abs(vmp.Volume) * mm * mm * mm;
                weight = string.Format("\nВес: Au 750 — {0:0.00} г, Au 585 — {1:0.00} г, Ag 925 — {2:0.00} г",
                    mm3 * Materials.MetalDensity[1] / 1000, mm3 * Materials.MetalDensity[2] / 1000, mm3 * Materials.MetalDensity[4] / 1000);
            }
            return name + "\n" + RingSizes.Describe(RingSizes.DiameterFromSize(s_system, s_size)) + weight;
        }

        Result Add(RhinoDoc doc, double mm, double tol)
        {
            Curve profile;
            var brep = Build(mm, tol, out profile);
            if (brep == null)
            {
                RhinoApp.WriteLine("Шинка не построилась: проверьте ширину и толщину.");
                return Result.Failure;
            }
            doc.Objects.AddBrep(brep);
            if (s_addCurve) doc.Objects.AddCurve(profile);
            RhinoApp.WriteLine("Шинка: " + Describe(brep, mm).Replace("\n", ". "));
            doc.Views.Redraw();
            return Result.Success;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            double mm = Util.ToMm(doc);
            double tol = doc.ModelAbsoluteTolerance;

            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("профиль шинки", "Шинка по профилю");
                w.Section(string.Format("Профиль ({0} вариантов)", RingProfiles.Count));
                var fProfile = w.AddField(new ProfileField("Профиль", s_profile));
                fProfile.Inner = s_inner;
                var fInner = w.Pills("Внутри", RingProfiles.InnerNames, s_inner);
                fInner.Changed += () => { fProfile.Inner = fInner.Index; fProfile.Repaint(); };
                w.Section("Размер кольца");
                var sys = w.Pills("Система", RingSizes.Systems, s_system);
                var fSize = w.Number("Размер", s_size, 0, 100, 2, 0.25, 10, 80);
                w.Section("Сечение, мм");
                var fWidth = w.Number("Ширина", s_width, 0.5, 30, 2, 0.1, 1, 12);
                var fThick = w.Number("Толщина", s_thick, 0.3, 15, 2, 0.1, 0.6, 5);
                var fCurve = w.Toggle("Добавить кривую профиля (для своего Sweep)", s_addCurve);
                Action pull = () =>
                {
                    s_profile = fProfile.Index; s_inner = fInner.Index; s_system = sys.Index; s_size = fSize.Value;
                    s_width = fWidth.Value; s_thick = fThick.Value; s_addCurve = fCurve.Value;
                };
                w.OnInfo(() =>
                {
                    pull();
                    Curve c;
                    return Describe(Build(mm, tol, out c), mm) + "\nКольцо в виде Front (ось пальца — Y).";
                });
                w.OnPreview(() =>
                {
                    pull();
                    var set = new PreviewSet();
                    Curve c;
                    var b = Build(mm, tol, out c);
                    if (b != null) set.Breps.Add(b);
                    if (c != null) set.Curves.Add(c);
                    return set;
                });
                if (!w.Run(doc)) return Result.Cancel;
                pull();
                return Add(doc, mm, tol);
            }

            // Scripted: -GP_RingProfile Profile=<1..N> Inner=... Size=... Width=... Thick=...
            var prof = new OptionInteger(s_profile + 1, 1, RingProfiles.All.Count);
            var size = new OptionDouble(s_size, 0, 100);
            var width = new OptionDouble(s_width, 0.5, 30);
            var thick = new OptionDouble(s_thick, 0.3, 15);
            var curve = new OptionToggle(s_addCurve, "No", "Yes");
            while (true)
            {
                var go = new GetOption();
                go.SetCommandPrompt(string.Format("Шинка: {0} (Enter = создать)", RingProfiles.All[prof.CurrentValue - 1].Full));
                go.AcceptNothing(true);
                go.AddOptionInteger("Profile", ref prof);
                go.AddOptionList("Inner", new[] { "Flat", "Comfort", "ComfortPlus" }, s_inner);
                go.AddOptionList("System", RingSizes.Systems, s_system);
                go.AddOptionDouble("Size", ref size);
                go.AddOptionDouble("Width", ref width);
                go.AddOptionDouble("Thick", ref thick);
                go.AddOptionToggle("AddCurve", ref curve);
                var r = go.Get();
                if (r == GetResult.Option)
                {
                    if (go.Option().EnglishName == "Inner") s_inner = go.Option().CurrentListOptionIndex;
                    if (go.Option().EnglishName == "System") s_system = go.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r != GetResult.Nothing) return Result.Cancel;
                break;
            }
            s_profile = prof.CurrentValue - 1;
            s_size = size.CurrentValue;
            s_width = width.CurrentValue;
            s_thick = thick.CurrentValue;
            s_addCurve = curve.CurrentValue;
            return Add(doc, mm, tol);
        }
    }
}
