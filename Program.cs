using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace OpenLiteMusic
{
    static class Program
    {
        public const string AppName = "OpenLite Music";
        const string MutexName = "OpenLiteMusic_SingleInstance";
        const string ActivateEventName = "OpenLiteMusic_Activate";
        const string RestartedArg = "--restarted";

        // Signalled by a second launch so the running instance brings its window to the front.
        public static EventWaitHandle ActivateEvent;

        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int processId);

        [STAThread]
        static void Main(string[] args)
        {
            bool restarted = args.Contains(RestartedArg);
            using (var mutex = new Mutex(false, MutexName))
            {
                // After a restart, wait for the previous instance to finish exiting.
                if (!TryAcquire(mutex, restarted ? 10000 : 0))
                {
                    AllowSetForegroundWindow(-1); // ASFW_ANY: let the running instance take focus
                    try
                    {
                        using (var evt = EventWaitHandle.OpenExisting(ActivateEventName)) evt.Set();
                    }
                    catch { }
                    return;
                }

                try
                {
                    ActivateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new MainForm());
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
            Environment.Exit(0); // make sure the process ends when the window closes
        }

        static bool TryAcquire(Mutex mutex, int timeoutMs)
        {
            try { return mutex.WaitOne(timeoutMs); }
            catch (AbandonedMutexException) { return true; } // previous instance crashed; we own it now
        }

        // Chromium flags passed on the command line are forwarded to WebView2, for testing,
        // e.g. --remote-debugging-port=9333.
        // --olm-defaults-off runs without the app's default flags (to measure against stock Chromium).
        const string DefaultsOffArg = "--olm-defaults-off";

        public static bool DefaultsOff => Environment.GetCommandLineArgs().Contains(DefaultsOffArg);

        public static string[] ChromiumArgs() =>
            Environment.GetCommandLineArgs().Skip(1)
                .Where(a => a.StartsWith("--") && a != RestartedArg && a != DefaultsOffArg).ToArray();

        // Start a fresh instance and close this one (used when the browser process dies).
        public static void Restart()
        {
            try
            {
                var keep = DefaultsOff ? new[] { DefaultsOffArg } : new string[0];
                string args = string.Join(" ", ChromiumArgs().Concat(keep).Concat(new[] { RestartedArg }));
                Process.Start(Application.ExecutablePath, args);
            }
            catch { }
            Application.Exit();
        }
    }

    // UI text. Follows the Windows display language, falls back to English.
    // To add a language, copy the "en" block, change the key to the two-letter code and translate.
    static class Strings
    {
        static readonly Dictionary<string, Dictionary<string, string>> Table =
            new Dictionary<string, Dictionary<string, string>>
            {
                ["en"] = new Dictionary<string, string>
                {
                    ["Open"] = "Open",
                    ["PlayPause"] = "Play / Pause",
                    ["Next"] = "Next",
                    ["Previous"] = "Previous",
                    ["Exit"] = "Exit",
                    ["Back"] = "Back",
                    ["Reload"] = "Reload",
                    ["CopyLink"] = "Copy link",
                    ["LinkCopied"] = "Link copied",
                    ["RuntimeMissing"] =
                        "OpenLite Music needs the Microsoft Edge WebView2 Runtime, which was not found on this PC.\n\n" +
                        "Open the download page now?",
                    ["InitFailed"] = "OpenLite Music could not start the web engine (WebView2).",
                    ["BrowserCrashed"] = "The web engine stopped unexpectedly.\n\nRestart OpenLite Music?",
                },
                ["pt"] = new Dictionary<string, string>
                {
                    ["Open"] = "Abrir",
                    ["PlayPause"] = "Play / Pause",
                    ["Next"] = "Próxima",
                    ["Previous"] = "Anterior",
                    ["Exit"] = "Sair",
                    ["Back"] = "Voltar",
                    ["Reload"] = "Recarregar",
                    ["CopyLink"] = "Copiar link",
                    ["LinkCopied"] = "Link copiado",
                    ["RuntimeMissing"] =
                        "O OpenLite Music precisa do Microsoft Edge WebView2 Runtime, que não foi encontrado neste PC.\n\n" +
                        "Abrir a página de download agora?",
                    ["InitFailed"] = "O OpenLite Music não conseguiu iniciar o motor web (WebView2).",
                    ["BrowserCrashed"] = "O motor web parou inesperadamente.\n\nReiniciar o OpenLite Music?",
                },
            };

        static readonly Dictionary<string, string> Current =
            Table.TryGetValue(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, out var t) ? t : Table["en"];

        public static string Get(string key) =>
            Current.TryGetValue(key, out var v) ? v : Table["en"][key];
    }

    sealed class MainForm : Form
    {
        const string Url = "https://music.youtube.com";
        const string WebView2DownloadPage = "https://developer.microsoft.com/microsoft-edge/webview2/";

        // Chromium flags chosen by measurement (window open and minimized, two passes each):
        // about 31% less committed memory open and 25% minimized,
        // with no change in CPU, startup or restore time. The GPU runs inside the browser
        // process instead of its own, and V8 favours memory over peak speed.
        // --disable-gpu saved a little more memory but used ~15x more CPU playing music videos
        // (software video decoding), so it was not adopted.
        // Turning off background throttling was tested too: ~28% more CPU while minimized, no gain.
        // --in-process-gpu was dropped: with the GPU inside the browser process the page went
        // white for most frames while resizing the window (31 of 60 frames in a drag test, 0 without it).
        static readonly string[] DefaultChromiumArgs = { "--js-flags=--optimize-for-size" };

        static readonly Color Bg = Color.FromArgb(3, 3, 3);

        readonly WebView2 web = new WebView2 { Dock = DockStyle.Fill };
        readonly NotifyIcon tray = new NotifyIcon();
        readonly TitleBar titleBar = new TitleBar { BackColor = Bg, Text = Program.AppName };
        readonly ToolTip tips = new ToolTip();
        NavButton backButton, reloadButton, copyButton;
        readonly string dataDir = DataDir();
        string StateFile => Path.Combine(dataDir, "window.txt");
        FormWindowState lastVisibleState = FormWindowState.Normal;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19; // older Win10
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        const int DWMWA_BORDER_COLOR = 34;               // Win11
        const int DWMWA_CAPTION_COLOR = 35;              // Win11
        const int DWMWA_TEXT_COLOR = 36;                 // Win11

        public MainForm()
        {
            Text = Program.AppName;
            Size = new Size(1200, 800);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg;
            Icon = LoadAppIcon();
            LoadWindowState();

            web.DefaultBackgroundColor = Bg; // avoid white flash
            // While resizing, the host control shows before the page catches up: keep it dark
            // too (default is the light system color).
            web.BackColor = Bg;
            Controls.Add(web);
            BuildNavBar();
            Controls.Add(titleBar); // added after the WebView so it docks first (top), web fills the rest
            Activated += (s, e) => titleBar.Active = true;
            Deactivate += (s, e) => titleBar.Active = false;

            var menu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                Font = new Font("Segoe UI", 9.5f),
                ShowImageMargin = true,
                Padding = new Padding(0, 4, 0, 4),
            };
            AddMenuItem(menu, "", Strings.Get("Open"), RestoreWindow);
            AddMenuItem(menu, "", Strings.Get("PlayPause"), () => Press("#play-pause-button"));
            AddMenuItem(menu, "", Strings.Get("Next"), () => Press(".next-button"));
            AddMenuItem(menu, "", Strings.Get("Previous"), () => Press(".previous-button"));
            menu.Items.Add(new ToolStripSeparator());
            AddMenuItem(menu, "", Strings.Get("Exit"), Close);
            menu.HandleCreated += (s, e) => StylePopup(menu.Handle);

            tray.Icon = Icon;
            tray.Text = Program.AppName;
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.MouseClick += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                if (WindowState == FormWindowState.Minimized) RestoreWindow();
                else WindowState = FormWindowState.Minimized;
            };

            Load += async (s, e) => await StartAsync();

            // When minimized, ask Chromium to trim caches and run GC (audio keeps playing).
            // Back to normal when restored.
            Resize += (s, e) =>
            {
                if (WindowState != FormWindowState.Minimized) lastVisibleState = WindowState;
                titleBar.Maximized = WindowState == FormWindowState.Maximized;
                UpdateMemoryTarget();
            };

            ListenForActivation();
        }

        // Navigation in the title bar: back, reload and copy link (the URL itself is never shown or editable).
        void BuildNavBar()
        {
            backButton = new NavButton("") { Enabled = false };
            reloadButton = new NavButton("") { Enabled = false };
            copyButton = new NavButton("") { Enabled = false };
            tips.SetToolTip(backButton, Strings.Get("Back"));
            tips.SetToolTip(reloadButton, Strings.Get("Reload"));
            tips.SetToolTip(copyButton, Strings.Get("CopyLink"));

            backButton.Click += (s, e) => { var c = web.CoreWebView2; if (c != null && c.CanGoBack) c.GoBack(); };
            reloadButton.Click += (s, e) => web.CoreWebView2?.Reload();
            copyButton.Click += (s, e) => CopyLink();

            // Layout: [icon] [back] [reload] title ........ [copy link] | [min] [max] [close]
            titleBar.AppIcon = new Icon(Icon, 16, 16).ToBitmap();
            int x = titleBar.IconBounds.Right + 8;
            foreach (var b in new[] { backButton, reloadButton })
            {
                b.Location = new Point(x, (titleBar.Height - b.Height) / 2);
                titleBar.Controls.Add(b);
                x += b.Width;
            }
            titleBar.TitleX = x + 10;
            titleBar.RightAction = copyButton;
        }

        readonly System.Windows.Forms.Timer copiedTimer = new System.Windows.Forms.Timer { Interval = 1500 };

        void CopyLink()
        {
            string url = web.CoreWebView2?.Source;
            if (string.IsNullOrEmpty(url)) return;
            try { Clipboard.SetText(url); }
            catch { return; } // clipboard busy
            // Brief confirmation: check mark instead of the link icon.
            copyButton.Glyph = "";
            tips.SetToolTip(copyButton, Strings.Get("LinkCopied"));
            copiedTimer.Stop();
            copiedTimer.Tick -= ResetCopyButton;
            copiedTimer.Tick += ResetCopyButton;
            copiedTimer.Start();
        }

        void ResetCopyButton(object sender, EventArgs e)
        {
            copiedTimer.Stop();
            copyButton.Glyph = "";
            tips.SetToolTip(copyButton, Strings.Get("CopyLink"));
        }

        // A second launch of the app signals this event: bring the existing window forward.
        void ListenForActivation()
        {
            var evt = Program.ActivateEvent;
            if (evt == null) return;
            var thread = new Thread(() =>
            {
                while (evt.WaitOne())
                {
                    if (IsDisposed) return;
                    try { BeginInvoke((Action)RestoreWindow); }
                    catch { /* handle not created yet or closing */ }
                }
            })
            { IsBackground = true, Name = "ActivationListener" };
            thread.Start();
        }

        static void AddMenuItem(ContextMenuStrip menu, string glyph, string text, Action click)
        {
            menu.Items.Add(new ToolStripMenuItem(text, DarkMenuRenderer.Glyph(glyph), (s, e) => click())
            {
                Padding = new Padding(2, 5, 12, 5),
            });
        }

        // Rounded corners and dark border on the menu (Windows 11).
        static void StylePopup(IntPtr h)
        {
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(h, 33, ref round, 4);
            Color b = DarkMenuRenderer.Border;
            int border = b.R | (b.G << 8) | (b.B << 16);
            DwmSetWindowAttribute(h, DWMWA_BORDER_COLOR, ref border, 4);
        }

        // Icon embedded in the .exe (app.ico, 16..256 px).
        static Icon LoadAppIcon()
        {
            var stream = typeof(MainForm).Assembly.GetManifestResourceStream("OpenLiteMusic.app.ico");
            return stream != null ? new Icon(stream) : SystemIcons.Application;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyTitleBar(Bg);
            // Recalculate the frame so WM_NCCALCSIZE below removes the system caption.
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }

        // ---------- custom title bar ----------
        // The system caption is removed (the frame stays, so snapping, resizing, shadows and
        // animations keep working) and TitleBar is drawn in its place. Hit testing tells Windows
        // where the caption, the top resize edge and the min/max/close buttons are, so dragging,
        // double-click to maximize, the system menu and Win11 snap layouts work as usual.

        const int WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084, WM_NCMOUSEMOVE = 0x00A0,
            WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2, WM_NCLBUTTONDBLCLK = 0x00A3,
            WM_NCMOUSELEAVE = 0x02A2;
        const int HTCLIENT = 1, HTCAPTION = 2, HTSYSMENU = 3, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
        const int SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
        const int SM_CYFRAME = 33, SM_CXPADDEDBORDER = 92;
        const int TopResizeBorder = 5;

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct TRACKMOUSEEVENT { public int cbSize, dwFlags; public IntPtr hwndTrack; public int dwHoverTime; }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, int flags);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);

        int pressedButton; // caption button (HT code) under a left-button press, 0 if none

        const int WM_WINDOWPOSCHANGING = 0x0046, WM_WINDOWPOSCHANGED = 0x0047;
        Size restoreGuard = Size.Empty; // size to keep while WinForms handles a restore
        bool wasNormal = true;

        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy, flags; }

        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_WINDOWPOSCHANGING when restoreGuard != Size.Empty:
                {
                    // WinForms re-applies its saved restore size during a restore, converting it
                    // with the standard caption, which this window does not have (+31 px each time).
                    // Keep the size Windows itself restored.
                    var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
                    if ((wp.flags & SWP_NOSIZE) == 0 && (wp.cx != restoreGuard.Width || wp.cy != restoreGuard.Height))
                    {
                        wp.cx = restoreGuard.Width;
                        wp.cy = restoreGuard.Height;
                        Marshal.StructureToPtr(wp, m.LParam, false);
                    }
                    break;
                }

                case WM_WINDOWPOSCHANGED:
                {
                    bool normal = !IsIconic(Handle) && !IsZoomed(Handle);
                    if (normal && !wasNormal)
                    {
                        // Minimized/maximized -> normal: Windows already placed it correctly.
                        GetWindowRect(Handle, out RECT w);
                        restoreGuard = new Size(w.Right - w.Left, w.Bottom - w.Top);
                        wasNormal = true;
                        try { base.WndProc(ref m); }
                        finally { restoreGuard = Size.Empty; }
                        return;
                    }
                    wasNormal = normal;
                    break;
                }

                case WM_NCCALCSIZE when m.WParam != IntPtr.Zero:
                {
                    // Let Windows compute the normal frame, then give the caption area to the client.
                    var r = Marshal.PtrToStructure<RECT>(m.LParam);
                    int top = r.Top;
                    base.WndProc(ref m);
                    r = Marshal.PtrToStructure<RECT>(m.LParam);
                    // A maximized window hangs over the screen edge by the frame thickness.
                    r.Top = top + (IsZoomed(Handle) ? GetSystemMetrics(SM_CYFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER) : 0);
                    Marshal.StructureToPtr(r, m.LParam, false);
                    m.Result = IntPtr.Zero;
                    return;
                }

                case WM_NCHITTEST:
                    base.WndProc(ref m); // side and bottom borders
                    if ((int)m.Result == HTCLIENT)
                    {
                        long lp = m.LParam.ToInt64();
                        var pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                        m.Result = (IntPtr)HitTest(pt);
                    }
                    return;

                case WM_NCMOUSEMOVE:
                {
                    int hit = (int)m.WParam;
                    titleBar.SetCaptionState(hit, pressedButton);
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = Marshal.SizeOf(typeof(TRACKMOUSEEVENT)),
                        dwFlags = 0x2 | 0x10, // TME_LEAVE | TME_NONCLIENT
                        hwndTrack = Handle,
                    };
                    TrackMouseEvent(ref tme);
                    if (TitleBar.IsCaptionButton(hit)) { m.Result = IntPtr.Zero; return; }
                    break;
                }

                case WM_NCMOUSELEAVE:
                    pressedButton = 0;
                    titleBar.SetCaptionState(0, 0);
                    break;

                case WM_NCLBUTTONDOWN:
                case WM_NCLBUTTONDBLCLK:
                    if (TitleBar.IsCaptionButton((int)m.WParam))
                    {
                        // Handled here: the default handler would draw the old-style buttons.
                        pressedButton = (int)m.WParam;
                        titleBar.SetCaptionState(pressedButton, pressedButton);
                        m.Result = IntPtr.Zero;
                        return;
                    }
                    break;

                case WM_NCLBUTTONUP:
                {
                    int hit = (int)m.WParam, pressed = pressedButton;
                    pressedButton = 0;
                    titleBar.SetCaptionState(hit, 0);
                    if (TitleBar.IsCaptionButton(hit))
                    {
                        if (hit == pressed) CaptionButtonClicked(hit);
                        m.Result = IntPtr.Zero;
                        return;
                    }
                    break;
                }
            }
            base.WndProc(ref m);
        }

        int HitTest(Point p)
        {
            if (p.Y >= titleBar.Height) return HTCLIENT;
            if (WindowState != FormWindowState.Maximized && p.Y < TopResizeBorder)
            {
                if (p.X < TopResizeBorder * 3) return HTTOPLEFT;
                if (p.X >= ClientSize.Width - TopResizeBorder * 3) return HTTOPRIGHT;
                return HTTOP;
            }
            if (titleBar.IconBounds.Contains(p)) return HTSYSMENU; // click: window menu, double-click: close
            int button = titleBar.CaptionButtonAt(p);
            return button != 0 ? button : HTCAPTION;
        }

        void CaptionButtonClicked(int hit)
        {
            switch (hit)
            {
                case TitleBar.HTMINBUTTON: WindowState = FormWindowState.Minimized; break;
                case TitleBar.HTMAXBUTTON:
                    WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                    break;
                case TitleBar.HTCLOSE: Close(); break;
            }
        }

        // Dark title bar using the site color (Win11) or plain dark mode (Win10).
        void ApplyTitleBar(Color c)
        {
            int on = 1;
            if (DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, 4) != 0)
                DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref on, 4);

            int colorref = c.R | (c.G << 8) | (c.B << 16);
            DwmSetWindowAttribute(Handle, DWMWA_CAPTION_COLOR, ref colorref, 4);
            DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref colorref, 4);
            int white = 0x00FFFFFF;
            DwmSetWindowAttribute(Handle, DWMWA_TEXT_COLOR, ref white, 4);
            titleBar.BackColor = c;
        }

        static string DataDir()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(local, "OpenLiteMusic");
            string old = Path.Combine(local, "YTMLite"); // old name: migrate to keep the login
            try { if (!Directory.Exists(dir) && Directory.Exists(old)) Directory.Move(old, dir); } catch { }
            return dir;
        }

        // ---------- startup and failure handling ----------

        async Task StartAsync()
        {
            try
            {
                await InitAsync();
            }
            catch (WebView2RuntimeNotFoundException)
            {
                var answer = MessageBox.Show(this, Strings.Get("RuntimeMissing"), Program.AppName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer == DialogResult.Yes) OpenExternal(new Uri(WebView2DownloadPage));
                BeginInvoke((Action)Close);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, Strings.Get("InitFailed") + "\n\n" + ex.Message, Program.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                BeginInvoke((Action)Close);
            }
        }

        async Task InitAsync()
        {
            string args = string.Join(" ",
                (Program.DefaultsOff ? new string[0] : DefaultChromiumArgs).Concat(Program.ChromiumArgs()));
            var options = new CoreWebView2EnvironmentOptions(args);
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir, options);
            await web.EnsureCoreWebView2Async(env);

            var core = web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;

            core.ProcessFailed += OnProcessFailed;

            reloadButton.Enabled = true;
            copyButton.Enabled = true;
            core.HistoryChanged += (s, e) => backButton.Enabled = core.CanGoBack;

            // Top-level navigations: stay on YouTube/Google over HTTPS, everything else
            // opens in the default browser. (Frames and subresources are not affected.)
            core.NavigationStarting += (s, e) =>
            {
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) { e.Cancel = true; return; }
                if (uri.Scheme == "about") return;
                if (IsAllowedHost(uri.Host))
                {
                    if (uri.Scheme == Uri.UriSchemeHttps) return;
                    if (uri.Scheme == Uri.UriSchemeHttp)
                    {
                        // upgrade to HTTPS
                        e.Cancel = true;
                        core.Navigate(new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri);
                        return;
                    }
                }
                e.Cancel = true;
                OpenExternal(uri);
            };

            // Links that want a new window: same rules, but never open a second app window.
            core.NewWindowRequested += (s, e) =>
            {
                e.Handled = true;
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) return;
                if (IsAllowedHost(uri.Host) && uri.Scheme == Uri.UriSchemeHttps) core.Navigate(uri.AbsoluteUri);
                else OpenExternal(uri);
            };

            // Paint the title bar with the site's theme-color (like the PWA does).
            core.NavigationCompleted += async (s, e) =>
            {
                try
                {
                    string r = await core.ExecuteScriptAsync(
                        "(document.querySelector('meta[name=\"theme-color\"]')||{}).content||''");
                    string hex = r.Trim('"');
                    if (hex.StartsWith("#") && hex.Length == 7)
                        ApplyTitleBar(ColorTranslator.FromHtml(hex));
                }
                catch { }
            };

            // Page title (current song) goes to the tray tooltip.
            core.DocumentTitleChanged += (s, e) =>
            {
                string t = core.DocumentTitle;
                if (string.IsNullOrWhiteSpace(t)) t = Program.AppName;
                tray.Text = t.Length > 63 ? t.Substring(0, 63) : t; // NotifyIcon limit
            };

            core.Navigate(Url);
        }

        void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            switch (e.ProcessFailedKind)
            {
                case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                    // The whole engine is gone; this WebView can't be reused.
                    BeginInvoke((Action)(() =>
                    {
                        var answer = MessageBox.Show(this, Strings.Get("BrowserCrashed"), Program.AppName,
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                        if (answer == DialogResult.Yes) Program.Restart();
                        else Close();
                    }));
                    break;

                case CoreWebView2ProcessFailedKind.RenderProcessExited:
                case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                    // The page crashed or hung: reload it.
                    BeginInvoke((Action)(() => { try { web.CoreWebView2?.Reload(); } catch { } }));
                    break;

                // GPU, utility and iframe processes are restarted by Chromium on its own.
            }
        }

        // ---------- URL policy ----------

        static readonly Regex GoogleCountryDomain =
            new Regex(@"^(www\.|accounts\.)?google\.(com?\.)?[a-z]{2,3}$", RegexOptions.Compiled);

        static bool IsAllowedHost(string host)
        {
            host = host.ToLowerInvariant();
            return IsDomainOrSub(host, "youtube.com")
                || IsDomainOrSub(host, "google.com")
                // Google sign-in passes through country domains, e.g. www.google.com.br/accounts/SetSID
                || GoogleCountryDomain.IsMatch(host);
        }

        // "youtube.com" or "*.youtube.com" -- but not "notyoutube.com".
        static bool IsDomainOrSub(string host, string domain) =>
            host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);

        static void OpenExternal(Uri uri)
        {
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return;
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }

        // ---------- window ----------

        void UpdateMemoryTarget()
        {
            var core = web.CoreWebView2;
            if (core == null) return;
            try
            {
                core.MemoryUsageTargetLevel = WindowState == FormWindowState.Minimized
                    ? CoreWebView2MemoryUsageTargetLevel.Low
                    : CoreWebView2MemoryUsageTargetLevel.Normal;
            }
            catch { /* older WebView2 runtime: ignore */ }
        }

        // X closes the app. Minimize to keep listening.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveWindowState();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosing(e);
        }

        // Save position, size and maximized state: "x,y,width,height,max".
        void SaveWindowState()
        {
            try
            {
                Rectangle r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                bool max = WindowState == FormWindowState.Maximized
                    || (WindowState == FormWindowState.Minimized && lastVisibleState == FormWindowState.Maximized);
                Directory.CreateDirectory(dataDir);
                File.WriteAllText(StateFile, $"{r.X},{r.Y},{r.Width},{r.Height},{(max ? 1 : 0)}");
            }
            catch { }
        }

        void LoadWindowState()
        {
            try
            {
                if (!File.Exists(StateFile)) return;
                string[] p = File.ReadAllText(StateFile).Trim().Split(',');
                var r = new Rectangle(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]), int.Parse(p[3]));
                if (r.Width < 400 || r.Height < 300) return;
                // skip if the window would be off every screen (e.g. monitor unplugged)
                if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(r))) return;
                r = FitToWorkingArea(r);

                StartPosition = FormStartPosition.Manual;
                Bounds = r;
                if (p.Length > 4 && p[4] == "1") WindowState = FormWindowState.Maximized;
            }
            catch { }
        }

        // Keep a restored window inside its monitor's working area (not under the taskbar).
        // The invisible resize borders (left, right, bottom) may hang outside it.
        static Rectangle FitToWorkingArea(Rectangle r)
        {
            Rectangle wa = Screen.FromRectangle(r).WorkingArea;
            int border = GetSystemMetrics(SM_CYFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
            var area = Rectangle.FromLTRB(wa.Left - border, wa.Top, wa.Right + border, wa.Bottom + border);
            r.Width = Math.Min(r.Width, area.Width);
            r.Height = Math.Min(r.Height, area.Height);
            r.X = Math.Max(area.Left, Math.Min(r.X, area.Right - r.Width));
            r.Y = Math.Max(area.Top, Math.Min(r.Y, area.Bottom - r.Height));
            return r;
        }

        void RestoreWindow()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = lastVisibleState;
            Show();
            Activate();
        }

        void Press(string selector)
        {
            web.CoreWebView2?.ExecuteScriptAsync($"document.querySelector('{selector}')?.click()");
        }
    }

    // Title bar: app title plus min/max/close. Mouse input over it goes to the form
    // (HTTRANSPARENT), which reports caption / button areas to Windows.
    sealed class TitleBar : Control
    {
        public const int HTMINBUTTON = 8, HTMAXBUTTON = 9, HTCLOSE = 20;
        readonly NavButton min, max, close;
        bool active = true;

        public TitleBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            // Buttons first: setting Dock/Height below already runs OnLayout.
            min = new NavButton("\uE921") { HitCode = HTMINBUTTON, Width = 46 };
            max = new NavButton("\uE922") { HitCode = HTMAXBUTTON, Width = 46 };
            close = new NavButton("\uE8BB") { HitCode = HTCLOSE, Width = 46 };
            Controls.AddRange(new Control[] { min, max, close });
            Dock = DockStyle.Top;
            Height = 34;
        }

        public int TitleX { get; set; } = 12;

        // App icon at the left, like any Windows title bar.
        public Image AppIcon { get; set; }
        public Rectangle IconBounds => new Rectangle(12, (Height - 16) / 2, 16, 16);

        // A button kept at the right, just before minimize (copy link).
        Control rightAction;
        public Control RightAction
        {
            get => rightAction;
            set { rightAction = value; Controls.Add(value); PerformLayout(); }
        }

        public bool Active
        {
            get => active;
            set { if (active == value) return; active = value; Invalidate(true); }
        }

        public bool Maximized { set => max.Glyph = value ? "\uE923" : "\uE922"; }

        public static bool IsCaptionButton(int hit) => hit == HTMINBUTTON || hit == HTMAXBUTTON || hit == HTCLOSE;

        // p in form client coordinates (the bar sits at 0,0).
        public int CaptionButtonAt(Point p)
        {
            foreach (var b in new[] { min, max, close })
                if (b.Bounds.Contains(p)) return b.HitCode;
            return 0;
        }

        public void SetCaptionState(int hot, int pressed)
        {
            foreach (var b in new[] { min, max, close })
            {
                b.Hot = b.HitCode == hot;
                b.Pressed = b.HitCode == pressed && hot == pressed;
            }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int x = Width;
            foreach (var b in new[] { close, max, min })
            {
                x -= b.Width;
                b.SetBounds(x, 0, b.Width, Height);
            }
            if (rightAction != null)
                rightAction.Location = new Point(x - 8 - rightAction.Width, (Height - rightAction.Height) / 2);
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            if (AppIcon != null)
            {
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                e.Graphics.DrawImage(AppIcon, IconBounds);
            }
            int right = rightAction != null ? rightAction.Left : min.Left;
            var area = new Rectangle(TitleX, 0, Math.Max(0, right - TitleX - 8), Height);
            using (var font = new Font("Segoe UI", 9f))
                TextRenderer.DrawText(e.Graphics, Text, font, area, active ? DarkMenuRenderer.Fore : NavButton.Inactive,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084) { m.Result = (IntPtr)(-1); return; } // WM_NCHITTEST -> HTTRANSPARENT
            base.WndProc(ref m);
        }
    }

    // Flat icon button for the title bar (glyph from the Windows symbol font, hover highlight).
    // With a HitCode it is a min/max/close button: the form drives its state, input passes through.
    sealed class NavButton : Control
    {
        public static readonly Color Inactive = Color.FromArgb(150, 150, 150);
        static readonly Color CloseRed = Color.FromArgb(196, 43, 28);
        string glyph;
        bool hover, down;

        public int HitCode { get; set; }

        public bool Hot
        {
            get => hover;
            set { if (hover == value) return; hover = value; Invalidate(); }
        }

        public bool Pressed
        {
            get => down;
            set { if (down == value) return; down = value; Invalidate(); }
        }

        protected override void WndProc(ref Message m)
        {
            if (HitCode != 0 && m.Msg == 0x0084) { m.Result = (IntPtr)(-1); return; } // HTTRANSPARENT
            base.WndProc(ref m);
        }

        public NavButton(string glyph)
        {
            this.glyph = glyph;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Size = new Size(36, 28);
        }

        public string Glyph
        {
            get => glyph;
            set { glyph = value; Invalidate(); }
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { hover = down = false; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool lit = Enabled && (hover || down);
            bool active = !(Parent is TitleBar tb) || tb.Active;
            Color fore = !Enabled ? Color.FromArgb(100, 100, 100) : (active || lit) ? DarkMenuRenderer.Fore : Inactive;
            if (lit && HitCode == TitleBar.HTCLOSE)
            {
                using (var brush = new SolidBrush(down ? Color.FromArgb(200, CloseRed) : CloseRed))
                    g.FillRectangle(brush, ClientRectangle);
                fore = Color.White;
            }
            else if (lit && HitCode != 0)
            {
                using (var brush = new SolidBrush(Color.FromArgb(down ? 30 : 20, 255, 255, 255)))
                    g.FillRectangle(brush, ClientRectangle);
            }
            else if (lit)
            {
                using (var path = DarkMenuRenderer.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), 4))
                using (var brush = new SolidBrush(Color.FromArgb(down ? 45 : 28, 255, 255, 255)))
                    g.FillPath(brush, path);
            }
            using (var font = new Font(DarkMenuRenderer.IconFont, HitCode != 0 ? 10f : 14f, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(fore))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.DrawString(glyph, font, brush, new RectangleF(0, 0, Width, Height), sf);
            }
        }
    }

    // Dark tray menu in the Windows 11 style.
    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public static readonly Color Back = Color.FromArgb(32, 32, 32);
        public static readonly Color Hover = Color.FromArgb(56, 56, 56);
        public static readonly Color Border = Color.FromArgb(58, 58, 58);
        public static readonly Color Fore = Color.FromArgb(240, 240, 240);

        public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Fore : Color.Gray;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var r = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundRect(r, 4))
            using (var brush = new SolidBrush(Hover))
                e.Graphics.FillPath(brush, path);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Border))
                e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }

        internal static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Icon from Windows' symbol font (Fluent on Win11, MDL2 on Win10).
        internal static readonly string IconFont =
            FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

        public static Bitmap Glyph(string ch)
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp))
            using (var font = new Font(IconFont, 11f, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(Fore))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.DrawString(ch, font, brush, new RectangleF(0, 0, 16, 16), sf);
            }
            return bmp;
        }

        sealed class DarkColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Back;
            public override Color ImageMarginGradientBegin => Back;
            public override Color ImageMarginGradientMiddle => Back;
            public override Color ImageMarginGradientEnd => Back;
            public override Color MenuBorder => Back; // the border comes from Windows (DWM)
            public override Color MenuItemBorder => Hover;
            public override Color MenuItemSelected => Hover;
            public override Color MenuItemSelectedGradientBegin => Hover;
            public override Color MenuItemSelectedGradientEnd => Hover;
            public override Color SeparatorDark => Border;
            public override Color SeparatorLight => Border;
        }
    }
}
