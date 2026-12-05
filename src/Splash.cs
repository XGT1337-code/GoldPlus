using System;
using Rhino;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace GoldPlus
{
    // Short animated splash when GoldPlus loads (like the grasshopper of Grasshopper Gold): a red text-art skull
    // (toolbar/make_splash.py) straight over the Rhino window — the black of the picture is see-through.
    // It fades in, tears into glitch strips twice and fades out. It never takes the focus and lets clicks through.
    // Not shown when Rhino runs with /nosplash (tests, scripts) or when GP_NOSPLASH is set.
    // A plain Windows layered window: colour-key transparency plus window opacity, closed outside its timer tick.
    class Splash : WF.Form
    {
        const double Total = 1.8;
        const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        readonly SD.Bitmap m_image;
        readonly WF.Timer m_timer = new WF.Timer { Interval = 30 };
        readonly Random m_rand = new Random();
        DateTime m_start;
        bool m_closing;
        int[] m_slices = new int[0];      // pairs: strip top, horizontal jump

        Splash(SD.Bitmap image)
        {
            m_image = image;
            FormBorderStyle = WF.FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = WF.FormStartPosition.Manual;
            BackColor = SD.Color.Black;
            TransparencyKey = SD.Color.Black;   // every pure black pixel shows what is behind
            ClientSize = image.Size;
            Opacity = 0;
            DoubleBuffered = true;
            m_timer.Tick += (s, e) => { try { Tick(); } catch { Finish(); } };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override WF.CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public static bool Wanted()
        {
            var cmd = System.Environment.CommandLine.ToLowerInvariant();
            return !cmd.Contains("/nosplash") && System.Environment.GetEnvironmentVariable("GP_NOSPLASH") == null;
        }

        public static void ShowOnce()
        {
            try
            {
                var stream = typeof(Splash).Assembly.GetManifestResourceStream("GoldPlus.splash.png");
                if (stream == null) return;
                var splash = new Splash(new SD.Bitmap(stream));
                // Centered on the Rhino window (screen pixels)
                var area = WF.Screen.PrimaryScreen.WorkingArea;
                var handle = RhinoApp.MainWindowHandle();
                if (handle != IntPtr.Zero) area = WF.Screen.FromHandle(handle).WorkingArea;
                Rect r;
                if (handle != IntPtr.Zero && GetWindowRect(handle, out r) && r.Right > r.Left)
                    area = new SD.Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                splash.Location = new SD.Point(area.X + (area.Width - splash.Width) / 2, area.Y + (area.Height - splash.Height) / 2);
                splash.m_start = DateTime.Now;
                splash.Show();
                splash.m_timer.Start();
            }
            catch (Exception ex)
            {
                // A splash must never break loading the plug-in
                RhinoApp.WriteLine("GoldPlus: " + ex.Message);
            }
        }

        struct Rect { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

        void Tick()
        {
            if (m_closing) return;
            double t = (DateTime.Now - m_start).TotalSeconds;
            if (t >= Total)
            {
                Finish();
                return;
            }
            Opacity = t < 0.3 ? t / 0.3 : t > 1.35 ? Math.Max(0, (Total - t) / (Total - 1.35)) : 1;
            // Two glitch bursts; between them the picture is still
            bool glitch = (t > 0.4 && t < 0.62) || (t > 0.9 && t < 1.05);
            if (glitch)
            {
                m_slices = new int[2 * (2 + m_rand.Next(4))];
                for (int i = 0; i < m_slices.Length; i += 2)
                {
                    m_slices[i] = m_rand.Next(m_image.Height - 24) / 6 * 6;
                    m_slices[i + 1] = m_rand.Next(-4, 5) * 6;
                }
            }
            else m_slices = new int[0];
            Invalidate();
        }

        // Stop the timer first and close a moment later, outside the timer tick
        void Finish()
        {
            if (m_closing) return;
            m_closing = true;
            m_timer.Stop();
            BeginInvoke(new Action(() =>
            {
                try { Close(); Dispose(); m_image.Dispose(); } catch { }
            }));
        }

        protected override void OnPaint(WF.PaintEventArgs e)
        {
            try
            {
                var g = e.Graphics;
                g.InterpolationMode = SD.Drawing2D.InterpolationMode.NearestNeighbor;
                g.DrawImageUnscaled(m_image, 0, 0);
                int w = m_image.Width;
                for (int i = 0; i + 1 < m_slices.Length; i += 2)
                {
                    int y = m_slices[i], h = 6 * (1 + (i / 2) % 3), dx = m_slices[i + 1];
                    g.FillRectangle(SD.Brushes.Black, 0, y, w, h);   // black = see-through
                    g.DrawImage(m_image, new SD.Rectangle(dx, y, w, h), new SD.Rectangle(0, y, w, h), SD.GraphicsUnit.Pixel);
                    using (var red = new SD.SolidBrush(SD.Color.FromArgb(255, 24, 16)))
                        g.FillRectangle(red, (y * 7) % (w - 60), y, 30 + (i * 11) % 40, 3);
                }
            }
            catch { }
        }

        protected override void OnPaintBackground(WF.PaintEventArgs e)
        {
            e.Graphics.Clear(SD.Color.Black);
        }
    }
}
