using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SolidWorksMcp
{
    public sealed class CadHudOverlay : Form
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("gdi32.dll", EntryPoint = "CreateRoundRectRgn")]
        private static extern IntPtr CreateRoundRectRgn(
            int nLeftRect,
            int nTopRect,
            int nRightRect,
            int nBottomRect,
            int nWidthEllipse,
            int nHeightEllipse);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        private const int HudWidth = 380;
        private const int HudHeight = 190;
        private const int CornerRadius = 14;
        private const int MaxLogLines = 3;
        private const int IdleAutoHideMs = 4000;
        private const double ActiveOpacity = 0.94;

        private static readonly object _sync = new object();
        private static CadHudOverlay _instance;
        private static ApplicationContext _appContext;
        private static Thread _uiThread;
        private static bool _shuttingDown;

        private static readonly Color BgCarbon = Color.FromArgb(18, 20, 24);        // #121418
        private static readonly Color PanelSurface = Color.FromArgb(26, 30, 37);    // #1A1E25
        private static readonly Color BorderSubtle = Color.FromArgb(42, 46, 55);    // #2A2E37
        private static readonly Color CrimsonAccent = Color.FromArgb(225, 29, 72);  // #E11D48
        private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);  // #F8FAFC
        private static readonly Color TextHeader = Color.FromArgb(203, 213, 225);   // #CBD5E1
        private static readonly Color TextMuted = Color.FromArgb(156, 163, 175);    // #9CA3AF
        private static readonly Color ReadyGreen = Color.FromArgb(16, 185, 129);    // #10B981
        private static readonly Color VerifyCyan = Color.FromArgb(56, 189, 248);    // #38BDF8
        private static readonly Color ErrorRed = Color.FromArgb(239, 68, 68);       // #EF4444

        private readonly Font _fontHeader = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        private readonly Font _fontBadge = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        private readonly Font _fontClose = new Font("Segoe UI", 10.0f, FontStyle.Bold);
        private readonly Font _fontTitle = new Font("Segoe UI", 11.0f, FontStyle.Bold);
        private readonly Font _fontDetail = new Font("Consolas", 9.0f, FontStyle.Regular);
        private readonly Font _fontLog = new Font("Consolas", 8.0f, FontStyle.Regular);

        private readonly System.Windows.Forms.Timer _animTimer;
        private readonly System.Windows.Forms.Timer _autoHideTimer;
        private readonly Queue<string> _miniLog = new Queue<string>();
        private readonly Rectangle _closeRect = new Rectangle(HudWidth - 30, 10, 20, 20);

        private string _status = "HAZIR";
        private string _titleTr = "SolidWorks Otonom CAD hazır";
        private string _detailTr = "MCP JSON-RPC komutu bekleniyor...";
        private int _targetProgress = 0;
        private double _displayProgress = 0.0;
        private double _pulsePhase = 0.0;
        private bool _closeHovered = false;

        private CadHudOverlay()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Visible = false;
            Opacity = 0.0;
            BackColor = BgCarbon;
            Width = HudWidth;
            Height = HudHeight;
            DoubleBuffered = true;

            SetStyle(
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);

            DockBottomRight();

            _animTimer = new System.Windows.Forms.Timer();
            _animTimer.Interval = 50;
            _animTimer.Tick += OnAnimTick;

            _autoHideTimer = new System.Windows.Forms.Timer();
            _autoHideTimer.Interval = IdleAutoHideMs;
            _autoHideTimer.Tick += OnAutoHideTick;
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        public static void HideConsoleWindow()
        {
            try
            {
                IntPtr hwnd = GetConsoleWindow();
                if (hwnd != IntPtr.Zero)
                {
                    ShowWindow(hwnd, SW_HIDE);
                    Logger.Info("Console window hidden via SW_HIDE.");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("HideConsoleWindow skipped: " + ex.Message);
            }
        }

        public static void Initialize()
        {
            lock (_sync)
            {
                if (_instance != null && !_instance.IsDisposed)
                {
                    return;
                }
                _shuttingDown = false;
            }

            ManualResetEvent ready = new ManualResetEvent(false);
            try
            {
                _uiThread = new Thread(delegate()
                {
                    ApplicationContext ctx = null;
                    try
                    {
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);

                        CadHudOverlay form = new CadHudOverlay();
                        form.HandleCreated += delegate(object s, EventArgs e)
                        {
                            form.ApplyRoundedRegion();
                        };

                        // Force Win32 handle creation while keeping the form hidden on startup
                        form.CreateControl();
                        IntPtr handle = form.Handle;
                        form.Visible = false;
                        form.Opacity = 0.0;

                        ctx = new ApplicationContext();
                        lock (_sync)
                        {
                            if (_shuttingDown)
                            {
                                try { ready.Set(); } catch { }
                                ctx.Dispose();
                                form.Dispose();
                                return;
                            }
                            _instance = form;
                            _appContext = ctx;
                        }

                        if (handle == IntPtr.Zero)
                        {
                            Logger.Warn("CadHudOverlay handle was zero during initialization.");
                        }
                        try { ready.Set(); } catch { }

                        Application.Run(ctx);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("CadHudOverlay STA thread stopped: " + ex.Message);
                    }
                    finally
                    {
                        lock (_sync)
                        {
                            _instance = null;
                            _appContext = null;
                        }
                        if (ctx != null)
                        {
                            try { ctx.Dispose(); } catch { }
                        }
                        try { ready.Set(); } catch { }
                    }
                });

                _uiThread.IsBackground = true;
                _uiThread.Name = "CadHudOverlayThread";
                _uiThread.SetApartmentState(ApartmentState.STA);
                _uiThread.Start();

                ready.WaitOne(1500);
            }
            catch (Exception ex)
            {
                Logger.Warn("Could not start CadHudOverlay: " + ex.Message);
            }
            finally
            {
                ready.Dispose();
            }
        }

        public static void UpdateStatus(string status, string titleTr, string detailTr, int progress)
        {
            CadHudOverlay form;
            lock (_sync)
            {
                form = _instance;
            }
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;

            int clamped = progress < 0 ? 0 : (progress > 100 ? 100 : progress);
            string safeStatus = string.IsNullOrWhiteSpace(status) ? "HAZIR" : status.Trim().ToUpperInvariant();
            string safeTitle = titleTr ?? "";
            string safeDetail = detailTr ?? "";
            bool isActiveState = safeStatus != "HAZIR";

            try
            {
                form.BeginInvoke((MethodInvoker)delegate()
                {
                    if (form.IsDisposed) return;

                    form._status = safeStatus;
                    form._titleTr = safeTitle;
                    form._detailTr = safeDetail;
                    form._targetProgress = clamped;

                    if (isActiveState)
                    {
                        form._autoHideTimer.Stop();
                        form.ShowHudWithoutFocus();
                    }
                    else if (form.Visible)
                    {
                        form.RestartAutoHideTimer();
                    }

                    form.Invalidate();
                });
            }
            catch
            {
            }
        }

        public static void CompleteStep(string completedStepTr, string nextDetailTr)
        {
            CadHudOverlay form;
            lock (_sync)
            {
                form = _instance;
            }
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;

            string safeDone = string.IsNullOrWhiteSpace(completedStepTr) ? "İşlem tamamlandı" : completedStepTr.Trim();
            string safeDetail = string.IsNullOrWhiteSpace(nextDetailTr) ? "Hazır — sıradaki komut bekleniyor" : nextDetailTr;

            try
            {
                form.BeginInvoke((MethodInvoker)delegate()
                {
                    if (form.IsDisposed) return;

                    form.PushMiniLogEntry(safeDone);
                    form._status = "HAZIR";
                    form._titleTr = safeDone;
                    form._detailTr = safeDetail;
                    form._targetProgress = 100;

                    if (form.Visible)
                    {
                        form.RestartAutoHideTimer();
                    }

                    form.Invalidate();
                });
            }
            catch
            {
            }
        }

        public static void Dismiss()
        {
            CadHudOverlay form;
            lock (_sync)
            {
                form = _instance;
            }
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;

            try
            {
                form.BeginInvoke((MethodInvoker)delegate()
                {
                    if (form.IsDisposed) return;
                    form.HideHudOverlay();
                });
            }
            catch
            {
            }
        }

        public static void Shutdown()
        {
            CadHudOverlay form;
            ApplicationContext ctx;
            lock (_sync)
            {
                _shuttingDown = true;
                form = _instance;
                ctx = _appContext;
            }

            if (form != null && !form.IsDisposed)
            {
                try
                {
                    if (form.IsHandleCreated)
                    {
                        form.BeginInvoke((MethodInvoker)delegate()
                        {
                            try
                            {
                                form.HideHudOverlay();
                                form.Close();
                                form.Dispose();
                            }
                            catch { }
                            try
                            {
                                if (ctx != null) ctx.ExitThread();
                                else Application.ExitThread();
                            }
                            catch { }
                        });
                    }
                }
                catch { }
            }

            if (_uiThread != null && _uiThread.IsAlive)
            {
                try { _uiThread.Join(500); } catch { }
            }
        }

        public static Dictionary<string, object> GetDiagnostics()
        {
            var info = new Dictionary<string, object>();
            CadHudOverlay form;
            lock (_sync)
            {
                form = _instance;
            }

            IntPtr consoleHwnd = IntPtr.Zero;
            bool consoleVisible = false;
            try
            {
                consoleHwnd = GetConsoleWindow();
                consoleVisible = consoleHwnd != IntPtr.Zero && IsWindowVisible(consoleHwnd);
            }
            catch { }
            info["console_hwnd"] = consoleHwnd.ToInt64();
            info["console_visible"] = consoleVisible;

            if (form == null || form.IsDisposed)
            {
                info["hud_active"] = false;
                return info;
            }

            try
            {
                if (form.IsHandleCreated)
                {
                    form.Invoke((MethodInvoker)delegate()
                    {
                        info["hud_active"] = true;
                        info["visible"] = form.Visible;
                        info["topmost"] = form.TopMost;
                        info["opacity"] = form.Opacity;
                        info["show_without_activation"] = form.ShowWithoutActivation;
                        info["x"] = form.Left;
                        info["y"] = form.Top;
                        info["width"] = form.Width;
                        info["height"] = form.Height;
                        info["status"] = form._status;
                        info["title_tr"] = form._titleTr;
                        info["detail_tr"] = form._detailTr;
                        info["target_progress"] = form._targetProgress;
                        info["mini_log_count"] = form._miniLog.Count;
                        info["auto_hide_timer_enabled"] = form._autoHideTimer.Enabled;
                    });
                }
            }
            catch (Exception ex)
            {
                info["hud_active"] = false;
                info["error"] = ex.Message;
            }
            return info;
        }

        private void ShowHudWithoutFocus()
        {
            DockBottomRight();
            Opacity = ActiveOpacity;
            if (!Visible)
            {
                Visible = true;
                ShowWindow(Handle, SW_SHOWNOACTIVATE);
                ApplyRoundedRegion();
            }
            if (!_animTimer.Enabled)
            {
                _animTimer.Start();
            }
        }

        private void HideHudOverlay()
        {
            _autoHideTimer.Stop();
            _animTimer.Stop();
            _closeHovered = false;
            Opacity = 0.0;
            if (Visible)
            {
                Hide();
            }
        }

        private void RestartAutoHideTimer()
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Interval = IdleAutoHideMs;
            _autoHideTimer.Start();
        }

        private void OnAutoHideTick(object sender, EventArgs e)
        {
            HideHudOverlay();
        }

        private void PushMiniLogEntry(string stepText)
        {
            while (_miniLog.Count >= MaxLogLines)
            {
                _miniLog.Dequeue();
            }
            _miniLog.Enqueue(stepText);
        }

        private void DockBottomRight()
        {
            Rectangle wa = Screen.PrimaryScreen != null
                ? Screen.PrimaryScreen.WorkingArea
                : new Rectangle(0, 0, 1280, 720);

            int x = Math.Max(wa.Left + 8, wa.Right - Width - 16);
            int y = Math.Max(wa.Top + 8, wa.Bottom - Height - 16);
            Location = new Point(x, y);
        }

        private void ApplyRoundedRegion()
        {
            IntPtr hRgn = IntPtr.Zero;
            try
            {
                hRgn = CreateRoundRectRgn(0, 0, Width + 1, Height + 1, CornerRadius, CornerRadius);
                if (hRgn != IntPtr.Zero)
                {
                    Region prev = Region;
                    Region = Region.FromHrgn(hRgn);
                    if (prev != null) prev.Dispose();
                }
            }
            catch
            {
            }
            finally
            {
                if (hRgn != IntPtr.Zero)
                {
                    DeleteObject(hRgn);
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool overClose = _closeRect.Contains(e.Location);
            if (overClose != _closeHovered)
            {
                _closeHovered = overClose;
                Cursor = overClose ? Cursors.Hand : Cursors.Default;
                Invalidate(_closeRect);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_closeHovered)
            {
                _closeHovered = false;
                Cursor = Cursors.Default;
                Invalidate(_closeRect);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && _closeRect.Contains(e.Location))
            {
                HideHudOverlay();
            }
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            if (!Visible) return;

            bool needRepaint = false;

            double diff = _targetProgress - _displayProgress;
            if (Math.Abs(diff) > 0.4)
            {
                _displayProgress += diff * 0.25;
                needRepaint = true;
            }
            else if (Math.Abs(diff) > 0.0)
            {
                _displayProgress = _targetProgress;
                needRepaint = true;
            }

            if (_status != "HAZIR")
            {
                _pulsePhase += 0.28;
                if (_pulsePhase > Math.PI * 2.0) _pulsePhase -= Math.PI * 2.0;
                needRepaint = true;
            }
            else if (_pulsePhase != 0.0)
            {
                _pulsePhase = 0.0;
                needRepaint = true;
            }

            if (needRepaint)
            {
                Invalidate();
            }
        }

        private Color ResolveStatusColor(string status)
        {
            if (status == "ÇİZİYOR" || status == "CIZIYOR") return CrimsonAccent;
            if (status == "DOĞRULANIYOR" || status == "DOGRULANIYOR") return VerifyCyan;
            if (status == "HATA") return ErrorRed;
            return ReadyGreen;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Dark carbon background
            using (SolidBrush bgBrush = new SolidBrush(BgCarbon))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }

            // Left crimson telemetry stripe (#E11D48)
            using (SolidBrush stripeBrush = new SolidBrush(CrimsonAccent))
            {
                g.FillRectangle(stripeBrush, 0, 0, 4, Height);
            }

            // Subtle rounded outer border (#2A2E37)
            using (GraphicsPath borderPath = BuildRoundedRectPath(0.5f, 0.5f, Width - 2f, Height - 2f, CornerRadius * 0.5f))
            using (Pen borderPen = new Pen(BorderSubtle, 1.25f))
            {
                g.DrawPath(borderPen, borderPath);
            }

            // Header bar title
            Rectangle hdrRect = new Rectangle(14, 11, 190, 20);
            TextRenderer.DrawText(
                g,
                "SOLIDWORKS OTONOM CAD",
                _fontHeader,
                hdrRect,
                TextHeader,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            // Subtle top-right close (×) button
            if (_closeHovered)
            {
                using (SolidBrush closeHoverBg = new SolidBrush(BorderSubtle))
                {
                    g.FillRectangle(closeHoverBg, _closeRect);
                }
            }
            TextRenderer.DrawText(
                g,
                "×",
                _fontClose,
                _closeRect,
                _closeHovered ? TextPrimary : TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            // Live status badge + pulsing LED dot (left of close button)
            Color statusCol = ResolveStatusColor(_status);
            Size badgeTextSize = TextRenderer.MeasureText(g, _status, _fontBadge, new Size(134, 20), TextFormatFlags.NoPadding);
            int badgeW = Math.Min(134, badgeTextSize.Width + 24);
            int badgeH = 20;
            Rectangle badgeRect = new Rectangle(_closeRect.Left - 6 - badgeW, 11, badgeW, badgeH);

            using (SolidBrush badgeBg = new SolidBrush(Color.FromArgb(32, statusCol)))
            using (Pen badgePen = new Pen(Color.FromArgb(140, statusCol), 1f))
            {
                g.FillRectangle(badgeBg, badgeRect);
                g.DrawRectangle(badgePen, badgeRect);
            }

            double pulseRatio = _status == "HAZIR" ? 1.0 : (0.45 + 0.55 * (0.5 + 0.5 * Math.Sin(_pulsePhase)));
            int dotAlpha = (int)Math.Round(255.0 * pulseRatio);
            using (SolidBrush dotBrush = new SolidBrush(Color.FromArgb(dotAlpha, statusCol)))
            {
                g.FillEllipse(dotBrush, badgeRect.Left + 7, badgeRect.Top + 6, 7, 7);
            }

            Rectangle badgeTextRect = new Rectangle(badgeRect.Left + 17, badgeRect.Top, badgeRect.Width - 20, badgeRect.Height);
            TextRenderer.DrawText(
                g,
                _status,
                _fontBadge,
                badgeTextRect,
                statusCol,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            // Primary Action Label (Bold 11pt Segoe UI)
            Rectangle titleRect = new Rectangle(14, 38, Width - 28, 28);
            TextRenderer.DrawText(
                g,
                _titleTr,
                _fontTitle,
                titleRect,
                TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Technical Detail Label (9pt Consolas, muted gray)
            Rectangle detailRect = new Rectangle(14, 68, Width - 28, 20);
            TextRenderer.DrawText(
                g,
                _detailTr,
                _fontDetail,
                detailRect,
                TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Smooth crimson progress bar
            Rectangle trackRect = new Rectangle(14, 96, Width - 28, 6);
            using (SolidBrush trackBrush = new SolidBrush(PanelSurface))
            {
                g.FillRectangle(trackBrush, trackRect);
            }

            double clampedPct = Math.Max(0.0, Math.Min(100.0, _displayProgress));
            int fillW = (int)Math.Round(trackRect.Width * (clampedPct / 100.0));
            if (fillW > 0)
            {
                Color barColor = _status == "HATA" ? ErrorRed : CrimsonAccent;
                using (SolidBrush fillBrush = new SolidBrush(barColor))
                {
                    g.FillRectangle(fillBrush, trackRect.X, trackRect.Y, fillW, trackRect.Height);
                }
            }

            // Divider line
            using (Pen divPen = new Pen(BorderSubtle, 1f))
            {
                g.DrawLine(divPen, 14, 111, Width - 14, 111);
            }

            // Compact 3-line mini-log with checkmarks
            string[] logs = _miniLog.ToArray();
            int yLog = 117;
            int lineH = 21;
            if (logs.Length == 0)
            {
                Rectangle emptyRect = new Rectangle(14, yLog, Width - 28, lineH);
                TextRenderer.DrawText(
                    g,
                    "• Telemetri akışı aktif (MCP Stdio)",
                    _fontLog,
                    emptyRect,
                    TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            else
            {
                for (int i = 0; i < logs.Length && i < MaxLogLines; i++)
                {
                    int rowY = yLog + i * lineH;
                    Rectangle checkRect = new Rectangle(14, rowY, 16, lineH);
                    Rectangle msgRect = new Rectangle(30, rowY, Width - 44, lineH);

                    TextRenderer.DrawText(
                        g,
                        "✓",
                        _fontLog,
                        checkRect,
                        ReadyGreen,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

                    TextRenderer.DrawText(
                        g,
                        logs[i],
                        _fontLog,
                        msgRect,
                        i == logs.Length - 1 ? TextHeader : TextMuted,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_animTimer != null)
                {
                    _animTimer.Stop();
                    _animTimer.Dispose();
                }
                if (_autoHideTimer != null)
                {
                    _autoHideTimer.Stop();
                    _autoHideTimer.Dispose();
                }
                _fontHeader.Dispose();
                _fontBadge.Dispose();
                _fontClose.Dispose();
                _fontTitle.Dispose();
                _fontDetail.Dispose();
                _fontLog.Dispose();
            }
            base.Dispose(disposing);
        }

        private static GraphicsPath BuildRoundedRectPath(float x, float y, float w, float h, float radius)
        {
            float d = radius * 2.0f;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
