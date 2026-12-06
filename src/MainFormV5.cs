/*
 * MainFormV5.cs  —  ONE Voice Solution v7.92
 *
 * UI REDESIGN v7.31+ (footer / branding version in APP_VERSION below):
 *   - Complete visual overhaul to match design mock exactly.
 *   - Dark space background with ~140 static, glowing stars (clipped to the background only).
 *   - ONE logo (top-left) + "The Geniusness Is In The Simplicity" tagline centered in header.
 *   - 4 circular neon glow meters with live frequency tracking capped at static volume %.
 *   - Unified [– VOLUME +] pill-shaped controls below meters.
 *   - Custom GDI+ drawn device icons for MICROPHONE (red) and SPEAKER (blue).
 *   - Footer: "One United Global LLC 2026. V {APP_VERSION}"
 *   - ALL audio logic, routing, and meter data connections mapped accurately.
 *
 * v7.30 changes (audio):
 *   - Mic pass-through restarts automatically after each recording finishes.
 *   - WaveFormat upgraded to 48000/16/stereo.
 *
 * v7.29 changes (audio):
 *   - Mic pass-through WaveOut volume explicitly set to 1.0f after Play().
 *
 * v7.27 changes (audio):
 *   - Mic pass-through: agent's live voice routed from Jabra mic through VB-Audio Cable Input.
 *
 * v7.21 changes (audio):
 *   - Volume sliders take effect from the FIRST playback.
 */
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NLog;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using WindowsFormsApp1.src;

namespace WindowsFormsApp1
{
    public class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            this.DoubleBuffered = true;
            this.SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            this.UpdateStyles();
        }
    }

    public partial class MainFormV5 : Form
    {
        // ── Brand colours ─────────────────────────────────────────────────────
        private static readonly Color ONE_RED       = Color.FromArgb(254, 1, 1);
        private static readonly Color BG_DARK       = Color.FromArgb(5, 5, 18);        // Deep space black-blue
        private static readonly Color BG_CARD       = Color.FromArgb(14, 14, 30);      // Dark card background
        private static readonly Color BG_PANEL      = Color.FromArgb(28, 28, 28);
        private static readonly Color TEXT_WHITE     = Color.White;
        private static readonly Color ONE_BLUE_SEL   = Color.FromArgb(0, 102, 204);

        // Meter colours per channel
        private static readonly Color METER_RED     = Color.FromArgb(254, 1, 1);
        private static readonly Color METER_BLUE    = Color.FromArgb(0, 160, 255);
        private static readonly Color METER_PURPLE  = Color.FromArgb(160, 32, 240);
        private static readonly Color METER_GREEN   = Color.FromArgb(0, 220, 80);

        // ── Version ───────────────────────────────────────────────────────────
        private const string APP_VERSION = "9.9.6";

        // ── Scale ─────────────────────────────────────────────────────────────
        private float _scale = 1.0f;
        // §Giff 06-19: re-fit the window when it lands on a DIFFERENT monitor (e.g. dragged to the laptop).
        // The window is sized for the screen it OPENS on; without this it keeps that size on a smaller screen
        // and runs off the edges. These track what the UI was last laid out for so we only rebuild on a change.
        private float _builtScale = -1f;
        private string _builtForScreen = "";
        private System.Windows.Forms.Timer _relayoutTimer;
        private int _volRowBottom = 0; // bottom Y of the volume +/- row — so device buttons sit equidistant below it

        // ── Background cache (prevents OutOfMemory from rapid GDI+ repaints) ─────
        private Bitmap _bgCache = null;
        private Size   _bgCacheSize = Size.Empty;
        /// <summary>
        /// Absolute floor for scaled type. Below this, text stops being readable, so we clamp — but a clamp is
        /// the START of a problem, not the end of one: clamped text no longer shrinks with its container, so the
        /// container has to accommodate it instead. Every drawn label now goes through FitFont for that reason.
        /// Giff 08-31: this was a silent Math.Max(7f, …) inline. Silent is what hid it for ten weeks.
        /// </summary>
        /// <summary>
        /// The floor expressed in PHYSICAL PIXELS, which is the only unit in which "too small to read" means
        /// anything. Roughly the height 7pt renders at 96 DPI — the value this floor was originally chosen as.
        /// </summary>
        private const float MIN_FONT_PX = 9.5f;
        /// <summary>Screen DPI, captured in CenterWithMargin. 96 until the first layout pass.</summary>
        private int _dpiForFonts = 96;
        /// <summary>
        /// The floor in POINTS at the current DPI.
        ///
        /// Giff 08-31: this was a flat 7pt constant, and that is a 96-DPI number masquerading as a universal
        /// one. Points are a physical unit — GDI multiplies by dpi/72 — so a 7pt floor renders ~9px tall at 96
        /// DPI (a genuine readability limit) but ~28px tall at 288 DPI, which is merely "medium sized text".
        /// The consequence was measurable: the mic button fitted all the way down to the floor and was STILL
        /// 690px wide in a 598px box, so EndEllipsis cropped it to "…Audio De…" while the speaker button, with
        /// eight fewer characters, squeaked in at 568px. Same code, same floor, different string length.
        /// Anchoring the floor in pixels lets the fit keep going exactly as far as it needs to at any DPI.
        /// </summary>
        private float MinFontPt => Math.Max(1f, MIN_FONT_PX * 72f / Math.Max(1, _dpiForFonts));
        /// <summary>Set when SF() has to clamp, so the condition is observable instead of invisible.</summary>
        private bool _fontFloorEngaged;
        /// <summary>Actual rendered height of the section-label row, vs the sectionLblH guess. See LAYOUT-V.</summary>
        private int _lastSectionLabelH;
        /// <summary>Last device-button signature logged, so the [BTN:] diagnostic fires once, not per paint.</summary>
        private string _loggedBtnSig;
        private float SF(float pt)
        {
            float want = (float)Math.Round(pt * _scale, 1);
            if (want < MinFontPt)
            {
                if (!_fontFloorEngaged)
                {
                    _fontFloorEngaged = true;
                    Log.Warn($"[UI] Font floor engaged: {pt}pt x scale {_scale:F3} = {want}pt, clamped to {MinFontPt}pt. " +
                             "Text no longer scales with its container here - FitFont is what keeps it inside.");
                }
                return MinFontPt;
            }
            return want;
        }
        // Giff 06-19: "chrome" text — labels, buttons, footer — sits 15% smaller than the meters/header.
        private float SFc(float pt) => SF(pt * 0.85f);

        /// <summary>
        /// The largest font from <paramref name="startPt"/> down whose rendering of <paramref name="text"/> fits
        /// <paramref name="maxWidth"/>. If nothing fits even at MinFontPt it returns that, and the caller has a
        /// measured width it can trust — so it can ellipsise deliberately rather than be cropped by GDI.
        ///
        /// Giff 08-31: the structural fix. Every clipped label on this screen was centered text drawn into a
        /// fixed rect — GDI centers, overflows BOTH edges, and crops ("AGENT RECORDINGS" losing a character each
        /// end, "VOLUME" losing its V and E). Measuring first makes that impossible regardless of DPI, scale,
        /// which monitor it lands on, or how long a device name is.
        /// </summary>
        private Font FitFont(string text, float startPt, FontStyle style, int maxWidth, out Size measured)
        {
            if (maxWidth < 1) maxWidth = 1;
            float pt = Math.Max(MinFontPt, startPt);
            Font f = new Font("Segoe UI", pt, style);
            while (true)
            {
                measured = TextRenderer.MeasureText(text ?? string.Empty, f,
                    new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                if (measured.Width <= maxWidth || pt <= MinFontPt) return f;
                pt = (float)Math.Round(pt - 0.5f, 1);
                if (pt < MinFontPt) pt = MinFontPt;
                f.Dispose();
                f = new Font("Segoe UI", pt, style);
            }
        }

        // DPI helper
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        private const int LOGPIXELSX = 88;

        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        // ── Audio ─────────────────────────────────────────────────────────────
        private WasapiCapture      _micCapture;
        private WaveInEvent        _micPassWaveIn;
        private WaveOutEvent       _micPassWaveOut;
        private BufferedWaveProvider _micPassBuffer;
        /// <summary>
        /// Reusable processing buffer for mic pass-through. Pre-allocated to avoid per-callback
        /// heap churn (~20 allocs/sec × 9,600 bytes = 192KB/sec) that causes GC pauses and audio
        /// dropouts during long calls. Grown on demand, never shrunk.
        /// </summary>
        private byte[]             _micPassProcBuf = Array.Empty<byte>();
        /// <summary>
        /// True while a bridge script is actively playing. Guards against StartLoopbackCapture()
        /// tearing down active audio sources during window restore or bridge reconnection events.
        /// Set to true on OnPlaybackStarted, false on OnPlaybackStopped.
        /// </summary>
        private volatile bool      _isCallActive   = false;
        private MMDeviceEnumerator _deviceEnum = new MMDeviceEnumerator();
        /// <summary>Keep mic pass-through conservative to prevent downstream VB-cable/call-app breakup.</summary>
        private const float MicPassThroughGain = 0.82f;
        private const float MicPassThroughHardLimit = 0.90f;
        private volatile float _micLevel            = 0f;
        /// <summary>Smoothed mic RMS (−1..1 samples) — drives bridge script gain like AudioService.PlayAudio.</summary>
        private float _smoothedMicRmsLinear = 0.126f;
        private int _bridgeLevelMatchThrottle;
        private volatile float _customerVoiceLevel  = 0f;
        private float _agentScriptLevel    = 0f;
        private float _customerScriptLevel = 0f;
        /// <summary>
        /// Smoothed script playback envelope used to suppress bridge playback bleed from RED loopback meter.
        /// </summary>
        private volatile float _bridgePlaybackEnvelope = 0f;
        /// <summary>
        /// Max raw meter sample seen this clip (never decays during silence inside the recording).
        /// Prevents bleed subtraction from collapsing between phrases → RED blips when speech resumes.
        /// </summary>
        private volatile float _bridgePlaybackSessionPeak = 0f;
        /// <summary>Throttles [Bridge→UI] diagnostic lines (~500ms).</summary>
        private readonly Stopwatch _bridgeUiDiagSw = Stopwatch.StartNew();

        // ── UI Controls ───────────────────────────────────────────────────────
        private PictureBox  _logoBox;
        private Label       _lblTagline;
        private Label       _lblAgentName;
        private ComboBox    _cboMic;
        private ComboBox    _cboHeadset;
        // Meter panels (used for real-time invalidation)
        private Panel       _myMicMeterLeft;       // Agent Voice (purple) — right side
        private Panel       _agentScriptMeter;     // Agent Recordings (green) — right side
        private Panel       _customerVoiceMeter;   // Customer Voice (red) — left side
        private Panel       _customerScriptMeter;  // Customer Recordings (blue) — left side
        private Label       _lblFooterCenter;
        private NotifyIcon  _trayIcon;
        private ContextMenuStrip _trayMenu;
        private System.Windows.Forms.Timer _meterTimer;
        private Button _btnClose;
        private Button _btnMinimize;
        private MMDevice _activeMicDevice;
        private MMDevice _activeSpeakerDevice;
        private MMDevice _activeVBCableDevice;

        // Volume gain values (0.0–2.0, default 1.0 = 0 dB)
        // These are the per-channel gain scalars used by the meter display and bridge.
        private float _volCustomerVoice      = 1.0f;
        private float _volCustomerScript     = 1.0f;
        private float _volAgentVoice         = 1.0f;
        private float _volAgentScript        = 1.0f;

        // dB display values (integer, shown in the [–][val][+] controls)
        private int _dbCustomerVoice     = -3;
        private int _dbCustomerScript    = -3;
        private int _dbAgentVoice        = -3;
        private int _dbAgentScript       = -3;

        // dB display labels
        private Label _lblDbCustomerVoice;
        private Label _lblDbCustomerScript;
        private Label _lblDbAgentVoice;
        private Label _lblDbAgentScript;

        // TrackBar fields kept for audio logic compatibility (hidden)
        private TrackBar _trkMicVol;
        private TrackBar _trkSpeakerVol;
        private TrackBar _trkAgentScriptVol;
        private TrackBar _trkCustomerScriptVol;
        private Label    _lblMicVol;
        private Label    _lblSpeakerVol;
        private Label    _lblAgentScriptVol;
        private Label    _lblCustomerScriptVol;

        // Loopback capture(s) for Customer Voice (RED): VB-Cable + default Multimedia render + optional Communications render.
        // Browser VoIP (Dialpad, WebRTC) often uses Role.Communications (e.g. Bluetooth Hands-Free) while we already tap Multimedia (Stereo).
        private WasapiLoopbackCapture  _loopbackCapture;
        private WasapiLoopbackCapture  _loopbackDefaultCapture;
        private WasapiLoopbackCapture  _loopbackCommunicationsCapture;
        private float                  _customerVoiceVolume = 1.0f;
        /// <summary>
        /// Timestamp when loopback capture last started. Loopback data is suppressed for the first
        /// 2 seconds after startup to prevent Windows startup sounds or app-launch audio from
        /// freezing the RED meter at a non-zero value before any call begins.
        /// </summary>
        private DateTime _loopbackStartTime = DateTime.MinValue;
        private const int LoopbackWarmupMs = 2000;
        /// <summary>
        /// Tracks when mic pass-through last started. Auto-restarts every 4 minutes to flush
        /// USB clock drift between the mic device and VB-Cable before it accumulates enough
        /// to cause a garble (observed ~7 min on Scarlett/Plugable USB setups).
        /// </summary>
        private DateTime _micPassLastRestart = DateTime.MinValue;
        private const int MicPassDriftRestartMs = 4 * 60 * 1000; // 4 minutes
        // Mic watchdog (v9.9.3): last time each mic stream delivered audio, and whether it stopped on its own.
        private DateTime _micLastDataUtc = DateTime.MinValue;
        private DateTime _micPassLastDataUtc = DateTime.MinValue;
        private volatile bool _micStopped, _micPassStopped;
        private string _activeMicName;
        private DateTime _micWatchdogLastFix = DateTime.MinValue;
        private int _micWatchdogFails;
        private bool _micWatchdogWaitLogged;
        private DateTime _lastPlaybackUtc = DateTime.MinValue;
        /// <summary>
        /// Mic gate constants for RED (customer voice) meter suppression.
        /// When the agent mic is active above MicGateThreshold, the VB-Cable loopback
        /// is dominated by mic passthrough audio — so we zero RED completely instead of
        /// trying to subtract (scalar subtraction is unreliable due to thread timing).
        /// MicGateHoldTickCount keeps RED zeroed for 300ms after mic drops below threshold
        /// to prevent flickering between syllables (each tick = 50ms meter timer interval).
        /// Tune MicGateThreshold: lower = more sensitive gate (may suppress during quiet speech);
        ///                        higher = less sensitive (may let brief mic spikes through).
        /// </summary>
        private const float MicGateThreshold    = 0.12f; // 12 % = only gates on clear speech, not quiet ambient
        private const int   MicGateHoldTickCount = 2;    // 2 × 50 ms = 100 ms release (was 300 ms — RED came back too slow)
        private int         _micGateHoldTicks    = 0;    // runtime hold-down counter
        /// <summary>
        /// During bridge playback, headphone loopback still carries tiny residual signal (DSP noise / bleed).
        /// Do not advance RED unless clearly above this — avoids ~4% random arc twitch when customer is silent.
        /// </summary>
        private const float RedMeterPlaybackNoiseGate = 0.058f;
        /// <summary>
        /// When not playing: loopback still has idle noise / quantization; kills ~4% blips when customer is muted/silent.
        /// </summary>
        private const float RedMeterIdleNoiseGate = 0.052f;

        [DllImport("user32.dll")]
        private static extern int SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int HTCAPTION        = 0x2;

        // ── Constructor ───────────────────────────────────────────────────────
        public MainFormV5() : this(null) { }
        public MainFormV5(string agentNameOverride)
        {
            InitializeComponent();
            BuildUI();
            SetupTrayIcon();
            SetupMeterTimer();
            LoadSettings();
            PopulateDevices();
            StartAudioCapture();
            StartHeartbeat();
            StartBridgeServer();
            AudioService.Instance.ScriptPlaybackToCustomerLevelChanged += OnScriptPlaybackToCustomerLevel;
            AudioService.Instance.ScriptPlaybackAgentHeadsetLevelChanged += OnScriptPlaybackAgentHeadsetLevel;
            StartLoopbackCapture();
            if (!string.IsNullOrEmpty(agentNameOverride) && _lblAgentName != null)
                _lblAgentName.Text = "Agent: " + agentNameOverride;
            this.Shown += (s, e) =>
            {
                AutoUpdater.CheckAndUpdate(APP_VERSION);
            };
        }

        private void InitializeComponent()
        {
            this.SuspendLayout();
            // We scale the whole UI ourselves via _scale, so turn OFF WinForms'
            // automatic DPI/font rescaling. Left on (the default), it re-scaled the
            // explicit ClientSize we set in CenterWithMargin AFTER the window was shown
            // at the monitor's real DPI — growing the window past the work-area HEIGHT
            // so the bottom/top touched the screen edge (width still had slack). None =
            // our computed bounds are honored exactly. (Giff, 06-13: "height still touches the edge".)
            this.AutoScaleMode   = AutoScaleMode.None;
            this.Text            = "ONE Voice Solution";
            this.BackColor       = BG_DARK;
            this.ForeColor       = TEXT_WHITE;
            this.FormBorderStyle = FormBorderStyle.None;
            this.MaximizeBox     = false;
            this.MinimizeBox     = false;
            this.StartPosition   = FormStartPosition.Manual;
            this.ShowInTaskbar   = true;
            this.DoubleBuffered  = true;
            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "one_logo.ico");
            if (File.Exists(iconPath)) this.Icon = new Icon(iconPath);
            CenterWithMargin();
            this.ResumeLayout(false);
        }

        // Re-apply the margin sizing once the window is actually shown — only now is the
        // real handle/monitor DPI known, so this corrects any construction-time estimate
        // and guarantees the all-sides gap on the display the window really lands on.
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (this.WindowState != FormWindowState.Normal)
                this.WindowState = FormWindowState.Normal;
            CenterWithMargin();
            // The UI was built at construction against the cursor's monitor; if the window actually landed
            // on a different-scaled monitor, _scale changed → rebuild so the content fits that screen.
            if (Math.Abs(_scale - _builtScale) > 0.001f) RebuildUI();
            // Re-fit whenever the window is later dragged onto a different monitor (the laptop fix).
            this.LocationChanged -= OnLocationChangedRefit;
            this.LocationChanged += OnLocationChangedRefit;
        }

        // §Giff 06-19: when the window is moved to a DIFFERENT monitor (e.g. dragged to the laptop), re-size
        // + rebuild it so it FITS that screen. Debounced so it fires once after the drag settles.
        private void OnLocationChangedRefit(object sender, EventArgs e)
        {
            if (!this.IsHandleCreated || this.WindowState != FormWindowState.Normal) return;
            string cur;
            try { cur = Screen.FromHandle(this.Handle).DeviceName; } catch { return; }
            if (cur == _builtForScreen) return; // same monitor → nothing to do
            if (_relayoutTimer == null)
            {
                _relayoutTimer = new System.Windows.Forms.Timer { Interval = 280 };
                _relayoutTimer.Tick += (s2, e2) =>
                {
                    _relayoutTimer.Stop();
                    string now;
                    try { now = Screen.FromHandle(this.Handle).DeviceName; } catch { return; }
                    if (now == _builtForScreen) return;
                    CenterWithMargin(); // re-sizes + recomputes _scale for the NEW monitor (sets _builtForScreen)
                    RebuildUI();        // re-lays-out the content at the new scale so it fits the screen
                };
            }
            _relayoutTimer.Stop();
            _relayoutTimer.Start();
        }

        // Tear down + recreate every child control at the current _scale. Audio capture and the level fields
        // are independent of these controls, and the meter timer reads the meter panels BY FIELD — both
        // survive (BuildUI reassigns the fields). Used after the window moves to a different-scaled monitor.
        private void RebuildUI()
        {
            _meterTimer?.Stop();   // don't let the 50ms meter tick Invalidate a half-disposed panel mid-rebuild
            this.SuspendLayout();
            try
            {
                var old = new System.Collections.Generic.List<Control>();
                foreach (Control c in this.Controls) old.Add(c);
                this.Controls.Clear();
                foreach (var c in old) { try { c.Dispose(); } catch { } }
                _bgCache?.Dispose(); _bgCache = null; // rebuild the cached space background at the new size
                BuildUI();
                LoadSettings();    // re-apply saved volumes/prefs to the freshly-built controls
                PopulateDevices(); // re-fill the mic/speaker dropdowns + restore selection — else they show "SELECT…" and can't be picked
            }
            catch (Exception ex) { Log.Warn("[UI] RebuildUI failed: " + ex.Message); }
            finally { this.ResumeLayout(true); this.Invalidate(); _meterTimer?.Start(); }
        }

        private void CenterWithMargin()
        {
            // Size against the monitor the window is ACTUALLY on once it exists; during
            // construction (no handle yet) fall back to the monitor under the cursor.
            Screen screen = this.IsHandleCreated
                ? Screen.FromHandle(this.Handle)
                : Screen.FromPoint(Cursor.Position);
            Rectangle wa  = screen.WorkingArea;
            _builtForScreen = screen.DeviceName; // remember which monitor this sizing is for (move-refit)

            float dpi = 96f;
            try
            {
                IntPtr hdc = GetDC(IntPtr.Zero);
                dpi = GetDeviceCaps(hdc, LOGPIXELSX);
                ReleaseDC(IntPtr.Zero, hdc);
                // Feed the font floor (§Giff 08-31). Points are a PHYSICAL unit — GDI multiplies by dpi/72 —
                // so a fixed point floor is really a 96-DPI-only floor, and three times too large at 288.
                _dpiForFonts = dpi > 0 ? (int)dpi : 96;
            }
            catch { }

            // Leave breathing room on EVERY edge so the borderless window never touches
            // the screen edges (Giff, 06-13). Target ~1 inch (= dpi px: 96 @ 100% scaling,
            // 120 @ 125%, …) but clamp to [48px, 10% of the smaller side] so the gap is
            // sane on both tiny laptops and 4K panels. Centered → equal gap on all 4 sides.
            int smaller  = Math.Min(wa.Width, wa.Height);
            // Giff 06-19: USE the available room — the window was way too thin. A ~5.5% gap keeps it OFF the
            // screen edges (his earlier ask) while filling most of the screen. (Was a ~1-inch/10% margin
            // PLUS an extra vertical cushion, which shrank it too far and still clipped the footer.)
            int marginPx = (int)Math.Max(40f, smaller * 0.055f);

            // Work area minus the margin on BOTH sides — width AND height alike. No extra vertical cushion:
            // let it fill the height; the footer is pinned from the bottom with its own gap (see BuildFooter).
            int w = wa.Width  - marginPx * 2;
            int h = wa.Height - marginPx * 2;
            if (w < 480) w = Math.Min(480, wa.Width);   // tiny-screen safety net
            if (h < 360) h = Math.Min(360, wa.Height);

            // ── THE CEILING (§Giff 08-31) ────────────────────────────────────────────────────────────────
            // This was clamped at 1.20 and that clamp is the whole bug behind "the gauges are too small and
            // there's a dead band across the middle".
            //
            // On a 3840x2160 panel at 288 DPI (300% scaling) the window is 3618x1794, which NEEDS a scale of
            // 2.19 to fill. Clamped to 1.20, every element was laid out at 55% of the size the window called
            // for: the gauge came out 408px where it wanted 744px, and the leftover height is the empty band.
            // Nothing was computing height off the wrong thing — everything was computing off a scale that was
            // not permitted to grow.
            //
            // 2.60 covers 300% DPI on a 4K panel with room to spare, and still stops runaway growth on a wall
            // display. If it ever binds again the log line below says so explicitly rather than silently
            // shrinking the UI, which is exactly how this survived nine releases.
            const float SCALE_MIN = 0.55f;
            const float SCALE_MAX = 2.60f;
            float sizeScale = Math.Min((float)w / 1400f, (float)h / 820f);
            _scale = Math.Max(SCALE_MIN, Math.Min(sizeScale, SCALE_MAX));
            if (sizeScale > SCALE_MAX)
                Log.Warn($"[UI] Scale ceiling hit: window {w}x{h} wants {sizeScale:F2}, clamped to {SCALE_MAX:F2}. " +
                         "The layout will not fill the window and a dead band will appear.");
            else if (sizeScale < SCALE_MIN)
                Log.Warn($"[UI] Scale floor hit: window {w}x{h} wants {sizeScale:F2}, clamped to {SCALE_MIN:F2}. " +
                         "Content is larger than the window can hold and may crop.");

            int cx = wa.Left + (wa.Width  - w) / 2;
            int cy = wa.Top  + (wa.Height - h) / 2;

            // Borderless form → outer Bounds == client area. Set Bounds directly (size +
            // position atomically, in screen coords) so no ClientSize→Size border math or
            // DPI round-trip can grow it past the margin.
            this.Bounds = new Rectangle(cx, cy, w, h);

            Log.Info($"[UI] Screen={screen.DeviceName} DPI={dpi} WA={wa} Margin={marginPx} FormBounds={this.Bounds} Scale={_scale:F2}");
        }

         // ── Paint: space background + dark card + horizontal glow flare ─────────
        // Background is cached to a Bitmap to prevent OutOfMemoryException from
        // rapid GDI+ object allocation during minimize/restore repaint cascades.
        // NOTE: base.OnPaint is intentionally NOT called — calling it triggers
        // recursive child-control repaints during restore which exhaust GDI+ memory.
        protected override void OnPaintBackground(PaintEventArgs e) { /* suppress erase flash */ }
        protected override void OnPaint(PaintEventArgs e)
        {
            int W = this.ClientSize.Width;
            int H = this.ClientSize.Height;
            if (W <= 0 || H <= 0) return;

            // Rebuild cache only when size changes or cache is empty
            if (_bgCache == null || _bgCacheSize != this.ClientSize)
            {
                try
                {
                    _bgCache?.Dispose();
                    _bgCache = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    _bgCacheSize = this.ClientSize;
                    using (var bg = Graphics.FromImage(_bgCache))
                    {
                        bg.SmoothingMode = SmoothingMode.AntiAlias;
                        PaintBackground(bg, W, H);
                    }
                }
                catch
                {
                    // If cache build fails, fill with solid background — never crash
                    try { e.Graphics.Clear(Color.FromArgb(5, 5, 12)); } catch { }
                    return;
                }
            }
            // Fast blit — no new GDI objects created on every repaint
            try { e.Graphics.DrawImage(_bgCache, 0, 0); } catch { }
        }

        private void PaintBackground(Graphics g, int W, int H)
        {
            // 1. Dark deep space background
            using (var bgBrush = new SolidBrush(Color.FromArgb(5, 5, 12)))
                g.FillRectangle(bgBrush, 0, 0, W, H);

            // 2. Draw nebulas
            void DrawNebula(int nx, int ny, int nw, int nh, Color c) {
                using (var gp = new GraphicsPath()) {
                    gp.AddEllipse(nx, ny, nw, nh);
                    using (var pgb = new PathGradientBrush(gp)) {
                        pgb.CenterColor = c;
                        pgb.SurroundColors = new[] { Color.FromArgb(0, c.R, c.G, c.B) };
                        g.FillPath(pgb, gp);
                    }
                }
            }
            DrawNebula(W / 2 - (int)(W * 0.4f), -(int)(H * 0.2f), (int)(W * 0.8f), (int)(H * 0.4f), Color.FromArgb(40, 255, 0, 0));
            DrawNebula(-(int)(W * 0.2f), H - (int)(H * 0.4f), (int)(W * 0.6f), (int)(H * 0.6f), Color.FromArgb(25, 255, 0, 0));
            DrawNebula(W - (int)(W * 0.4f), H - (int)(H * 0.4f), (int)(W * 0.6f), (int)(H * 0.6f), Color.FromArgb(25, 0, 120, 255));

            // 3. Static stars — realistic temperature colors, glow halos, diffraction spikes.
            //    Giff 06-19: count CUT 75% (94 -> 23) and given generous clearance from every control so NO
            //    star sits near a label / line / button / word. BACKGROUND ONLY: any star landing within the
            //    (now larger) margin of a control/text — labels, VOLUME +/-, dropdowns, meters, the WHAT-THE
            //    header lines, footer, title/logo — is skipped so nothing renders over or beside the UI.
            int starExclMargin = (int)(24 * _scale); // generous clearance — halo/spike bleed + breathing room
            bool StarBlocked(int px, int py) {
                foreach (Control ctl in this.Controls) {
                    if (!ctl.Visible || ctl.Width <= 1 || ctl.Height <= 1) continue;
                    var rr = ctl.Bounds; rr.Inflate(starExclMargin, starExclMargin);
                    if (rr.Contains(px, py)) return true;
                }
                return false;
            }
            // §Giff 06-19: draw EXACTLY 7 stars (he counted only 1 before — the count is now what actually
            // renders, not attempts). Try random spots until 7 land clear of every control; cap the attempts.
            var rnd = new Random(W * H);
            int starsDrawn = 0;
            for (int i = 0; i < 600 && starsDrawn < 7; i++) {
                int sx = rnd.Next(W);
                int sy = rnd.Next(H);
                if (StarBlocked(sx, sy)) continue;
                starsDrawn++;
                // Size skewed toward small — most stars are tiny, few are large (realistic distribution)
                double r1 = rnd.NextDouble(), r2 = rnd.NextDouble();
                float sz = (float)(Math.Min(r1, r2) * 3.2f + 0.4f);

                // Star temperature color: blue-white (hot) → white → yellow-white → orange-warm
                int colorRoll = rnd.Next(100);
                int sr, sg, sb;
                if      (colorRoll < 15) { sr = 180; sg = 200; sb = 255; }   // blue-white (O/B type)
                else if (colorRoll < 55) { sr = 255; sg = 255; sb = 255; }   // pure white (A type)
                else if (colorRoll < 82) { sr = 255; sg = 248; sb = 210; }   // yellow-white (F/G type)
                else                     { sr = 255; sg = 215; sb = 170; }   // orange-warm (K type)

                int alpha = rnd.Next(25, 160);
                bool isBright = sz > 2.0f;

                if (isBright) {
                    // Outer soft halo
                    float haloR = sz * 3.5f;
                    using (var haloPath = new GraphicsPath()) {
                        haloPath.AddEllipse(sx - haloR, sy - haloR, haloR * 2, haloR * 2);
                        using (var pgb = new PathGradientBrush(haloPath)) {
                            pgb.CenterColor    = Color.FromArgb(Math.Min(255, alpha + 50), sr, sg, sb);
                            pgb.SurroundColors = new[] { Color.FromArgb(0, sr, sg, sb) };
                            g.FillPath(pgb, haloPath);
                        }
                    }
                    // 4-spike diffraction cross (like telescope optics)
                    float spikeLen = sz * 5f;
                    int spikeAlpha = alpha / 3;
                    using (var sp = new Pen(Color.FromArgb(spikeAlpha, sr, sg, sb), 0.6f)) {
                        g.DrawLine(sp, sx - spikeLen, sy, sx + spikeLen, sy);
                        g.DrawLine(sp, sx, sy - spikeLen, sx, sy + spikeLen);
                    }
                    alpha = Math.Min(255, alpha + 80);
                }

                using (var b = new SolidBrush(Color.FromArgb(alpha, sr, sg, sb)))
                    g.FillEllipse(b, sx - sz / 2f, sy - sz / 2f, sz, sz);
            }

            // 4. Horizontal red light flare
            int cardPad = (int)(18 * _scale);
            int headerH = (int)(90 * _scale);
            int flareY  = cardPad + headerH;
            int flareX1 = (int)(30 * _scale);
            int flareX2 = W - (int)(30 * _scale);
            int glowH2  = (int)(14f * _scale);
            using (var lgb2 = new LinearGradientBrush(
                new Rectangle(flareX1, flareY - glowH2 / 2, Math.Max(1, flareX2 - flareX1), glowH2),
                Color.FromArgb(60, 254, 1, 1), Color.FromArgb(60, 254, 1, 1), 0f))
            {
                lgb2.InterpolationColors = new ColorBlend { Colors = new[] { Color.FromArgb(60, 254, 1, 1), Color.FromArgb(20, 255, 255, 255), Color.FromArgb(60, 254, 1, 1) }, Positions = new[] { 0f, 0.5f, 1f } };
                using (var pen2 = new Pen(lgb2, glowH2)) g.DrawLine(pen2, flareX1, flareY, flareX2, flareY);
            }
            int glowH = (int)(5f * _scale);
            using (var lgb = new LinearGradientBrush(
                new Rectangle(flareX1, flareY - glowH / 2, Math.Max(1, flareX2 - flareX1), glowH),
                Color.FromArgb(180, 254, 1, 1), Color.FromArgb(180, 254, 1, 1), 0f))
            {
                lgb.InterpolationColors = new ColorBlend { Colors = new[] { Color.FromArgb(180, 254, 1, 1), Color.FromArgb(220, 255, 255, 255), Color.FromArgb(180, 254, 1, 1) }, Positions = new[] { 0f, 0.5f, 1f } };
                using (var pen = new Pen(lgb, glowH)) g.DrawLine(pen, flareX1, flareY, flareX2, flareY);
            }
            int coreH = (int)(2f * _scale);
            using (var lcore = new LinearGradientBrush(
                new Rectangle(flareX1, flareY - 1, Math.Max(1, flareX2 - flareX1), Math.Max(2, coreH)),
                Color.FromArgb(255, 254, 1, 1), Color.FromArgb(255, 254, 1, 1), 0f))
            {
                lcore.InterpolationColors = new ColorBlend { Colors = new[] { Color.FromArgb(255, 254, 1, 1), Color.FromArgb(255, 255, 255, 255), Color.FromArgb(255, 254, 1, 1) }, Positions = new[] { 0f, 0.5f, 1f } };
                using (var penCore = new Pen(lcore, Math.Max(1.5f, coreH))) g.DrawLine(penCore, flareX1, flareY, flareX2, flareY);
            }

            // 5. Window Border — red neon glow (multi-pass)
            using (var path = RoundedRect(new Rectangle(1, 1, W - 3, H - 3), (int)(15 * _scale)))
            {
                using (var gp1 = new Pen(Color.FromArgb(18, 255, 0, 0), 18f * _scale))  g.DrawPath(gp1, path);
                using (var gp2 = new Pen(Color.FromArgb(35, 255, 0, 0), 12f * _scale))  g.DrawPath(gp2, path);
                using (var gp3 = new Pen(Color.FromArgb(60, 255, 0, 0), 7f * _scale))   g.DrawPath(gp3, path);
                using (var gp4 = new Pen(Color.FromArgb(100, 255, 0, 0), 3.5f * _scale)) g.DrawPath(gp4, path);
                using (var gp5 = new Pen(Color.FromArgb(200, 255, 40, 40), 1.2f * _scale)) g.DrawPath(gp5, path);
            }
        }

        // ── Build UI ──────────────────────────────────────────────────────────
        private void BuildUI()
        {
            int W = this.ClientSize.Width;
            int H = this.ClientSize.Height;
            int cardPad = (int)(18 * _scale);

            BuildHeader(W, cardPad);
            BuildMeterSection(W, H, cardPad);
            BuildFooter(W, H, cardPad);        // before the device buttons so we can read the footer's REAL Y to center them
            BuildDeviceButtons(W, H, cardPad);
            BuildWindowButtons(W, cardPad);
            BuildHiddenTrackBars(); // keep audio logic wired
            _builtScale = _scale;   // remember the scale this UI was laid out at (move-refit / OnShown rebuild)
        }

        // ── Header ────────────────────────────────────────────────────────────
        private void BuildHeader(int W, int cardPad)
        {
            int headerH = (int)(90 * _scale);
            int logoH   = (int)(94 * _scale);   // Giff 06-19: a little bigger (was 84) — Zoom box fills the header band
            int logoW   = (int)(258 * _scale);  // keep the ONE logo's aspect (was 230)
            int logoX   = cardPad + (int)(24 * _scale);
            int logoY   = cardPad + (headerH - logoH) / 2;

            _logoBox = new PictureBox
            {
                Bounds    = new Rectangle(logoX, logoY, logoW, logoH),
                SizeMode  = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent
            };
            LoadLogo();
            this.Controls.Add(_logoBox);
            AttachDrag(_logoBox);

            // Tagline: centered across the entire window
            _lblTagline = new Label
            {
                Text      = "The Geniusness Is In The Simplicity",
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                Font      = new Font("Segoe UI", SF(21f), FontStyle.Bold),
                AutoSize  = true
            };
            this.Controls.Add(_lblTagline);
            AttachDrag(_lblTagline);
            int tagW  = TextRenderer.MeasureText(_lblTagline.Text, _lblTagline.Font).Width;
            int tagH  = TextRenderer.MeasureText(_lblTagline.Text, _lblTagline.Font).Height;
            _lblTagline.Location = new Point((W - tagW) / 2, cardPad + (headerH - tagH) / 2);

            // Agent name (hidden, kept for heartbeat logic)
            _lblAgentName = new Label
            {
                Text      = "Agent: " + AppSettings.Instance.AgentName,
                ForeColor = Color.Transparent,
                BackColor = Color.Transparent,
                Font      = new Font("Segoe UI", SF(11f), FontStyle.Regular),
                AutoSize  = true,
                Location  = new Point(-500, -500)
            };
            this.Controls.Add(_lblAgentName);
        }

        // ── Window buttons ────────────────────────────────────────────────────
        private void BuildWindowButtons(int W, int cardPad)
        {
            int btnSz     = (int)(34 * _scale);   // Giff 06-19: a touch bigger so the minimize/close glyphs sit clean + centered
            int btnMargin = cardPad + (int)(10 * _scale);
            int btnY      = cardPad + (int)(10 * _scale);
            // Size the GLYPH from the BUTTON, in pixels (§Giff 08-31). This was SF(11f) — a POINT size — while
            // the button is sized in PIXELS (34*_scale). Points are physical: at 288 DPI SF(11) = 24pt renders
            // ~96px tall inside a 74px button, so the glyph overflowed and Windows clipped it. The close "X"
            // lost its top half and read as a checkmark; the minimize bar was cut away entirely, leaving an
            // empty grey square. Deriving the point size from the button height at the live DPI keeps the
            // glyph proportional to its button at any scaling.
            float glyphPt = Math.Max(4f, (btnSz * 0.42f) * 72f / Math.Max(1, _dpiForFonts));
            // Giff 08-31: keep the buttons clear of the red flare line under the title. The line sits at
            // cardPad + 90*_scale and is drawn 14*_scale thick, so its top edge is flareY - glowH2/2. If the
            // buttons would reach it, lift them; if that pushes them off the top of the card, shrink instead.
            // Both were previously fixed offsets that happened to work at one scale and one DPI.
            int flareTop  = cardPad + (int)(90 * _scale) - (int)(14f * _scale) / 2;
            int clearance = (int)(8 * _scale);
            if (btnY + btnSz > flareTop - clearance)
            {
                btnY = Math.Max((int)(6 * _scale), flareTop - clearance - btnSz);
                if (btnY + btnSz > flareTop - clearance)
                    btnSz = Math.Max((int)(18 * _scale), flareTop - clearance - btnY);
                Log.Info($"[LAYOUT] Window buttons lifted clear of the flare line: btnY={btnY} btnSz={btnSz} flareTop={flareTop}");
            }

            _btnClose = new Button
            {
                Text      = "\u2715",
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Color.FromArgb(55, 55, 65),
                Font      = new Font("Segoe UI", glyphPt, FontStyle.Bold),
                Bounds    = new Rectangle(W - btnSz - btnMargin, btnY, btnSz, btnSz),
                Cursor    = Cursors.Hand,
                TabStop   = false
            };
            _btnClose.FlatAppearance.BorderSize = 0;
            _btnClose.FlatAppearance.MouseOverBackColor = Color.FromArgb(200, 0, 0);
            _btnClose.Click += (s, e) => Application.Exit();
            this.Controls.Add(_btnClose);

            _btnMinimize = new Button
            {
                Text      = "\u2212",
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Color.FromArgb(55, 55, 65),
                Font      = new Font("Segoe UI", glyphPt, FontStyle.Bold),
                Bounds    = new Rectangle(W - btnSz * 2 - btnMargin - (int)(8 * _scale), btnY, btnSz, btnSz),
                Cursor    = Cursors.Hand,
                TabStop   = false
            };
            _btnMinimize.FlatAppearance.BorderSize = 0;
            _btnMinimize.FlatAppearance.MouseOverBackColor = Color.FromArgb(80, 80, 90);
            _btnMinimize.Click += (s, e) => { this.WindowState = FormWindowState.Minimized; };
            this.Controls.Add(_btnMinimize);

            // Drag the window by its title strip. Remove-then-add so a rebuild (monitor re-fit) never stacks it.
            this.MouseDown -= FormTitleBarDrag;
            this.MouseDown += FormTitleBarDrag;
        }

        private void FormTitleBarDrag(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && e.Y < (int)(90 * _scale) + (int)(18 * _scale))
            {
                ReleaseCapture();
                SendMessage(this.Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
            }
        }

        // ── Meter section ─────────────────────────────────────────────────────
        private void BuildMeterSection(int W, int H, int cardPad)
        {
            int headerH    = (int)(90 * _scale);
            // sectionTop: moved down to give breathing room from the red flare line
            int sectionTop = cardPad + headerH + (int)(45 * _scale);
            
            // Sizing constants
            // Giff 08-31: RESERVE THE FOOTER'S REAL HEIGHT, same bug as the header one row down. `44 * _scale`
            // was a guess made before the footer's fonts were known; at 288 DPI two lines render far taller
            // than the 96px it reserved, so the footer climbed up over the mic/speaker buttons and cut them
            // in half. Measured the same way it is built, so reservation and render cannot disagree.
            int footerH     = MeasureFooterHeight();
            int btnAreaH    = (int)(90 * _scale);
            int dbCtrlH     = (int)(50 * _scale);  // Increased to match device button height
            int lblH        = (int)(34 * _scale); // Increased height to prevent font cropping at the top
            // Horizontal envelope first — the header's height depends on how wide it is allowed to be.
            int innerPad    = cardPad + (int)(24 * _scale);
            int usableW     = W - innerPad * 2;
            int meterSpacing = usableW / 4;

            // ── RESERVE THE HEADER'S REAL HEIGHT (§Giff 08-31) ────────────────────────────────────────────
            // This was `(int)(28 * _scale)` — a guess made before the header's font is chosen, and at 288 DPI
            // it was wrong by a factor of two and a half: the guess reserved 61px for a row that actually
            // renders 153px. The header panel therefore hung 70px INTO the meters, and because it is added to
            // Controls before them it paints over their tops — which is why all four rings were flat at the
            // top rather than curved. Measuring the row the same way it is built removes the guess entirely.
            int sectionLblH = MeasureSectionLabelHeight(meterSpacing * 2);

            // ── Vertical envelope (§Giff 08-31) ───────────────────────────────────────────────────────────
            // The gauge used to be sized from width and an arbitrary 340*_scale cap, with the available HEIGHT
            // never consulted at all. That is the second half of "the gauges are too small and there is a dead
            // band in the middle": the circle could not grow past the cap no matter how much room sat under it.
            int topBoundary = sectionTop + sectionLblH;
            int bottomBoundary = H - btnAreaH - footerH - (int)(10 * _scale);
            int availableH = bottomBoundary - topBoundary;
            int spacingToCtrl = (int)(10 * _scale); // gap between meter panel and volume controls

            // Meter diameter: fill the available width across 4 slots AND the height left after the volume row.
            // Whichever runs out first is the limit — so the gauges grow into the space instead of stopping at
            // a constant. The 340*_scale ceiling is deliberately gone; the room itself is the ceiling now.
            int widthLimit  = (int)(meterSpacing * 0.95f);
            int heightLimit = availableH - spacingToCtrl - dbCtrlH;
            int meterDiam   = Math.Max(140, Math.Min(widthLimit, heightLimit));

            // Meter panel height: full diameter to show full inner circle
            int meterPanelH = meterDiam;

            int blockH = meterPanelH + spacingToCtrl + dbCtrlH;

            // ── LAYOUT DIAGNOSTIC (§Giff 08-31) ──────────────────────────────────────────────────────────
            // Reasoning about this layout from the source has been wrong repeatedly — the numbers are the only
            // thing that has ever settled it. Dump every horizontal boundary that matters, so "is it clipped"
            // is a subtraction rather than an opinion. Gauge 3 is the rightmost; if its right edge exceeds
            // W - cardPad the ring is being cut by the frame.
            int g3Right = innerPad + 3 * meterSpacing + meterDiam;
            Log.Info($"[LAYOUT] scale={_scale:F3} W={W} H={H} cardPad={cardPad} innerPad={innerPad} " +
                     $"usableW={usableW} meterSpacing={meterSpacing} diam={meterDiam} " +
                     $"(widthLimit={widthLimit} heightLimit={heightLimit}) " +
                     $"gaugeRights=[{innerPad + meterDiam},{innerPad + meterSpacing + meterDiam}," +
                     $"{innerPad + 2 * meterSpacing + meterDiam},{g3Right}] " +
                     $"rightSafeEdge={W - cardPad} overhang={g3Right - (W - cardPad)} " +
                     $"availH={availableH} blockH={blockH}");
            
            // §Giff 06-19: nudge the whole meters+volume block UP a little so the bottom gets more cushion.
            int meterTop = Math.Max(topBoundary, topBoundary + (availableH - blockH) / 2 - (int)(22 * _scale));
            // Remember where the volume +/- row ENDS so the device buttons can sit equidistant below it.
            _volRowBottom = meterTop + meterPanelH + spacingToCtrl + dbCtrlH;

            // ── Section labels ──────────────────────────────────────────────────
            // Left label spans over meters 0+1, right label spans over meters 2+3
            BuildSectionLabel(innerPad, sectionTop, meterSpacing * 2,
                              "WHAT THE ", "AGENT", " HEARS",
                              Color.FromArgb(195, 195, 205), METER_BLUE);

            BuildSectionLabel(innerPad + meterSpacing * 2, sectionTop, meterSpacing * 2,
                              "WHAT THE ", "CUSTOMER", " HEARS",
                              Color.FromArgb(195, 195, 205), METER_PURPLE);

            // NO vertical divider line — sections separated by natural spacing only

            // ── VERTICAL OVERLAP CHECK (§Giff 08-31) ─────────────────────────────────────────────────────
            // Logged HERE, after the header panels exist — the earlier position read the field before either
            // was built and reported 0. `sectionLblH` (28*_scale) is a guess at the header row's height made
            // before the font is chosen; the panel's real height is textH + 8*_scale. If the real height runs
            // past `topBoundary`, the header panel sits over the tops of the meter panels and clips all four
            // rings flat — which is exactly the "cut off at the top" symptom.
            {
                int headerBottom = sectionTop + _lastSectionLabelH;
                int overlapPx = headerBottom - meterTop;
                Log.Info($"[LAYOUT-V] sectionTop={sectionTop} sectionLblH(guess)={sectionLblH} " +
                         $"headerPanelH(actual)={_lastSectionLabelH} headerBottom={headerBottom} " +
                         $"topBoundary={topBoundary} meterTop={meterTop} overlap={overlapPx}");
                if (overlapPx > 0)
                    Log.Warn($"[LAYOUT-V] HEADER OVERLAPS THE METERS by {overlapPx}px — ring tops will be clipped. " +
                             $"sectionLblH guess ({sectionLblH}) is smaller than the real header height ({_lastSectionLabelH}).");
            }

            // ── 4 Meters ─────────────────────────────────────────────────────────────
            // 0: Customer Voice (RED)       — left side (AGENT HEARS)
            // 1: Agent Recordings (BLUE)    — left side (AGENT HEARS)
            // 2: Agent Voice (PURPLE)       — right side (CUSTOMER HEARS)
            // 3: Agent Recordings (GREEN)   — right side
            string[] labels = { "CUSTOMER VOICE", "AGENT RECORDINGS", "AGENT VOICE", "AGENT RECORDINGS" };
            Color[]  colors = { METER_RED, METER_BLUE, METER_PURPLE, METER_GREEN };
            string[] keys   = { "customerVoice", "agentScript_left", "myMicLevel", "agentScript" };

            for (int i = 0; i < 4; i++)
            {
                // Center each meter within its equal slot
                int mx = innerPad + i * meterSpacing + (meterSpacing - meterDiam) / 2;
                int my = meterTop;

                // Circular meter panel (label text drawn inside the panel to avoid clipping issues)
                BuildCircularMeter(mx, my, meterDiam, colors[i], keys[i], labels[i]);

                // [–] [dB] [+] controls
                int ctrlY = my + meterPanelH + spacingToCtrl;
                BuildDbControl(mx, ctrlY, meterDiam, colors[i], i);
            }
        }

        /// <summary>
        /// How tall the two footer lines actually render, plus their gap and a little breathing room
        /// (§Giff 08-31). Mirrors BuildFooter's fonts exactly — change one, change the other.
        /// </summary>
        private int MeasureFooterHeight()
        {
            using (var f1 = new Font("Segoe UI", SFc(9f), FontStyle.Regular))
            using (var f2 = new Font("Segoe UI", SFc(8f), FontStyle.Regular))
            {
                int h1 = TextRenderer.MeasureText($"One United Global LLC 2026.  V {APP_VERSION}", f1).Height;
                int h2 = TextRenderer.MeasureText("W.O.T. 31 !", f2).Height;
                int gap = (int)(3 * _scale);
                // + a cushion so the footer never sits flush against whatever is above it.
                return h1 + gap + h2 + (int)(14 * _scale);
            }
        }

        /// <summary>
        /// How tall the section-label row will actually be at width <paramref name="w"/>, using the SAME fit
        /// the row is built with (§Giff 08-31).
        ///
        /// The caller used to reserve `28 * _scale` for this row — a constant guessed before the font was
        /// known. At 288 DPI that reserved 61px for a row that renders 153px, so the header panel hung 70px
        /// into the meter panels below it and, painting first, flattened the top of all four rings. One
        /// function now answers "how tall is this row" for both the reservation and the render, so the two
        /// cannot drift apart again.
        /// </summary>
        private int MeasureSectionLabelHeight(int w)
        {
            int edgeGapFit = (int)(20 * _scale);
            int textGapFit = (int)(15 * _scale);
            int ruleMinFit = (int)(28 * _scale);
            int textBudget = w - 2 * (edgeGapFit + textGapFit + ruleMinFit);
            if (textBudget < 1) textBudget = w / 2;

            var infinite = new Size(int.MaxValue, int.MaxValue);
            // Measure BOTH rows and take the taller. Counter-intuitively that is the row with the SHORTER
            // text: "WHAT THE AGENT HEARS" is narrower than "WHAT THE CUSTOMER HEARS", so it survives the fit
            // at a LARGER point size and therefore renders TALLER. Measuring only the wider row (the first
            // attempt at this) under-reserved by 16px and the rings were still clipped, just less.
            int tallest = 0;
            foreach (var keyword in new[] { "AGENT", "CUSTOMER" })
            {
                const string pre = "WHAT THE ", suf = " HEARS";
                float pt = SFc(15f);
                Font f = new Font("Segoe UI", pt, FontStyle.Bold);
                try
                {
                    while (true)
                    {
                        int total = TextRenderer.MeasureText(pre,     f, infinite, TextFormatFlags.NoPadding).Width
                                  + TextRenderer.MeasureText(keyword, f, infinite, TextFormatFlags.NoPadding).Width
                                  + TextRenderer.MeasureText(suf,     f, infinite, TextFormatFlags.NoPadding).Width;
                        if (total <= textBudget || pt <= MinFontPt) break;
                        pt = (float)Math.Round(pt - 0.5f, 1);
                        if (pt < MinFontPt) pt = MinFontPt;
                        f.Dispose();
                        f = new Font("Segoe UI", pt, FontStyle.Bold);
                    }
                    tallest = Math.Max(tallest, TextRenderer.MeasureText(keyword, f).Height);
                }
                finally { f.Dispose(); }
            }
            return tallest + (int)(8 * _scale);
        }

        // ── Section label with colored keyword ────────────────────────────────
        private void BuildSectionLabel(int x, int y, int w,
                                       string prefix, string keyword, string suffix,
                                       Color baseColor, Color keyColor)
        {
            // We render this as a single owner-draw panel for exact color control.
            //
            // Giff 08-31: the header must leave room for its own margins AND for the two divider rules, so the
            // font is fitted to the space that is left after both are reserved — not to the raw panel width.
            // Before this, the text simply grew with _scale until it ran to the panel edges: at 300% DPI it
            // touched the window frame on both sides, and because drawSubtleLine() below is a no-op whenever
            // x2 <= x1, the rules either side of "WHAT THE AGENT HEARS" silently stopped drawing altogether.
            // That is why the two headers read as one run-on line. Reserving the space fixes both at once.
            int edgeGapFit = (int)(20 * _scale);   // outer margin, mirrored from the paint below
            int textGapFit = (int)(15 * _scale);   // gap between the text block and each rule
            int ruleMinFit = (int)(28 * _scale);   // a rule shorter than this is not worth drawing
            int textBudget = w - 2 * (edgeGapFit + textGapFit + ruleMinFit);
            if (textBudget < 1) textBudget = w / 2;

            // Fit against the SUM OF THE THREE PARTS, which is how the row is actually drawn — not against the
            // joined string. Giff 08-31, second pass: fitting "WHAT THE " + "AGENT" + " HEARS" as one string
            // under-measures, because each of the three pieces carries its own side bearings when drawn
            // separately. The diagnostic caught it exactly: panel=1718, fit budget=1446, actual laid-out
            // text=1565 — 119px wider than the fit believed, which ate the margins and both rules and left
            // 1px per side. Measure it the way it is drawn or the fit is fiction.
            var measFlags = TextFormatFlags.NoPadding;
            var infinite  = new Size(int.MaxValue, int.MaxValue);
            float pt = SFc(15f);
            Font font = new Font("Segoe UI", pt, FontStyle.Bold);
            int prefW, keyW, sufW, totalTW;
            while (true)
            {
                prefW = TextRenderer.MeasureText(prefix,  font, infinite, measFlags).Width;
                keyW  = TextRenderer.MeasureText(keyword, font, infinite, measFlags).Width;
                sufW  = TextRenderer.MeasureText(suffix,  font, infinite, measFlags).Width;
                totalTW = prefW + keyW + sufW;
                if (totalTW <= textBudget || pt <= MinFontPt) break;
                pt = (float)Math.Round(pt - 0.5f, 1);
                if (pt < MinFontPt) pt = MinFontPt;
                font.Dispose();
                font = new Font("Segoe UI", pt, FontStyle.Bold);
            }
            int textH = TextRenderer.MeasureText(keyword, font).Height;

            // Left divider line + text + right divider line
            var panel = new Panel
            {
                Bounds    = new Rectangle(x, y, w, textH + (int)(8 * _scale)),
                // NOTE: the caller sizes the space for this row as sectionLblH = 28*_scale, a guess made
                // before the font is known. The real height is recorded below so LAYOUT-V can compare them.
                BackColor = Color.Transparent
            };
            _lastSectionLabelH = Math.Max(_lastSectionLabelH, panel.Height);
            string pref = prefix, kw = keyword, suf = suffix;
            Color bc = baseColor, kc = keyColor;
            panel.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int pw = panel.Width;
                int ph = panel.Height;
                int textY = (ph - textH) / 2;
                int lineY  = ph / 2 + (int)(1 * _scale);

                // ── ONE UNIT (§Giff 08-31) ───────────────────────────────────────────────────────────────
                // The header is laid out as a single row — margin | rule | gap | text | gap | rule | margin —
                // measured together against the panel width. Previously the text was centred first and each
                // rule was then given whatever happened to be left, so as the text grew with _scale the rules
                // collapsed to 5px stubs (drawSubtleLine is a silent no-op when x2 <= x1) and the text ran to
                // the panel edge. Now the margins and a minimum rule are reserved FIRST and the text is fitted
                // into what remains, so every piece has room by construction and the row can never eat itself.
                int edgeGap = (int)(20 * _scale); // hard margin at both outer edges — never encroached on
                int textGap = (int)(15 * _scale); // gap between the text block and each rule
                int minRule = (int)(28 * _scale); // below this a rule reads as a stub, not a rule

                // Text is centred in the row; the rules fill the space either side of it, symmetrically.
                int startX = (pw - totalTW) / 2;
                int leftRuleEnd    = startX - textGap;
                int rightRuleStart = startX + totalTW + textGap;

                Action<int, int> drawSubtleLine = (x1, x2) => {
                    if (x2 - x1 < minRule) return;   // still guarded, but the fit above means it should not fire
                    using (var gp1 = new Pen(Color.FromArgb(100, kc), 2f * _scale)) g.DrawLine(gp1, x1, lineY, x2, lineY);
                    using (var gp2 = new Pen(Color.FromArgb(220, kc), 1f * _scale)) g.DrawLine(gp2, x1, lineY, x2, lineY);
                };

                drawSubtleLine(edgeGap, leftRuleEnd);
                drawSubtleLine(rightRuleStart, pw - edgeGap);

                if (leftRuleEnd - edgeGap < minRule || (pw - edgeGap) - rightRuleStart < minRule)
                    Log.Warn($"[LAYOUT] Section rule squeezed: panel={pw} text={totalTW} " +
                             $"left={leftRuleEnd - edgeGap}px right={(pw - edgeGap) - rightRuleStart}px (min {minRule}). " +
                             "The fit budget in BuildSectionLabel is too generous for this width.");

                // Text segments
                TextRenderer.DrawText(g, pref, font, new Point(startX, textY), bc);
                TextRenderer.DrawText(g, kw,   font, new Point(startX + prefW, textY), kc);
                TextRenderer.DrawText(g, suf,  font, new Point(startX + prefW + keyW, textY), bc);
            };
            this.Controls.Add(panel);
        }

        // ── Circular meter panel ──────────────────────────────────────────────
        private Panel BuildCircularMeter(int x, int y, int diam, Color meterColor, string key, string labelText)
        {
            // Panel height: full diameter
            int panelHeight = diam;
            var panel = new DoubleBufferedPanel
            {
                Bounds    = new Rectangle(x, y, diam, panelHeight),
                BackColor = Color.Transparent,
                Tag       = key
            };

            Color mc = meterColor;
            panel.Paint += (s, e) => DrawDialMeter(e.Graphics, (Panel)s, mc, key, labelText);
            this.Controls.Add(panel);

            switch (key)
            {
                case "myMicLevel":      _myMicMeterLeft      = panel; break;
                case "customerVoice":   _customerVoiceMeter  = panel; break;
                case "agentScript":     _agentScriptMeter    = panel; break;
                case "agentScript_left":_customerScriptMeter = panel; break;
            }
            return panel;
        }

        // ── Draw circular dial VU meter ───────────────────────────────────────
        private void DrawDialMeter(Graphics g, Panel panel, Color meterColor, string key, string labelText)
        {
            g.SmoothingMode     = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;

            int diam = panel.Width;
            int cx   = diam / 2;
            int cy   = diam / 2;

            // Block background stars from showing through the transparent panel.
            // Fill the circular meter face with the same deep-space background color.
            using (var bgPath = new GraphicsPath()) {
                bgPath.AddEllipse(1, 1, diam - 2, diam - 2);
                using (var bgBrush = new SolidBrush(Color.FromArgb(5, 5, 12)))
                    g.FillPath(bgBrush, bgPath);
            }

            // All arcs share the same span
            const float startAngle = 135f;
            const float sweepAngle = 270f;

            // Generous margin so outer glow never clips at panel edge
            int margin    = (int)(26 * _scale);
            int outerR    = diam / 2 - margin;
            int arcR      = outerR - (int)(28 * _scale);
            int innerR    = outerR - (int)(36 * _scale);

            int tickOuter = outerR;
            int tickMajor = outerR - (int)(18 * _scale);
            int tickMinor = outerR - (int)(9 * _scale);

            int   percent  = GetVolumePercent(key);
            float volLevel = Math.Min(GetLevel(key), percent / 100f);

            Func<float, bool> inArc = (theta) =>
                (((theta - startAngle) % 360f + 360f) % 360f) <= sweepAngle;

            // Helper for soft diffused neon glow
            Action<float, float, float, float, Color, bool, float, int> DrawGlowLine = (radius, startAng, sweep, coreThick, col, isFull, glowWidthMult, passes) => {
                // Fixed maximum width, with many passes for a smooth, diffused blend
                float maxGlowWidth = 24f * _scale * glowWidthMult;
                for (int p = passes; p > 0; p--) {
                    float thick = coreThick + (maxGlowWidth * ((float)p / passes));
                    int alpha = 180 / (p * p + 1); // smooth exponential falloff
                    if (alpha < 1) alpha = 1;
                    using (var glow = new Pen(Color.FromArgb(alpha, col), thick)) {
                        glow.StartCap = System.Drawing.Drawing2D.LineCap.Round; glow.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                        if (isFull) g.DrawEllipse(glow, cx - radius, cy - radius, radius * 2, radius * 2);
                        else g.DrawArc(glow, cx - radius, cy - radius, radius * 2, radius * 2, startAng, sweep);
                    }
                }
                // Solid core
                using (var core = new Pen(Color.FromArgb(220, col), coreThick)) {
                    core.StartCap = System.Drawing.Drawing2D.LineCap.Round; core.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                    if (isFull) g.DrawEllipse(core, cx - radius, cy - radius, radius * 2, radius * 2);
                    else g.DrawArc(core, cx - radius, cy - radius, radius * 2, radius * 2, startAng, sweep);
                }
            };

            // 2. Outer Ring
            float outerStart = startAngle - 6f;
            float outerSweep = sweepAngle + 12f;
            DrawGlowLine(outerR, outerStart, outerSweep, 3.0f * _scale, meterColor, false, 1.8f, 24);

            // 3. Ticks pointing inward (with slight blur)
            int tickCount = 40;
            for (int t = 0; t <= tickCount; t++)
            {
                float tickGdi = startAngle + (t / (float)tickCount) * sweepAngle;
                double ma = tickGdi * Math.PI / 180.0;
                bool major = (t % 5 == 0);
                int tEnd = major ? tickMajor : tickMinor;
                float x1 = cx + (float)(tickOuter * Math.Cos(ma));
                float y1 = cy + (float)(tickOuter * Math.Sin(ma));
                float x2 = cx + (float)(tEnd * Math.Cos(ma));
                float y2 = cy + (float)(tEnd * Math.Sin(ma));

                // Tick glow
                using (var glowPen = new Pen(Color.FromArgb(major ? 40 : 15, meterColor), major ? 4f * _scale : 3f * _scale))
                    g.DrawLine(glowPen, x1, y1, x2, y2);
                
                // Tick core
                using (var corePen = new Pen(Color.FromArgb(major ? 220 : 120, meterColor), major ? 1.5f * _scale : 1f * _scale))
                    g.DrawLine(corePen, x1, y1, x2, y2);
            }

            // 4. Inner Ring
            DrawGlowLine(innerR, 0, 360, 0.5f * _scale, meterColor, true, 0.4f, 16);

            // Transparent depth color inside the meter
            using (var gp = new GraphicsPath()) {
                gp.AddEllipse(cx - innerR, cy - innerR, innerR * 2, innerR * 2);
                using (var pgb = new PathGradientBrush(gp)) {
                    pgb.CenterColor = Color.FromArgb(90, meterColor);
                    pgb.SurroundColors = new[] { Color.FromArgb(25, meterColor) };
                    g.FillPath(pgb, gp);
                }
            }

            // 5. Background track for progress
            float arcThick = 6f * _scale;
            // The user requested the unfilled progress bar to be transparent instead of solid color, so we don't draw it.
            // (Removed the trackPen drawing to make it completely empty/transparent)

            // 6. Glowing Progress Arc
            if (volLevel > 0.005f)
            {
                // Visual floor: ensure even tiny sounds are visible as at least a 3.5% arc
                float litSweep = Math.Max(sweepAngle * 0.035f, sweepAngle * volLevel);
                
                // Diffused progress glow
                int glowPasses = 16;
                float maxArcGlow = 32f * _scale;
                for (int p = glowPasses; p > 0; p--) {
                    float thick = arcThick + (maxArcGlow * ((float)p / glowPasses));
                    int alpha = 160 / (p * p + 1); // smooth falloff
                    if (alpha < 1) alpha = 1;
                    using (var glow = new Pen(Color.FromArgb(alpha, meterColor), thick)) {
                        glow.StartCap = System.Drawing.Drawing2D.LineCap.Round; glow.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                        g.DrawArc(glow, cx - arcR, cy - arcR, arcR * 2, arcR * 2, startAngle, litSweep);
                    }
                }
                
                // Bright color core
                using (var gp2 = new Pen(Color.FromArgb(220, meterColor), arcThick)) {
                    gp2.StartCap = System.Drawing.Drawing2D.LineCap.Round; gp2.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                    g.DrawArc(gp2, cx - arcR, cy - arcR, arcR * 2, arcR * 2, startAngle, litSweep);
                }
                
                // Bright meter-color inner core
                var coreColor = Color.FromArgb(255,
                    Math.Min(255, meterColor.R + 80),
                    Math.Min(255, meterColor.G + 80),
                    Math.Min(255, meterColor.B + 80));
                using (var gp3 = new Pen(coreColor, arcThick - 3f * _scale)) {
                    gp3.StartCap = System.Drawing.Drawing2D.LineCap.Round; gp3.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                    g.DrawArc(gp3, cx - arcR, cy - arcR, arcR * 2, arcR * 2, startAngle, litSweep);
                }
            }

            // 7. Center percentage display = this channel's VOLUME SETTING (0–100%),
            //    the value driven by the – / + buttons (GetVolumePercent). This is a
            //    DIFFERENT value from the bouncing ring above (which is the live audio
            //    level, volLevel) — do not merge them. The number tracks the +/- buttons;
            //    the ring keeps reacting to live audio.
            int pctDisp = Math.Max(0, Math.Min(100, percent));
            string numStr = pctDisp.ToString();
            string supStr = "%";
            float numSize = SF(34f);
            float supSize = SF(15f);
            using (var numFont = new Font("Segoe UI", numSize, FontStyle.Bold))
            using (var supFont = new Font("Segoe UI", supSize, FontStyle.Bold))
            {
                // Center the NUMBER on the meter's exact center (cx, cy) using a
                // Center/Center StringFormat, so GDI+ places it by true glyph metrics
                // and the value sits dead-center in the ring. (The old code centered the
                // number + "%" block together, which pushed the big number left of
                // center — what looked off.) The "%" then hangs as a small superscript
                // off the number's top-right and no longer shifts the number.
                SizeF numMeas = g.MeasureString(numStr, numFont, PointF.Empty, StringFormat.GenericTypographic);
                using (var sfMid = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var numBr = new SolidBrush(meterColor))
                    g.DrawString(numStr, numFont, numBr, new PointF(cx, cy), sfMid);
                using (var sfSup = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center })
                using (var supBr = new SolidBrush(Color.FromArgb(210, meterColor)))
                    g.DrawString(supStr, supFont, supBr,
                        new PointF(cx + numMeas.Width / 2f + 1f * _scale, cy - numMeas.Height * 0.20f), sfSup);
            }

            // 8. Section Label (drawn directly on panel to prevent WinForms clipping artifacts)
            // Giff 08-31: fit the font to the panel BEFORE drawing. This label is centered on cx, so when it is
            // wider than the panel it overflows equally left and right and the panel crops both ends — which is
            // exactly how "AGENT RECORDINGS" lost a character at each edge. The label is now guaranteed to fit
            // whatever width the meter ended up with, at any scale or DPI.
            // Giff 08-31: fit the label to the RING, not to the panel. The panel is `diam` wide but the ring
            // inside it is only diam - 2*margin across (margin = 26*_scale, same constant the dial uses), so
            // fitting to the panel let "AGENT RECORDINGS" render visibly wider than the circle it belongs to —
            // which is what reads as "the label runs wider than its gauge" and, on the rightmost gauge, as the
            // ring looking flattened beside an overrunning label. The diagnostic confirmed the panel itself is
            // NOT clipped by the frame (right edge 3484 vs safe edge 3581), so the mismatch was always here.
            int lblBudget = diam - 2 * (int)(26 * _scale);
            Size szL;
            using (var lblFont = FitFont(labelText, SFc(11f), FontStyle.Bold, lblBudget, out szL))
            {
                TextRenderer.DrawText(g, labelText, lblFont,
                    new Point(cx - szL.Width / 2, diam - szL.Height), Color.White,
                    TextFormatFlags.NoPadding);
            }
        }

        // ── [–] [dB] [+] control row ──────────────────────────────────────────
        private void BuildDbControl(int meterX, int y, int meterW, Color accentColor, int channelIndex)
        {
            int btnW   = (int)(48 * _scale * 0.85f);  // Giff 06-19: chrome 15% smaller (meters/header unchanged)
            int btnH   = (int)(46 * _scale * 0.85f);
            int valW   = (int)(159 * _scale * 0.85f); // combined previous width + gaps
            int totalW = btnW * 2 + valW;
            int startX = meterX + (meterW - totalW) / 2;

            int ch = channelIndex;

            // Render a single unified box that contains the label and the +/- buttons inside of it
            var containerPnl = new DoubleBufferedPanel {
                Bounds = new Rectangle(startX, y, totalW, btnH),
                BackColor = Color.Transparent
            };

            Color idleBorder = accentColor;
            Color currentBorder = idleBorder;
            
            containerPnl.Paint += (s, e) => {
                var gg = e.Graphics;
                gg.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var r = new Rectangle(1, 1, containerPnl.Width - 3, containerPnl.Height - 3);
                using (var path = RoundedRect(r, (int)(8 * _scale))) {
                    using (var gp1 = new Pen(Color.FromArgb(60, accentColor), 4f))
                        gg.DrawPath(gp1, path);
                    using (var pen = new Pen(currentBorder, 1.5f))
                        gg.DrawPath(pen, path);
                }

                // Volume Text in center.
                // Giff 08-31: fit to valW first. This rect sits BETWEEN the − and + buttons, so overflow did not
                // merely clip — centered text spilled out of both ends of the rect and over the two buttons,
                // which is the overlap on the screenshot, and "VOLUME" lost its V and its E to the crop.
                Size szV;
                using (var font = FitFont("VOLUME", SFc(12f), FontStyle.Bold, valW, out szV))
                {
                    var textRect = new Rectangle(btnW, 0, valW, btnH);
                    TextRenderer.DrawText(gg, "VOLUME", font, textRect, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            };
            this.Controls.Add(containerPnl);

            // Create invisible transparent overlay buttons for the + and - click zones
            Func<int, int, int, string, DoubleBufferedPanel> makeBtn = (bx, bw, bh, txt) =>
            {
                var pnl = new DoubleBufferedPanel {
                    Bounds = new Rectangle(bx, 0, bw, bh),
                    BackColor = Color.Transparent,
                    Cursor = Cursors.Hand
                };

                Color hoverFill = Color.FromArgb(40, accentColor);
                Color downFill = Color.FromArgb(70, accentColor);
                Color currentFill = Color.Transparent;

                void repaint() { pnl.Invalidate(); containerPnl.Invalidate(); }

                pnl.MouseEnter += (s, e) => { currentFill = hoverFill; repaint(); };
                pnl.MouseLeave += (s, e) => { currentFill = Color.Transparent; repaint(); };
                pnl.MouseDown  += (s, e) => { currentFill = downFill; repaint(); };
                pnl.MouseUp    += (s, e) => { currentFill = hoverFill; repaint(); };

                pnl.Paint += (s, e) => {
                    var gg = e.Graphics;
                    gg.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    
                    var rBtn = new Rectangle(1, 1, pnl.Width - 3, pnl.Height - 3);
                    using (var path = RoundedRect(rBtn, (int)(8 * _scale))) {
                        if (currentFill != Color.Transparent) {
                            using (var brush = new SolidBrush(currentFill)) gg.FillPath(brush, path);
                        }
                        
                        // Draw glowing border for the button itself
                        using (var glow = new Pen(Color.FromArgb(60, accentColor), 4f))
                            gg.DrawPath(glow, path);
                        using (var pen = new Pen(idleBorder, 1.5f))
                            gg.DrawPath(pen, path);
                    }
                    
                    // §Giff 06-19: draw +/- as GEOMETRIC LINES, not font glyphs. A thin dash/plus glyph never
                    // truly vertically-centered in the text box (read low/off no matter the flags). Two crossed
                    // strokes are mathematically centered and look identical on every machine.
                    int cx  = pnl.Width  / 2;
                    int cy  = pnl.Height / 2;
                    int arm = (int)(Math.Min(pnl.Width, pnl.Height) * 0.24f); // half-length of each stroke
                    float penW = Math.Max(2.2f, 3.2f * _scale);
                    using (var glowPen = new Pen(Color.FromArgb(120, accentColor), penW + 3.5f) {
                               StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                    using (var corePen = new Pen(Color.White, penW) {
                               StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                    {
                        gg.DrawLine(glowPen, cx - arm, cy, cx + arm, cy); // horizontal stroke (both − and +)
                        gg.DrawLine(corePen, cx - arm, cy, cx + arm, cy);
                        if (txt == "+")
                        {
                            gg.DrawLine(glowPen, cx, cy - arm, cx, cy + arm); // vertical stroke (plus only)
                            gg.DrawLine(corePen, cx, cy - arm, cx, cy + arm);
                        }
                    }
                };

                containerPnl.Controls.Add(pnl);
                return pnl;
            };

            var minusPanel = makeBtn(0, btnW, btnH, "–");
            var plusPanel  = makeBtn(containerPnl.Width - btnW, btnW, btnH, "+");

            var lblVal = new Label { Visible = false, Bounds = new Rectangle(-500, -500, 10, 10) };
            switch (channelIndex)
            {
                case 0: _lblDbCustomerVoice   = lblVal; break;
                case 1: _lblDbCustomerScript  = lblVal; break;
                case 2: _lblDbAgentVoice      = lblVal; break;
                case 3: _lblDbAgentScript     = lblVal; break;
            }
            this.Controls.Add(lblVal);

            Action<DoubleBufferedPanel, int> wireBtn = (btn, delta) => {
                System.Windows.Forms.Timer repeatTimer = null;
                btn.MouseDown += (s, e) => {
                    if (e.Button != MouseButtons.Left) return;
                    AdjustDb(ch, delta, lblVal);
                    containerPnl.Invalidate();
                    
                    if (repeatTimer != null) { repeatTimer.Stop(); repeatTimer.Dispose(); }
                    repeatTimer = new System.Windows.Forms.Timer { Interval = 450 }; // Initial delay
                    repeatTimer.Tick += (ts, te) => {
                        repeatTimer.Interval = 40; // Faster repeat
                        AdjustDb(ch, delta, lblVal);
                        containerPnl.Invalidate();
                    };
                    repeatTimer.Start();
                };
                EventHandler stopAction = (s, e) => {
                    if (repeatTimer != null) { repeatTimer.Stop(); repeatTimer.Dispose(); repeatTimer = null; }
                };
                btn.MouseUp += (s, e) => stopAction(s, e);
                btn.MouseLeave += (s, e) => stopAction(s, e);
            };

            wireBtn(minusPanel, -1);
            wireBtn(plusPanel,  1);
        }

        private string GetDbText(int channelIndex)
        {
            int db;
            switch (channelIndex)
            {
                case 0:  db = _dbCustomerVoice;  break;
                case 1:  db = _dbCustomerScript; break;
                case 2:  db = _dbAgentVoice;     break;
                case 3:  db = _dbAgentScript;    break;
                default: db = -3;                break;
            }
            return db.ToString();
        }

        private void AdjustDb(int channelIndex, int delta, Label lblVal)
        {
            switch (channelIndex)
            {
                case 0:
                    _dbCustomerVoice = Math.Max(-20, Math.Min(6, _dbCustomerVoice + delta));
                    _customerVoiceVolume = DbToLinear(_dbCustomerVoice);
                    AppSettings.Instance.SpeakerSystemVolume = DbToPercent(_dbCustomerVoice);
                    AppSettings.Instance.CustomerVoiceDb = _dbCustomerVoice;
                    ApplyCustomerVoiceListenEndpointVolume();
                    _customerVoiceMeter?.Invalidate();
                    break;
                case 1:
                    _dbCustomerScript = Math.Max(-20, Math.Min(6, _dbCustomerScript + delta));
                    AppSettings.Instance.SetVolume("agentScript", DbToLinear(_dbCustomerScript));
                    AppSettings.Instance.CustomerScriptDb = _dbCustomerScript;
                    LocalBridgeServer.Instance.SetVolume("agent", DbToPercent(_dbCustomerScript));
                    _customerScriptMeter?.Invalidate();
                    break;
                case 2:
                    _dbAgentVoice = Math.Max(-20, Math.Min(6, _dbAgentVoice + delta));
                    if (_activeMicDevice != null)
                        try { _activeMicDevice.AudioEndpointVolume.MasterVolumeLevelScalar = MicScalar(); } catch { }
                    AppSettings.Instance.MicSystemVolume = DbToPercent(_dbAgentVoice);
                    AppSettings.Instance.AgentVoiceDb = _dbAgentVoice;
                    _myMicMeterLeft?.Invalidate();
                    break;
                case 3:
                    _dbAgentScript = Math.Max(-20, Math.Min(6, _dbAgentScript + delta));
                    AppSettings.Instance.SetVolume("customerScript", DbToLinear(_dbAgentScript));
                    AppSettings.Instance.AgentScriptDb = _dbAgentScript;
                    LocalBridgeServer.Instance.SetVolume("customer", DbToPercent(_dbAgentScript));
                    _agentScriptMeter?.Invalidate();
                    break;
            }
            // Save settings in background to prevent UI stutter during rapid clicks
            Task.Run(() => { try { AppSettings.Instance.Save(); } catch { } });
        }

        private static float DbToLinear(int db) => (float)Math.Pow(10.0, db / 20.0);

        // Windows mic level for the Agent Voice knob (Windows tops out at 100%).
        private float MicScalar() => Math.Min(1f, DbToLinear(_dbAgentVoice));
        
        // Map the allowed dB range (-20 to +6) to 0% - 100%
        private static int DbToPercent(int db)
        {
            float p = ((db + 20f) / 26f) * 100f;
            return (int)Math.Max(0, Math.Min(100, Math.Round(p)));
        }

        private void ApplyButtonGlow(Button btn, Color accent, bool idle)
        {
            // Idle: very subtle border glow only
            int alpha = idle ? 55 : 160;
            btn.FlatAppearance.BorderColor = Color.FromArgb(alpha, accent);
        }

        private void AttachHoverGlow(Button btn, Color accent)
        {
            btn.MouseEnter += (s, e) =>
            {
                btn.FlatAppearance.BorderColor = Color.FromArgb(200, accent);
                btn.BackColor = Color.FromArgb(45, accent);
            };
            btn.MouseLeave += (s, e) =>
            {
                btn.FlatAppearance.BorderColor = Color.FromArgb(55, accent);
                btn.BackColor = Color.FromArgb(28, 28, 42);
            };
        }

        // ── Device buttons ────────────────────────────────────────────────────
        private void BuildDeviceButtons(int W, int H, int cardPad)
        {
            int btnH     = (int)(70 * _scale * 0.85f);  // Giff 06-19: chrome 15% smaller
            int btnW     = (int)(Math.Min(W * 0.36f, 400 * _scale) * 0.85f);
            // §Giff 06-19: center the mic/speaker buttons in the MIDDLE between the ACTUAL bottom of the volume
            // row (_volRowBottom, set in BuildMeterSection) and the ACTUAL top of the "One United Global LLC"
            // footer line (read its real Y — BuildFooter runs just before this). No height-guessing this time.
            int zoneTop   = _volRowBottom > 0 ? _volRowBottom : (H - (int)(156 * _scale));
            int footerTop = (_lblFooterCenter != null && !_lblFooterCenter.IsDisposed)
                                ? _lblFooterCenter.Top
                                : (H - cardPad - (int)(52 * _scale));
            int btnY      = zoneTop + (footerTop - zoneTop - btnH) / 2;
            if (btnY < zoneTop + (int)(8 * _scale)) btnY = zoneTop + (int)(8 * _scale); // never hug the volume row
            int gap      = (int)(30 * _scale);
            int totalBtnW = btnW * 2 + gap;
            int btnX0    = (W - totalBtnW) / 2;

            DoubleBufferedPanel BuildDeviceButton(int bx, int by, int bw, int bh, string text, Color accent, Action<Control> onClick, string iconType)
            {
                var pnl = new DoubleBufferedPanel {
                    Bounds = new Rectangle(bx, by, bw, bh),
                    BackColor = Color.Transparent,
                    Cursor = Cursors.Hand,
                    Tag = text
                };
                Color idleBorder = accent;
                Color hoverBorder = Color.White;
                Color currentBorder = idleBorder;
                Color currentFill = Color.Transparent;
                
                pnl.MouseEnter += (s, e) => { currentBorder = hoverBorder; currentFill = Color.FromArgb(40, accent); pnl.Invalidate(); };
                pnl.MouseLeave += (s, e) => { currentBorder = idleBorder; currentFill = Color.Transparent; pnl.Invalidate(); };
                pnl.MouseDown += (s, e) => { currentFill = Color.FromArgb(70, accent); pnl.Invalidate(); };
                pnl.MouseUp += (s, e) => { currentFill = Color.FromArgb(40, accent); pnl.Invalidate(); };
                
                pnl.Click += (s, e) => onClick(pnl);
                
                pnl.Paint += (s, e) => {
                    var g = e.Graphics;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    var r = new Rectangle(2, 2, pnl.Width - 5, pnl.Height - 5);
                    using (var path = RoundedRect(r, (int)(8 * _scale))) {
                        if (currentFill != Color.Transparent) {
                            using (var b = new SolidBrush(currentFill)) g.FillPath(b, path);
                        }
                        // Outer soft glow passes
                        using (var g1 = new Pen(Color.FromArgb(30, accent), 28f)) g.DrawPath(g1, path);
                        using (var g2 = new Pen(Color.FromArgb(60, accent), 14f)) g.DrawPath(g2, path);
                        using (var glow = new Pen(Color.FromArgb(100, accent), 5f)) g.DrawPath(glow, path);
                        using (var pen = new Pen(currentBorder, 2f)) g.DrawPath(pen, path);
                    }
                    int iconSz = (int)(26 * _scale);
                    int ix = (int)(22 * _scale);

                    // Shift text to the right so it never overlaps the icon
                    int textLeft = ix + iconSz + (int)(10 * _scale);
                    var textRect = new Rectangle(textLeft, 0, pnl.Width - textLeft - (int)(10 * _scale), pnl.Height);
                    // Giff 08-31: fit to the rect rather than relying on EndEllipsis. The ellipsis was GDI
                    // reporting defeat — it is why these read "Microp…" and "Speake…". Shrinking to fit shows
                    // the whole device name; EndEllipsis stays as a last resort for names too long even at the
                    // minimum size, so the fallback is still graceful rather than a crop.
                    // Giff 08-31 (second pass): the DRAW must use the same flags the FIT measured with.
                    // FitFont measures with NoPadding; this call did not pass it, so GDI added its own internal
                    // padding on top of a string already fitted to the last few pixels — and EndEllipsis fired
                    // regardless. That is why the mic button still read "…Audio D…" while the speaker button
                    // beside it, with a shorter name and more slack, rendered in full. Mismatched flags, not a
                    // mismatched width.
                    const TextFormatFlags DeviceBtnFlags =
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
                    Size szB;
                    using (var font = FitFont(pnl.Tag as string, SFc(16f), FontStyle.Bold, textRect.Width, out szB))
                    {
                        // DIAGNOSTIC (§Giff 08-31): logged ONCE per button per text, not per paint — this is a
                        // Paint handler and the meters repaint constantly, so an unconditional log here would
                        // bury the file. Kept because it is what found the bug: the fit was reaching this
                        // button all along and bottoming out on a DPI-blind 7pt floor while still 92px too
                        // wide. If a device name ever truncates again, this line says why in one read.
                        string btnSig = iconType + "|" + (pnl.Tag as string ?? "") + "|" + textRect.Width;
                        if (_loggedBtnSig != btnSig)
                        {
                            _loggedBtnSig = btnSig;
                            int drawnW = TextRenderer.MeasureText(pnl.Tag as string, font,
                                            new Size(int.MaxValue, int.MaxValue), DeviceBtnFlags).Width;
                            Log.Info($"[BTN:{iconType}] pnlW={pnl.Width} textLeft={textLeft} rectW={textRect.Width} " +
                                     $"startPt={SFc(16f):F1} fittedPt={font.SizeInPoints:F1} fitW={szB.Width} " +
                                     $"drawnW={drawnW} over={drawnW - textRect.Width} tagLen={(pnl.Tag as string ?? "").Length} " +
                                     $"tag=\"{pnl.Tag as string}\"");
                        }
                        TextRenderer.DrawText(g, pnl.Tag as string, font, textRect, Color.White, DeviceBtnFlags);
                    }

                    // Draw custom vector icon on the left
                    if (!string.IsNullOrEmpty(iconType)) {
                        int iy = (pnl.Height - iconSz) / 2;
                        using (var pen = new Pen(Color.White, 2f * _scale) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                        using (var brush = new SolidBrush(Color.White)) {
                            if (iconType == "mic") {
                                float cx = ix + iconSz / 2f;
                                float capW = 8f * _scale;
                                float capH = 12f * _scale;
                                float capR = capW / 2f;
                                float cy = iy + 2f * _scale;
                                
                                // Perfect pill shape using floating-point GraphicsPath to avoid cut-off flat tops
                                using (var gp = new GraphicsPath()) {
                                    gp.AddArc(cx - capR, cy, capW, capW, 180, 180);
                                    gp.AddArc(cx - capR, cy + capH - capW, capW, capW, 0, 180);
                                    gp.CloseFigure();
                                    g.DrawPath(pen, gp);
                                }
                                
                                g.DrawArc(pen, cx - capR - 4f*_scale, cy + capH/2f - 2f*_scale, capW + 8f*_scale, capH, 0, 180);
                                g.DrawLine(pen, cx, cy + capH + 4f*_scale, cx, iy + iconSz - 2f*_scale);
                                g.DrawLine(pen, cx - 5f*_scale, iy + iconSz - 2f*_scale, cx + 5f*_scale, iy + iconSz - 2f*_scale);
                            }
                            else if (iconType == "speaker") {
                                float left = ix + 2f * _scale;
                                float cy = iy + iconSz / 2f;
                                g.FillRectangle(brush, left, cy - 3f*_scale, 5f*_scale, 6f*_scale);
                                PointF[] cone = {
                                    new PointF(left + 5f*_scale, cy - 3f*_scale),
                                    new PointF(left + 12f*_scale, cy - 8f*_scale),
                                    new PointF(left + 12f*_scale, cy + 8f*_scale),
                                    new PointF(left + 5f*_scale, cy + 3f*_scale)
                                };
                                g.FillPolygon(brush, cone);
                                g.DrawArc(pen, left + 6f*_scale, cy - 5f*_scale, 10f*_scale, 10f*_scale, -60, 120);
                                g.DrawArc(pen, left + 6f*_scale, cy - 9f*_scale, 18f*_scale, 18f*_scale, -60, 120);
                            }
                        }
                    }
                };
                this.Controls.Add(pnl);
                return pnl;
            }

            var btnMic = BuildDeviceButton(btnX0, btnY, btnW, btnH, "SELECT MICROPHONE   \u25BC", METER_RED, ShowMicDropdown, "mic");
            var btnSpk = BuildDeviceButton(btnX0 + btnW + gap, btnY, btnW, btnH, "SELECT SPEAKER   \u25BC", METER_BLUE, ShowSpeakerDropdown, "speaker");

            _cboMic     = new ComboBox { Visible = false, Location = new Point(-500, -500), Width = 1 };
            _cboHeadset = new ComboBox { Visible = false, Location = new Point(-500, -500), Width = 1 };
            this.Controls.Add(_cboMic);
            this.Controls.Add(_cboHeadset);

            _cboMic.SelectedIndexChanged += (s, e) => {
                if (_cboMic.SelectedIndex >= 0) {
                    btnMic.Tag = TruncateDevice(_cboMic.Text) + "   \u25BC";
                    btnMic.Invalidate();
                }
            };
            _cboHeadset.SelectedIndexChanged += (s, e) => {
                if (_cboHeadset.SelectedIndex >= 0) {
                    btnSpk.Tag = TruncateDevice(_cboHeadset.Text) + "   \u25BC";
                    btnSpk.Invalidate();
                }
            };
        }

        /// <summary>
        /// Device names are no longer cut at a character count (§Giff 08-31).
        ///
        /// The old signature took maxLen and chopped at 22 characters regardless of font, scale, DPI or how wide
        /// the button actually was — so it truncated names that would have fitted comfortably, and it looked
        /// identical at every Windows scaling, which is why one of the two symptoms on this screen never varied
        /// with DPI. The button now shrinks its own font to fit (see FitFont at the paint), so the full name is
        /// passed through and only a genuinely absurd string is cut — measured, not counted.
        /// </summary>
        private string TruncateDevice(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            // A sane upper bound so a pathological driver string cannot blow out the fit loop. Not a layout
            // decision: the layout decision is made by measurement in FitFont.
            const int Absurd = 120;
            return name.Length > Absurd ? name.Substring(0, Absurd) + "…" : name;
        }

        private void ShowMicDropdown(Control anchor)
        {
            var ctx = new ContextMenuStrip();
            ctx.Renderer  = new ModernMenuRenderer(METER_RED);
            ctx.BackColor = Color.FromArgb(18, 18, 28);
            ctx.ForeColor = Color.White;
            ctx.ShowImageMargin = false;
            ctx.Font      = new Font("Segoe UI", SF(11f), FontStyle.Regular);

            foreach (string item in _cboMic.Items)
            {
                string it = item;
                var mi = new ToolStripMenuItem(it) { 
                    ForeColor = Color.White,
                    Height = (int)(32 * _scale),
                    Padding = new Padding(10, 5, 10, 5)
                };
                mi.Click += (s, e) =>
                {
                    int idx = _cboMic.Items.IndexOf(it);
                    if (idx >= 0) _cboMic.SelectedIndex = idx;
                };
                ctx.Items.Add(mi);
            }
            ctx.Show(anchor, new Point(0, anchor.Height + 2));
        }

        private void ShowSpeakerDropdown(Control anchor)
        {
            var ctx = new ContextMenuStrip();
            ctx.Renderer  = new ModernMenuRenderer(METER_BLUE);
            ctx.BackColor = Color.FromArgb(18, 18, 28);
            ctx.ForeColor = Color.White;
            ctx.ShowImageMargin = false;
            ctx.Font      = new Font("Segoe UI", SF(11f), FontStyle.Regular);

            foreach (string item in _cboHeadset.Items)
            {
                string it = item;
                var mi = new ToolStripMenuItem(it) { 
                    ForeColor = Color.White,
                    Height = (int)(32 * _scale),
                    Padding = new Padding(10, 5, 10, 5)
                };
                mi.Click += (s, e) =>
                {
                    int idx = _cboHeadset.Items.IndexOf(it);
                    if (idx >= 0) _cboHeadset.SelectedIndex = idx;
                };
                ctx.Items.Add(mi);
            }
            ctx.Show(anchor, new Point(0, anchor.Height + 2));
        }

        // ── Custom Dropdown Renderer ──────────────────────────────────────────
        public class ModernMenuRenderer : ToolStripProfessionalRenderer
        {
            private Color _accent;
            public ModernMenuRenderer(Color accent) : base(new ModernMenuColorTable()) { _accent = accent; }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
                
                // Glowing border layers
                using (var p1 = new Pen(Color.FromArgb(60, _accent), 3f)) g.DrawRectangle(p1, r);
                using (var p2 = new Pen(Color.FromArgb(180, _accent), 1f)) g.DrawRectangle(p2, r);
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (e.Item.Selected)
                {
                    var g = e.Graphics;
                    var r = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
                    using (var brush = new SolidBrush(Color.FromArgb(60, _accent)))
                        g.FillRectangle(brush, r);
                    using (var pen = new Pen(Color.FromArgb(150, _accent), 1f))
                        g.DrawRectangle(pen, r);
                }
            }
        }

        public class ModernMenuColorTable : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Color.FromArgb(18, 18, 28);
            public override Color MenuBorder => Color.Transparent; // Handled by renderer
            public override Color MenuItemSelected => Color.Transparent; // Handled by renderer
            public override Color MenuItemSelectedGradientBegin => Color.Transparent;
            public override Color MenuItemSelectedGradientEnd => Color.Transparent;
        }

        // ── Footer ────────────────────────────────────────────────────────────
        private void BuildFooter(int W, int H, int cardPad)
        {
            int gap = (int)(3 * _scale); // between the two footer lines

            _lblFooterCenter = new Label
            {
                Text      = $"One United Global LLC 2026.  V {APP_VERSION}",
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                // Giff 08-31: 13 -> 9. The footer is a credit line, not content; at 288 DPI the old size
                // rendered tall enough to climb over the mic/speaker buttons above it.
                Font      = new Font("Segoe UI", SFc(9f), FontStyle.Regular),
                AutoSize  = true
            };
            this.Controls.Add(_lblFooterCenter);
            int fcW = TextRenderer.MeasureText(_lblFooterCenter.Text, _lblFooterCenter.Font).Width;
            int fcH = TextRenderer.MeasureText(_lblFooterCenter.Text, _lblFooterCenter.Font).Height;
            // W.O.T. 31 ! — second footer line
            var lblWot = new Label
            {
                Text      = "W.O.T. 31 !",
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                Font      = new Font("Segoe UI", SFc(8f), FontStyle.Regular),   // Giff 08-31: 12 -> 8, see above
                AutoSize  = true
            };
            this.Controls.Add(lblWot);
            int wotW = TextRenderer.MeasureText(lblWot.Text, lblWot.Font).Width;
            int wotH = TextRenderer.MeasureText(lblWot.Text, lblWot.Font).Height;

            // §Giff 06-19: pin BOTH lines from the BOTTOM up so the last line (W.O.T.) always clears the
            // window's bottom edge with a cardPad cushion below it (it kept getting cut off).
            int wotTop = H - cardPad - wotH;
            int fcTop  = wotTop - gap - fcH;
            lblWot.Location           = new Point((W - wotW) / 2, wotTop);
            _lblFooterCenter.Location = new Point((W - fcW) / 2, fcTop);
        }

        // ── Hidden TrackBars (audio logic compatibility) ───────────────────────
        private void BuildHiddenTrackBars()
        {
            // These are required by the audio logic (StartAudioCapture, PopulateDevices).
            // They are hidden off-screen and never shown.
            _trkMicVol = new TrackBar
            {
                Minimum = 0, Maximum = 100,
                Value   = Math.Max(0, Math.Min(100, AppSettings.Instance.MicSystemVolume)),
                Bounds  = new Rectangle(-2000, -2000, 100, 20),
                Visible = false
            };
            _lblMicVol = new Label { Bounds = new Rectangle(-2000, -2000, 60, 20), Visible = false };
            _trkSpeakerVol = new TrackBar
            {
                Minimum = 0, Maximum = 100,
                Value   = Math.Max(0, Math.Min(100, AppSettings.Instance.SpeakerSystemVolume)),
                Bounds  = new Rectangle(-2000, -2000, 100, 20),
                Visible = false
            };
            _lblSpeakerVol = new Label { Bounds = new Rectangle(-2000, -2000, 60, 20), Visible = false };

            int agentDefault    = (int)(AppSettings.Instance.GetVolume("agentScript",    0.90f) * 100);
            int customerDefault = (int)(AppSettings.Instance.GetVolume("customerScript", 0.85f) * 100);
            agentDefault    = Math.Max(0, Math.Min(100, agentDefault));
            customerDefault = Math.Max(0, Math.Min(100, customerDefault));

            _trkAgentScriptVol = new TrackBar
            {
                Minimum = 0, Maximum = 100, Value = agentDefault,
                Bounds  = new Rectangle(-2000, -2000, 100, 20), Visible = false
            };
            _lblAgentScriptVol = new Label { Bounds = new Rectangle(-2000, -2000, 60, 20), Visible = false };
            _trkCustomerScriptVol = new TrackBar
            {
                Minimum = 0, Maximum = 100, Value = customerDefault,
                Bounds  = new Rectangle(-2000, -2000, 100, 20), Visible = false
            };
            _lblCustomerScriptVol = new Label { Bounds = new Rectangle(-2000, -2000, 60, 20), Visible = false };

            this.Controls.AddRange(new Control[] {
                _trkMicVol, _lblMicVol, _trkSpeakerVol, _lblSpeakerVol,
                _trkAgentScriptVol, _lblAgentScriptVol,
                _trkCustomerScriptVol, _lblCustomerScriptVol
            });
        }

        // ── Level getter ──────────────────────────────────────────────────────
        private float GetLevel(string key)
        {
            switch (key)
            {
                // Violet = agent live mic toward customer. During script playback, mic pass-through is
                // muted so the customer does not hear the agent — hide meter motion so UI matches reality.
                case "myMicLevel":      return LocalBridgeServer.Instance.IsPlaying ? 0f : _micLevel;
                case "customerVoice":
                    {
                        float v = _customerVoiceLevel;
                        if (LocalBridgeServer.Instance.IsPlaying)
                        {
                            if (v < RedMeterPlaybackNoiseGate) return 0f;
                        }
                        else
                        {
                            if (v < RedMeterIdleNoiseGate) return 0f;
                        }
                        return v;
                    }
                case "agentScript":     return _agentScriptLevel;
                case "agentScript_left":return _customerScriptLevel;
                default: return 0f;
            }
        }

        private int GetVolumePercent(string key)
        {
            switch (key)
            {
                case "customerVoice":   return DbToPercent(_dbCustomerVoice);
                // Bridge script rings: DbToPercent(-20) is 0 — would clamp arc off even when levels fire.
                case "agentScript_left":return Math.Max(1, DbToPercent(_dbCustomerScript));
                case "myMicLevel":      return DbToPercent(_dbAgentVoice);
                case "agentScript":     return Math.Max(1, DbToPercent(_dbAgentScript));
                default: return 50;
            }
        }

        // ── Tray icon ─────────────────────────────────────────────────────────
        private void SetupTrayIcon()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Items.Add("Open ONE Voice", null, (s, e) => RestoreFromTray());
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Exit", null, (s, e) => Application.Exit());
            _trayIcon = new NotifyIcon
            {
                Text             = "ONE Voice Solution",
                ContextMenuStrip = _trayMenu,
                Visible          = true
            };
            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "one_logo.ico");
            _trayIcon.Icon = File.Exists(iconPath) ? new Icon(iconPath) : SystemIcons.Application;
            _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
            // Minimize stays in taskbar — no tray hide
            this.Resize += (s, e) =>
            {
                // Window stays in taskbar when minimized
            };
        }

        private void RestoreFromTray()
        {
            this.ShowInTaskbar = true;
            this.WindowState   = FormWindowState.Normal;
            this.BringToFront();
            this.Activate();
        }

        // Rebuild all controls on restore from minimize — prevents GDI corruption (broken red boxes)
        private bool _wasMinimized = false;
        protected override void WndProc(ref Message m)
        {
            const int WM_SIZE        = 0x0005;
            const int SIZE_MINIMIZED = 1;
            const int SIZE_RESTORED  = 0;
            const int SIZE_MAXIMIZED = 2;
            base.WndProc(ref m);
            if (m.Msg == WM_SIZE)
            {
                int sizeType = m.WParam.ToInt32();
                if (sizeType == SIZE_MINIMIZED)
                {
                    _wasMinimized = true;
                }
                else if (_wasMinimized && (sizeType == SIZE_RESTORED || sizeType == SIZE_MAXIMIZED))
                {
                    _wasMinimized = false;
                    this.BeginInvoke(new Action(() =>
                    {
                        // Clear background cache so it rebuilds fresh after restore
                        _bgCache?.Dispose();
                        _bgCache = null;
                        _bgCacheSize = Size.Empty;

                        // Stop meter timer FIRST so it cannot fire Invalidate on disposed controls
                        _meterTimer?.Stop();

                        // Null out all meter + UI field references before disposing controls
                        // so the timer tick cannot call .Invalidate() on a disposed handle
                        _myMicMeterLeft     = null;
                        _customerVoiceMeter = null;
                        _agentScriptMeter   = null;
                        _customerScriptMeter = null;
                        _logoBox            = null;
                        _lblTagline         = null;
                        _lblAgentName       = null;
                        _lblFooterCenter    = null;
                        _btnClose           = null;
                        _btnMinimize        = null;

                        this.SuspendLayout();

                        // Dispose and remove all existing controls
                        var controls = new System.Windows.Forms.Control[this.Controls.Count];
                        this.Controls.CopyTo(controls, 0);
                        this.Controls.Clear();
                        foreach (var c in controls)
                        {
                            try { if (c is PictureBox pb) pb.Image = null; } catch { }
                            try { if (c != null && !c.IsDisposed) c.Dispose(); } catch { }
                        }

                        // Rebuild fresh UI
                        BuildUI();
                        // Re-populate audio devices — BuildUI creates new _cboMic/_cboHeadset
                        // combo boxes that are empty until PopulateDevices() fills them.
                        // Without this, the mic/speaker dropdown buttons show nothing after restore.
                        PopulateDevices();
                        // Bug 3 fix: do NOT restart loopback captures while a script is actively
                        // playing. StartLoopbackCapture() disposes and recreates all three
                        // WasapiLoopbackCapture instances, which interrupts the RED meter sources
                        // mid-call. Defer until playback is complete (_isCallActive cleared by
                        // OnPlaybackStopped). Device numbers were already updated by PopulateDevices().
                        if (!_isCallActive)
                            StartLoopbackCapture();
                        this.ResumeLayout(true);
                        this.Invalidate(true);
                        this.Refresh();

                        // Restart meter timer now that new controls are in place
                        _meterTimer?.Start();
                    }));
                }
            }
        }

        // ── Meter timer ───────────────────────────────────────────────────────
        private void SetupMeterTimer()
        {
            _meterTimer = new System.Windows.Forms.Timer { Interval = 50 };
            int micCheckTicks = 0;
            _meterTimer.Tick += (s, e) =>
            {
                // Every 2 s: if something else moved the Windows mic level (browser auto-gain, Windows, another
                // app), put it back where the agent set the Agent Voice knob.
                if (++micCheckTicks >= 40)
                {
                    micCheckTicks = 0;
                    CheckMicAlive();
                    try
                    {
                        var vol = _activeMicDevice?.AudioEndpointVolume;
                        if (vol != null && Math.Abs(vol.MasterVolumeLevelScalar - MicScalar()) > 0.02f)
                        {
                            Log.Info($"[Audio] Mic level was moved to {vol.MasterVolumeLevelScalar:P0} - put back to {MicScalar():P0}");
                            vol.MasterVolumeLevelScalar = MicScalar();
                        }
                    }
                    catch { }
                }
                if (_micLevel > 0)
                {
                    _micLevel = Math.Max(0f, _micLevel - 0.02f);
                    _myMicMeterLeft?.Invalidate();
                }
                if (_customerVoiceLevel > 0)
                {
                    _customerVoiceLevel = Math.Max(0f, _customerVoiceLevel - 0.10f);
                    _customerVoiceMeter?.Invalidate();
                }
                if (_agentScriptLevel > 0)
                {
                    _agentScriptLevel = Math.Max(0f, _agentScriptLevel - 0.008f);
                    _agentScriptMeter?.Invalidate();
                }
                if (_customerScriptLevel > 0)
                {
                    _customerScriptLevel = Math.Max(0f, _customerScriptLevel - 0.008f);
                    _customerScriptMeter?.Invalidate();
                }

                // Periodic mic pass-through restart — prevents USB clock drift from accumulating
                // into audible garble. Drift between mic device clock and VB-Cable clock builds up
                // ~1ms/min; at ~7 min the 250ms buffer overflows → garble. Restart every 4 min
                // resets the buffer to a clean state. Only restarts when no script is playing.
                if (_micPassWaveIn != null &&
                    !LocalBridgeServer.Instance.IsPlaying &&
                    _micPassLastRestart != DateTime.MinValue &&
                    (DateTime.UtcNow - _micPassLastRestart).TotalMilliseconds > MicPassDriftRestartMs)
                {
                    string micName = _activeMicDevice?.FriendlyName;
                    Log.Info("[PassThrough] Drift restart — flushing clock drift after 4 min.");
                    StopMicPassThrough();
                    if (!string.IsNullOrEmpty(micName))
                        StartMicPassThrough(micName);
                }
            };
            _meterTimer.Start();
        }

        // §Giff 11-03 "my mic went out - almost lost 2 sales": after a day of running, the mic capture died
        // silently (wireless drop / device reset) and nothing brought it back until the app was restarted.
        // Every 2 s: if the mic capture or the pass-through to the call stopped delivering audio, restart both
        // on the SAME mic. Never falls back to another device (that could be the customer line) - waits for it.
        private void CheckMicAlive()
        {
            if (string.IsNullOrEmpty(_activeMicName)) return;
            var now = DateTime.UtcNow;
            // §Giff 11-03 (v9.9.4) "recordings are cutting out": while a recording plays the pass-through is shut OFF
            // on purpose (OnPlaybackStarted), and v9.9.3 took that for a dead mic and restarted it mid-card. Hands off
            // while a recording plays and for 3 s after (OnPlaybackStopped restarts the pass-through itself).
            if (LocalBridgeServer.Instance.IsPlaying) { _lastPlaybackUtc = now; return; }
            if ((now - _lastPlaybackUtc).TotalSeconds < 3) return;
            bool micDead  = _micCapture == null || _micStopped || (now - _micLastDataUtc).TotalSeconds > 3;
            bool passDead = LocalBridgeServer.Instance.CableDeviceNumber >= 0 &&
                            (_micPassWaveIn == null || _micPassStopped || (now - _micPassLastDataUtc).TotalSeconds > 3);
            if (!micDead && !passDead) { _micWatchdogFails = 0; _micWatchdogWaitLogged = false; return; }
            if ((now - _micWatchdogLastFix).TotalSeconds < (_micWatchdogFails < 3 ? 5 : 30)) return;
            _micWatchdogLastFix = now;
            bool present = false;
            try { present = _deviceEnum.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Any(d => d.FriendlyName == _activeMicName); }
            catch { }
            if (!present)
            {
                if (!_micWatchdogWaitLogged) Log.Warn($"[Audio] Mic watchdog: '{_activeMicName}' is gone - waiting for it to come back");
                _micWatchdogWaitLogged = true;
                return;
            }
            _micWatchdogFails++;
            Log.Warn($"[Audio] Mic watchdog: {(micDead ? "mic capture" : "call pass-through")} stopped - restarting '{_activeMicName}' (try {_micWatchdogFails})");
            StartAudioCapture(_activeMicName);
        }

        // ── Audio capture (microphone) ────────────────────────────────────────
        private void StartAudioCapture(string deviceName = null)
        {
            try { _micCapture?.StopRecording(); } catch { }
            try { _micCapture?.Dispose(); }       catch { }
            _micCapture = null;
            StopMicPassThrough();

            try
            {
                var devices = _deviceEnum.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                if (!devices.Any()) { Log.Warn("[Audio] No capture devices."); return; }
                string targetName = deviceName ?? (_cboMic?.Text) ?? AppSettings.Instance.MicDevice;
                MMDevice device   = null;
                if (!string.IsNullOrWhiteSpace(targetName))
                    device = devices.FirstOrDefault(d => d.FriendlyName == targetName);
                if (device == null)
                    device = devices.FirstOrDefault(d =>
                        !d.FriendlyName.Contains("CABLE") &&
                        !d.FriendlyName.Contains("VB-Audio") &&
                        !d.FriendlyName.Contains("Virtual")) ?? devices.First();
                Log.Info($"[Audio] Capturing: {device.FriendlyName}");
                _activeMicDevice = device;
                _activeMicName   = device.FriendlyName;
                if (_trkMicVol != null)
                {
                    try
                    {
                        int savedPct = AppSettings.Instance.MicSystemVolume;
                        device.AudioEndpointVolume.MasterVolumeLevelScalar = MicScalar();
                        if (_trkMicVol.InvokeRequired)
                            _trkMicVol.BeginInvoke(new Action(() => { _trkMicVol.Value = savedPct; if (_lblMicVol != null) _lblMicVol.Text = $"{savedPct}%"; }));
                        else { _trkMicVol.Value = savedPct; if (_lblMicVol != null) _lblMicVol.Text = $"{savedPct}%"; }
                    }
                    catch { }
                }

                var cap = new WasapiCapture(device, false);
                _micCapture = cap;
                _micStopped = false;
                _micLastDataUtc = DateTime.UtcNow;
                cap.RecordingStopped += (s, e) =>
                {
                    if (!ReferenceEquals(cap, _micCapture)) return;
                    _micStopped = true;
                    Log.Warn($"[Audio] Mic capture stopped: {e.Exception?.Message ?? "no error"}");
                };
                _micCapture.DataAvailable += (s, e) =>
                {
                    _micLastDataUtc = DateTime.UtcNow;
                    if (e.BytesRecorded < 4) return;
                    float max    = 0f;
                    int   stride = (_micCapture.WaveFormat.BitsPerSample == 16) ? 2 : 4;
                    double sumSq = 0;
                    int    n      = 0;
                    for (int i = 0; i + stride <= e.BytesRecorded; i += stride)
                    {
                        float sample = stride == 2
                            ? BitConverter.ToInt16(e.Buffer, i) / 32768f
                            : BitConverter.ToSingle(e.Buffer, i);
                        float a = Math.Abs(sample);
                        if (a > max) max = a;
                        sumSq += sample * sample;
                        n++;
                    }
                    _micLevel = Math.Min(1f, max * 3.25f);
                    if (n > 0)
                    {
                        float frameRms = (float)Math.Sqrt(sumSq / n);
                        if (frameRms > 0.001f)
                            _smoothedMicRmsLinear = frameRms * 0.1f + _smoothedMicRmsLinear * 0.9f;
                    }
                    // §Giff 12-06 — "they should be independent of each other... so we can adjust what the customer hears".
                    // The recordings used to follow the live mic level (Agent Voice knob + how loud Giff talked), so moving
                    // Agent Voice also moved the recordings on BOTH sides. No more: recordings follow only their own knobs.
                };
                _micCapture.StartRecording();
                StartMicPassThrough(device.FriendlyName);
            }
            catch (Exception ex) { Log.Warn($"[Audio] Capture failed: {ex.Message}"); }
        }

        private void StopMicPassThrough()
        {
            try { if (_micPassWaveIn != null) _micPassWaveIn.DataAvailable -= MicPassWaveIn_DataAvailable; } catch { }
            try { _micPassWaveIn?.StopRecording(); } catch { }
            try { _micPassWaveIn?.Dispose(); }       catch { }
            _micPassWaveIn = null;
            try { _micPassWaveOut?.Stop(); }    catch { }
            try { _micPassWaveOut?.Dispose(); } catch { }
            _micPassWaveOut = null;
            _micPassBuffer = null;
        }

        private void StartMicPassThrough(string deviceFriendlyName)
        {
            int cableNum = LocalBridgeServer.Instance.CableDeviceNumber;
            if (cableNum < 0)
            {
                Log.Warn("[PassThrough] VB-Cable not found — mic pass-through disabled.");
                return;
            }

            int waveInNum = FindWaveInDeviceNumber(deviceFriendlyName);
            if (waveInNum < 0)
            {
                Log.Warn($"[PassThrough] Could not find WaveIn device for '{deviceFriendlyName}'.");
                return;
            }

            try
            {
                _micPassWaveIn = new WaveInEvent
                {
                    DeviceNumber       = waveInNum,
                    WaveFormat         = new WaveFormat(48000, 16, 2),
                    BufferMilliseconds = 100   // larger WaveIn chunks = less sensitive to brief USB hiccups
                };
                _micPassBuffer = new BufferedWaveProvider(_micPassWaveIn.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(500)  // 500ms headroom vs 250ms — absorbs USB stalls
                };
                _micPassWaveIn.DataAvailable += MicPassWaveIn_DataAvailable;
                var passIn = _micPassWaveIn;
                _micPassStopped = false;
                _micPassLastDataUtc = DateTime.UtcNow;
                passIn.RecordingStopped += (s, e) =>
                {
                    if (!ReferenceEquals(passIn, _micPassWaveIn)) return;
                    _micPassStopped = true;
                    Log.Warn($"[PassThrough] Mic stream stopped: {e.Exception?.Message ?? "no error"}");
                };

                _micPassWaveOut = new WaveOutEvent
                {
                    DeviceNumber   = cableNum,
                    DesiredLatency = 200  // 200ms vs 100ms — sustains playback during brief WaveIn stalls
                };
                _micPassWaveOut.Init(_micPassBuffer);
                _micPassWaveIn.StartRecording();
                _micPassWaveOut.Play();
                _micPassWaveOut.Volume = 1.0f;
                _micPassLastRestart = DateTime.UtcNow;

                Log.Info($"[PassThrough] ACTIVE: WaveIn #{waveInNum} ('{deviceFriendlyName}') → WaveOut #{cableNum} (CABLE)");
            }
            catch (Exception ex)
            {
                Log.Warn($"[PassThrough] Failed: {ex.Message}");
                StopMicPassThrough();
            }
        }

        private void MicPassWaveIn_DataAvailable(object sender, WaveInEventArgs e)
        {
            _micPassLastDataUtc = DateTime.UtcNow;
            if (_micPassBuffer == null || e.BytesRecorded < 2) return;

            // §Avatar mode: when the portal flips the mic mute (POST /mic-mute), drop the
            // agent's live voice so the customer hears ONLY the converted avatar voice
            // (sent in via /play on PTT release). Default false → normal calls untouched.
            if (LocalBridgeServer.Instance != null && LocalBridgeServer.Instance.MicMuted) return;

            // Reuse pre-allocated buffer — grow only when needed, never shrink.
            // Prevents ~192KB/sec of heap churn (20 callbacks/sec × ~9,600 bytes each) that
            // would accumulate GC pressure and cause audio dropouts on calls lasting 4+ hours.
            if (_micPassProcBuf.Length < e.BytesRecorded)
                _micPassProcBuf = new byte[e.BytesRecorded];
            Buffer.BlockCopy(e.Buffer, 0, _micPassProcBuf, 0, e.BytesRecorded);

            for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
            {
                short sample = BitConverter.ToInt16(_micPassProcBuf, i);
                float x = sample / 32768f;

                // Conservative make-up gain + hard ceiling to avoid call-path overload artifacts.
                x *= MicPassThroughGain;
                if (x > MicPassThroughHardLimit) x = MicPassThroughHardLimit;
                else if (x < -MicPassThroughHardLimit) x = -MicPassThroughHardLimit;

                short y = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, (int)(x * 32767f)));
                // Direct bit-write: zero allocation vs BitConverter.GetBytes(y) which allocates
                // a byte[2] on every sample — at 48kHz stereo that was ~96,000 heap allocations/sec
                // (~3 MB/sec Gen0 garbage) causing GC pauses and progressive audio degradation on calls
                // lasting more than a few minutes. Little-endian layout matches BitConverter output.
                _micPassProcBuf[i]     = (byte)(y & 0xFF);
                _micPassProcBuf[i + 1] = (byte)((y >> 8) & 0xFF);
            }

            _micPassBuffer.AddSamples(_micPassProcBuf, 0, e.BytesRecorded);
        }

        private int FindWaveInDeviceNumber(string targetDeviceName)
        {
            if (string.IsNullOrEmpty(targetDeviceName)) return -1;
            string target = targetDeviceName.ToLower().Trim();
            Log.Info($"[PassThrough] Finding WaveIn match for '{targetDeviceName}'");
            int count   = WaveIn.DeviceCount;
            int bestIdx = -1;
            int bestLen = 0;
            for (int i = 0; i < count; i++)
            {
                string prod = WaveIn.GetCapabilities(i).ProductName.ToLower().Trim();
                if (target.Contains(prod) || prod.Contains(target))
                {
                    Log.Info($"[PassThrough] WaveIn #{i}: MATCH");
                    return i;
                }
                int common = 0;
                int minLen = Math.Min(target.Length, prod.Length);
                for (int c = 0; c < minLen; c++) { if (target[c] == prod[c]) common++; else break; }
                if (common > bestLen) { bestLen = common; bestIdx = i; }
            }
            if (bestIdx >= 0 && bestLen >= 8) return bestIdx;
            Log.Warn($"[PassThrough] No WaveIn match for '{targetDeviceName}'");
            return -1;
        }

        // ── Loopback capture ──────────────────────────────────────────────────
        private float DecodeLoopbackPeak(byte[] buffer, int bytesRecorded)
        {
            if (bytesRecorded < 4) return 0f;
            float max = 0f;
            for (int i = 0; i + 4 <= bytesRecorded; i += 4)
            {
                float sample = Math.Abs(BitConverter.ToSingle(buffer, i)) * _customerVoiceVolume;
                if (sample > max) max = sample;
            }
            return Math.Min(1f, max * 2.85f);
        }

        private void PushCustomerVoicePeak(float level)
        {
            if (LocalBridgeServer.Instance.IsPlaying)
            {
                if (level < RedMeterPlaybackNoiseGate)
                    level = 0f;
            }
            else
            {
                if (level < RedMeterIdleNoiseGate)
                    level = 0f;
            }
            if (level > _customerVoiceLevel) _customerVoiceLevel = level;
        }

        /// <param name="softerBleedRemoval">
        /// Headphone loopback: use softer subtraction so quiet customer speech still moves RED during script playback.
        /// </param>
        /// <param name="softerBleedRemoval">
        /// Multimedia headphone path: slight relax so quiet customer speech survives subtraction during playback.
        /// Communications/HF path: pass false — agent script often shares this endpoint with VoIP; weak subtraction lets RED track playback.
        /// </param>
        private float SuppressBridgePlaybackFromRed(float loopbackLevel, bool softerBleedRemoval = false)
        {
            if (!LocalBridgeServer.Instance.IsPlaying) return loopbackLevel;
            float envRef = Math.Max(_bridgePlaybackEnvelope, _bridgePlaybackSessionPeak);
            float suppress = Math.Min(loopbackLevel, envRef * 1.22f);
            // Previously 0.5× gutted bleed rejection; keep most of envelope match so RED does not follow agent recordings.
            if (softerBleedRemoval) suppress *= 0.88f;
            float cleaned = Math.Max(0f, loopbackLevel - suppress);
            float noiseFloor = softerBleedRemoval ? 0.024f : 0.018f;
            return cleaned < noiseFloor ? 0f : cleaned;
        }

        private void StartLoopbackCapture()
        {
            try
            {
                try { _loopbackCapture?.StopRecording(); _loopbackCapture?.Dispose(); } catch { }
                try { _loopbackDefaultCapture?.StopRecording(); _loopbackDefaultCapture?.Dispose(); } catch { }
                try { _loopbackCommunicationsCapture?.StopRecording(); _loopbackCommunicationsCapture?.Dispose(); } catch { }
                _loopbackCapture = null;
                _loopbackDefaultCapture = null;
                _loopbackCommunicationsCapture = null;

                MMDevice defaultRender = null;
                try { defaultRender = _deviceEnum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
                catch { /* no default */ }

                MMDevice communicationsRender = null;
                try { communicationsRender = _deviceEnum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications); }
                catch { /* no communications default */ }

                bool CommSameAsMultimedia(MMDevice mm, MMDevice comm)
                {
                    if (mm == null || comm == null) return false;
                    return string.Equals(mm.ID, comm.ID, StringComparison.OrdinalIgnoreCase);
                }

                void TryStartCommunicationsLoopback(MMDevice cableDev)
                {
                    if (communicationsRender == null) return;
                    if (CommSameAsMultimedia(defaultRender, communicationsRender))
                        return;
                    if (cableDev != null &&
                        string.Equals(communicationsRender.ID, cableDev.ID, StringComparison.OrdinalIgnoreCase))
                        return;
                    try
                    {
                        Log.Info($"[Audio] Loopback capture → Communications render '{communicationsRender.FriendlyName}' (browser VoIP / HF path)");
                        _loopbackCommunicationsCapture = new WasapiLoopbackCapture(communicationsRender);
                        _loopbackCommunicationsCapture.DataAvailable += LoopbackCommunications_DataAvailable_PushRed;
                        _loopbackCommunicationsCapture.StartRecording();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[Audio] Communications loopback failed: {ex.Message}");
                        try { _loopbackCommunicationsCapture?.Dispose(); } catch { }
                        _loopbackCommunicationsCapture = null;
                    }
                }

                if (_activeVBCableDevice == null)
                {
                    Log.Warn("[Audio] No VB-Cable device — RED loopback uses default playback device only.");
                    _loopbackCapture = new WasapiLoopbackCapture();
                    _loopbackCapture.DataAvailable += LoopbackDefault_DataAvailable_PushRed;
                    _loopbackCapture.StartRecording();
                    TryStartCommunicationsLoopback(null);
                    _loopbackStartTime = DateTime.UtcNow;
                    Log.Info("[Audio] Loopback capture started (default + optional Communications).");
                    return;
                }

                // Cable: Dialpad / apps routed to VB-Cable (customer toward agent path).
                Log.Info($"[Audio] Loopback capture → VB-Cable render '{_activeVBCableDevice.FriendlyName}'");
                _loopbackCapture = new WasapiLoopbackCapture(_activeVBCableDevice);
                _loopbackCapture.DataAvailable += LoopbackCable_DataAvailable_PushRed;
                _loopbackCapture.StartRecording();

                // Second tap: default speakers/headphones (YouTube, browser sim customer) — usually NOT the cable endpoint.
                bool defaultSameAsCable = defaultRender != null &&
                    string.Equals(defaultRender.ID, _activeVBCableDevice.ID, StringComparison.OrdinalIgnoreCase);
                if (!defaultSameAsCable && defaultRender != null)
                {
                    Log.Info($"[Audio] Loopback capture → default Multimedia render '{defaultRender.FriendlyName}' (browser / system playback)");
                    _loopbackDefaultCapture = new WasapiLoopbackCapture(defaultRender);
                    _loopbackDefaultCapture.DataAvailable += LoopbackDefault_DataAvailable_PushRed;
                    _loopbackDefaultCapture.StartRecording();
                }

                TryStartCommunicationsLoopback(_activeVBCableDevice);

                _loopbackStartTime = DateTime.UtcNow;
                Log.Info("[Audio] Loopback capture started.");
            }
            catch (Exception ex) { Log.Warn($"[Audio] Loopback failed: {ex.Message}"); }
        }

        private void LoopbackCable_DataAvailable_PushRed(object sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded < 4) return;
            if ((DateTime.UtcNow - _loopbackStartTime).TotalMilliseconds < LoopbackWarmupMs) return;
            // During bridge playback, VB-Cable loopback mostly contains script audio.
            // Ignore this source so RED does not react to agent recordings.
            // Customer voice should still come from default/headphone loopback.
            if (LocalBridgeServer.Instance.IsPlaying) return;

            // ── Mic gate (replaces scalar bleed subtraction) ────────────────────
            // Scalar subtraction (micLevel × coupling) is unreliable because the mic
            // capture callback and loopback callback run on different threads with
            // different buffer timing. A gate is simpler and 100% effective:
            // if the agent mic is active, the VB-Cable loopback is mostly mic audio → zero RED.
            if (_micLevel > MicGateThreshold)
            {
                _micGateHoldTicks = MicGateHoldTickCount; // reset hold
                _customerVoiceLevel = 0f;
                return;
            }
            if (_micGateHoldTicks > 0)
            {
                _micGateHoldTicks--;
                _customerVoiceLevel = 0f;
                return;
            }

            float level = DecodeLoopbackPeak(e.Buffer, e.BytesRecorded);
            PushCustomerVoicePeak(SuppressBridgePlaybackFromRed(level));
        }

        private void LoopbackDefault_DataAvailable_PushRed(object sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded < 4) return;
            if ((DateTime.UtcNow - _loopbackStartTime).TotalMilliseconds < LoopbackWarmupMs) return;

            // During bridge playback the headset loopback carries script audio from waveAgentOut.
            // Passing that through SuppressBridgePlaybackFromRed is imprecise — envelope lag causes
            // residual bleed on the RED (customer voice) meter while scripts play.
            // Suppress entirely: the agent is listening to a script; customer-voice RED is not
            // meaningful during playback. Mirrors the same guard on LoopbackCable.
            if (LocalBridgeServer.Instance.IsPlaying) return;

            // No mic gate here: the headset speaker loopback carries customer voice, not mic audio.
            // Softphone echo cancellation prevents agent mic from bleeding into the speaker path.
            // Hard-zeroing RED on every agent utterance caused choppy, non-realtime animation.
            float level = DecodeLoopbackPeak(e.Buffer, e.BytesRecorded);
            PushCustomerVoicePeak(SuppressBridgePlaybackFromRed(level));
        }

        /// <summary>
        /// Windows Communications default (browser VoIP / Hands-Free). Same RED rules as Multimedia loopback.
        /// Suppressed entirely during bridge playback — this endpoint often shares hardware with the agent
        /// headset path, making envelope subtraction unreliable and causing RED bleed during scripts.
        /// </summary>
        private void LoopbackCommunications_DataAvailable_PushRed(object sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded < 4) return;
            if ((DateTime.UtcNow - _loopbackStartTime).TotalMilliseconds < LoopbackWarmupMs) return;

            // Guard matches LoopbackCable and LoopbackDefault: zero RED during playback.
            // Channel bleed fix: script audio on the Communications endpoint would otherwise
            // push _customerVoiceLevel via imprecise envelope subtraction.
            if (LocalBridgeServer.Instance.IsPlaying) return;

            // No mic gate here: same reason as LoopbackDefault — softphone echo cancellation
            // keeps agent mic out of the speaker loopback. Gate was causing hard drops that made
            // RED choppy. Track audio directly for smooth, realtime customer voice animation.
            float level = DecodeLoopbackPeak(e.Buffer, e.BytesRecorded);
            PushCustomerVoicePeak(SuppressBridgePlaybackFromRed(level));
        }

        /// <summary>CUSTOMER VOICE volume affects Windows master volume on the agent headset render device.</summary>
        private void ApplyCustomerVoiceListenEndpointVolume()
        {
            if (_activeSpeakerDevice == null) return;
            try
            {
                _activeSpeakerDevice.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Min(1f, DbToLinear(_dbCustomerVoice));
            }
            catch (Exception ex)
            {
                Log.Warn($"[Audio] Could not set customer-voice listen level on headset: {ex.Message}");
            }
            // §Giff 12-06: the red knob must not move the blue recordings — tell the bridge the headset's real master.
            try { LocalBridgeServer.Instance.SetHeadsetMasterLevel(_activeSpeakerDevice.AudioEndpointVolume.MasterVolumeLevelScalar); } catch { }
        }

        // ── Device population ─────────────────────────────────────────────────
        private void PopulateDevices()
        {
            try
            {
                var caps = _deviceEnum.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                foreach (var d in caps) _cboMic.Items.Add(d.FriendlyName);
                if (_cboMic.Items.Count > 0)
                {
                    int idx = _cboMic.Items.IndexOf(AppSettings.Instance.MicDevice);
                    _cboMic.SelectedIndex = idx >= 0 ? idx : 0;
                    _cboMic.BackColor = ONE_BLUE_SEL;
                    _cboMic.ForeColor = Color.White;
                }
                var rends = _deviceEnum.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
                foreach (var d in rends) _cboHeadset.Items.Add(d.FriendlyName);
                if (_cboHeadset.Items.Count > 0)
                {
                    int idx = _cboHeadset.Items.IndexOf(AppSettings.Instance.HeadsetDevice);
                    _cboHeadset.SelectedIndex = idx >= 0 ? idx : 0;
                    _cboHeadset.BackColor = ONE_BLUE_SEL;
                    _cboHeadset.ForeColor = Color.White;

                    int selIdx = _cboHeadset.SelectedIndex;
                    if (selIdx >= 0 && selIdx < rends.Count)
                    {
                        _activeSpeakerDevice = rends[selIdx];
                        int waveOutNum = FindWaveOutDeviceNumber(rends[selIdx].FriendlyName);
                        LocalBridgeServer.Instance.SetOutputDevice(waveOutNum);
                        LocalBridgeServer.Instance.SetAgentRenderDevice(_activeSpeakerDevice);
                        ApplyCustomerVoiceListenEndpointVolume();
                        Log.Info($"[Audio] Initial speaker: {rends[selIdx].FriendlyName} → WaveOut #{waveOutNum}");
                        try
                        {
                            int savedPct = AppSettings.Instance.SpeakerSystemVolume;
                            _customerVoiceVolume = DbToLinear(_dbCustomerVoice);
                            if (_trkSpeakerVol != null) { _trkSpeakerVol.Value = savedPct; if (_lblSpeakerVol != null) _lblSpeakerVol.Text = $"{savedPct}%"; }
                        }
                        catch { }
                    }
                }
                foreach (var d in rends)
                    Log.Info($"[Audio] Render Device: '{d.FriendlyName}' | State: {d.State} | ID: {d.ID}");

                // BUG FIX: Tightened VB-Cable detection.
                // Previously matched "Virtual" and "Line " which could pick up unrelated devices
                // (e.g. "Virtual Surround Sound", "Line In") and route customer audio to the wrong output.
                // Now only matches the actual VB-Audio Virtual Cable product name patterns.
                _activeVBCableDevice = rends.FirstOrDefault(d =>
                    d.FriendlyName.IndexOf("CABLE Input",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                    d.FriendlyName.IndexOf("CABLE Output", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    d.FriendlyName.IndexOf("VB-Audio",     StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (d.FriendlyName.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     d.FriendlyName.IndexOf("VB",    StringComparison.OrdinalIgnoreCase) >= 0));
                // Fallback: if strict match fails, try broader CABLE match (catches older VB-Cable installs)
                if (_activeVBCableDevice == null)
                {
                    _activeVBCableDevice = rends.FirstOrDefault(d =>
                        d.FriendlyName.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (_activeVBCableDevice != null)
                        Log.Warn($"[Audio] VB-Cable found via broad CABLE match: '{_activeVBCableDevice.FriendlyName}' — verify this is VB-Audio Virtual Cable");
                }

                if (_activeVBCableDevice != null)
                {
                    Log.Info($"[Audio] VB-Cable: '{_activeVBCableDevice.FriendlyName}'");
                    int cableNum = FindWaveOutDeviceNumber(_activeVBCableDevice.FriendlyName);
                    LocalBridgeServer.Instance.SetCableDevice(cableNum);
                }
                else
                {
                    Log.Info("[Audio] No VB-Cable found.");
                }

                _cboHeadset.SelectedIndexChanged += (s2, e2) =>
                {
                    _cboHeadset.BackColor = ONE_BLUE_SEL;
                    _cboHeadset.ForeColor = Color.White;
                    int si = _cboHeadset.SelectedIndex;
                    if (si >= 0 && si < rends.Count)
                    {
                        _activeSpeakerDevice = rends[si];
                        AppSettings.Instance.HeadsetDevice = _cboHeadset.Text;
                        AppSettings.Instance.Save();
                        int waveOutNum = FindWaveOutDeviceNumber(rends[si].FriendlyName);
                        LocalBridgeServer.Instance.SetOutputDevice(waveOutNum);
                        LocalBridgeServer.Instance.SetAgentRenderDevice(_activeSpeakerDevice);
                        ApplyCustomerVoiceListenEndpointVolume();
                        Log.Info($"[Audio] Speaker changed: {rends[si].FriendlyName} → WaveOut #{waveOutNum}");
                        try
                        {
                            float cur = _activeSpeakerDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                            int pct = (int)(cur * 100);
                            if (_trkSpeakerVol != null) { _trkSpeakerVol.Value = pct; if (_lblSpeakerVol != null) _lblSpeakerVol.Text = $"{pct}%"; }
                        }
                        catch { }
                    }
                };
            }
            catch (Exception ex) { Log.Warn($"[Audio] Device enum: {ex.Message}"); }
        }

        private int FindWaveOutDeviceNumber(string targetDeviceName)
        {
            if (string.IsNullOrEmpty(targetDeviceName)) return -1;
            string target = targetDeviceName.ToLower().Trim();
            Log.Info($"[Audio] Finding WaveOut match for '{targetDeviceName}'");
            int count = WaveOut.DeviceCount;
            int bestIdx = -1;
            int bestScore = 0;
            for (int i = 0; i < count; i++)
            {
                var capabilities = WaveOut.GetCapabilities(i);
                string prod = capabilities.ProductName.ToLower().Trim();
                if (target.Contains(prod) || prod.Contains(target))
                {
                    Log.Info($"[Audio] WaveOut #{i}: MATCH");
                    return i;
                }
                string targetAlpha = new string(target.Where(char.IsLetterOrDigit).ToArray());
                string prodAlpha   = new string(prod.Where(char.IsLetterOrDigit).ToArray());
                bool alphaMatch    = targetAlpha.StartsWith(prodAlpha) || prodAlpha.StartsWith(targetAlpha);
                int alphaScore     = alphaMatch ? Math.Min(targetAlpha.Length, prodAlpha.Length) : 0;
                char[] sep         = new char[] { ' ', '(', ')', '-', '/', '[', ']', ',', '.' };
                string[] prodWords   = prod.Split(sep,   StringSplitOptions.RemoveEmptyEntries);
                string[] targetWords = target.Split(sep, StringSplitOptions.RemoveEmptyEntries);
                int wordMatches = 0;
                foreach (var pw in prodWords)
                {
                    if (pw.Length < 3) { if (targetWords.Contains(pw)) wordMatches++; continue; }
                    if (targetWords.Any(tw => tw.StartsWith(pw) || pw.StartsWith(tw))) wordMatches++;
                }
                int wordScore    = wordMatches * 5;
                int currentScore = Math.Max(alphaScore, wordScore);
                if (currentScore > bestScore) { bestScore = currentScore; bestIdx = i; }
            }
            if (bestIdx >= 0 && bestScore >= 5) return bestIdx;
            Log.Warn($"[Audio] No WaveOut match for '{targetDeviceName}'");
            return -1;
        }

        // ── Script playback meters (ScriptsForm) ──────────────────────────────
        // Dedicated AudioService channels avoid feeding live VoIP AudioIntensityChanged into these rings.
        private void OnScriptPlaybackToCustomerLevel(object sender, AudioIntensityEventArgs e)
        {
            if (IsDisposed) return;
            float peaked = Math.Min(1f, e.Intensity / 100f * 0.95f) * 0.85f;
            void tick()
            {
                if (IsDisposed) return;
                if (peaked > _agentScriptLevel) _agentScriptLevel = peaked;
                _agentScriptMeter?.Invalidate();
            }
            if (InvokeRequired) BeginInvoke((Action)tick); else tick();
        }

        private void OnScriptPlaybackAgentHeadsetLevel(object sender, AudioIntensityEventArgs e)
        {
            if (IsDisposed) return;
            float peaked = Math.Min(1f, e.Intensity / 100f * 0.95f) * 0.85f;
            void tick()
            {
                if (IsDisposed) return;
                if (peaked > _customerScriptLevel) _customerScriptLevel = peaked;
                _customerScriptMeter?.Invalidate();
            }
            if (InvokeRequired) BeginInvoke((Action)tick); else tick();
        }

        // ── Local Bridge Server ───────────────────────────────────────────────
        private void StartBridgeServer()
        {
            var bridge = LocalBridgeServer.Instance;
            Log.Info("[Bridge→UI] Script meters: bridge channel 'agent'(headset)→BLUE left ring; 'customer'(VB-Cable)→GREEN right. WhatsApp/discord/etc. must use 'CABLE Output' / VB-Audio as mic for callers to hear script audio. Dial arcs cap at slider %.");
            bridge.OnPlaybackLevel += (level, channel) =>
            {
                if (this.IsDisposed) return;
                const float smoothK = 0.65f;  // Increased for faster real-time tracking (was 0.24)
                                               // 0.44 was too sluggish, causing the BLUE agent ring to appear flat
                                               // during playback. 0.72 gives visible real-time tracking.
                Action update = () =>
                {
                    // Bridge: "agent" = headset playback; "customer" = VB-Cable toward caller.
                    // Left (BLUE) = _customerScriptLevel; right (GREEN) = _agentScriptLevel.
                    if (channel == "agent")
                    {
                        float t = level * 1.85f; // Heavily boosted for visibility at low volume (Scott request)
                        _customerScriptLevel = _customerScriptLevel * (1f - smoothK) + t * smoothK;
                        _customerScriptMeter?.Invalidate();
                    }
                    else
                    {
                        // Match BLUE boost so GREEN (customer/VB-Cable) meter tracks perceived headset energy (~same as agent ear).
                        float t = level * 1.85f;
                        _agentScriptLevel = _agentScriptLevel * (1f - smoothK) + t * smoothK;
                        _agentScriptMeter?.Invalidate();
                    }
                    _bridgePlaybackEnvelope = Math.Max(_customerScriptLevel, _agentScriptLevel);
                    float boosted = level * 1.85f;
                    if (boosted > _bridgePlaybackSessionPeak)
                        _bridgePlaybackSessionPeak = boosted;

                    if (_bridgeUiDiagSw.ElapsedMilliseconds >= 500)
                    {
                        _bridgeUiDiagSw.Restart();
                        int capBlue  = GetVolumePercent("agentScript_left");
                        int capGreen = GetVolumePercent("agentScript");
                        Log.Info($"[Bridge→UI] rx ch={channel} rawLvl={level:F3} → BLUE(left)_lvl={_customerScriptLevel:F3} cap={capBlue}% GREEN(right)_lvl={_agentScriptLevel:F3} cap={capGreen}% RED(loopback)={_customerVoiceLevel:F3} panelNull BLUE={_customerScriptMeter == null} GREEN={_agentScriptMeter == null} bridgePlaying={LocalBridgeServer.Instance.IsPlaying}");
                    }
                };
                if (this.InvokeRequired) this.BeginInvoke(update); else update();
            };
            bridge.OnPlaybackStarted += () =>
            {
                if (this.IsDisposed) return;
                _isCallActive = true; // guard window-restore from restarting loopback mid-playback
                Action mutePassThrough = () =>
                {
                    StopMicPassThrough();
                    _customerVoiceLevel = 0f;
                    _customerVoiceMeter?.Invalidate();
                    _myMicMeterLeft?.Invalidate(); // violet shows 0 while customer path is muted
                    _bridgePlaybackSessionPeak = 0.052f; // seed bleed reference so first syllable does not under-subtract RED
                    Log.Info("[PassThrough] Hard-muted while recording is playing.");
                };
                if (this.InvokeRequired) this.BeginInvoke(mutePassThrough); else mutePassThrough();
            };
            bridge.OnPlaybackStopped += () =>
            {
                if (this.IsDisposed) return;
                _isCallActive = false; // release guard so window-restore can restart loopback normally
                Action reset = () =>
                {
                    _agentScriptLevel    = 0f;
                    _customerScriptLevel = 0f;
                    _bridgePlaybackEnvelope = 0f;
                    _bridgePlaybackSessionPeak = 0f;
                    _agentScriptMeter?.Invalidate();
                    _customerScriptMeter?.Invalidate();
                    if (_activeMicDevice != null)
                    {
                        StopMicPassThrough();
                        StartMicPassThrough(_activeMicDevice.FriendlyName);
                        _myMicMeterLeft?.Invalidate();
                        Log.Info("[PassThrough] Restarted after recording stopped.");
                    }
                };
                if (this.InvokeRequired) this.BeginInvoke(reset); else reset();
            };

            // Start the bridge at exactly what the knobs show (same mapping the knob clicks use).
            int savedAgent    = DbToPercent(_dbCustomerScript);
            int savedCustomer = DbToPercent(_dbAgentScript);
            bridge.SetInitialVolume("agent",    savedAgent);
            bridge.SetInitialVolume("customer", savedCustomer);
            Log.Info($"[Audio] Initial volumes: agent={savedAgent}% customer={savedCustomer}%");
            bridge.Start();
        }

        // ── Heartbeat / License ───────────────────────────────────────────────
        private const string OWNER_UUID = "4C4C4544-0058-3510-8043-B5C04F595733";
        private async void StartHeartbeat()
        {
            string machineId = MachineId.Get();
            if (string.Equals(machineId, OWNER_UUID, StringComparison.OrdinalIgnoreCase))
            {
                if (_lblAgentName != null) _lblAgentName.Text = "Agent: Owner";
                Log.Info("[License] Owner machine — bypassed.");
                return;
            }
            string key = AppSettings.Instance.LicenseKey;
            if (string.IsNullOrEmpty(key)) return;
            bool ok = await HeartbeatService.Instance.DesktopLoginAsync(key, machineId);
            if (ok)
            {
                string name = HeartbeatService.Instance.AgentName;
                if (!string.IsNullOrEmpty(name))
                {
                    AppSettings.Instance.AgentName = name;
                    AppSettings.Instance.Save();
                    if (_lblAgentName != null) _lblAgentName.Text = "Agent: " + name;
                }
                HeartbeatService.Instance.Start();
            }
            HeartbeatService.Instance.LicenseInvalid += (s, e) =>
            {
                this.Invoke((Action)(() =>
                {
                    MessageBox.Show(e.Reason + "\n\nPlease visit onevoicesolution.com to renew.",
                        "License Invalid", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    Application.Exit();
                }));
            };
            HeartbeatService.Instance.SeatLimitExceeded += (s, e) =>
            {
                this.Invoke((Action)(() =>
                {
                    MessageBox.Show(
                        $"Your license allows {e.PurchasedSeats} concurrent seat(s), " +
                        $"but {e.ActiveSeats} are currently active.\n\n" +
                        "Please close ONE Voice on another machine or upgrade your plan.",
                        "Seat Limit Exceeded", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }));
            };
        }

        // ── Settings ──────────────────────────────────────────────────────────
        private void LoadSettings()
        {
            var s = AppSettings.Instance;
            // Restore dB values from saved volume percentages
            int micPct     = Math.Max(1, Math.Min(200, s.MicSystemVolume));
            int spkPct     = Math.Max(1, Math.Min(200, s.SpeakerSystemVolume));
            int agentPct   = Math.Max(1, (int)(s.GetVolume("agentScript",    0.90f) * 100));
            int custPct    = Math.Max(1, (int)(s.GetVolume("customerScript", 0.85f) * 100));
            _dbAgentVoice      = ClampDb(s.AgentVoiceDb     ?? LinearToDb(micPct   / 100f));
            _dbCustomerVoice   = ClampDb(s.CustomerVoiceDb  ?? LinearToDb(spkPct   / 100f));
            _dbCustomerScript  = ClampDb(s.CustomerScriptDb ?? LinearToDb(agentPct / 100f));
            _dbAgentScript     = ClampDb(s.AgentScriptDb    ?? LinearToDb(custPct  / 100f));

            // §Giff 12-06 one-time: recordings no longer get turned down by the red knob, so lower the blue knob by what
            // the red knob was taking off — the recordings sound exactly as loud as before the update.
            if (s.BlueIndependentMigrated != true)
            {
                float master = Math.Min(1f, DbToLinear(_dbCustomerVoice));
                if (master < 0.99f)
                {
                    double newPct = DbToPercent(_dbCustomerScript) * Math.Pow(master, 1.0 / 1.45);
                    _dbCustomerScript = ClampDb((int)Math.Round(newPct * 26.0 / 100.0 - 20.0));
                    s.CustomerScriptDb = _dbCustomerScript;
                }
                s.BlueIndependentMigrated = true;
                try { s.Save(); } catch { }
            }
        }

        private static int ClampDb(int db) => Math.Max(-20, Math.Min(6, db));

        private static int LinearToDb(float linear)
        {
            if (linear <= 0.001f) return -20;
            int db = (int)Math.Round(20.0 * Math.Log10(linear));
            return Math.Max(-20, Math.Min(6, db));
        }

        // ── Logo ──────────────────────────────────────────────────────────────
        private void LoadLogo()
        {
            string agencyLogo = AppSettings.Instance.AgencyLogoPath;
            string oneLogo    = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "logo.png");
            
            // Fallback for debug mode if not copied to output directory
            if (!File.Exists(oneLogo)) {
                oneLogo = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "res", "logo.png");
            }

            string logoPath   = (!string.IsNullOrEmpty(agencyLogo) && File.Exists(agencyLogo))
                ? agencyLogo : oneLogo;
                
            if (File.Exists(logoPath) && _logoBox != null)
                _logoBox.Image = Image.FromFile(logoPath);
        }

        // ── Drag support ──────────────────────────────────────────────────────
        private void AttachDrag(Control c)
        {
            c.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(this.Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
                }
            };
        }

        // ── Helpers ───────────────────────────────────────────────────────────
        private static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, radius * 2, radius * 2, 180, 90);
            path.AddArc(r.Right - radius * 2, r.Y, radius * 2, radius * 2, 270, 90);
            path.AddArc(r.Right - radius * 2, r.Bottom - radius * 2, radius * 2, radius * 2, 0, 90);
            path.AddArc(r.X, r.Bottom - radius * 2, radius * 2, radius * 2, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ── Form close ────────────────────────────────────────────────────────
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            AudioService.Instance.ScriptPlaybackToCustomerLevelChanged -= OnScriptPlaybackToCustomerLevel;
            AudioService.Instance.ScriptPlaybackAgentHeadsetLevelChanged -= OnScriptPlaybackAgentHeadsetLevel;
            HeartbeatService.Instance.Stop();
            LocalBridgeServer.Instance.Stop();
            _meterTimer?.Stop();
            _micCapture?.StopRecording();
            _micCapture?.Dispose();
            try { _micPassWaveIn?.StopRecording(); } catch { }
            try { _micPassWaveIn?.Dispose(); }       catch { }
            try { _micPassWaveOut?.Stop(); }    catch { }
            try { _micPassWaveOut?.Dispose(); } catch { }
            try { _loopbackCapture?.StopRecording(); } catch { }
            try { _loopbackCapture?.Dispose(); } catch { }
            try { _loopbackDefaultCapture?.StopRecording(); } catch { }
            try { _loopbackDefaultCapture?.Dispose(); } catch { }
            try { _loopbackCommunicationsCapture?.StopRecording(); } catch { }
            try { _loopbackCommunicationsCapture?.Dispose(); } catch { }
            _trayIcon?.Dispose();
            base.OnFormClosing(e);
        }
    }
}
