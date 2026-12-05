using System;
using Eto.Drawing;
using Eto.Forms;
using Rhino;

namespace GoldPlus
{
    // Short animated splash when GoldPlus loads (like the grasshopper of Grasshopper Gold): a red text-art skull
    // (toolbar/make_splash.py) that fades in from black, tears into glitch strips twice and fades out. It never takes the focus.
    // Not shown when Rhino runs with /nosplash (tests, scripts) or when GP_NOSPLASH is set.
    // The window itself stays opaque (window transparency crashed Rhino on close); fading is drawn into the picture.
    class Splash : Form
    {
        const double Total = 1.8;
        readonly Bitmap m_image;
        readonly Drawable m_canvas = new Drawable();
        readonly UITimer m_timer = new UITimer { Interval = 0.03 };
        readonly Random m_rand = new Random();
        DateTime m_start;
        bool m_closing;
        double m_dark = 1;                // 1 = black, 0 = full picture
        int[] m_slices = new int[0];      // pairs: strip top, horizontal jump

        Splash(Bitmap image)
        {
            m_image = image;
            WindowStyle = WindowStyle.None;
            Resizable = false;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            BackgroundColor = Colors.Black;
            ClientSize = image.Size;
            m_canvas.Paint += (s, e) => { try { Draw(e.Graphics); } catch { } };
            Content = m_canvas;
            m_timer.Elapsed += (s, e) => { try { Tick(); } catch { Finish(); } };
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
                var splash = new Splash(new Bitmap(stream));
                var owner = Rhino.UI.RhinoEtoApp.MainWindow;
                var area = owner != null ? owner.Bounds : new Rectangle(Screen.PrimaryScreen.WorkingArea);
                splash.Location = new Point(area.X + (area.Width - splash.ClientSize.Width) / 2,
                    area.Y + (area.Height - splash.ClientSize.Height) / 2);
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

        void Tick()
        {
            if (m_closing) return;
            double t = (DateTime.Now - m_start).TotalSeconds;
            if (t >= Total)
            {
                Finish();
                return;
            }
            m_dark = t < 0.3 ? 1 - t / 0.3 : t > 1.35 ? Math.Min(1, (t - 1.35) / (Total - 1.35)) : 0;
            // Two glitch bursts; between them the picture is still
            bool glitch = (t > 0.4 && t < 0.62) || (t > 0.9 && t < 1.05);
            if (glitch)
            {
                m_slices = new int[2 * (2 + m_rand.Next(4))];
                for (int i = 0; i < m_slices.Length; i += 2)
                {
                    m_slices[i] = m_rand.Next(m_image.Height - 24) / 6 * 6;   // snap to the pixel grid
                    m_slices[i + 1] = (m_rand.Next(-4, 5)) * 6;
                }
            }
            else m_slices = new int[0];
            m_canvas.Invalidate();
        }

        // Stop the timer first and close a moment later, outside the timer callback
        void Finish()
        {
            if (m_closing) return;
            m_closing = true;
            m_timer.Stop();
            Application.Instance.AsyncInvoke(() =>
            {
                try { Close(); } catch { }
            });
        }

        void Draw(Graphics g)
        {
            float w = m_image.Width, h = m_image.Height;
            g.ImageInterpolation = ImageInterpolation.None;
            g.DrawImage(m_image, 0, 0);
            for (int i = 0; i + 1 < m_slices.Length; i += 2)
            {
                float y = m_slices[i], sh = 6 * (1 + (i / 2) % 3), dx = m_slices[i + 1];
                g.FillRectangle(Colors.Black, new RectangleF(0, y, w, sh));
                g.DrawImage(m_image, new RectangleF(0, y, w, sh), new RectangleF(dx, y, w, sh));
                // Bright run on the torn edge, like a broken signal
                g.FillRectangle(Color.FromArgb(255, 40, 40), new RectangleF((y * 7) % (w - 60), y, 30 + (i * 11) % 40, 3));
            }
            if (m_dark > 0) g.FillRectangle(Color.FromArgb(0, 0, 0, (int)(255 * Math.Min(1, m_dark))), new RectangleF(0, 0, w, h));
        }
    }
}
