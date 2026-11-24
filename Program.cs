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
        static readonly string[] DefaultChromiumArgs = { "--in-process-gpu", "--js-flags=--optimize-for-size" };

        static readonly Color Bg = Color.FromArgb(3, 3, 3);

        readonly WebView2 web = new WebView2 { Dock = DockStyle.Fill };
        readonly NotifyIcon tray = new NotifyIcon();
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
            Controls.Add(web);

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
                UpdateMemoryTarget();
            };

            ListenForActivation();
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

                StartPosition = FormStartPosition.Manual;
                Bounds = r;
                if (p.Length > 4 && p[4] == "1") WindowState = FormWindowState.Maximized;
            }
            catch { }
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

        static GraphicsPath RoundRect(Rectangle r, int radius)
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
        static readonly string IconFont =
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
