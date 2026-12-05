using System;
using System.Collections.Generic;
using System.Linq;
using Eto.Drawing;
using Eto.Forms;

namespace GoldPlus
{
    // Shared look for every GoldPlus window: dark background, gold accents, painted tiles and buttons
    static class GoldUI
    {
        public static readonly Color Bg = Color.FromArgb(30, 30, 35, 255);
        public static readonly Color Panel = Color.FromArgb(44, 44, 52, 255);
        public static readonly Color PanelHover = Color.FromArgb(58, 58, 68, 255);
        public static readonly Color Text = Color.FromArgb(232, 232, 238, 255);
        public static readonly Color Muted = Color.FromArgb(150, 150, 162, 255);
        public static readonly Color Gold = Color.FromArgb(232, 186, 92, 255);
        public static readonly Color GoldDark = Color.FromArgb(150, 104, 24, 255);
        public static readonly Color Warn = Color.FromArgb(255, 120, 110, 255);

        public static Font TitleFont { get { return new Font(SystemFont.Bold, 13f, FontDecoration.None); } }
        public static Font BoldFont { get { return new Font(SystemFont.Bold, 9.5f, FontDecoration.None); } }
        public static Font SmallFont { get { return new Font(SystemFont.Default, 8.5f, FontDecoration.None); } }

        public static void Style(Window dlg, string title)
        {
            dlg.Title = title;
            dlg.BackgroundColor = Bg;
            dlg.Padding = new Padding(14);
            dlg.Resizable = false;
        }

        public static Label Title(string text)
        {
            return new Label { Text = text, Font = TitleFont, TextColor = Gold };
        }

        public static Label Section(string text)
        {
            return new Label { Text = text.ToUpperInvariant(), Font = BoldFont, TextColor = Muted };
        }

        public static Label Caption(string text)
        {
            return new Label { Text = text, TextColor = Text, VerticalAlignment = VerticalAlignment.Center };
        }

        public static Label Info()
        {
            return new Label { TextColor = Muted, Font = SmallFont, Wrap = WrapMode.Word, Width = 380 };
        }

        public static NumericStepper Stepper(double value, double min, double max, int decimals, double inc)
        {
            return new NumericStepper { MinValue = min, MaxValue = max, DecimalPlaces = decimals, Increment = inc, Value = value, Width = 86 };
        }

        // Native check box text stays dark on Windows, so the caption is a separate light label (clickable too)
        public static CheckBox Check(string text, bool value)
        {
            var cb = new CheckBox { Checked = value, Tag = text };
            return cb;
        }

        public static Control CheckRow(CheckBox cb)
        {
            var label = Caption(cb.Tag as string ?? "");
            label.MouseDown += (s, e) => { if (cb.Enabled) cb.Checked = cb.Checked != true; };
            return new TableLayout { Spacing = new Size(6, 0), Rows = { new TableRow(cb, new TableCell(label, true)) } };
        }

        // Row "caption  control" inside a dark panel
        public static Panel Card(params Control[] rows)
        {
            var layout = new DynamicLayout { Spacing = new Size(8, 6), Padding = new Padding(10) };
            foreach (var r in rows) layout.AddRow(r);
            return new Panel { Content = layout, BackgroundColor = Panel };
        }

        public static TableLayout Pair(string caption, Control control)
        {
            return new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(new TableCell(Caption(caption), true), control) } };
        }
    }

    // Painted button: rounded, gold for the main action, dark for the others
    class GoldButton : Drawable
    {
        readonly string m_text;
        readonly bool m_primary;
        bool m_hover;
        public event EventHandler<EventArgs> Click;

        public GoldButton(string text, bool primary, int width = 120, int height = 34)
        {
            m_text = text;
            m_primary = primary;
            Size = new Size(width, height);
            MouseEnter += (s, e) => { m_hover = true; Invalidate(); };
            MouseLeave += (s, e) => { m_hover = false; Invalidate(); };
            MouseDown += (s, e) => PerformClick();
        }

        public void PerformClick()
        {
            if (Click != null) Click(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.AntiAlias = true;
            g.FillRectangle(GoldUI.Bg, new RectangleF(0, 0, Width, Height));
            var rect = new RectangleF(1, 1, Width - 2, Height - 2);
            var path = GraphicsPath.GetRoundRect(rect, 8);
            if (m_primary)
            {
                var top = m_hover ? Color.FromArgb(255, 222, 140, 255) : Color.FromArgb(246, 206, 120, 255);
                g.FillPath(new LinearGradientBrush(top, GoldUI.GoldDark, new PointF(0, 0), new PointF(0, Height)), path);
            }
            else g.FillPath(m_hover ? GoldUI.PanelHover : GoldUI.Panel, path);
            g.DrawPath(new Pen(m_primary ? GoldUI.GoldDark : Color.FromArgb(80, 80, 92, 255), 1), path);
            var font = GoldUI.BoldFont;
            var size = g.MeasureString(font, m_text);
            g.DrawText(font, m_primary ? Color.FromArgb(40, 26, 0, 255) : GoldUI.Text,
                (Width - size.Width) / 2, (Height - size.Height) / 2, m_text);
        }
    }

    // Selectable picture tile (gem cuts, presets); one of a group is selected
    class Tile : Drawable
    {
        readonly Action<Graphics, RectangleF> m_paint;
        readonly string m_caption;
        bool m_hover;
        bool m_selected;
        public event EventHandler<EventArgs> Click;

        public Tile(string caption, Action<Graphics, RectangleF> paint, int size = 62)
        {
            m_caption = caption;
            m_paint = paint;
            Size = new Size(size, size + 16);
            ToolTip = caption;
            MouseEnter += (s, e) => { m_hover = true; Invalidate(); };
            MouseLeave += (s, e) => { m_hover = false; Invalidate(); };
            MouseDown += (s, e) => { if (Click != null) Click(this, EventArgs.Empty); };
        }

        public bool Selected
        {
            get { return m_selected; }
            set { m_selected = value; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.AntiAlias = true;
            g.FillRectangle(GoldUI.Bg, new RectangleF(0, 0, Width, Height));
            float s = Width;
            var box = GraphicsPath.GetRoundRect(new RectangleF(1, 1, s - 2, s - 2), 9);
            g.FillPath(m_hover || m_selected ? GoldUI.PanelHover : GoldUI.Panel, box);
            g.DrawPath(new Pen(m_selected ? GoldUI.Gold : Color.FromArgb(70, 70, 82, 255), m_selected ? 2.2f : 1f), box);
            m_paint(g, new RectangleF(9, 9, s - 18, s - 18));
            var font = GoldUI.SmallFont;
            var size = g.MeasureString(font, m_caption);
            g.DrawText(font, m_selected ? GoldUI.Gold : GoldUI.Muted, (s - size.Width) / 2, s + 1, m_caption);
        }
    }

    // Row of tiles where exactly one is selected
    class TileGroup
    {
        public readonly List<Tile> Tiles = new List<Tile>();
        int m_index;
        public event EventHandler<EventArgs> Changed;

        public TileGroup(IEnumerable<Tile> tiles, int selected)
        {
            Tiles.AddRange(tiles);
            for (int i = 0; i < Tiles.Count; i++)
            {
                int k = i;
                Tiles[i].Click += (s, e) => { Index = k; if (Changed != null) Changed(this, EventArgs.Empty); };
            }
            Index = selected;
        }

        public int Index
        {
            get { return m_index; }
            set
            {
                m_index = Math.Max(0, Math.Min(Tiles.Count - 1, value));
                for (int i = 0; i < Tiles.Count; i++) Tiles[i].Selected = i == m_index;
            }
        }

        public Control Row()
        {
            var layout = new StackLayout { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var t in Tiles) layout.Items.Add(t);
            return layout;
        }
    }

    // Faceted gem pictures for tiles: outline polygon, table and facet lines with a cool gradient
    static class GemPaint
    {
        public static void Draw(Graphics g, RectangleF r, IList<PointF> outline)
        {
            var cx = r.X + r.Width / 2;
            var cy = r.Y + r.Height / 2;
            var path = new GraphicsPath();
            path.AddLines(outline);
            path.CloseFigure();
            g.FillPath(new LinearGradientBrush(Color.FromArgb(240, 248, 255, 255), Color.FromArgb(96, 140, 210, 255),
                new PointF(r.X, r.Y), new PointF(r.Right, r.Bottom)), path);
            var table = outline.Select(p => new PointF(cx + (p.X - cx) * 0.52f, cy + (p.Y - cy) * 0.52f)).ToList();
            var facet = new Pen(Color.FromArgb(70, 110, 180, 255), 1f);
            for (int i = 0; i < outline.Count; i++) g.DrawLine(facet, outline[i], table[i]);
            var tpath = new GraphicsPath();
            tpath.AddLines(table);
            tpath.CloseFigure();
            g.FillPath(Color.FromArgb(70, 255, 255, 255), tpath);
            g.DrawPath(facet, tpath);
            g.DrawPath(new Pen(Color.FromArgb(40, 80, 150, 255), 1.4f), path);
        }

        // Outline of a gem shape (unit coordinates, X along the length) mapped into the tile
        public static List<PointF> Fit(IList<Rhino.Geometry.Point3d> unit, RectangleF r)
        {
            double maxX = unit.Max(p => Math.Abs(p.X)), maxY = unit.Max(p => Math.Abs(p.Y));
            double k = Math.Min(r.Width / 2 / maxX, r.Height / 2 / maxY);
            float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            return unit.Select(p => new PointF(cx + (float)(p.X * k), cy - (float)(p.Y * k))).ToList();
        }
    }
}
