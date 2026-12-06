using System;
using System.Collections.Generic;
using System.Linq;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.Geometry;
using SColor = System.Drawing.Color;

namespace GoldPlus
{
    // What a window shows in the viewport while values change
    class PreviewSet
    {
        public readonly List<Mesh> Metal = new List<Mesh>();
        public readonly List<Mesh> Gems = new List<Mesh>();
        public readonly List<Mesh> Marked = new List<Mesh>();   // highlighted (problems, selection)
        public readonly List<Brep> Breps = new List<Brep>();
        public readonly List<Curve> Curves = new List<Curve>();
        public readonly List<Point3d> Points = new List<Point3d>();
        public readonly List<TextDot> Dots = new List<TextDot>();

        public BoundingBox Box()
        {
            var b = BoundingBox.Empty;
            foreach (var m in Metal.Concat(Gems).Concat(Marked)) b.Union(m.GetBoundingBox(false));
            foreach (var x in Breps) b.Union(x.GetBoundingBox(false));
            foreach (var c in Curves) b.Union(c.GetBoundingBox(false));
            foreach (var p in Points) b.Union(p);
            foreach (var d in Dots) b.Union(d.Point);
            return b;
        }
    }

    class PreviewConduit : Rhino.Display.DisplayConduit
    {
        public PreviewSet Set = new PreviewSet();
        static readonly Rhino.Display.DisplayMaterial s_metal = new Rhino.Display.DisplayMaterial(SColor.FromArgb(235, 190, 90), 0.0);
        static readonly Rhino.Display.DisplayMaterial s_gem = new Rhino.Display.DisplayMaterial(SColor.FromArgb(185, 220, 255), 0.0);
        static readonly Rhino.Display.DisplayMaterial s_marked = new Rhino.Display.DisplayMaterial(SColor.FromArgb(240, 60, 80), 0.0);

        protected override void CalculateBoundingBox(Rhino.Display.CalculateBoundingBoxEventArgs e)
        {
            var b = Set.Box();
            if (b.IsValid) e.IncludeBoundingBox(b);
        }

        protected override void PostDrawObjects(Rhino.Display.DrawEventArgs e)
        {
            foreach (var m in Set.Metal) e.Display.DrawMeshShaded(m, s_metal);
            foreach (var m in Set.Gems) e.Display.DrawMeshShaded(m, s_gem);
            foreach (var m in Set.Marked) e.Display.DrawMeshShaded(m, s_marked);
            foreach (var b in Set.Breps) e.Display.DrawBrepShaded(b, s_metal);
            foreach (var c in Set.Curves) e.Display.DrawCurve(c, SColor.FromArgb(255, 150, 0), 3);
            foreach (var p in Set.Points) e.Display.DrawPoint(p, Rhino.Display.PointStyle.RoundSimple, 6, SColor.FromArgb(230, 0, 160));
        }

        protected override void DrawForeground(Rhino.Display.DrawEventArgs e)
        {
            // Marked things (cutters, problems) can hide inside the part: their edges are drawn on top of everything
            if (Set.Marked.Count > 0)
            {
                e.Display.EnableDepthTesting(false);
                foreach (var m in Set.Marked) e.Display.DrawMeshWires(m, SColor.FromArgb(150, 230, 40, 60));
                e.Display.EnableDepthTesting(true);
            }
            foreach (var d in Set.Dots) e.Display.DrawDot(d.Point, d.Text, SColor.FromArgb(40, 40, 48), SColor.White);
        }
    }

    abstract class Field
    {
        public string Caption;
        public Control Control;
        public event Action Changed;
        protected void Raise() { if (Changed != null) Changed(); }
        public abstract void Set(object value);
    }

    // Number with a stepper and, for useful ranges, a slider
    class NumberField : Field
    {
        readonly NumericStepper m_stepper;
        readonly Slider m_slider;
        double m_smin, m_smax;
        bool m_sync;

        public NumberField(string caption, double value, double min, double max, int decimals, double step, double sliderMin, double sliderMax)
        {
            Caption = caption;
            m_stepper = GoldUI.Stepper(value, min, max, decimals, step);
            m_stepper.ValueChanged += (s, e) => { SyncSlider(); Raise(); };
            var row = new TableRow(new TableCell(GoldUI.Caption(caption), true));
            if (sliderMax > sliderMin)
            {
                m_smin = sliderMin;
                m_smax = sliderMax;
                m_slider = new Slider { MinValue = 0, MaxValue = 1000, Width = 150 };
                m_slider.ValueChanged += (s, e) =>
                {
                    if (m_sync) return;
                    double v = m_smin + (m_smax - m_smin) * m_slider.Value / 1000.0;
                    double k = Math.Pow(10, decimals);
                    m_stepper.Value = Math.Round(v * k) / k;
                };
                row.Cells.Add(m_slider);
                SyncSlider();
            }
            row.Cells.Add(m_stepper);
            Control = new TableLayout { Spacing = new Size(8, 0), Rows = { row } };
        }

        void SyncSlider()
        {
            if (m_slider == null) return;
            m_sync = true;
            double f = (m_stepper.Value - m_smin) / (m_smax - m_smin);
            m_slider.Value = (int)Math.Round(Math.Max(0, Math.Min(1, f)) * 1000);
            m_sync = false;
        }

        public double Value { get { return m_stepper.Value; } set { m_stepper.Value = value; } }
        public int Int { get { return (int)Math.Round(m_stepper.Value); } }

        // New slider range (e.g. when the size system changes)
        public void Range(double sliderMin, double sliderMax)
        {
            m_smin = sliderMin;
            m_smax = sliderMax;
            SyncSlider();
        }
        public bool Enabled { set { m_stepper.Enabled = value; if (m_slider != null) m_slider.Enabled = value; } }
        public override void Set(object value) { Value = Convert.ToDouble(value); }
    }

    // Row of painted picture tiles or text pills, one selected
    class ChoiceField : Field
    {
        readonly TileGroup m_tiles;
        readonly Pills m_pills;

        public ChoiceField(string caption, TileGroup tiles)
        {
            Caption = caption;
            m_tiles = tiles;
            tiles.Changed += (s, e) => Raise();
            Control = tiles.Row();
        }

        public ChoiceField(string caption, string[] names, int index)
        {
            Caption = caption;
            m_pills = new Pills(names, index);
            m_pills.Changed += () => Raise();
            Control = new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(new TableCell(GoldUI.Caption(caption), true), m_pills) } };
        }

        public int Index
        {
            get { return m_tiles != null ? m_tiles.Index : m_pills.Index; }
            set { if (m_tiles != null) m_tiles.Index = value; else m_pills.Index = value; Raise(); }
        }

        public override void Set(object value) { Index = Convert.ToInt32(value); }
    }

    class ToggleField : Field
    {
        readonly CheckBox m_box;

        public ToggleField(string caption, bool value)
        {
            Caption = caption;
            m_box = GoldUI.Check(caption, value);
            m_box.CheckedChanged += (s, e) => Raise();
            Control = GoldUI.CheckRow(m_box);
        }

        public bool Value { get { return m_box.Checked == true; } set { m_box.Checked = value; } }
        public bool Enabled { set { m_box.Enabled = value; } }
        public override void Set(object value) { Value = Convert.ToBoolean(value); }
    }

    class TextField : Field
    {
        readonly TextBox m_box;

        public TextField(string caption, string value)
        {
            Caption = caption;
            m_box = new TextBox { Text = value, Width = 200 };
            m_box.TextChanged += (s, e) => Raise();
            Control = new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(new TableCell(GoldUI.Caption(caption), true), m_box) } };
        }

        public string Value { get { return m_box.Text; } set { m_box.Text = value; } }
        public override void Set(object value) { Value = Convert.ToString(value); }
    }

    class DropField : Field
    {
        readonly DropDown m_drop = new DropDown { Width = 200 };

        public DropField(string caption, IEnumerable<string> items, int index)
        {
            Caption = caption;
            foreach (var i in items) m_drop.Items.Add(i);
            m_drop.SelectedIndex = Math.Max(0, index);
            m_drop.SelectedIndexChanged += (s, e) => Raise();
            Control = new TableLayout { Spacing = new Size(8, 0), Rows = { new TableRow(new TableCell(GoldUI.Caption(caption), true), m_drop) } };
        }

        public int Index { get { return Math.Max(0, m_drop.SelectedIndex); } set { m_drop.SelectedIndex = value; } }
        public string Text { get { return m_drop.SelectedValue != null ? m_drop.SelectedValue.ToString() : ""; } }
        public override void Set(object value)
        {
            if (value is string)
            {
                for (int i = 0; i < m_drop.Items.Count; i++)
                    if (m_drop.Items[i].Text == (string)value) { m_drop.SelectedIndex = i; return; }
            }
            else Index = Convert.ToInt32(value);
        }
    }

    // Segmented text choice: "RU | EU | US"
    class Pills : Drawable
    {
        readonly string[] m_names;
        int m_index;
        public event Action Changed;

        public Pills(string[] names, int index)
        {
            m_names = names;
            m_index = Math.Max(0, Math.Min(names.Length - 1, index));
            Size = new Size(Math.Max(150, names.Sum(n => 18 + n.Length * 8)), 28);
            MouseDown += (s, e) =>
            {
                int i = (int)(e.Location.X / (Width / (float)m_names.Length));
                Index = Math.Max(0, Math.Min(m_names.Length - 1, i));
                if (Changed != null) Changed();
            };
        }

        public int Index
        {
            get { return m_index; }
            set { m_index = Math.Max(0, Math.Min(m_names.Length - 1, value)); Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.AntiAlias = true;
            g.FillRectangle(GoldUI.Panel, new RectangleF(0, 0, Width, Height));
            float w = Width / (float)m_names.Length;
            var outer = GraphicsPath.GetRoundRect(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 13);
            g.FillPath(GoldUI.Bg, outer);
            var font = GoldUI.BoldFont;
            for (int i = 0; i < m_names.Length; i++)
            {
                var r = new RectangleF(i * w + 2, 2, w - 4, Height - 4);
                if (i == m_index)
                    g.FillPath(new LinearGradientBrush(Color.FromArgb(246, 206, 120, 255), GoldUI.GoldDark, new PointF(0, 0), new PointF(0, Height)),
                        GraphicsPath.GetRoundRect(r, 11));
                var size = g.MeasureString(font, m_names[i]);
                g.DrawText(font, i == m_index ? Color.FromArgb(40, 26, 0, 255) : GoldUI.Text,
                    r.X + (r.Width - size.Width) / 2, r.Y + (r.Height - size.Height) / 2, m_names[i]);
            }
            g.DrawPath(new Pen(Color.FromArgb(80, 80, 92, 255), 1), outer);
        }
    }

    // Dark GoldPlus window built from fields; refreshes info text and viewport preview on every change
    class GoldWindow : Dialog<bool>
    {
        public static GoldWindow Current { get; private set; }   // for recorded demos

        readonly DynamicLayout m_layout = new DynamicLayout { Spacing = new Size(10, 8) };
        readonly Dictionary<string, Field> m_fields = new Dictionary<string, Field>();
        readonly Dictionary<string, GoldButton> m_buttons = new Dictionary<string, GoldButton>();
        readonly Label m_info = GoldUI.Info();
        DynamicLayout m_card;
        Func<PreviewSet> m_preview;
        Func<string> m_infoFn;
        PreviewConduit m_conduit;
        RhinoDoc m_doc;
        bool m_live = true;

        public GoldWindow(string windowTitle, string heading)
        {
            GoldUI.Style(this, "GoldPlus — " + windowTitle);
            m_layout.AddRow(GoldUI.Title(heading.ToUpperInvariant()));
        }

        public void Section(string text)
        {
            m_card = null;
            m_layout.AddRow(GoldUI.Section(text));
        }

        void AddToCard(Control c)
        {
            if (m_card == null)
            {
                m_card = new DynamicLayout { Spacing = new Size(8, 6), Padding = new Padding(10) };
                m_layout.AddRow(new Panel { Content = m_card, BackgroundColor = GoldUI.Panel });
            }
            m_card.AddRow(c);
        }

        T Add<T>(T f) where T : Field
        {
            m_fields[f.Caption] = f;
            f.Changed += RequestRefresh;
            return f;
        }

        // Many changes in a row (a slider being dragged, a stepper held) make one recalculation, a moment later,
        // so the window does not freeze on heavy previews
        UITimer m_debounce;
        bool m_closed;

        public void RequestRefresh()
        {
            if (m_closed) return;
            if (m_debounce == null)
            {
                m_debounce = new UITimer { Interval = 0.05 };
                m_debounce.Elapsed += (s, e) =>
                {
                    m_debounce.Stop();
                    Refresh();
                };
            }
            m_debounce.Stop();
            m_debounce.Start();
        }

        // Called after every recalculation (tools that draw their own preview read the fields here)
        public event Action Changed;

        public NumberField Number(string caption, double value, double min, double max, int decimals, double step,
            double sliderMin = 0, double sliderMax = 0)
        {
            var f = Add(new NumberField(caption, value, min, max, decimals, step, sliderMin, sliderMax));
            AddToCard(f.Control);
            return f;
        }

        public ChoiceField Pills(string caption, string[] names, int index)
        {
            var f = Add(new ChoiceField(caption, names, index));
            AddToCard(f.Control);
            return f;
        }

        public ChoiceField Tiles(string caption, string[] names, Action<int, Graphics, RectangleF> paint, int index, int size = 58)
        {
            var tiles = new TileGroup(Enumerable.Range(0, names.Length).Select(i => new Tile(names[i], (g, r) => paint(i, g, r), size)), index);
            var f = Add(new ChoiceField(caption, tiles));
            m_card = null;
            m_layout.AddRow(f.Control);
            return f;
        }

        public ToggleField Toggle(string caption, bool value)
        {
            var f = Add(new ToggleField(caption, value));
            AddToCard(f.Control);
            return f;
        }

        public TextField Text(string caption, string value)
        {
            var f = Add(new TextField(caption, value));
            AddToCard(f.Control);
            return f;
        }

        public DropField Drop(string caption, IEnumerable<string> items, int index)
        {
            var f = Add(new DropField(caption, items, index));
            AddToCard(f.Control);
            return f;
        }

        public void AddControl(Control c) { AddToCard(c); }

        // Field with its own control (picture grids and the like), on its own row outside the cards
        public T AddField<T>(T f) where T : Field
        {
            Add(f);
            m_card = null;
            m_layout.AddRow(f.Control);
            return f;
        }

        public void Note(string text)
        {
            var l = GoldUI.Info();
            l.Text = text;
            AddToCard(l);
        }

        // Live preview of the result; heavy ones are calculated only on the "Предпросмотр" button
        public void OnPreview(Func<PreviewSet> preview, bool live = true)
        {
            m_preview = preview;
            m_live = live;
        }

        public void OnInfo(Func<string> info) { m_infoFn = info; }

        // Info as a monospace table (reports with columns)
        public bool MonoInfo
        {
            set
            {
                m_info.Font = value ? Fonts.Monospace(10) : GoldUI.SmallFont;
                m_info.TextColor = value ? GoldUI.Text : GoldUI.Muted;
                m_info.Width = value ? 460 : 380;
            }
        }

        public void Button(string text, Action click)
        {
            var b = new GoldButton(text, false, 160, 32);
            b.Click += (s, e) =>
            {
                uint undo = m_host != null && !m_tool ? m_doc.BeginUndoRecord(text) : 0;
                try { click(); }
                finally { if (undo != 0) m_doc.EndUndoRecord(undo); }
                Refresh();
            };
            m_buttons[text] = b;
            m_layout.AddRow(b);
        }

        public void Refresh()
        {
            if (m_closed) return;
            try
            {
                if (Changed != null) Changed();
                if (m_infoFn != null) m_info.Text = m_infoFn();
                if (m_preview != null && m_live) ShowPreview();
            }
            catch (Exception ex)
            {
                m_info.Text = "Ошибка предпросмотра: " + ex.Message;
            }
        }

        void ShowPreview()
        {
            if (m_conduit == null) return;
            m_conduit.Set = m_preview() ?? new PreviewSet();
            m_conduit.Enabled = true;
            m_doc.Views.Redraw();
        }

        // Shows the window; true when the main button was pressed
        public bool Run(RhinoDoc doc, string primary = "СОЗДАТЬ", string secondary = "Отмена")
        {
            m_doc = doc;
            m_conduit = new PreviewConduit();
            if (m_preview != null && !m_live)
                Button("Предпросмотр", () => { try { ShowPreview(); } catch (Exception ex) { m_info.Text = "Ошибка: " + ex.Message; } });
            m_layout.AddRow(m_info);
            var main = new GoldButton(primary, true, 150, 38);
            main.Click += (s, e) => Close(true);
            m_buttons[primary] = main;
            // Empty stretching cell on the left pushes the buttons to the right
            var row = new TableRow();
            row.Cells.Add(new TableCell(null, true));
            if (!string.IsNullOrEmpty(secondary))
            {
                var cancel = new GoldButton(secondary, false, 100, 38);
                cancel.Click += (s, e) => Close(false);
                m_buttons[secondary] = cancel;
                row.Cells.Add(cancel);
            }
            row.Cells.Add(main);
            m_layout.AddRow(new TableLayout { Spacing = new Size(8, 0), Rows = { row } });
            Content = m_layout;
            // The window shows at once; the preview is calculated right after it appears
            if (m_infoFn != null && m_preview == null) Refresh();
            Shown += (s, e) => RequestRefresh();
            Current = this;
            bool debug = Environment.GetEnvironmentVariable("GP_DEBUG") != null;
            if (debug) RhinoApp.WriteLine("[GoldWindow] show " + Title);
            try
            {
                // Semi-modal: the viewports can still be rotated, panned and zoomed while the window is open
                bool result = Rhino.UI.EtoExtensions.ShowSemiModal(this, doc, Rhino.UI.RhinoEtoApp.MainWindow);
                if (debug) RhinoApp.WriteLine("[GoldWindow] closed, result " + result);
                return result;
            }
            catch (Exception ex)
            {
                if (debug) RhinoApp.WriteLine("[GoldWindow] error " + ex);
                throw;
            }
            finally
            {
                m_closed = true;
                if (m_debounce != null) m_debounce.Stop();
                Current = null;
                m_conduit.Enabled = false;
                doc.Views.Redraw();
            }
        }

        // ---------------- live mode
        // The window stays open while the command ends, so Rhino is not frozen: objects can be selected, moved,
        // edited with the gumball or any command, and the preview follows the model. The main button calls
        // commit (it must read the model again), as one undo step.
        Form m_host;
        Func<Rhino.Commands.Result> m_commit;
        UITimer m_watch;
        bool m_dirty;
        public static bool LiveEnabled { get { return Environment.GetEnvironmentVariable("GP_NOLIVE") == null; } }

        // The handle of the window on screen (the live window when there is one), for recorded demos
        public IntPtr WindowHandle { get { return m_host != null ? m_host.NativeHandle : NativeHandle; } }

        public void Place(int x, int y)
        {
            if (m_host != null) m_host.Location = new Eto.Drawing.Point(x, y);
            else Location = new Eto.Drawing.Point(x, y);
        }

        public int WindowWidth { get { return m_host != null ? m_host.Width : Width; } }

        public Rhino.Commands.Result RunLive(RhinoDoc doc, Func<Rhino.Commands.Result> commit, string primary = "СОЗДАТЬ", string secondary = "Отмена")
        {
            if (!LiveEnabled) return Run(doc, primary, secondary) ? commit() : Rhino.Commands.Result.Cancel;
            if (Current != null && Current.m_host != null) Current.CloseLive();
            m_doc = doc;
            m_commit = commit;
            m_conduit = new PreviewConduit();
            if (m_preview != null && !m_live)
                Button("Предпросмотр", () => { try { ShowPreview(); } catch (Exception ex) { m_info.Text = "Ошибка: " + ex.Message; } });
            m_layout.AddRow(m_info);
            var main = new GoldButton(primary, true, 150, 38);
            main.Click += (s, e) => Commit();
            m_buttons[primary] = main;
            var row = new TableRow();
            row.Cells.Add(new TableCell(null, true));
            if (!string.IsNullOrEmpty(secondary))
            {
                var cancel = new GoldButton(secondary, false, 100, 38);
                cancel.Click += (s, e) => CloseLive();
                m_buttons[secondary] = cancel;
                row.Cells.Add(cancel);
            }
            row.Cells.Add(main);
            m_layout.AddRow(new TableLayout { Spacing = new Size(8, 0), Rows = { row } });
            m_host = new Form { Owner = Rhino.UI.RhinoEtoApp.MainWindow, ShowInTaskbar = false, Minimizable = false, Maximizable = false };
            GoldUI.Style(m_host, Title);
            m_host.Content = m_layout;
            m_host.Closed += (s, e) => Detach();
            RhinoDoc.ReplaceRhinoObject += OnReplace;
            RhinoDoc.AddRhinoObject += OnModel;
            RhinoDoc.DeleteRhinoObject += OnModel;
            RhinoDoc.UndeleteRhinoObject += OnModel;
            RhinoDoc.CloseDocument += OnClosing;
            m_watch = new UITimer { Interval = 0.2 };
            m_watch.Elapsed += (s, e) =>
            {
                // Recalculate once the model has settled (not in the middle of someone else's command)
                if (!m_dirty || Rhino.Commands.Command.InCommand()) return;
                m_dirty = false;
                Refresh();
            };
            m_watch.Start();
            if (m_infoFn != null && m_preview == null) Refresh();
            m_host.Shown += (s, e) => RequestRefresh();
            Current = this;
            m_host.Show();
            return Rhino.Commands.Result.Success;
        }

        // ---------------- tool panel
        // A window next to a command that keeps running (dragging in the viewport): no undo steps of its own,
        // the buttons only tell the command what to do
        bool m_tool;

        public void ShowTool(RhinoDoc doc, string primary, Action primaryClick, string secondary, Action secondaryClick)
        {
            m_doc = doc;
            m_tool = true;
            m_layout.AddRow(m_info);
            var main = new GoldButton(primary, true, 150, 38);
            main.Click += (s, e) => primaryClick();
            m_buttons[primary] = main;
            var row = new TableRow();
            row.Cells.Add(new TableCell(null, true));
            var cancel = new GoldButton(secondary, false, 100, 38);
            cancel.Click += (s, e) => secondaryClick();
            m_buttons[secondary] = cancel;
            row.Cells.Add(cancel);
            row.Cells.Add(main);
            m_layout.AddRow(new TableLayout { Spacing = new Size(8, 0), Rows = { row } });
            m_host = new Form { Owner = Rhino.UI.RhinoEtoApp.MainWindow, ShowInTaskbar = false, Minimizable = false, Maximizable = false };
            GoldUI.Style(m_host, Title);
            m_host.Content = new Scrollable { Content = m_layout, Border = BorderType.None, ExpandContentWidth = true };
            m_host.Closed += (s, e) =>
            {
                bool byUser = m_host != null;
                m_closed = true;
                if (m_debounce != null) m_debounce.Stop();
                m_host = null;
                if (Current == this) Current = null;
                if (byUser) secondaryClick();
            };
            Current = this;
            Refresh();
            m_host.Show();
            // Right side of Rhino, like the parameters panel in Matrix
            var mw = Rhino.UI.RhinoEtoApp.MainWindow.Bounds;
            var sz = m_host.Size;
            int h = Math.Min(sz.Height, mw.Height - 160);
            m_host.Size = new Size(sz.Width + 20, h);
            m_host.Location = new Eto.Drawing.Point(mw.Right - m_host.Width - 30, mw.Y + 130);
        }

        public void CloseTool()
        {
            if (m_host == null) return;
            var h = m_host;
            m_host = null;
            m_closed = true;
            if (m_debounce != null) m_debounce.Stop();
            if (Current == this) Current = null;
            try { h.Close(); } catch { }
        }

        public void Info(string text) { m_info.Text = text; }

        void OnModel(object sender, Rhino.DocObjects.RhinoObjectEventArgs e) { m_dirty = true; }

        void OnReplace(object sender, Rhino.DocObjects.RhinoReplaceObjectEventArgs e) { m_dirty = true; }

        void OnClosing(object sender, DocumentEventArgs e) { CloseLive(); }

        void Commit()
        {
            uint undo = m_doc.BeginUndoRecord(Title);
            Rhino.Commands.Result result;
            try
            {
                // Our own additions must not trigger another preview pass
                RhinoDoc.AddRhinoObject -= OnModel;
                RhinoDoc.ReplaceRhinoObject -= OnReplace;
                RhinoDoc.DeleteRhinoObject -= OnModel;
                result = m_commit();
            }
            catch (Exception ex)
            {
                result = Rhino.Commands.Result.Failure;
                m_info.Text = "Ошибка: " + ex.Message;
            }
            finally
            {
                m_doc.EndUndoRecord(undo);
            }
            if (result == Rhino.Commands.Result.Success || result == Rhino.Commands.Result.Nothing) CloseLive();
            else
            {
                RhinoDoc.AddRhinoObject += OnModel;
                RhinoDoc.ReplaceRhinoObject += OnReplace;
                RhinoDoc.DeleteRhinoObject += OnModel;
            }
            m_doc.Views.Redraw();
        }

        void CloseLive()
        {
            if (m_host == null) return;
            var host = m_host;
            Detach();
            try { host.Close(); } catch { }
        }

        void Detach()
        {
            m_closed = true;
            if (m_debounce != null) m_debounce.Stop();
            RhinoDoc.ReplaceRhinoObject -= OnReplace;
            RhinoDoc.AddRhinoObject -= OnModel;
            RhinoDoc.DeleteRhinoObject -= OnModel;
            RhinoDoc.UndeleteRhinoObject -= OnModel;
            RhinoDoc.CloseDocument -= OnClosing;
            if (m_watch != null) { m_watch.Stop(); m_watch = null; }
            if (m_conduit != null) m_conduit.Enabled = false;
            if (Current == this) Current = null;
            m_host = null;
            if (m_doc != null) m_doc.Views.Redraw();
        }

        // Demo driver: set a field by its caption, press a button by its text
        public bool SetField(string caption, object value)
        {
            Field f;
            if (!m_fields.TryGetValue(caption, out f)) return false;
            f.Set(value);
            Refresh();
            return true;
        }

        public bool Press(string text)
        {
            GoldButton b;
            if (!m_buttons.TryGetValue(text, out b)) return false;
            b.PerformClick();
            return true;
        }
    }

    // Read-only result window (weights, sizes, reports) with a monospace table
    static class ReportWindow
    {
        public static void Show(string windowTitle, string heading, string table, string note = null)
        {
            var w = new GoldWindow(windowTitle, heading);
            var l = new Label { Text = table, TextColor = GoldUI.Text, Font = Fonts.Monospace(10) };
            w.Section("Результат");
            w.AddControl(l);
            if (!string.IsNullOrEmpty(note)) w.Note(note);
            w.RunLive(RhinoDoc.ActiveDoc, () => Rhino.Commands.Result.Success, "Закрыть", null);
        }
    }
}
