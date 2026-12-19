// Audio-Spektrum-Analyzer (WASAPI-Loopback) – 15 Bänder, 30 Hz – 15 kHz, Peak-Hold
// Kompilierbar mit dem in Windows enthaltenen .NET-Framework-Compiler (csc.exe, C# 5).
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AudioSpektrum
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SpectrumForm());
        }
    }

    // ------------------------------------------------------------------
    // WASAPI COM-Interop
    // ------------------------------------------------------------------
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(int stgmAccess, out IntPtr properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    // ------------------------------------------------------------------
    // Loopback-Aufnahme des Standard-Wiedergabegeräts (eigener MTA-Thread)
    // ------------------------------------------------------------------
    class LoopbackCapture
    {
        const int RingSize = 1 << 16;
        const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        const int CLSCTX_ALL = 0x17;
        static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        static readonly Guid SUBTYPE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");

        readonly float[] ring = new float[RingSize];
        long written;
        readonly object sync = new object();
        volatile bool running;
        Thread thread;

        public volatile int SampleRate = 48000;
        public volatile string Status = "Verbinde mit Audiogerät ...";

        public void Start()
        {
            running = true;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "Loopback";
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            if (thread != null) thread.Join(1500);
        }

        public void GetLatest(float[] dest, int count)
        {
            lock (sync)
            {
                long start = written - count;
                for (int i = 0; i < count; i++)
                {
                    long idx = start + i;
                    dest[i] = idx < 0 ? 0f : ring[idx & (RingSize - 1)];
                }
            }
        }

        void Write(float[] mono, int count)
        {
            lock (sync)
            {
                for (int i = 0; i < count; i++)
                {
                    ring[written & (RingSize - 1)] = mono[i];
                    written++;
                }
            }
        }

        void Run()
        {
            while (running)
            {
                try
                {
                    Capture();
                }
                catch (Exception ex)
                {
                    Status = "Kein Audiogerät verfügbar (" + ex.Message + ")";
                }
                // Nach Fehler / Gerätewechsel kurz warten und neu verbinden
                for (int i = 0; i < 10 && running; i++) Thread.Sleep(50);
            }
        }

        static string DefaultDeviceId(IMMDeviceEnumerator en)
        {
            IMMDevice dev = null;
            try
            {
                en.GetDefaultAudioEndpoint(0 /*eRender*/, 0 /*eConsole*/, out dev);
                string id;
                dev.GetId(out id);
                return id;
            }
            catch { return null; }
            finally { if (dev != null) Marshal.ReleaseComObject(dev); }
        }

        void Capture()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient cc = null;
            IntPtr fmt = IntPtr.Zero;
            bool started = false;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                en.GetDefaultAudioEndpoint(0, 0, out dev);
                string devId;
                dev.GetId(out devId);

                Guid iid = IID_IAudioClient;
                object o;
                dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o);
                client = (IAudioClient)o;

                client.GetMixFormat(out fmt);
                int tag = (ushort)Marshal.ReadInt16(fmt, 0);
                int channels = Marshal.ReadInt16(fmt, 2);
                int rate = Marshal.ReadInt32(fmt, 4);
                int blockAlign = Marshal.ReadInt16(fmt, 12);
                int bits = Marshal.ReadInt16(fmt, 14);
                bool isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    byte[] g = new byte[16];
                    Marshal.Copy(fmt + 24, g, 0, 16);
                    isFloat = new Guid(g) == SUBTYPE_FLOAT;
                }

                client.Initialize(0 /*shared*/, AUDCLNT_STREAMFLAGS_LOOPBACK, 2000000 /*200 ms*/, 0, fmt, IntPtr.Zero);

                Guid iidc = IID_IAudioCaptureClient;
                client.GetService(ref iidc, out o);
                cc = (IAudioCaptureClient)o;

                SampleRate = rate;
                client.Start();
                started = true;
                Status = null;

                byte[] raw = new byte[0];
                float[] mono = new float[0];
                Stopwatch sw = Stopwatch.StartNew();
                long lastData = 0, lastFill = 0, lastDevCheck = 0;

                while (running)
                {
                    Thread.Sleep(5);
                    bool got = false;
                    uint packet;
                    cc.GetNextPacketSize(out packet);
                    while (packet > 0)
                    {
                        IntPtr data; uint frames, flags; ulong p1, p2;
                        cc.GetBuffer(out data, out frames, out flags, out p1, out p2);
                        int n = (int)frames;
                        if (mono.Length < n) mono = new float[n];
                        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                        {
                            Array.Clear(mono, 0, n);
                        }
                        else
                        {
                            int bytes = n * blockAlign;
                            if (raw.Length < bytes) raw = new byte[bytes];
                            Marshal.Copy(data, raw, 0, bytes);
                            ToMono(raw, n, channels, blockAlign, bits, isFloat, mono);
                        }
                        cc.ReleaseBuffer(frames);
                        Write(mono, n);
                        got = true;
                        cc.GetNextPacketSize(out packet);
                    }

                    long now = sw.ElapsedMilliseconds;
                    if (got)
                    {
                        lastData = now; lastFill = now;
                    }
                    else if (now - lastData > 40)
                    {
                        // Bei Stille liefert Loopback keine Pakete -> Nullen nachschieben
                        int z = (int)((now - lastFill) * rate / 1000);
                        if (z > 0)
                        {
                            z = Math.Min(z, RingSize);
                            if (mono.Length < z) mono = new float[z];
                            Array.Clear(mono, 0, z);
                            Write(mono, z);
                            lastFill = now;
                        }
                    }

                    if (now - lastDevCheck > 1000)
                    {
                        lastDevCheck = now;
                        string cur = DefaultDeviceId(en);
                        if (cur != null && cur != devId) break; // Standardgerät gewechselt
                    }
                }
            }
            finally
            {
                if (started) { try { client.Stop(); } catch { } }
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (cc != null) Marshal.ReleaseComObject(cc);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        static void ToMono(byte[] raw, int frames, int ch, int blockAlign, int bits, bool isFloat, float[] mono)
        {
            int bps = bits / 8;
            float inv = 1f / ch;
            for (int f = 0; f < frames; f++)
            {
                int off = f * blockAlign;
                float sum = 0;
                for (int c = 0; c < ch; c++)
                {
                    int p = off + c * bps;
                    float v;
                    if (isFloat && bps == 4) v = BitConverter.ToSingle(raw, p);
                    else if (isFloat && bps == 8) v = (float)BitConverter.ToDouble(raw, p);
                    else if (bps == 2) v = BitConverter.ToInt16(raw, p) / 32768f;
                    else if (bps == 3) v = ((raw[p] << 8 | raw[p + 1] << 16 | raw[p + 2] << 24) >> 8) / 8388608f;
                    else if (bps == 4) v = BitConverter.ToInt32(raw, p) / 2147483648f;
                    else v = 0;
                    sum += v;
                }
                mono[f] = sum * inv;
            }
        }
    }

    // ------------------------------------------------------------------
    // Anzeige
    // ------------------------------------------------------------------
    class SpectrumForm : Form
    {
        const int Bands = 15;
        const double FMin = 30.0, FMax = 15000.0;

        readonly LoopbackCapture capture = new LoopbackCapture();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastTime;

        int sampleRate, fftSize;
        float[] samples;
        double[] re, im, window;
        int[] binLo = new int[Bands], binHi = new int[Bands];
        double norm;
        readonly double[] centers = new double[Bands];

        readonly double[] level = new double[Bands];   // 0..1
        readonly double[] peak = new double[Bands];    // 0..1
        readonly double[] peakHold = new double[Bands];
        readonly double[] peakVel = new double[Bands];

        // Einstellungen
        double rangeDb = 60;
        double holdSeconds = 1.5;
        bool showLabels = true;
        bool fullscreen;
        FormWindowState prevState;
        FormBorderStyle prevBorder;

        static readonly Color CGreen = Color.FromArgb(40, 220, 70);
        static readonly Color CYellow = Color.FromArgb(255, 205, 0);
        static readonly Color CRed = Color.FromArgb(255, 45, 35);

        public SpectrumForm()
        {
            Text = "Audio Spektrum";
            ClientSize = new Size(720, 400);
            MinimumSize = new Size(160, 100);
            BackColor = Color.Black;
            StartPosition = FormStartPosition.CenterScreen;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Icon = MakeIcon();

            double ratio = Math.Pow(FMax / FMin, 1.0 / Bands);
            for (int b = 0; b < Bands; b++)
                centers[b] = FMin * Math.Pow(ratio, b + 0.5);

            BuildMenu();
            DoubleClick += delegate { ToggleFullscreen(); };
            KeyPreview = true;
            KeyDown += OnKey;

            timer.Interval = 15;
            timer.Tick += delegate { UpdateSpectrum(); };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            capture.Start();
            timer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            timer.Stop();
            capture.Stop();
            base.OnFormClosing(e);
        }

        // ---------------- Menü / Tasten ----------------
        void BuildMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();

            ToolStripMenuItem labels = new ToolStripMenuItem("Beschriftung anzeigen");
            labels.Checked = showLabels;
            labels.Click += delegate { showLabels = !showLabels; labels.Checked = showLabels; Invalidate(); };
            m.Items.Add(labels);

            ToolStripMenuItem range = new ToolStripMenuItem("Dynamikbereich");
            foreach (int db in new int[] { 40, 50, 60, 70, 80, 90 })
            {
                int v = db;
                ToolStripMenuItem it = new ToolStripMenuItem(v + " dB");
                it.Checked = v == (int)rangeDb;
                it.Click += delegate
                {
                    rangeDb = v;
                    foreach (ToolStripMenuItem x in range.DropDownItems) x.Checked = x == it;
                };
                range.DropDownItems.Add(it);
            }
            m.Items.Add(range);

            ToolStripMenuItem hold = new ToolStripMenuItem("Peak-Haltezeit");
            foreach (double s in new double[] { 0.5, 1.0, 1.5, 2.0, 3.0, 5.0 })
            {
                double v = s;
                ToolStripMenuItem it = new ToolStripMenuItem(v.ToString("0.0", CultureInfo.GetCultureInfo("de-DE")) + " s");
                it.Checked = v == holdSeconds;
                it.Click += delegate
                {
                    holdSeconds = v;
                    foreach (ToolStripMenuItem x in hold.DropDownItems) x.Checked = x == it;
                };
                hold.DropDownItems.Add(it);
            }
            m.Items.Add(hold);

            ToolStripMenuItem top = new ToolStripMenuItem("Immer im Vordergrund");
            top.Click += delegate { TopMost = !TopMost; top.Checked = TopMost; };
            m.Items.Add(top);

            ToolStripMenuItem fs = new ToolStripMenuItem("Vollbild (Doppelklick / F11)");
            fs.Click += delegate { ToggleFullscreen(); };
            m.Items.Add(fs);

            m.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem quit = new ToolStripMenuItem("Beenden");
            quit.Click += delegate { Close(); };
            m.Items.Add(quit);

            ContextMenuStrip = m;
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F11 || (e.KeyCode == Keys.Enter && e.Alt)) ToggleFullscreen();
            else if (e.KeyCode == Keys.Escape && fullscreen) ToggleFullscreen();
            else if (e.KeyCode == Keys.L) { showLabels = !showLabels; ((ToolStripMenuItem)ContextMenuStrip.Items[0]).Checked = showLabels; Invalidate(); }
        }

        void ToggleFullscreen()
        {
            if (!fullscreen)
            {
                prevState = WindowState;
                prevBorder = FormBorderStyle;
                FormBorderStyle = FormBorderStyle.None;
                if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
                WindowState = FormWindowState.Maximized;
                fullscreen = true;
            }
            else
            {
                FormBorderStyle = prevBorder;
                WindowState = prevState;
                fullscreen = false;
            }
        }

        // ---------------- Analyse ----------------
        void Setup(int rate)
        {
            sampleRate = rate;
            fftSize = 1024;
            while (fftSize < rate / 12) fftSize *= 2;   // 44.1/48 kHz -> 4096 Punkte (~11 Hz Auflösung)

            samples = new float[fftSize];
            re = new double[fftSize];
            im = new double[fftSize];
            window = new double[fftSize];
            for (int i = 0; i < fftSize; i++)
                window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (fftSize - 1));

            // Bezug: Vollaussteuerungs-Sinus (Hann-Fenster, einseitige Leistungssumme) = 0 dB
            norm = 3.0 * fftSize * (double)fftSize / 32.0;

            double df = (double)rate / fftSize;
            double ratio = Math.Pow(FMax / FMin, 1.0 / Bands);
            for (int b = 0; b < Bands; b++)
            {
                double lo = FMin * Math.Pow(ratio, b), hi = FMin * Math.Pow(ratio, b + 1);
                int a = (int)Math.Ceiling(lo / df);
                int z = (int)Math.Ceiling(hi / df) - 1;
                if (z < a) { a = z = (int)Math.Round(Math.Sqrt(lo * hi) / df); }
                binLo[b] = Math.Max(1, a);
                binHi[b] = Math.Min(fftSize / 2 - 1, z);
            }
        }

        static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                int half = len >> 1;
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < half; k++)
                    {
                        int a = i + k, b = a + half;
                        double tr = re[b] * cr - im[b] * ci;
                        double ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti;
                        re[a] += tr; im[a] += ti;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }

        void UpdateSpectrum()
        {
            double now = clock.Elapsed.TotalSeconds;
            double dt = Math.Min(0.1, now - lastTime);
            lastTime = now;

            int rate = capture.SampleRate;
            if (rate != sampleRate || samples == null) Setup(rate);

            capture.GetLatest(samples, fftSize);
            for (int i = 0; i < fftSize; i++) { re[i] = samples[i] * window[i]; im[i] = 0; }
            Fft(re, im);

            for (int b = 0; b < Bands; b++)
            {
                double p = 0;
                for (int k = binLo[b]; k <= binHi[b]; k++) p += re[k] * re[k] + im[k] * im[k];
                double db = 10 * Math.Log10(p / norm + 1e-20);
                double v = Math.Max(0, Math.Min(1, (db + rangeDb) / rangeDb));

                // Balken: sofortiger Anstieg, gleichmäßiger Abfall
                if (v > level[b]) level[b] = v;
                else level[b] = Math.Max(v, level[b] - 1.4 * dt);

                // Peak-Speicher: halten, dann beschleunigt fallen
                if (level[b] >= peak[b])
                {
                    peak[b] = level[b]; peakHold[b] = holdSeconds; peakVel[b] = 0;
                }
                else if (peakHold[b] > 0) peakHold[b] -= dt;
                else
                {
                    peakVel[b] += 2.0 * dt;
                    peak[b] = Math.Max(level[b], peak[b] - peakVel[b] * dt);
                }
            }
            Invalidate();
        }

        // ---------------- Zeichnen ----------------
        static Color ColorAt(double frac)
        {
            return frac < 0.6 ? CGreen : frac < 0.85 ? CYellow : CRed;
        }

        static Color Dim(Color c) { return Color.FromArgb(c.R / 7 + 8, c.G / 7 + 8, c.B / 7 + 8); }
        static Color Light(Color c) { return Color.FromArgb((c.R + 255 * 2) / 3, (c.G + 255 * 2) / 3, (c.B + 255 * 2) / 3); }

        static string FreqLabel(double f)
        {
            CultureInfo de = CultureInfo.GetCultureInfo("de-DE");
            if (f < 1000) return Math.Round(f).ToString(de) + " Hz";
            double k = f / 1000.0;
            return (k < 10 ? k.ToString("0.0", de) : Math.Round(k).ToString(de)) + " kHz";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Color.Black);
            g.SmoothingMode = SmoothingMode.None;

            int w = ClientSize.Width, h = ClientSize.Height;
            if (w < 20 || h < 20) return;

            float margin = Math.Max(3f, Math.Min(w, h) * 0.02f);
            float labelH = showLabels ? Math.Max(12f, Math.Min(36f, h * 0.07f)) : 0f;
            if (labelH > h * 0.3f) labelH = 0;

            float areaX = margin, areaY = margin;
            float areaW = w - 2 * margin;
            float areaH = h - 2 * margin - labelH;
            if (areaH < 10) return;

            float slot = areaW / Bands;
            float barGap = Math.Max(2f, slot * 0.12f);
            float barW = slot - barGap;

            int segCount = (int)Math.Max(8, Math.Min(40, areaH / 7));
            float segPitch = areaH / segCount;
            float segGap = Math.Max(1f, segPitch * 0.22f);
            float segH = segPitch - segGap;

            using (SolidBrush brush = new SolidBrush(Color.Black))
            {
                for (int b = 0; b < Bands; b++)
                {
                    float x = areaX + b * slot + barGap / 2;
                    int lit = (int)Math.Round(level[b] * segCount);
                    int pk = (int)Math.Ceiling(peak[b] * segCount) - 1;

                    for (int s = 0; s < segCount; s++)
                    {
                        Color c = ColorAt((s + 0.5) / segCount);
                        if (s == pk && pk >= lit) c = Light(c);
                        else if (s >= lit) c = Dim(c);
                        brush.Color = c;
                        float y = areaY + areaH - (s + 1) * segPitch + segGap / 2;
                        g.FillRectangle(brush, x, y, barW, segH);
                    }
                }

                if (labelH > 0)
                {
                    // Schriftgröße so wählen, dass die breiteste Beschriftung in einen Balken passt
                    float fontPx = labelH * 0.62f;
                    using (Font probe = new Font("Segoe UI", 100f, FontStyle.Regular, GraphicsUnit.Pixel))
                    {
                        float widest = 0;
                        for (int b = 0; b < Bands; b++)
                            widest = Math.Max(widest, g.MeasureString(FreqLabel(centers[b]), probe).Width);
                        if (widest > 0) fontPx = Math.Min(fontPx, 100f * slot * 0.95f / widest);
                    }
                    if (fontPx >= 6)
                    {
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        using (Font font = new Font("Segoe UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel))
                        using (StringFormat sf = new StringFormat())
                        {
                            sf.Alignment = StringAlignment.Center;
                            sf.LineAlignment = StringAlignment.Center;
                            sf.FormatFlags = StringFormatFlags.NoWrap;
                            brush.Color = Color.FromArgb(150, 150, 150);
                            for (int b = 0; b < Bands; b++)
                            {
                                RectangleF r = new RectangleF(areaX + b * slot, areaY + areaH, slot, labelH + margin * 0.5f);
                                g.DrawString(FreqLabel(centers[b]), font, brush, r, sf);
                            }
                        }
                    }
                }

                string status = capture.Status;
                if (status != null)
                {
                    using (Font f = new Font("Segoe UI", 12f, GraphicsUnit.Pixel))
                    {
                        brush.Color = Color.FromArgb(200, 200, 200);
                        g.DrawString(status, f, brush, margin, margin);
                    }
                }
            }
        }

        static Icon MakeIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Black);
                    int[] hs = { 14, 24, 18, 28, 10 };
                    for (int i = 0; i < hs.Length; i++)
                    {
                        using (SolidBrush b = new SolidBrush(hs[i] > 22 ? CYellow : CGreen))
                            g.FillRectangle(b, 2 + i * 6, 31 - hs[i], 5, hs[i]);
                        using (SolidBrush r = new SolidBrush(CRed))
                            g.FillRectangle(r, 2 + i * 6, 29 - hs[i], 5, 2);
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }
}
