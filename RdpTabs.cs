// RdpTabs - minimal WinForms tabbed RDP client prototype (vault card #397)
// Hosts the OS RDP ActiveX (mstscax.dll) via AxHost + IDispatch late binding.
//
// Hard-won facts (Win11 26200, 2026-12-10):
//  * Legacy "MsRdpClient*" ProgIDs do NOT exist. The control lives in the
//    "MsTscAx.MsTscAx.N" / "MsRDP.MsRDP.N" families.
//  * A CLSID key existing is NOT proof the class can be created: some versions
//    (e.g. MsTscAx.MsTscAx.13, MsRDP.MsRDP.12) fail activation with
//    CLASS_E_CLASSNOTAVAILABLE (0x80040111). So we probe by really creating.
//  * Connect() is silently refused (Connected stays 0, never even 2) when the
//    OCX has no real, non-zero window size yet. Force layout + size first.
//
// No interop assemblies needed: the in-box .NET Framework csc.exe compiles this.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace RdpTabs
{
    internal static class Log
    {
        private static readonly string Path = BuildPath();

        private static string BuildPath()
        {
            // Prefer the exe directory (portable, travels with the install).
            // Elevated installs often leave it writable only for existing files,
            // so probe a real create first and fall back to per-user app data —
            // without the fallback the installed copy logs nowhere at all.
            try
            {
                string p = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rdptabs.log");
                using (File.Open(p, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) return p;
            }
            catch { }
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RdpTabs");
            try { Directory.CreateDirectory(dir); } catch { }
            return System.IO.Path.Combine(dir, "rdptabs.log");
        }

        public static void W(string s)
        {
            try
            {
                File.AppendAllText(Path,
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + Environment.NewLine);
            }
            catch
            {
                // logging must never take the app down
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            // Compiled by the in-box csc without a TargetFrameworkAttribute,
            // so the 4.8 runtime applies 4.0-era defaults: ServicePointManager
            // negotiates only SSL3/TLS1.0 and every HTTPS call to GitHub died
            // with "Could not create SSL/TLS secure channel". Opt in to TLS 1.2.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // UI framework DLLs ship embedded in this exe as managed resources so
            // the released exe stays a single file (the self-update swaps exactly
            // that one file). This hook materializes one on first use; when a plain
            // DLL sits next to the exe (dev tree) the normal probe wins first.
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e)
            {
                try
                {
                    string simple = new AssemblyName(e.Name).Name;
                    using (var rs = Assembly.GetExecutingAssembly().GetManifestResourceStream(simple + ".dll"))
                    {
                        if (rs == null) return null;
                        var buf = new byte[rs.Length];
                        int read = 0;
                        while (read < buf.Length)
                        {
                            int n = rs.Read(buf, read, buf.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        Log.W(simple + " resolved from embedded resource (" + read + " bytes)");
                        return Assembly.Load(buf);
                    }
                }
                catch (Exception ex)
                {
                    Log.W("embedded assembly load failed: " + ex.Message);
                    return null;
                }
            };
            Log.W("==== start ====");
            Log.W("process bits: " + (IntPtr.Size == 8 ? "64-bit" : "32-bit")
                  + "  Is64BitProcess=" + Environment.Is64BitProcess);
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
                {
                    Log.W("ThreadException: " + e.Exception);
                    MessageBox.Show(e.Exception.ToString(), "Unhandled exception",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                };
                Application.Run(new MainForm(args));
            }
            catch (Exception ex)
            {
                // startup crashes used to die silently here — record them
                Log.W("FATAL during startup/shutdown: " + ex);
                MessageBox.Show(ex.ToString(), "RdpTabs startup error",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                throw;
            }
        }
    }

    // AxHost wrapper created from an activation-probed CLSID of the RDP ActiveX
    internal sealed class AxRdpClient : AxHost
    {
        private static string _clsid;

        private static readonly string[] ProgIdCandidates =
        {
            "MsTscAx.MsTscAx.12",
            "MsTscAx.MsTscAx.11",
            "MsTscAx.MsTscAx.10",
            "MsRDP.MsRDP.11",
            "MsRDP.MsRDP.10",
            "MsRDP.MsRDP.9",
            "MsRDP.MsRDP.8"
        };

        public static string SelectedProgId { get; private set; }

        private static string RdpClsid
        {
            get
            {
                if (_clsid == null)
                {
                    var tried = new System.Text.StringBuilder();
                    foreach (var progId in ProgIdCandidates)
                    {
                        string clsid;
                        using (var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(progId + @"\CLSID"))
                        {
                            clsid = k == null ? null : (string)k.GetValue(null);
                        }
                        if (string.IsNullOrEmpty(clsid))
                        {
                            tried.Append(progId).Append("=nokey; ");
                            continue;
                        }
                        try
                        {
                            var t = Type.GetTypeFromCLSID(new Guid(clsid));
                            var probe = Activator.CreateInstance(t);
                            System.Runtime.InteropServices.Marshal.ReleaseComObject(probe);
                            _clsid = clsid;
                            SelectedProgId = progId;
                            Log.W("RDP ActiveX selected: " + progId + " " + clsid);
                            break;
                        }
                        catch (Exception ex)
                        {
                            int hr = ex.InnerException != null ? ex.InnerException.HResult : ex.HResult;
                            tried.Append(progId).Append("=0x").Append(hr.ToString("X8")).Append("; ");
                        }
                    }
                    if (_clsid == null)
                        throw new InvalidOperationException("No activatable RDP ActiveX CLSID. Tried: " + tried);
                }
                return _clsid;
            }
        }

        public AxRdpClient() : base(RdpClsid)
        {
        }

        public object RawOcx
        {
            get { return GetOcx(); }
        }
    }

    // The app's single visual language: white surfaces, near-black ink,
    // hairline dividers and exactly one accent (#0F6CBD, the start page's
    // "+ New" blue) used in solid fills — no gradients anywhere.
    internal static class UiTheme
    {
        public static readonly Color AccentRest = Color.FromArgb(15, 108, 189);
        public static readonly Color AccentHover = Color.FromArgb(27, 123, 209);
        public static readonly Color AccentDown = Color.FromArgb(12, 87, 160);

        public static void AccentState(Krypton.Toolkit.PaletteTriple st, Color back)
        {
            AccentState(st.Back, st.Border, st.Content, back);
        }

        public static void AccentState(Krypton.Toolkit.PaletteTripleRedirect st, Color back)
        {
            AccentState(st.Back, st.Border, st.Content, back);
        }

        public static void AccentState(Krypton.Toolkit.PaletteBack back, Krypton.Toolkit.PaletteBorder border, Krypton.Toolkit.PaletteContent content, Color fill)
        {
            back.ColorStyle = Krypton.Toolkit.PaletteColorStyle.Solid;
            back.Color1 = fill;
            border.ColorStyle = Krypton.Toolkit.PaletteColorStyle.Solid;
            border.Color1 = fill;
            content.ShortText.Color1 = Color.White;
        }
    }

    internal sealed class ConnectForm : Krypton.Toolkit.KryptonForm
    {
        private readonly Krypton.Toolkit.KryptonTextBox _server;
        private readonly Krypton.Toolkit.KryptonTextBox _user;
        private readonly Krypton.Toolkit.KryptonTextBox _password;
        private readonly Krypton.Toolkit.KryptonTextBox _domain;
        private Krypton.Toolkit.KryptonCheckBox _savePwd;
        private Krypton.Toolkit.KryptonComboBox _recent;
        private readonly List<HistoryStore.Entry> _recentEntries = new List<HistoryStore.Entry>();
        private Krypton.Toolkit.KryptonTextBox _port;
        private Krypton.Toolkit.KryptonComboBox _color;
        private Krypton.Toolkit.KryptonCheckBox _cbDrives, _cbClip, _cbPrn;
        private Label _advToggle;
        private readonly List<Control> _advControls = new List<Control>();
        private Krypton.Toolkit.KryptonButton _btnConnect, _btnCancel;
        private Label _divider;

        public string Server { get { return _server.Text.Trim(); } }
        public string UserName { get { return _user.Text.Trim(); } }
        public string Password { get { return _password.Text; } }
        public string Domain { get { return _domain.Text.Trim(); } }
        public bool SavePassword { get { return _savePwd != null && _savePwd.Checked; } }

        // Advanced section values as chosen; shipped defaults when untouched
        public SessionConfig Config
        {
            get
            {
                SessionConfig c = new SessionConfig();
                int p;
                if (int.TryParse(_port.Text.Trim(), out p) && p > 0 && p < 65536) c.Port = p;
                string cs = _color.SelectedItem as string;
                if (cs == "16" || cs == "24" || cs == "32") c.ColorDepth = int.Parse(cs);
                c.RedirectDrives = _cbDrives.Checked;
                c.RedirectClipboard = _cbClip.Checked;
                c.RedirectPrinters = _cbPrn.Checked;
                return c;
            }
        }

        private static readonly Color Ink = Color.FromArgb(31, 31, 31);
        private static readonly Color SecondaryInk = Color.FromArgb(96, 96, 96);

        public ConnectForm(string presetServer, string presetUser, string presetPassword, SessionConfig presetConfig = null)
        {
            Text = "New RDP Connection";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9F);
            // white form surface — the dialog speaks the start page's visual
            // language: white body, near-black ink, hairline dividers, one accent
            PaletteMode = Krypton.Toolkit.PaletteMode.Microsoft365White;
            ClientSize = new Size(440, 380);

            Controls.Add(new Label
            {
                Text = "Connect to a remote desktop",
                Font = new Font("Segoe UI Semibold", 11.75F),
                ForeColor = Ink,
                BackColor = Color.Transparent,
                Location = new Point(20, 14),
                AutoSize = true
            });

            var recentLabel = new Label
            {
                Text = "Recent",
                ForeColor = SecondaryInk,
                BackColor = Color.Transparent,
                Location = new Point(20, 46),
                Size = new Size(92, 20),
                TextAlign = ContentAlignment.MiddleRight
            };
            _recent = new Krypton.Toolkit.KryptonComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(122, 42),
                Size = new Size(298, 26),
                TabIndex = 0
            };
            var recentEntries = HistoryStore.Load();
            int preselect = -1;
            for (int i = 0; i < recentEntries.Count; i++)
            {
                HistoryStore.Entry e = recentEntries[i];
                _recentEntries.Add(e);
                _recent.Items.Add(e.Server + (e.User.Length > 0 ? "  ·  " + e.User : ""));
                if (string.Equals(e.Server, presetServer, StringComparison.OrdinalIgnoreCase) &&
                    (presetUser == null || string.Equals(e.User, presetUser, StringComparison.OrdinalIgnoreCase)))
                    preselect = i;
            }
            if (recentEntries.Count > 0)
            {
                Controls.Add(recentLabel);
                Controls.Add(_recent);
                // preselect before wiring the handler: setting SelectedIndex
                // fires it synchronously and the fields do not exist yet
                // (preset values below already fill them)
                if (preselect >= 0) _recent.SelectedIndex = preselect;
            }

            _server = MakeField("Server", 98, presetServer ?? "", 1);
            _user = MakeField("User name", 152, presetUser ?? "", 2);
            _password = MakeField("Password", 194, presetPassword ?? "", 3);
            _password.UseSystemPasswordChar = true;
            _domain = MakeField("Domain", 236, "", 4);

            Controls.Add(new Label
            {
                Text = "host or host:port (3389 by default)",
                Font = new Font("Segoe UI", 8.25F),
                ForeColor = Color.FromArgb(150, 150, 150),
                BackColor = Color.Transparent,
                Location = new Point(122, 127),
                AutoSize = true
            });

            _savePwd = new Krypton.Toolkit.KryptonCheckBox
            {
                Text = "Save password",
                Location = new Point(122, 266),
                TabIndex = 6,
                Checked = !string.IsNullOrEmpty(presetPassword)
            };
            Controls.Add(_savePwd);

            // Advanced section: per-server knobs (port / color depth / local
            // resource redirects), collapsed by default. The expander sits on
            // its own row in the accent color so it reads as a control; the
            // controls go straight on the form (a Panel would paint its own
            // background over the Krypton surface).
            _advToggle = new Label
            {
                Text = "▸ Advanced",
                ForeColor = UiTheme.AccentRest,
                BackColor = Color.Transparent,
                AutoSize = true,
                Location = new Point(122, 288),
                Cursor = Cursors.Hand
            };
            _advToggle.Click += delegate { ToggleAdvanced(); };
            Controls.Add(_advToggle);

            _advControls.Add(new Label { Text = "Port", ForeColor = SecondaryInk, BackColor = Color.Transparent, Location = new Point(20, 328), Size = new Size(92, 18), TextAlign = ContentAlignment.MiddleRight });
            _port = new Krypton.Toolkit.KryptonTextBox { Location = new Point(122, 322), Size = new Size(64, 26), Text = "3389" };
            _port.StateNormal.Border.ColorStyle = Krypton.Toolkit.PaletteColorStyle.Solid;
            _port.StateNormal.Border.Color1 = Color.FromArgb(217, 217, 217);
            _port.StateActive.Border.ColorStyle = Krypton.Toolkit.PaletteColorStyle.Solid;
            _port.StateActive.Border.Color1 = UiTheme.AccentRest;
            _advControls.Add(_port);
            _advControls.Add(new Label { Text = "Color", ForeColor = SecondaryInk, BackColor = Color.Transparent, Location = new Point(196, 328), Size = new Size(50, 18), TextAlign = ContentAlignment.MiddleRight });
            _color = new Krypton.Toolkit.KryptonComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(250, 322), Size = new Size(64, 26) };
            _color.Items.Add("32"); _color.Items.Add("24"); _color.Items.Add("16");
            _color.SelectedIndex = 0;
            _advControls.Add(_color);
            _cbDrives = new Krypton.Toolkit.KryptonCheckBox { Text = "Drives", Location = new Point(122, 356), Checked = true };
            _cbClip = new Krypton.Toolkit.KryptonCheckBox { Text = "Clipboard", Location = new Point(210, 356), Checked = true };
            _cbPrn = new Krypton.Toolkit.KryptonCheckBox { Text = "Printers", Location = new Point(322, 356), Checked = false };
            _advControls.Add(_cbDrives);
            _advControls.Add(_cbClip);
            _advControls.Add(_cbPrn);
            foreach (Control ctl in _advControls) { Controls.Add(ctl); ctl.Visible = false; }

            if (presetConfig != null)
            {
                _port.Text = presetConfig.Port.ToString();
                _color.SelectedItem = presetConfig.ColorDepth.ToString();
                _cbDrives.Checked = presetConfig.RedirectDrives;
                _cbClip.Checked = presetConfig.RedirectClipboard;
                _cbPrn.Checked = presetConfig.RedirectPrinters;
            }

            // wire only after every field FillFromRecent touches exists;
            // wiring it earlier crashes on the ctor-time preselect (NRE)
            if (recentEntries.Count > 0)
                _recent.SelectedIndexChanged += delegate { FillFromRecent(); };

            _btnConnect = new Krypton.Toolkit.KryptonButton
            {
                Text = "Connect",
                DialogResult = DialogResult.OK,
                Location = new Point(226, 322),
                Size = new Size(92, 30),
                TabIndex = 7
            };
            UiTheme.AccentState(_btnConnect.StateNormal, UiTheme.AccentRest);
            UiTheme.AccentState(_btnConnect.StateTracking, UiTheme.AccentHover);
            UiTheme.AccentState(_btnConnect.StatePressed, UiTheme.AccentDown);
            UiTheme.AccentState(_btnConnect.OverrideDefault, UiTheme.AccentRest);
            UiTheme.AccentState(_btnConnect.OverrideFocus, UiTheme.AccentHover);
            _btnCancel = new Krypton.Toolkit.KryptonButton
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Location = new Point(326, 322),
                Size = new Size(92, 30),
                TabIndex = 8
            };
            Controls.Add(_btnConnect);
            Controls.Add(_btnCancel);
            AcceptButton = _btnConnect;
            CancelButton = _btnCancel;

            _divider = new Label { Location = new Point(20, 314), Size = new Size(398, 1), BackColor = Color.FromArgb(229, 229, 229) };
            Controls.Add(_divider);

            if (presetPassword == null && presetServer != null && presetServer.Length > 0 && _password.Text.Length == 0)
            {
                CredManStore.Credentials cc = CredManStore.Get(presetServer);
                if (cc != null)
                {
                    _password.Text = cc.Password;
                    if (_user.Text.Trim().Length == 0 && !string.IsNullOrEmpty(cc.User)) _user.Text = cc.User;
                    _savePwd.Checked = true;
                }
            }

            _dpiKeepSize = Size;   // the authored size; kept on every screen
            Log.W("connect form ctor: size=" + Size.Width + "x" + Size.Height
                  + " client=" + ClientSize.Width + "x" + ClientSize.Height
                  + " deviceDpi=" + DeviceDpi
                  + " autoScale=" + AutoScaleMode
                  + " dims=" + AutoScaleDimensions
                  + " curDims=" + CurrentAutoScaleDimensions
                  + " kryptonFactor=" + FactorDpiX.ToString("F2"));
        }

        // fills Server/User/Password from the history entry picked in the Recent combo
        private void FillFromRecent()
        {
            if (_recent.SelectedIndex < 0 || _recent.SelectedIndex >= _recentEntries.Count) return;
            HistoryStore.Entry e = _recentEntries[_recent.SelectedIndex];
            _server.Text = e.Server;
            _user.Text = e.User;
            string pwd = HistoryStore.Decrypt(e.ProtectedPassword);
            if (string.IsNullOrEmpty(pwd))
            {
                CredManStore.Credentials cc = CredManStore.Get(e.Server);   // credman first, DPAPI is the fallback
                if (cc != null)
                {
                    pwd = cc.Password;
                    if (_user.Text.Trim().Length == 0 && !string.IsNullOrEmpty(cc.User)) _user.Text = cc.User;
                }
            }
            _password.Text = pwd ?? "";
            _savePwd.Checked = pwd != null;
            SessionConfig c = SessionConfig.Parse(e.Config);
            _port.Text = c.Port.ToString();
            _color.SelectedItem = c.ColorDepth.ToString();
            _cbDrives.Checked = c.RedirectDrives;
            _cbClip.Checked = c.RedirectClipboard;
            _cbPrn.Checked = c.RedirectPrinters;
        }

        // collapse/expand the Advanced section: show/hide its controls, shift
        // the divider and buttons, grow the form. _dpiKeepSize follows so the
        // per-monitor DPI restore (WndProc) keeps the layout actually shown.
        private void ToggleAdvanced()
        {
            bool open = !_advControls[0].Visible;
            foreach (Control ctl in _advControls) ctl.Visible = open;
            _advToggle.Text = open ? "▾ Advanced" : "▸ Advanced";
            int dy = open ? 98 : -98;
            _divider.Top += dy;
            _btnConnect.Top += dy;
            _btnCancel.Top += dy;
            ClientSize = new Size(ClientSize.Width, ClientSize.Height + dy);
            _dpiKeepSize = Size;
            Log.W("connect form advanced " + (open ? "open" : "closed") + ", size=" + Size.Width + "x" + Size.Height);
        }

        // Per-monitor DPI: this dialog is pixel-authored at the 96-DPI baseline
        // and looks correct on a 100% screen as designed and slightly compact
        // on the 125% main screen (the approved look). The only breaker was
        // WinForms auto-applying the OS-suggested rect on WM_DPICHANGED —
        // shrinking the window on a lower-DPI screen while the 96-authored
        // children stay put, which clipped. So: no scaling at all; keep the
        // authored size on every screen and just re-center where the OS
        // wanted the window (deferred, so the restore lands after Krypton's
        // own WM_DPICHANGED post-processing).
        private const int WM_DPICHANGED = 0x02E0;
        // captured at construction (the authored size). Krypton's own async
        // post-crossing restore returns to this same creation size, so our
        // restore and Krypton's agree instead of fighting; the log-verified
        // capture-at-first-crossing variant poisoned itself with the already
        // shrunk 357x310 (the suggested rect applied before our handler).
        private Size _dpiKeepSize;   // non-readonly: ToggleAdvanced re-authors the layout

        [StructLayout(LayoutKind.Sequential)]
        private struct DpiRect { public int Left; public int Top; public int Right; public int Bottom; }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DPICHANGED)
            {
                int newDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                DpiRect r = (DpiRect)Marshal.PtrToStructure(m.LParam, typeof(DpiRect));
                int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
                Log.W("connect form WM_DPICHANGED -> " + newDpi + " dpi; arrival size " + Size.Width + "x" + Size.Height
                      + " deviceDpi=" + DeviceDpi + " kryptonFactor=" + FactorDpiX.ToString("F2")
                      + "; keeping " + _dpiKeepSize.Width + "x" + _dpiKeepSize.Height);
                BeginInvoke((MethodInvoker)delegate
                {
                    Bounds = new Rectangle(cx - _dpiKeepSize.Width / 2, cy - _dpiKeepSize.Height / 2,
                                           _dpiKeepSize.Width, _dpiKeepSize.Height);
                    Log.W("connect form keep-size applied, size now " + Size.Width + "x" + Size.Height);
                });
            }
            base.WndProc(ref m);
        }

        private Krypton.Toolkit.KryptonTextBox MakeField(string label, int y, string text, int tabIndex)
        {
            Controls.Add(new Label
            {
                Text = label,
                ForeColor = SecondaryInk,
                BackColor = Color.Transparent,
                Location = new Point(20, y + 6),
                Size = new Size(92, 20),
                TextAlign = ContentAlignment.MiddleRight,
                TabIndex = tabIndex
            });
            var box = new Krypton.Toolkit.KryptonTextBox
            {
                Text = text,
                Location = new Point(122, y),
                Size = new Size(298, 26),
                TabIndex = tabIndex
            };
            // light hairline border at rest, accent border while focused
            box.StateNormal.Border.ColorStyle = Krypton.Toolkit.PaletteColorStyle.Solid;
            box.StateNormal.Border.Color1 = Color.FromArgb(217, 217, 217);
            box.StateActive.Border.ColorStyle = Krypton.Toolkit.PaletteColorStyle.Solid;
            box.StateActive.Border.Color1 = UiTheme.AccentRest;
            Controls.Add(box);
            return box;
        }
    }

    // Fullscreen connection bar modeled after the native mstsc bar: a dark
    // rounded strip floating at the top of the screen. Session tabs (with a
    // live state dot) sit on the LEFT — several at once — and the caption
    // buttons (minimize / restore / close) sit on the right. Pure mouse UI:
    // it does not touch the keyboard or the control's input grab in any way.
    // Per-server connection knobs (what ConfigureAndConnect used to hardcode,
    // minus identity/password which live beside them in history). Serialized
    // as one semicolon-separated key=value blob — the 5th column of a
    // history.txt line — so old files need no migration: missing keys fall
    // back to the shipped defaults below. Resolution is deliberately NOT a
    // knob: the control negotiates it live from the window/fullscreen state.
    internal sealed class SessionConfig
    {
        public int Port = 3389;
        public int ColorDepth = 32;
        public bool RedirectDrives = true;      // OCX default False (measured 2026-12-16); mstsc shares all drives
        public bool RedirectClipboard = true;   // OCX default True (measured 2026-12-17)
        public bool RedirectPrinters = false;   // OCX default False (measured 2026-12-17)

        public string Serialize()
        {
            return "port=" + Port
                + ";color=" + ColorDepth
                + ";drives=" + (RedirectDrives ? 1 : 0)
                + ";clip=" + (RedirectClipboard ? 1 : 0)
                + ";prn=" + (RedirectPrinters ? 1 : 0);
        }

        // lenient: unknown keys ignored, bad values fall back to defaults
        public static SessionConfig Parse(string blob)
        {
            SessionConfig c = new SessionConfig();
            if (string.IsNullOrEmpty(blob)) return c;
            foreach (string part in blob.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string k = part.Substring(0, eq).Trim();
                string v = part.Substring(eq + 1).Trim();
                int n;
                if (k == "port" && int.TryParse(v, out n) && n > 0 && n < 65536) c.Port = n;
                else if (k == "color" && (v == "16" || v == "24" || v == "32")) c.ColorDepth = int.Parse(v);
                else if (k == "drives") c.RedirectDrives = v == "1";
                else if (k == "clip") c.RedirectClipboard = v == "1";
                else if (k == "prn") c.RedirectPrinters = v == "1";
            }
            return c;
        }
    }

    // Recent-connection history for the start page. Plain text, one entry per
    // line: server<TAB>user<TAB>lastTicks[<TAB>protectedPassword[<TAB>config]].
    // The optional 4th field is a DPAPI (CurrentUser) encrypted password in
    // base64 — bound to this Windows user on this machine, NOT portable. The
    // optional 5th field is a SessionConfig blob ("k=v;k=v"). NO plaintext
    // passwords.
    internal static class HistoryStore
    {
        public sealed class Entry
        {
            public string Server;
            public string User;
            public DateTime Last;
            public string ProtectedPassword;   // DPAPI blob, null = not saved
            public string Config;              // SessionConfig blob, null = defaults
        }

        private static readonly string StorePath =
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "history.txt");

        public static List<Entry> Load()
        {
            var list = new List<Entry>();
            try
            {
                if (File.Exists(StorePath))
                {
                    foreach (string line in File.ReadAllLines(StorePath))
                    {
                        string[] parts = line.Split('\t');
                        if (parts.Length < 3) continue;
                        long ticks;
                        if (!long.TryParse(parts[2], out ticks)) continue;
                        list.Add(new Entry
                        {
                            Server = parts[0],
                            User = parts[1],
                            Last = new DateTime(ticks),
                            ProtectedPassword = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null,
                            Config = parts.Length > 4 && parts[4].Length > 0 ? parts[4] : null
                        });
                    }
                    list.Sort(delegate(Entry a, Entry b) { return b.Last.CompareTo(a.Last); });
                }
            }
            catch (Exception ex)
            {
                Log.W("history load failed: " + ex.Message);
            }
            return list;
        }

        // password = null clears a stored password for that entry.
        public static void Touch(string server, string user, string password, string config)
        {
            try
            {
                var list = Load();
                list.RemoveAll(delegate(Entry e)
                {
                    return string.Equals(e.Server, server, StringComparison.OrdinalIgnoreCase);
                });
                list.Insert(0, new Entry
                {
                    Server = server,
                    User = user ?? "",
                    Last = DateTime.Now,
                    ProtectedPassword = string.IsNullOrEmpty(password) ? null : Encrypt(password),
                    Config = config
                });
                if (list.Count > 20) list.RemoveRange(20, list.Count - 20);
                WriteAll(list);
            }
            catch (Exception ex)
            {
                Log.W("history save failed: " + ex.Message);
            }
        }

        private static void WriteAll(List<Entry> list)
        {
            using (var w = new StreamWriter(StorePath, false))
                foreach (Entry e in list)
                    w.WriteLine(e.Server + "\t" + e.User + "\t" + e.Last.Ticks
                        + (e.ProtectedPassword == null ? "" : "\t" + e.ProtectedPassword)
                        + (e.Config == null ? "" : "\t" + e.Config));
        }

        public static bool Remove(string server)
        {
            try
            {
                var list = Load();
                int removed = list.RemoveAll(delegate(Entry e)
                {
                    return string.Equals(e.Server, server, StringComparison.OrdinalIgnoreCase);
                });
                if (removed > 0) WriteAll(list);
                return removed > 0;
            }
            catch (Exception ex)
            {
                Log.W("history remove failed: " + ex.Message);
                return false;
            }
        }

        public static void Clear()
        {
            try { WriteAll(new List<Entry>()); }
            catch (Exception ex)
            {
                Log.W("history clear failed: " + ex.Message);
            }
        }

        // DPAPI CurrentUser: decryptable only by the same Windows user on the
        // same machine. Returns null when nothing is stored or decryption fails
        // (e.g. the file was copied from another account).
        public static string Decrypt(string protectedBase64)
        {
            if (string.IsNullOrEmpty(protectedBase64)) return null;
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(protectedBase64), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex)
            {
                Log.W("password decrypt failed: " + ex.Message);
                return null;
            }
        }

        private static string Encrypt(string password)
        {
            byte[] blob = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(blob);
        }
    }

    // App-level settings: one "key=value" per line in settings.txt next to the
    // exe (same directory discipline as history.txt). A missing file, a bad
    // line, or an unwritable directory must never break startup or the UI —
    // every failure falls back to defaults and is logged, not thrown.
    internal static class SettingsStore
    {
        private static readonly string StorePath =
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.txt");
        private static Dictionary<string, string> _map;

        private static Dictionary<string, string> Map()
        {
            if (_map != null) return _map;
            _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(StorePath))
                {
                    foreach (string line in File.ReadAllLines(StorePath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        _map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                    }
                }
            }
            catch (Exception ex) { Log.W("settings load failed: " + ex.Message); }
            return _map;
        }

        public static string Get(string key, string fallback)
        {
            string v;
            return Map().TryGetValue(key, out v) && v.Length > 0 ? v : fallback;
        }

        public static void Set(string key, string value)
        {
            Map()[key] = value;
            try
            {
                using (var w = new StreamWriter(StorePath, false))
                    foreach (KeyValuePair<string, string> kv in _map)
                        w.WriteLine(kv.Key + "=" + kv.Value);
            }
            catch (Exception ex) { Log.W("settings save failed: " + ex.Message); }
        }
    }

    // Windows Credential Manager under the TERMSRV/<host> names. GENERIC type
    // only: measured 2026-12-17, CredRead succeeds on the DOMAIN_PASSWORD
    // entries mstsc writes but returns an empty blob (OS-protected, the
    // password is unusable) — the readable interop surface is GENERIC, the
    // same thing `cmdkey /generic:TERMSRV/<host>` creates. Persistence
    // LOCAL_MACHINE = this Windows user on this machine, the same scope the
    // DPAPI CurrentUser blobs had; entries show up (and are deletable) in the
    // Credential Manager control panel.
    internal static class CredManStore
    {
        public sealed class Credentials
        {
            public string User;
            public string Password;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        private const int CRED_TYPE_GENERIC = 1;
        private const int CRED_PERSIST_LOCAL_MACHINE = 2;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, int type, int flags, out IntPtr credPtr);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite([In] ref CREDENTIAL cred, int flags);
        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr cred);

        private static string Target(string server)
        {
            return "TERMSRV/" + server;
        }

        // null when no readable generic credential exists — same as a read
        // failure; the DPAPI fallback covers both
        public static Credentials Get(string server)
        {
            IntPtr p;
            if (!CredRead(Target(server), CRED_TYPE_GENERIC, 0, out p)) return null;
            try
            {
                CREDENTIAL c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
                if (c.CredentialBlobSize <= 0 || string.IsNullOrEmpty(c.UserName)) return null;
                string password = Marshal.PtrToStringUni(c.CredentialBlob, c.CredentialBlobSize / 2);
                if (string.IsNullOrEmpty(password)) return null;
                Credentials r = new Credentials();
                r.User = c.UserName;
                r.Password = password;
                return r;
            }
            finally { CredFree(p); }
        }

        // false = the write failed; callers must then NOT clear the DPAPI
        // fallback column, or the password would be gone from both stores.
        public static bool Set(string server, string user, string password)
        {
            CREDENTIAL c = new CREDENTIAL();
            IntPtr blob = IntPtr.Zero;
            try
            {
                blob = Marshal.StringToHGlobalUni(password);
                c.Flags = 0;
                c.Type = CRED_TYPE_GENERIC;
                c.TargetName = Target(server);
                c.UserName = string.IsNullOrEmpty(user) ? null : user;
                c.CredentialBlobSize = password.Length * 2;   // UTF-16 bytes
                c.CredentialBlob = blob;
                c.Persist = CRED_PERSIST_LOCAL_MACHINE;
                if (CredWrite(ref c, 0)) return true;
                Log.W("credman write failed '" + Target(server) + "': err=" + Marshal.GetLastWin32Error());
                return false;
            }
            catch (Exception ex)
            {
                Log.W("credman write failed '" + Target(server) + "': " + ex.Message);
                return false;
            }
            finally { if (blob != IntPtr.Zero) Marshal.FreeHGlobal(blob); }
        }
    }

    // ICMP round-trip probe behind the connection bar's latency readout. Uses
    // iphlpapi's IcmpSendEcho (the engine behind ping.exe) — no raw socket, no
    // admin rights, safe on any worker thread.
    internal static class LatencyPing
    {
        [DllImport("iphlpapi.dll")]
        private static extern IntPtr IcmpCreateFile();
        [DllImport("iphlpapi.dll")]
        private static extern bool IcmpCloseHandle(IntPtr handle);
        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint IcmpSendEcho(IntPtr icmpHandle, uint destination, byte[] requestData, ushort requestSize, IntPtr requestOptions, byte[] replyBuffer, uint replySize, int timeout);

        // One echo. Returns round-trip milliseconds (0 = sub-millisecond) or
        // -1 on any failure (timeout, ICMP refused, API error). The reply is
        // parsed by offset, not struct marshalling: ICMP_ECHO_REPLY keeps
        // Status at +4 and RoundTripTime at +8 on both x86 and x64 — the
        // pointer-tail fields that shift with the architecture come after.
        public static int Echo(IPAddress ip)
        {
            try
            {
                IntPtr h = IcmpCreateFile();
                if (h == IntPtr.Zero || h == (IntPtr)(-1)) return -1;
                try
                {
                    byte[] req = new byte[8];
                    byte[] reply = new byte[64];   // >= ICMP_ECHO_REPLY (48 on x64) + payload
                    uint dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);   // network byte order, as IPAddr expects
                    if (IcmpSendEcho(h, dest, req, (ushort)req.Length, IntPtr.Zero, reply, (uint)reply.Length, 1000) == 0) return -1;
                    if (BitConverter.ToUInt32(reply, 4) != 0) return -1;   // IP_SUCCESS only
                    uint rtt = BitConverter.ToUInt32(reply, 8);
                    return rtt > (uint)int.MaxValue ? int.MaxValue : (int)rtt;
                }
                finally { IcmpCloseHandle(h); }
            }
            catch { return -1; }
        }
    }

    // Fullscreen connection bar modeled 1:1 on the native mstsc bar: a dark
    // rounded strip floating at the top with a pin (auto-hide toggle), a
    // connection-quality signal meter driven by the latency probe (the RDP
    // OnNetworkStatusChanged qualityLevel stays as the fallback), the active
    // session name centered, and the minimize / restore / close caption
    // buttons on the right. Our addition: session tab chips on the LEFT so
    // several sessions stay one click away.
    // The bar can be dragged horizontally along the top edge.
    // Per-pixel-alpha layered top-level window: the whole bar (translucent
    // rounded background, rim, chips, pin, signal meter, centered title,
    // caption buttons) is rendered into a 32bpp ARGB bitmap and composited
    // over the screen with UpdateLayeredWindow — smooth anti-aliased rounded
    // corners AND true translucency over the remote picture, both impossible
    // for a child control. Pixels with alpha 0 are click-through, exactly
    // like the native bar; WS_EX_NOACTIVATE keeps bar clicks from stealing
    // the RDP session's keyboard focus.
    internal sealed class ConnectionBarWindow : Form
    {
        public sealed class ChipInfo
        {
            public string Name;
            public TabPage Page;   // object identity: duplicate server names are legal
            public int State;      // 0 disconnected, 1 connected, 2 connecting
            public int Quality;    // raw qualityLevel from OnNetworkStatusChanged, -1 = unknown
            public int LatencyMs = -1;  // ICMP round-trip ms, -1 unknown, -2 probe failed (bar title)
            public bool Active;
        }

        public Action<TabPage> SwitchRequested;
        public Action CloseActiveRequested;       // caption ✕: close the session on screen
        public Action<TabPage> ChipCloseRequested; // tab right-click: close that session
        public Action<TabPage> ChipReconnectRequested; // tab right-click: reconnect a dropped session
        public Action NewRequested;
        public Action MinimizeRequested;
        public Action RestoreRequested;

        private static readonly Color BarBack = Color.FromArgb(170, 16, 16, 16);
        private static readonly Color ChipBack = Color.FromArgb(150, 52, 52, 52);
        private static readonly Color ChipActive = Color.FromArgb(200, 84, 84, 84);
        private static readonly Color ChipHover = Color.FromArgb(170, 66, 66, 66);
        private static readonly Color ChipInk = Color.FromArgb(255, 235, 235, 235);
        private static readonly Color GlyphInk = Color.FromArgb(255, 230, 230, 230);
        private static readonly Color GlyphDim = Color.FromArgb(220, 140, 140, 140);
        private static readonly Color DotOn = Color.FromArgb(255, 122, 200, 90);
        private static readonly Color DotConnecting = Color.FromArgb(255, 230, 190, 80);
        private static readonly Color DotOff = Color.FromArgb(255, 150, 150, 150);
        private static readonly Color RimInk = Color.FromArgb(170, 110, 110, 110);
        private static readonly Color CloseHover = Color.FromArgb(220, 196, 43, 28);
        private static readonly Color ZoneHover = Color.FromArgb(150, 50, 50, 50);
        private static readonly Font GlyphFont = new Font("Segoe MDL2 Assets", 8.5F);
        private static readonly Font BarTextFont = new Font("Segoe UI", 8.5F);
        private static readonly Font PlusFont = new Font("Segoe UI", 10F, FontStyle.Bold);

        private sealed class ChipHit
        {
            public Rectangle Rect;
            public TabPage Page;
            public string Name;
            public int State;
            public bool Active;
            public bool Hover;
        }

        private readonly List<ChipHit> _chips = new List<ChipHit>();
        private ChipHit _hoverChip;
        private string _hoverZone;   // pin / min / restore / close / plus / null
        private Rectangle _pinRect, _signalRect, _plusRect;
        private Rectangle _minRect, _restoreRect, _closeRect;
        private int _bars = 4;
        private int _opacityPct = 100;   // global ULW blend factor, percent (bar background right-click)
        public Action<int> OpacityChanged;   // user picked a preset; the owner persists it
        private int _contentEnd;
        private Screen _screen;

        public int MinWidth;

        private bool _autoHide;          // pin state: bar slides up, a sliver stays grabbable
        private bool _dragging;
        private int _dragStartCursorX;
        private int _dragStartLeft;
        private int _anchorTop;          // screen Y of the resting position

        private readonly Timer _hoverTimer = new Timer { Interval = 250 };

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        // Diagnostic: foreground window description (pid + class + hwnd) for the
        // focus-trail logs. hwnd matters: the main form and this bar share the
        // same process and the same WinForms window class.
        private static string DescribeFg()
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return "null";
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            var sb = new System.Text.StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return "pid=" + pid + " class=" + sb + " hwnd=" + h;
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private static readonly IntPtr HwndTopmost = new IntPtr(-1);
        private static readonly IntPtr HwndNotTopmost = new IntPtr(-2);
        private const uint SwpNoSize = 0x1, SwpNomove = 0x2, SwpNoActivate = 0x10, SwpNoZorder = 0x4;

        // Position/size writes MUST carry SWP_NOACTIVATE: the plain WinForms
        // Top/Left/Width setters call SetWindowPos without it, and a window op
        // without that flag activates the window — WS_EX_NOACTIVATE only stops
        // mouse-click activation. Measured 2026-12-13: after the user clicked
        // back into the fullscreen session, the bar ended up foreground within
        // ~100 ms and the session needed a second click. All bar geometry goes
        // through here.
        private void SetWindowBounds(int x, int y, int w, int h)
        {
            SetWindowPos(Handle, IntPtr.Zero, x, y, w, h, SwpNoZorder | SwpNoActivate);
        }
        private bool _topmost = true;
        public Form OwnerForm;          // the fullscreen main window, set at OnShown; Form reference (not a cached handle: FormBorderStyle changes recreate the handle)
        private bool _hasSessions;

        // Topmost only while our app owns the foreground: a maximized host app
        // on the same screen must be able to cover the bar (native mstsc does),
        // while the bar must still float above the fullscreen session window.
        // SetWindowPos toggles WS_EX_TOPMOST without recreating the handle -
        // Form.TopMost goes through UpdateStyles/RecreateHandle, which would
        // wipe the layered window's ULW bitmap.
        public void SetTopmost(bool on)
        {
            if (_topmost == on) return;
            _topmost = on;
            Log.W("bar topmost=" + on + ", fg " + DescribeFg());
            SetWindowPos(Handle, on ? HwndTopmost : HwndNotTopmost, 0, 0, 0, 0,
                SwpNoSize | SwpNomove | SwpNoActivate);
        }

        // Single visibility / z-order / slide decision, refreshed by the 250ms
        // hover timer. Behavior the user picked: focus anywhere outside the app
        // hides the bar completely (regardless of pin state); hovering the top
        // edge of the session screen pulls it back out; focus back on the
        // session restores pin semantics. Ours -> topmost so the bar floats
        // above the fullscreen window; foreign -> sunk below the foreground
        // window (which may then cover it, e.g. a maximized app on that screen).
        private void UpdateBarState()
        {
            // .Handle (not a cached IntPtr): entering fullscreen recreates the
            // main form's handle (FormBorderStyle=None), which would make a
            // cached one stale and permanently demote the bar.
            IntPtr fg = GetForegroundWindow();
            // fg == Handle as a safety net: if anything ever activates the bar
            // anyway, do not loop hide/show over it.
            bool ours = OwnerForm != null && (fg == OwnerForm.Handle || fg == Handle);
            bool hotzone = false;
            if (!ours)
            {
                // Anchor-based rect (resting position at the screen top), NOT
                // the current Top: a hot zone that moves with the slide state
                // feeds back on itself (show -> expand -> cursor outside ->
                // hide -> collapse -> cursor inside -> ...) and flickers at
                // the timer rate when the cursor sits near the boundary.
                Rectangle r = RectangleToScreen(new Rectangle(0, _anchorTop - Top, Width, Height));
                r.Inflate(2, 8);   // pull-down band, same idea as the slide hysteresis
                hotzone = r.Contains(Cursor.Position);
            }
            bool want = _hasSessions && (ours || hotzone);
            if (Visible != want)
            {
                if (want)
                {
                    Show();
                    // Show is supposed to be activation-free (ShowWithoutActivation),
                    // but the measured 2026-12-13 focus trail shows the bar ending up
                    // foreground right after it appears. Undo any residual steal at
                    // once — we are the foreground process here, so SetForegroundWindow
                    // back to the session window is permitted.
                    if (GetForegroundWindow() == Handle && OwnerForm != null)
                    {
                        SetForegroundWindow(OwnerForm.Handle);
                        Log.W("bar stole foreground on show -> restored to owner");
                    }
                    Log.W("bar show, fg " + DescribeFg());
                }
                else { Hide(); Log.W("bar hide, fg " + DescribeFg()); }
            }
            if (!Visible) return;
            if (ours) SetTopmost(true); else SinkBelow(GetForegroundWindow());
            UpdateSlide();
        }

        public void SetHasSessions(bool v)
        {
            if (_hasSessions == v) return;
            _hasSessions = v;
            UpdateBarState();
        }

        // Drop out of the topmost band and land directly BELOW the foreground
        // host window, so the host covers the bar while the bar still covers
        // the fullscreen session. A plain HWND_NOTOPMOST demotion is not
        // enough - it re-enters the top of the non-topmost band, i.e. right
        // back above the host app the user activated earlier.
        public void SinkBelow(IntPtr after)
        {
            if (after == IntPtr.Zero || after == Handle) return;
            _topmost = false;
            SetWindowPos(Handle, after, 0, 0, 0, 0, SwpNoSize | SwpNomove | SwpNoActivate);
        }

        public ConnectionBarWindow()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Size = new Size(600, 32);
            _hoverTimer.Tick += delegate { UpdateBarState(); };
            _hoverTimer.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000;   // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW: not in Alt-Tab
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE: clicks never steal the RDP keyboard focus
                return cp;
            }
        }

        // WS_EX_NOACTIVATE only blocks mouse-click activation; WinForms'
        // Show() path explicitly activates the form (programmatic activation
        // overrides the style), so every Show() made the bar the foreground
        // window -> the next tick saw fg != owner -> hide -> fg reverted ->
        // show ... a 250ms show/hide loop that also stole focus. This hook
        // makes WinForms use SW_SHOWNOACTIVATE.
        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        // a layered window's content only exists after the first Redraw —
        // Show() alone leaves it fully transparent (= invisible)
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Redraw();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) Redraw();
        }

        // ---- per-pixel-alpha composition (UpdateLayeredWindow) ----

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int Width, Height; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint Size;
            public int Width;
            public int Height;   // negative = top-down
            public ushort Planes;
            public ushort BitCount;
            public uint Compression;
            public uint SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public uint ClrUsed;
            public uint ClrImportant;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER Header;
            public uint Colors;
        }

        private const uint ULW_ALPHA = 2;

        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(IntPtr hWnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, [In] ref BLENDFUNCTION pblend, uint dwFlags);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr o);

        // Uniform whole-bar translucency: SourceConstantAlpha in
        // UpdateLayeredWindow scales every pixel's alpha, so the bar (text
        // included) fades as one layer. pct 10..100; 100 = today's look.
        public void SetOpacityPercent(int pct)
        {
            if (pct < 10) pct = 10;
            if (pct > 100) pct = 100;
            if (_opacityPct == pct) return;
            _opacityPct = pct;
            Redraw();
        }

        // renders the whole bar into an ARGB bitmap (premultiplied) and
        // composites it at the window position — smooth corners, translucency
        public void Redraw()
        {
            if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
            using (var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    PaintBar(g);
                }
                Rectangle full = new Rectangle(0, 0, bmp.Width, bmp.Height);
                var data = bmp.LockBits(full, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
                try
                {
                    int len = data.Stride * bmp.Height;
                    var bytes = new byte[len];
                    Marshal.Copy(data.Scan0, bytes, 0, len);
                    for (int i = 0; i + 3 < len; i += 4)
                    {
                        // premultiply RGB by A — ULW per-pixel alpha expects it
                        bytes[i] = (byte)(bytes[i] * bytes[i + 3] / 255);
                        bytes[i + 1] = (byte)(bytes[i + 1] * bytes[i + 3] / 255);
                        bytes[i + 2] = (byte)(bytes[i + 2] * bytes[i + 3] / 255);
                    }
                    IntPtr hdcScreen = GetDC(IntPtr.Zero);
                    IntPtr memDc = CreateCompatibleDC(hdcScreen);
                    var bmi = new BITMAPINFO();
                    bmi.Header.Size = 40;
                    bmi.Header.Width = bmp.Width;
                    bmi.Header.Height = -bmp.Height;
                    bmi.Header.Planes = 1;
                    bmi.Header.BitCount = 32;
                    IntPtr bits;
                    IntPtr dib = CreateDIBSection(hdcScreen, ref bmi, 0, out bits, IntPtr.Zero, 0);
                    if (dib != IntPtr.Zero)
                    {
                        Marshal.Copy(bytes, 0, bits, len);
                        SelectObject(memDc, dib);
                        var dst = new POINT { X = Left, Y = Top };
                        var size = new SIZE { Width = Width, Height = Height };
                        var src = new POINT { X = 0, Y = 0 };
                        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = (byte)(_opacityPct * 255 / 100), AlphaFormat = 1 };
                        UpdateLayeredWindow(Handle, hdcScreen, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
                        DeleteObject(dib);
                    }
                    DeleteDC(memDc);
                    ReleaseDC(IntPtr.Zero, hdcScreen);
                }
                finally { bmp.UnlockBits(data); }
            }
        }

        private void PaintBar(Graphics g)
        {
            using (var path = RoundedRegion(0, 0, Width, Height, 10))
            {
                using (var b = new SolidBrush(BarBack)) g.FillPath(b, path);
                using (var p = new Pen(RimInk, 1)) g.DrawPath(p, path);
            }

            // pin (two-state glyph, hover zone)
            if (_hoverZone == "pin")
                using (var b = new SolidBrush(ZoneHover)) g.FillRectangle(b, _pinRect);
            DrawGlyph(g, _autoHide ? 0xE840 : 0xE718, _pinRect);

            // signal meter
            int[] heights = { 4, 7, 10, 12 };
            for (int i = 0; i < 4; i++)
            {
                bool lit = i < _bars;
                using (var b = new SolidBrush(lit ? GlyphInk : Color.FromArgb(220, 88, 88, 88)))
                    g.FillRectangle(b, _signalRect.X + 2 + i * 4, _signalRect.Y + 12 - heights[i], 3, heights[i]);
            }

            // session chips
            foreach (ChipHit c in _chips)
            {
                using (var cp = RoundedRegion(c.Rect.X, c.Rect.Y, c.Rect.Width, c.Rect.Height, 6))
                using (var b = new SolidBrush(c.Active ? ChipActive : (c.Hover ? ChipHover : ChipBack)))
                    g.FillPath(b, cp);
                using (var b = new SolidBrush(DotFor(c.State)))
                    g.FillRectangle(b, c.Rect.X + 7, c.Rect.Y + 8, 6, 6);
                using (var b = new SolidBrush(ChipInk))
                    g.DrawString(c.Name, BarTextFont, b, c.Rect.X + 17, c.Rect.Y + 2);
            }

            // plus
            if (_hoverZone == "plus")
                using (var b = new SolidBrush(ZoneHover)) g.FillRectangle(b, _plusRect);
            using (var b = new SolidBrush(GlyphInk))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("+", PlusFont, b, new RectangleF(_plusRect.X, _plusRect.Y, _plusRect.Width, _plusRect.Height), fmt);

            // active session name + ICMP latency centered in the leftover space
            // (latency part dimmed; both hidden when crowded)
            if (!string.IsNullOrEmpty(_titleText))
            {
                string full = _titleText + (_latencyText ?? "");
                SizeF fs = g.MeasureString(full, BarTextFont);
                int space = _minRect.X - _contentEnd;
                if (space > fs.Width + 12)
                {
                    float tx = _contentEnd + (space - fs.Width) / 2;
                    using (var b = new SolidBrush(GlyphInk))
                        g.DrawString(_titleText, BarTextFont, b, tx, 7);
                    if (_latencyText != null)
                        using (var b = new SolidBrush(GlyphDim))
                            g.DrawString(_latencyText, BarTextFont, b, tx + g.MeasureString(_titleText, BarTextFont).Width, 7);
                }
            }

            // caption buttons
            if (_hoverZone == "min")
                using (var b = new SolidBrush(ZoneHover)) g.FillRectangle(b, _minRect);
            if (_hoverZone == "restore")
                using (var b = new SolidBrush(ZoneHover)) g.FillRectangle(b, _restoreRect);
            if (_hoverZone == "close")
                using (var b = new SolidBrush(CloseHover)) g.FillRectangle(b, _closeRect);
            DrawGlyph(g, 0xE921, _minRect);
            DrawGlyph(g, 0xE923, _restoreRect);
            DrawGlyph(g, 0xE8BB, _closeRect);
        }

        private string _titleText;
        private string _latencyText;   // " · 23ms" style suffix, null when unknown

        private void DrawGlyph(Graphics g, int codepoint, Rectangle r)
        {
            // GDI+ centers the font LINE box, and at 8.5pt the MDL2 ink rides
            // ~2px high inside it: measured ink centers for E718/E840/E921/
            // E923/E8BB all land 2px above the 32px bar's center. Nudge the
            // draw rect down so the INK is centered (most visible on the tall
            // tilted pin E840 in auto-hide state).
            const int InkBias = 2;
            using (var b = new SolidBrush(GlyphInk))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(char.ConvertFromUtf32(codepoint), GlyphFont, b, new RectangleF(r.X, r.Y + InkBias, r.Width, r.Height), fmt);
        }

        // ---- layout / data ----

        public void SetChips(IList<ChipInfo> chips)
        {
            _chips.Clear();
            _hoverChip = null;
            _hoverZone = null;

            int x = 62;   // pin + signal meter
            string activeName = null;
            int activeQuality = -1;
            int activeLatency = -1;
            foreach (ChipInfo c in chips)
            {
                int w = 20 + TextRenderer.MeasureText(c.Name, BarTextFont).Width;
                _chips.Add(new ChipHit
                {
                    Rect = new Rectangle(x, 5, w, 22),
                    Page = c.Page,
                    Name = c.Name,
                    State = c.State,
                    Active = c.Active
                });
                if (c.Active) { activeName = c.Name; activeQuality = c.Quality; activeLatency = c.LatencyMs; }
                x += w + 4;
            }
            _plusRect = new Rectangle(x, 5, 24, 22);
            x += 24 + 6;

            int bw = Math.Max(x + 3 * 34 + 20, MinWidth);
            if (_screen != null && bw > _screen.Bounds.Width - 20) bw = _screen.Bounds.Width - 20;
            SetWindowBounds(Left, Top, bw, Height);
            _minRect = new Rectangle(Width - 118, 1, 34, 29);
            _restoreRect = new Rectangle(Width - 82, 1, 34, 29);
            _closeRect = new Rectangle(Width - 46, 1, 34, 29);
            _pinRect = new Rectangle(10, 1, 24, 29);
            _signalRect = new Rectangle(38, 10, 22, 12);
            _contentEnd = x;

            // signal meter: latency-driven when a probe result exists (fresh
            // every 3 s), falling back to the RDP qualityLevel when it does
            // not (probe failed or not yet sampled; unknown quality = 4)
            int latencyBars = BarsForLatency(activeLatency);
            _bars = latencyBars >= 0 ? latencyBars
                : activeQuality < 0 ? 4 : Math.Min(4, Math.Max(0, activeQuality));
            _titleText = activeName ?? "";
            _latencyText = activeLatency == -2 ? " · --"
                : activeLatency >= 0 ? " · " + (activeLatency == 0 ? "<1ms" : activeLatency + "ms")
                : null;
            Redraw();
        }

        public void CenterHorizontally(Screen scr)
        {
            _screen = scr;
            int w = Width;
            if (w > scr.Bounds.Width - 20) w = scr.Bounds.Width - 20;
            SetWindowBounds(scr.Bounds.X + Math.Max(0, (scr.Bounds.Width - w) / 2), Top, w, Height);
            _anchorTop = scr.Bounds.Y;
            UpdateSlide();
            Redraw();
        }

        // ---- interaction ----

        private static GraphicsPath RoundedRegion(int x, int y, int w, int h, int r)
        {
            var p = new GraphicsPath();
            p.AddArc(x, y, 2 * r, 2 * r, 180, 90);
            p.AddArc(x + w - 2 * r - 1, y, 2 * r, 2 * r, 270, 90);
            p.AddArc(x + w - 2 * r - 1, y + h - 2 * r - 1, 2 * r, 2 * r, 0, 90);
            p.AddArc(x, y + h - 2 * r - 1, 2 * r, 2 * r, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static Color DotFor(int state)
        {
            return state == 1 ? DotOn : state == 2 ? DotConnecting : DotOff;
        }

        // latency -> lit bars (0-4). Sub-20 ms reads as full strength; the
        // bands roughly track where RDP interactivity degrades.
        private static int BarsForLatency(int ms)
        {
            if (ms < 0) return -1;   // no probe data: caller falls back
            if (ms < 20) return 4;
            if (ms < 50) return 3;
            if (ms < 120) return 2;
            if (ms < 300) return 1;
            return 0;
        }

        private string ZoneAt(Point p)
        {
            if (_pinRect.Contains(p)) return "pin";
            if (_closeRect.Contains(p)) return "close";
            if (_minRect.Contains(p)) return "min";
            if (_restoreRect.Contains(p)) return "restore";
            if (_plusRect.Contains(p)) return "plus";
            return null;
        }

        private ChipHit ChipAt(Point p)
        {
            foreach (ChipHit c in _chips)
                if (c.Rect.Contains(p)) return c;
            return null;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Log.W("bar mousedown " + e.Button + " at " + e.Location + " zone=" + ZoneAt(e.Location));
            if (e.Button == MouseButtons.Left)
            {
                foreach (ChipHit c in _chips)
                {
                    if (c.Rect.Contains(e.Location))
                    {
                        if (SwitchRequested != null) SwitchRequested(c.Page);
                        return;
                    }
                }
                if (_plusRect.Contains(e.Location)) { if (NewRequested != null) NewRequested(); return; }
                if (_pinRect.Contains(e.Location)) { SetAutoHide(!_autoHide); Redraw(); return; }
                if (_minRect.Contains(e.Location)) { if (MinimizeRequested != null) MinimizeRequested(); return; }
                if (_restoreRect.Contains(e.Location)) { if (RestoreRequested != null) RestoreRequested(); return; }
                if (_closeRect.Contains(e.Location)) { if (CloseActiveRequested != null) CloseActiveRequested(); return; }
                OnDragMouseDown(e.Location);   // background: horizontal drag
            }
            if (e.Button == MouseButtons.Right)
            {
                foreach (ChipHit c in _chips)
                {
                    if (c.Rect.Contains(e.Location))
                    {
                        var menu = new ContextMenuStrip();
                        TabPage pg = c.Page;
                        if (c.State == 0)   // reconnect only makes sense for a dropped session
                            menu.Items.Add("Reconnect", null, delegate { if (ChipReconnectRequested != null) ChipReconnectRequested(pg); });
                        menu.Items.Add("Close", null, delegate { if (ChipCloseRequested != null) ChipCloseRequested(pg); });
                        menu.Show(this, e.Location);
                        return;
                    }
                }
                // background right-click: whole-bar opacity presets (ULW blend)
                var om = new ContextMenuStrip();
                int[] presets = { 100, 85, 70, 55 };
                foreach (int p in presets)
                {
                    int pct = p;   // local copy before capture (house style)
                    ToolStripMenuItem it = new ToolStripMenuItem(p + "%");
                    it.Checked = (p == _opacityPct);
                    it.Click += delegate { SetOpacityPercent(pct); if (OpacityChanged != null) OpacityChanged(pct); };
                    om.Items.Add(it);
                }
                om.Show(this, e.Location);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            DragMove();
            ChipHit c = ChipAt(e.Location);
            string zone = ZoneAt(e.Location);
            if (c != _hoverChip || zone != _hoverZone)
            {
                if (_hoverChip != null) _hoverChip.Hover = false;
                _hoverChip = c;
                if (c != null) c.Hover = true;
                _hoverZone = zone;
                Redraw();
            }
            Cursor = (c != null || zone != null) ? Cursors.Hand : Cursors.Default;
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _dragging = false;
            base.OnMouseUp(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hoverZone = null;
            if (_hoverChip != null) { _hoverChip.Hover = false; _hoverChip = null; }
            Redraw();
            Cursor = Cursors.Default;
            base.OnMouseLeave(e);
        }

        private void OnDragMouseDown(Point p)
        {
            if (_autoHide && Top < _anchorTop) return;   // hidden: not draggable until revealed
            _dragging = true;
            _dragStartCursorX = Cursor.Position.X;
            _dragStartLeft = Left;
        }

        private void DragMove()
        {
            if (!_dragging) return;
            int screenW = _screen != null ? _screen.Bounds.Width : 3000;
            int screenX = _screen != null ? _screen.Bounds.X : 0;
            int newLeft = _dragStartLeft + (Cursor.Position.X - _dragStartCursorX);
            newLeft = Math.Max(screenX, Math.Min(screenX + screenW - Width, newLeft));
            SetWindowBounds(newLeft, Top, Width, Height);
        }

        private void SetAutoHide(bool on)
        {
            _autoHide = on;
            // native-style two-state pin: upright = bar stays, tilted = bar slides away
            Redraw();
        }

        // pin semantics: with auto-hide on, the bar slides up leaving a 10 px
        // sliver; hovering that sliver pulls it back down. Timer-based so the
        // hidden state is handled uniformly.
        private void UpdateSlide()
        {
            if (!Visible || _dragging) return;
            Rectangle r = RectangleToScreen(new Rectangle(0, 0, Width, Height));
            bool over = r.Contains(Cursor.Position);
            int target;
            if (!_autoHide)
            {
                target = _anchorTop;   // flush with the top edge, like native
            }
            else
            {
                // hysteresis: a cursor parked on the very top pixel row is outside
                // the revealed bar but inside the hidden sliver — without the band
                // it flickers hide/show forever
                if (Top >= _anchorTop) r.Inflate(2, 6);
                over = r.Contains(Cursor.Position);
                target = over ? _anchorTop : _anchorTop - (Height - 10);
            }
            if (Top != target)
            {
                SetWindowBounds(Left, target, Width, Height);
                Redraw();
            }
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly TabControl _tabs;
        private readonly Timer _statusTimer;
        private readonly string _autoServer;
        private readonly Panel _fsPanel;
        private readonly ConnectionBarWindow _bar = new ConnectionBarWindow();
        private NotifyIcon _tray;
        private bool _forceExit;
        private bool _downloading;
        private readonly Panel _startPanel;
        private readonly RecentList _historyList;
        private readonly Panel _emptyPanel;
        private Label _startCount;
        private readonly Dictionary<TabPage, Label> _closeMarks = new Dictionary<TabPage, Label>();
        private Label _addTabMark;
        private bool _fullscreen;
        private readonly Timer _latencyTimer = new Timer { Interval = 3000 };   // ICMP probe for the bar's latency readout
        private bool _fsTransition;
        private Session _fsSession;
        private Rectangle _savedBounds;
        private string _chipSig;

        // One live RDP session = one tab. Holds the OCX, its event cookies and
        // the last error reported by the control.
        private sealed class Session
        {
            public TabPage Page;
            public AxRdpClient Rdp;
            public object Ocx;
            public readonly List<KeyValuePair<int, Delegate>> Hooks = new List<KeyValuePair<int, Delegate>>();
            public string LastError;
            public Timer ResizeTimer;
            public bool LoggedIn;
            public string Server;
            public string UserName;
            public string Domain;
            public string Password;
            public bool SavePassword;
            public SessionConfig Config;
            public bool ClearDpapiOnLogin;   // credential now lives in the Credential Manager: drop the legacy DPAPI column at login
            public int ResizeRetries;
            public int SessionW, SessionH, SessionScale = 100;
            public int Quality = -1;   // last OnNetworkStatusChanged qualityLevel, -1 = unknown
            public int LatencyMs = -1;     // ICMP round-trip for the bar title: -1 unknown, -2 probe failed
            public IPAddress LatencyIp;    // server IP resolved once per session for the latency probe
            public bool LatencyBusy;       // a latency probe is in flight
        }

        // Owner-drawn start-page list: one row per machine — avatar chip with a
        // hue derived from the server name, name + user, and a timestamp that
        // swaps for edit/delete actions while the row is hovered.
        private sealed class RecentList : ListBox
        {
            public enum RowHit { None, Row, Edit, Delete }

            private const int RowH = 56;
            private static readonly Color Accent = Color.FromArgb(15, 108, 189);
            private static readonly Color Ink = Color.FromArgb(27, 27, 27);
            private static readonly Color Sub = Color.FromArgb(110, 110, 110);
            private static readonly Color HoverBack = Color.FromArgb(243, 247, 251);
            private static readonly Color SelBack = Color.FromArgb(233, 241, 250);
            private static readonly Color[] AvatarHues =
            {
                Color.FromArgb(62, 124, 168),    // blue
                Color.FromArgb(59, 138, 110),    // green
                Color.FromArgb(124, 107, 174),   // violet
                Color.FromArgb(178, 110, 75),    // sienna
                Color.FromArgb(168, 92, 124)     // rose
            };
            private static readonly Font NameFont = new Font("Segoe UI Semibold", 11.25F);
            private static readonly Font MetaFont = new Font("Segoe UI", 9F);
            private static readonly Font AvatarFont = new Font("Segoe UI Semibold", 10.5F);
            private static readonly Font GlyphFont = new Font("Segoe MDL2 Assets", 10F);

            private int _hover = -1;

            public RecentList()
            {
                DoubleBuffered = true;
                BorderStyle = System.Windows.Forms.BorderStyle.None;
                DrawMode = DrawMode.OwnerDrawFixed;
                ItemHeight = RowH;
                IntegralHeight = false;
                BackColor = Color.White;
            }

            public int HoverIndex { get { return _hover; } }

            public bool UpdateHover(Point p)
            {
                int idx = IndexFromPoint(p);
                if (idx == _hover) return false;
                InvalidateItem(_hover);
                InvalidateItem(idx);
                _hover = idx;
                return true;
            }

            public void ClearHover()
            {
                if (_hover < 0) return;
                InvalidateItem(_hover);
                _hover = -1;
            }

            private void InvalidateItem(int index)
            {
                if (index >= 0 && index < Items.Count) Invalidate(GetItemRectangle(index));
            }

            public RowHit HitRow(int index, Point p)
            {
                Rectangle r = GetItemRectangle(index);
                Rectangle edit = new Rectangle(r.Right - 72, r.Top + 14, 28, 28);
                Rectangle del = new Rectangle(r.Right - 38, r.Top + 14, 28, 28);
                if (del.Contains(p)) return RowHit.Delete;
                if (edit.Contains(p)) return RowHit.Edit;
                if (r.Contains(p)) return RowHit.Row;
                return RowHit.None;
            }

            protected override void OnDrawItem(DrawItemEventArgs e)
            {
                if (e.Index < 0 || e.Index >= Items.Count) { e.DrawBackground(); return; }
                HistoryStore.Entry en = Items[e.Index] as HistoryStore.Entry;
                // paint the full item bounds ourselves: e.DrawBackground() uses
                // SystemColors.Highlight for selected items, which would leak
                // around the inset card as a blue outline
                using (SolidBrush b = new SolidBrush(Color.White))
                    e.Graphics.FillRectangle(b, e.Bounds);
                if (en == null) return;

                bool sel = (e.State & DrawItemState.Selected) != 0;
                bool hov = e.Index == _hover;
                Rectangle card = new Rectangle(e.Bounds.X + 4, e.Bounds.Y + 1, e.Bounds.Width - 8, e.Bounds.Height - 2);

                Color back = sel ? SelBack : hov ? HoverBack : Color.White;
                using (GraphicsPath path = Rounded(card, 6))
                using (SolidBrush b = new SolidBrush(back))
                    e.Graphics.FillPath(b, path);
                if (sel)
                    using (SolidBrush b = new SolidBrush(Accent))
                        e.Graphics.FillRectangle(b, card.X, card.Y + 12, 3, card.Height - 24);

                // avatar chip: first character on a hue derived from the server name
                string label = string.IsNullOrEmpty(en.Server) ? "?" : en.Server.Substring(0, 1).ToUpperInvariant();
                int hue = 0;
                foreach (char c in en.Server ?? "") hue = hue * 31 + c;
                Color chipBack = AvatarHues[(hue & 0x7fffffff) % AvatarHues.Length];
                Rectangle chip = new Rectangle(card.X + 12, card.Y + 13, 28, 28);
                using (GraphicsPath path = Rounded(chip, 7))
                using (SolidBrush b = new SolidBrush(chipBack))
                    e.Graphics.FillPath(b, path);
                TextRenderer.DrawText(e.Graphics, label, AvatarFont, chip, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                int tx = chip.Right + 14;
                int tw = card.Right - tx - 96;
                TextRenderer.DrawText(e.Graphics, en.Server, NameFont,
                    new Rectangle(tx, card.Y + 8, tw, 20), Ink,
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                if (!string.IsNullOrEmpty(en.User))
                    TextRenderer.DrawText(e.Graphics, en.User, MetaFont,
                        new Rectangle(tx, card.Y + 31, tw, 16), Sub,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                if (!hov)
                    TextRenderer.DrawText(e.Graphics, en.Last.ToString("yyyy-MM-dd HH:mm"), MetaFont,
                        new Rectangle(card.Right - 150, card.Y + 31, 138, 16), Sub,
                        TextFormatFlags.Right | TextFormatFlags.SingleLine);
                else
                {
                    // hover swaps the timestamp for edit/delete actions
                    TextRenderer.DrawText(e.Graphics, "", GlyphFont,
                        new Rectangle(card.Right - 72, card.Y + 13, 28, 28), Sub,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    TextRenderer.DrawText(e.Graphics, "", GlyphFont,
                        new Rectangle(card.Right - 38, card.Y + 13, 28, 28), Sub,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
            }

            private static GraphicsPath Rounded(Rectangle r, int rad)
            {
                var p = new GraphicsPath();
                int d = rad * 2;
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }
        }

        private readonly Dictionary<TabPage, Session> _sessions = new Dictionary<TabPage, Session>();

        public MainForm(string[] args)
        {
            _autoServer = (args != null && args.Length > 0) ? args[0] : null;

            Text = "RdpTabs v" + AppVersion();
            Icon = LoadAppIcon();   // explicit: Form.Icon's implicit default kept the old icon
            CleanupOldBinary();     // leftover from a previous self-update
            Log.W("exe dir writable: " + ExeDirWritable());   // false = self-update cannot install (handled on update failure)
            ClientSize = new Size(1100, 700);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);

            // start page: recent connections, shown while no session is open
            _startPanel = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Color.White };
            var startInner = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
            var startHeading = new Label
            {
                Text = "Recent connections",
                Font = new Font("Segoe UI Semibold", 14.5F),
                ForeColor = Color.FromArgb(27, 27, 27),
                BackColor = Color.Transparent,
                Location = new Point(24, 18),
                AutoSize = true
            };
            _startCount = new Label
            {
                ForeColor = Color.FromArgb(110, 110, 110),
                BackColor = Color.Transparent,
                Location = new Point(24, 50),
                AutoSize = true
            };
            var newConnBtn = MakeAccentButton("+  New connection", new Size(148, 32));
            newConnBtn.Click += delegate { OpenConnect(null, null, null); };
            var headerDivider = new Label { BackColor = Color.FromArgb(232, 232, 232) };
            _historyList = new RecentList { Dock = DockStyle.Fill };
            _historyList.DoubleClick += delegate { OpenSelectedHistory(); };
            _historyList.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter)
                {
                    OpenSelectedHistory();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                if (e.KeyCode == Keys.Delete) DeleteSelectedHistory();
            };
            _historyList.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (_historyList.UpdateHover(e.Location))
                    _historyList.Cursor = _historyList.HoverIndex >= 0 ? Cursors.Hand : Cursors.Default;
            };
            _historyList.MouseLeave += delegate { _historyList.ClearHover(); };
            _historyList.MouseClick += delegate(object s, MouseEventArgs e)
            {
                int idx = _historyList.IndexFromPoint(e.Location);
                if (idx < 0) return;
                if (e.Button == MouseButtons.Left)
                {
                    RecentList.RowHit hit = _historyList.HitRow(idx, e.Location);
                    if (hit == RecentList.RowHit.Edit) { _historyList.SelectedIndex = idx; EditSelectedHistory(); }
                    else if (hit == RecentList.RowHit.Delete) { _historyList.SelectedIndex = idx; DeleteSelectedHistory(); }
                    else _historyList.SelectedIndex = idx;
                }
                else if (e.Button == MouseButtons.Right)
                {
                    _historyList.SelectedIndex = idx;   // right-click selects, then menu acts on it
                }
            };
            var historyMenu = new ContextMenuStrip();
            historyMenu.Items.Add("Connect", null, delegate { OpenSelectedHistory(); });
            historyMenu.Items.Add("Edit...", null, delegate { EditSelectedHistory(); });
            historyMenu.Items.Add("Delete", null, delegate { DeleteSelectedHistory(); });
            historyMenu.Items.Add(new ToolStripSeparator());
            historyMenu.Items.Add("Clear all", null, delegate { ClearAllHistory(); });
            _historyList.ContextMenuStrip = historyMenu;
            var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 16, 16), BackColor = Color.White };
            listHost.Controls.Add(_historyList);
            // empty state: an invitation to act, not an apology
            _emptyPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Visible = false };
            var emptyTitle = new Label
            {
                Text = "No connections yet",
                Font = new Font("Segoe UI Semibold", 13F),
                ForeColor = Color.FromArgb(27, 27, 27),
                BackColor = Color.Transparent,
                AutoSize = true
            };
            var emptyBody = new Label
            {
                Text = "Connect to a machine and it will appear here.",
                ForeColor = Color.FromArgb(110, 110, 110),
                BackColor = Color.Transparent,
                AutoSize = true
            };
            var emptyBtn = MakeAccentButton("+  New connection", new Size(148, 32));
            emptyBtn.Click += delegate { OpenConnect(null, null, null); };
            _emptyPanel.Controls.Add(emptyTitle);
            _emptyPanel.Controls.Add(emptyBody);
            _emptyPanel.Controls.Add(emptyBtn);
            EventHandler recenterEmpty = delegate
            {
                Size ts = TextRenderer.MeasureText(emptyTitle.Text, emptyTitle.Font);
                Size bs = TextRenderer.MeasureText(emptyBody.Text, emptyBody.Font);
                int total = ts.Height + 10 + bs.Height + 24 + emptyBtn.Height;
                int y = Math.Max(16, (_emptyPanel.Height - total) / 2 - 24);
                emptyTitle.Location = new Point((_emptyPanel.Width - ts.Width) / 2, y);
                emptyBody.Location = new Point((_emptyPanel.Width - bs.Width) / 2, y + ts.Height + 10);
                emptyBtn.Location = new Point((_emptyPanel.Width - emptyBtn.Width) / 2, y + ts.Height + 10 + bs.Height + 24);
            };
            _emptyPanel.Resize += recenterEmpty;
            recenterEmpty(null, null);
            var header = new Panel { Dock = DockStyle.Top, Height = 80, BackColor = Color.White };
            header.Controls.Add(startHeading);
            header.Controls.Add(_startCount);
            header.Controls.Add(newConnBtn);
            header.Controls.Add(headerDivider);
            // anchor deltas are captured against the panel's default 200px width
            // at add time and push the button off-screen once docked; position
            // explicitly on resize instead
            EventHandler layoutHeader = delegate
            {
                newConnBtn.Location = new Point(header.Width - 24 - newConnBtn.Width, 18);
                headerDivider.Location = new Point(24, 78);
                headerDivider.Size = new Size(header.Width - 48, 1);
            };
            header.Resize += layoutHeader;
            layoutHeader(null, null);
            startInner.Controls.Add(listHost);       // Dock=Fill first: docks yield to the Top band
            startInner.Controls.Add(_emptyPanel);
            startInner.Controls.Add(header);
            _startPanel.Controls.Add(startInner);

            // Moving between monitors of different DPI keeps the logical size, so no
            // Resize event fires; realign the session scale explicitly.
            DpiChanged += delegate(object sender, DpiChangedEventArgs e)
            {
                foreach (Session s in _sessions.Values) ScheduleRemoteSizeUpdate(s, 300);
            };

            _tabs = new TabControl { Dock = DockStyle.Fill };
            _tabs.MouseClick += OnTabMouseClick;

            // windowed-mode tab strip overlays: "+" to open a connection at the
            // right end of the header row, per-tab close marks (menu removed —
            // it duplicated the New connection entry)
            _addTabMark = new Label
            {
                Text = "+",
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(90, 90, 90),
                BackColor = Color.Transparent,
                Size = new Size(24, 26),
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand,
                Visible = false
            };
            _addTabMark.Click += delegate { OpenConnect(null, null, null); };
            Controls.Add(_addTabMark);
            _addTabMark.BringToFront();

            _statusTimer = new Timer { Interval = 1000 };
            _statusTimer.Tick += delegate { RefreshStatus(); };
            _statusTimer.Start();

            _latencyTimer.Tick += delegate { TickLatency(); };
            _latencyTimer.Start();

            _shortcutTimer = new Timer();
            StartShortcutTimer();

            _fsPanel = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Color.Black };
            _bar.SwitchRequested = delegate(TabPage page)
            {
                SwitchFullscreenTo(page);
                Activate();            // chip click is explicit intent: focus the session
                _bar.BringToFront();   // activation pushed the main form above the bar
            };
            _bar.CloseActiveRequested = delegate { if (_fsSession != null) ConfirmCloseSession(_fsSession.Page); };
            _bar.ChipCloseRequested = delegate(TabPage page) { ConfirmCloseSession(page); };
            _bar.ChipReconnectRequested = delegate(TabPage page)
            {
                Session s;
                if (_sessions.TryGetValue(page, out s)) ReconnectSession(s);
            };
            _bar.NewRequested = delegate { OpenConnect(null, null, null); };
            _bar.MinimizeRequested = delegate { WindowState = FormWindowState.Minimized; };
            _bar.RestoreRequested = delegate { ExitFullscreen(); Activate(); };   // un-maximize == leave fullscreen
            // bar opacity: apply the saved preset, persist user changes
            int savedPct;
            if (!int.TryParse(SettingsStore.Get("barOpacity", "100"), out savedPct)) savedPct = 100;
            _bar.SetOpacityPercent(savedPct);
            _bar.OpacityChanged = delegate(int pct) { SettingsStore.Set("barOpacity", pct.ToString()); };
            FormClosed += delegate { _latencyTimer.Dispose(); _bar.Dispose(); _tray.Dispose(); };
            // Tray icon: resident (always visible) while the app runs.
            // Note: hiding via Hide() removes the taskbar button too; we never
            // toggle ShowInTaskbar at runtime because that recreates the form
            // handle (and every child, including the RDP ActiveX).
            _tray = new NotifyIcon { Icon = Icon, Text = "RdpTabs", Visible = true };
            _tray.MouseClick += delegate(object src, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) RestoreFromTray();
            };
            ContextMenuStrip trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("Open", null, delegate { RestoreFromTray(); });
            trayMenu.Items.Add("Check for updates", null, delegate { CheckForUpdates(false); });
            trayMenu.Items.Add("Exit", null, delegate { _forceExit = true; Close(); });
            _tray.ContextMenuStrip = trayMenu;
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (_forceExit) return;                                 // Exit from the tray menu
                if (e.CloseReason != CloseReason.UserClosing) return;   // never block shutdown / logoff
                int live = 0;
                foreach (Session s in _sessions.Values) { if (SafeConnected(s.Ocx) != 0) live++; }
                if (live == 0) return;
                DialogResult r = AskCloseAction(live);
                if (r == DialogResult.No) { e.Cancel = true; HideToTray(); return; }
                if (r != DialogResult.Yes) e.Cancel = true;   // Cancel keeps everything as-is
            };

            Controls.Add(_startPanel);
            Controls.Add(_fsPanel);
            Controls.Add(_tabs);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_autoServer != null)
                AddSession(_autoServer, "", "", "", false);   // command-line auto-connect
            RefreshStartPage();
            _bar.OwnerForm = this;   // the bar's 250ms state machine reads .Handle live (recreation-proof)
            // an update downloaded earlier but not applied still waits here
            BeginInvoke((MethodInvoker)delegate { OfferPendingUpdate(); });
            // silent update check once per start, after the UI has settled
            Timer updateTimer = new Timer { Interval = 3000 };
            updateTimer.Tick += delegate
            {
                updateTimer.Stop();
                updateTimer.Dispose();
                CheckForUpdates(true);
            };
            updateTimer.Start();
        }

        // Form.Icon's implicit default does not reliably follow the /win32icon
        // resource (measured: tray + taskbar kept the old icon after the exe
        // resource changed), so extract the exe icon explicitly.
        private static Icon LoadAppIcon()
        {
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { return SystemIcons.Application; }
        }

        // ---- version + self-update against GitHub Releases ----
        // Release flow: push a tag vN.N.N -> CI builds with /version:N.N.N and
        // attaches bin/RdpTabs.exe to the release. The updater resolves the
        // latest tag via the releases/latest REDIRECT (302 Location), not the
        // REST API: unauthenticated API quota is 60/h per exit IP, which dies
        // instantly on shared proxy exits. Asset URLs are constructed from the
        // tag; the download CDN is not rate limited.

        private const string RepoSlug = "weeklyforge/RdpTabs";

        private static string AppVersion()
        {
            return Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        }

        private static void CleanupOldBinary()
        {
            try
            {
                string old = Application.ExecutablePath + ".old";
                if (File.Exists(old)) File.Delete(old);
            }
            catch (Exception ex) { Log.W("cleanup .old failed: " + ex.Message); }
        }

        // silent=true: only surface a dialog when a newer version exists
        private void CheckForUpdates(bool silent)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                string latest = null;
                string error = null;
                try { latest = FetchLatestTag(); }
                catch (Exception ex) { error = ex.Message; Log.W("update check failed: " + ex.Message); }

                if (error != null)
                {
                    if (!silent) BeginInvoke((MethodInvoker)delegate
                    {
                        MessageBox.Show(this, "Update check failed:\n\n" + error,
                            "Check for updates", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    });
                    return;
                }
                if (latest == null)
                {
                    if (!silent) BeginInvoke((MethodInvoker)delegate
                    {
                        MessageBox.Show(this, "No releases found in " + RepoSlug + ".",
                            "Check for updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    });
                    return;
                }
                if (CompareVersions(latest, AppVersion()) > 0)
                {
                    BeginInvoke((MethodInvoker)delegate { DownloadUpdate(latest); });
                }
                else if (!silent)
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        MessageBox.Show(this, "You are running the latest version (" + AppVersion() + ").",
                            "Check for updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    });
                }
            });
        }

        private static string FetchLatestTag()
        {
            // /releases/latest 302s to /releases/tag/vX.Y.Z (or to /releases
            // when no release exists). The redirect is not API-rate-limited.
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(
                "https://github.com/" + RepoSlug + "/releases/latest");
            req.UserAgent = "RdpTabs-Updater";
            req.AllowAutoRedirect = false;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                string loc = resp.Headers["Location"];
                Match m = Regex.Match(loc ?? "", "/tag/v?([0-9.]+)$");
                return m.Success ? m.Groups[1].Value : null;
            }
        }

        private static int CompareVersions(string a, string b)
        {
            string[] pa = a.Split('.'), pb = b.Split('.');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                int va = i < pa.Length ? int.Parse(pa[i]) : 0;
                int vb = i < pb.Length ? int.Parse(pb[i]) : 0;
                if (va != vb) return va - vb;
            }
            return 0;
        }

        // Runs on the UI thread but moves the work to the pool. Both the silent
        // startup check and the tray entry funnel here: download first, ask
        // only when the file is ready.
        private void DownloadUpdate(string latest)
        {
            if (_downloading) return;
            _downloading = true;
            string tmp = Application.ExecutablePath + ".new";
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string url = FetchAssetUrl(latest);
                    Log.W("downloading update " + latest + " from " + url);
                    using (WebClient wc = new WebClient())
                    {
                        wc.Headers.Add("User-Agent", "RdpTabs-Updater");
                        wc.DownloadFile(url, tmp);
                    }
                    AssemblyName.GetAssemblyName(tmp);   // throws on a partial/corrupt file
                    Log.W("update " + latest + " downloaded, offering restart");
                    BeginInvoke((MethodInvoker)delegate { OfferRestart(latest); });
                }
                catch (Exception ex)
                {
                    Log.W("update download failed: " + ex);   // full text: WebClientException.Message is generic, the inner one is not
                    BeginInvoke((MethodInvoker)delegate { HandleUpdateFailure(latest, ex); });
                    try { File.Delete(tmp); } catch { }
                }
                finally { _downloading = false; }
            });
        }

        private static string FetchAssetUrl(string latest)
        {
            return "https://github.com/" + RepoSlug + "/releases/download/v"
                 + latest + "/RdpTabs.exe";
        }

        // Runs on the UI thread after a failed download. When the real cause is
        // a non-writable install directory (elevated-created dirs are often
        // "modify existing only", which blocks both the .new download file and
        // the log), offer a one-click elevated repair and retry instead of a
        // dead-end error; otherwise show the inner message.
        private void HandleUpdateFailure(string latest, Exception ex)
        {
            Exception inner = ex.InnerException ?? ex;
            if (ExeDirWritable())
            {
                MessageBox.Show(this, "Update download failed:\n\n" + inner.Message,
                    "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            DialogResult r = MessageBox.Show(this,
                "The install directory is not writable, so the update cannot be saved:\n" +
                AppDomain.CurrentDomain.BaseDirectory + "\n\n" +
                "Grant write access now? Windows will ask for admin approval once.",
                "Update failed", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            if (!RepairExeDirAcl() || !ExeDirWritable())
            {
                MessageBox.Show(this,
                    "Still not writable — fix the folder permissions manually:\n" +
                    AppDomain.CurrentDomain.BaseDirectory,
                    "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Log.W("exe dir writable after ACL repair, retrying update " + latest);
            DownloadUpdate(latest);   // _downloading was already reset by the pool thread's finally
        }

        private static bool ExeDirWritable()
        {
            try
            {
                string probe = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "write-probe.tmp");
                using (File.Open(probe, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)) { }
                try { File.Delete(probe); } catch { }
                return true;
            }
            catch { return false; }
        }

        // Same grant as the manual fix: Users (well-known SID) modify,
        // inheritable. Requires the user to approve the UAC prompt.
        private static bool RepairExeDirAcl()
        {
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                string args = "\"" + dir + "\" /grant \"*S-1-5-32-545:(OI)(CI)M\" /T";
                using (Process p = Process.Start(new ProcessStartInfo("icacls.exe", args)
                {
                    Verb = "runas",
                    UseShellExecute = true
                }))
                {
                    if (p == null) return false;
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                Log.W("ACL repair failed: " + ex.Message);   // a declined UAC prompt lands here
                return false;
            }
        }

        private void OfferRestart(string latest)
        {
            DialogResult r = MessageBox.Show(this,
                "RdpTabs " + latest + " has been downloaded.\n\nRestart now to apply the update?",
                "Update ready", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r == DialogResult.Yes) ApplyUpdate();
        }

        // rename dance: the running exe cannot be overwritten but can be
        // renamed. Both moves retry briefly (antivirus scanners hold a lock on
        // a freshly written exe) and roll back if the second move fails -
        // otherwise the exe disappears from disk entirely (seen once: move1
        // ok, move2 threw on an AV lock, the app survived only via the
        // renamed file and nothing could start it again).
        private void ApplyUpdate()
        {
            string exe = Application.ExecutablePath;
            string bak = exe + ".old";
            string tmp = exe + ".new";
            try
            {
                if (!File.Exists(tmp)) throw new Exception("downloaded file " + tmp + " is gone");
                if (File.Exists(bak)) File.Delete(bak);
                MoveWithRetry(exe, bak);
                try
                {
                    MoveWithRetry(tmp, exe);
                }
                catch
                {
                    MoveWithRetry(bak, exe);   // roll back: the exe must not vanish
                    throw;
                }
                Log.W("update applied, restarting");
                Process.Start(exe);
                _forceExit = true;
                Close();
            }
            catch (Exception ex)
            {
                Log.W("update apply failed: " + ex.Message);
                MessageBox.Show(this, "Update failed:\n\n" + ex.Message,
                    "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void MoveWithRetry(string from, string to)
        {
            for (int i = 0; ; i++)
            {
                try { File.Move(from, to); return; }
                catch (IOException ex)
                {
                    if (i >= 5) throw;
                    Log.W("move retry " + (i + 1) + ": " + ex.Message);
                    System.Threading.Thread.Sleep(200);
                }
            }
        }

        // At startup: an update downloaded earlier but not applied (the user
        // chose "not now"). A corrupt leftover fails the assembly read and is
        // deleted instead of being offered.
        private void OfferPendingUpdate()
        {
            string tmp = Application.ExecutablePath + ".new";
            try
            {
                if (!File.Exists(tmp)) return;
                AssemblyName.GetAssemblyName(tmp);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                return;
            }
            DialogResult r = MessageBox.Show(this,
                "A downloaded update is waiting to be applied.\n\nRestart now to apply it?",
                "Update ready", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r == DialogResult.Yes) ApplyUpdate();
        }

        // ---- close flow: exit (disconnect all) vs minimize-to-tray ----

        private DialogResult AskCloseAction(int live)
        {
            using (Form dlg = new Form())
            {
                dlg.Text = "Close RdpTabs";
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(430, 116);
                dlg.Font = Font;

                Label msg = new Label
                {
                    Text = live + " remote session(s) are active.\nWhat should happen on close?",
                    Location = new Point(14, 14),
                    Size = new Size(400, 44)
                };
                Button bExit = new Button
                {
                    Text = "Exit (disconnect all)",
                    DialogResult = DialogResult.Yes,
                    Location = new Point(14, 70),
                    Size = new Size(160, 30)
                };
                Button bTray = new Button
                {
                    Text = "Minimize to tray",
                    DialogResult = DialogResult.No,
                    Location = new Point(182, 70),
                    Size = new Size(130, 30)
                };
                Button bCancel = new Button
                {
                    Text = "Cancel",
                    DialogResult = DialogResult.Cancel,
                    Location = new Point(320, 70),
                    Size = new Size(96, 30)
                };
                dlg.Controls.AddRange(new Control[] { msg, bExit, bTray, bCancel });
                dlg.CancelButton = bCancel;
                return dlg.ShowDialog(this);
            }
        }

        private void HideToTray()
        {
            _tray.Visible = true;
            Hide();   // taskbar button goes away with the window; no handle recreation
        }

        private void RestoreFromTray()
        {
            Show();   // icon stays: resident by design
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        // ---- host shortcut: Ctrl+N via GetAsyncKeyState polling ----
        // Why polling: every event-driven mechanism failed or conflicted here
        // (all measured 2026-12-11):
        //   * IMessageFilter: bypassed while the OLE control is UI-active — its
        //     TranslateAccelerator eats keydowns before thread filters run.
        //   * managed thread WH_KEYBOARD hook: froze the app on the first key.
        //   * RegisterRawInputDevices: keyboard raw-input registration is
        //     process-level, last call wins — our sink replaced the RDP
        //     control's own grab and Win / Win+R forwarding broke.
        // The control must own the keyboard raw-input registration, so the host
        // shortcut polls global key state instead: no hooks, no filters, no
        // registration, works in every focus phase. 50 ms UI-thread timer.
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private readonly Timer _shortcutTimer;
        private bool _nWasDown;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private void StartShortcutTimer()
        {
            _shortcutTimer.Interval = 50;
            _shortcutTimer.Tick += delegate { CheckShortcut(); };
            _shortcutTimer.Start();
            Log.W("shortcut poll timer started (50ms)");
        }

        private static int _pollTicks;

        private void CheckShortcut()
        {
            bool nDown = (GetAsyncKeyState((int)Keys.N) & 0x8000) != 0;
            if (++_pollTicks <= 40)   // temporary heartbeat for the first 2 seconds
                Log.W(string.Format("poll tick {0}: nDown={1}", _pollTicks, nDown));

            if (!nDown)
            {
                _nWasDown = false;
                return;
            }
            if (_nWasDown) return;   // held or auto-repeat: fire once per press
            _nWasDown = true;

            bool ctrl = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
            bool alt = (GetAsyncKeyState(VkMenu) & 0x8000) != 0;
            if (!ctrl || alt) return;   // plain typing stays out of the log

            IntPtr fg = GetForegroundWindow();
            uint pid = 0;
            uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out pid);
            int ourPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            Log.W(string.Format("poll: Ctrl+N fgThread={0} fgPid={1} ourPid={2} dialogOpen={3}",
                fgThread, pid, ourPid, _dialogOpen));
            if (fg == IntPtr.Zero || pid != ourPid) return;   // foreground must be one of our windows (any thread)
            if (_dialogOpen) return;
            Log.W("shortcut poll: Ctrl+N, opening dialog");
            RequestNewConnection();
        }

        // ---- fullscreen, mstsc style: maximize == fullscreen ----
        // Entering is driven by the window state transition (see OnResize), not by
        // a key or menu command. FormBorderStyle=None while WindowState stays
        // Maximized covers the whole screen including the taskbar.

        private Session ActiveSession
        {
            get
            {
                return _tabs.SelectedTab != null && _sessions.ContainsKey(_tabs.SelectedTab)
                    ? _sessions[_tabs.SelectedTab]
                    : null;
            }
        }

        private FormWindowState _lastWindowState = FormWindowState.Normal;

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_fullscreen) CenterBar();
            LayoutTabOverlays();
            if (_fsTransition) { _lastWindowState = WindowState; return; }
            if (WindowState == _lastWindowState) return;
            FormWindowState prev = _lastWindowState;
            _lastWindowState = WindowState;
            if (WindowState == FormWindowState.Maximized && prev == FormWindowState.Normal && !_fullscreen)
                EnterFullscreen();                    // maximize == go fullscreen (mstsc style)
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        // Diagnostic: describe a window (pid + class) for the focus-trail logs.
        private static string DescribeWindow(IntPtr h)
        {
            if (h == IntPtr.Zero) return "null";
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            var sb = new System.Text.StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return "pid=" + pid + " class=" + sb + " hwnd=" + h;
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            Log.W("form OnActivated, fg " + DescribeWindow(GetForegroundWindow()));
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Log.W("form OnDeactivate, fg " + DescribeWindow(GetForegroundWindow()));
        }

        private void EnterFullscreen()
        {
            if (_fullscreen || _fsTransition) return;
            Session s = ActiveSession;
            if (s == null) return;   // plain maximized window: nothing to full-screen yet
            _fsTransition = true;
            try
            {
                _fullscreen = true;
                _fsSession = s;
                _savedBounds = RestoreBounds;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Normal;
                Bounds = Screen.FromControl(this).Bounds;   // cover the taskbar too
                _tabs.Visible = false;
                _fsPanel.Visible = true;
                _bar.MinWidth = Math.Min(Screen.FromControl(this).Bounds.Width * 42 / 100, 900);
                MoveToFullscreen(s);
                _bar.SetHasSessions(true);   // UpdateBarState shows + topmosts it
                _bar.Redraw();
                CenterBar();
                LayoutTabOverlays();
                _lastWindowState = FormWindowState.Normal;
                Log.W("fullscreen on: " + Convert.ToString(s.Page.Tag));
            }
            finally { _fsTransition = false; }
        }

        private void ExitFullscreen()
        {
            if (!_fullscreen || _fsTransition) return;
            _fsTransition = true;
            try
            {
                _fullscreen = false;
                // bring every parked session back to its tab (they all live in
                // the fullscreen panel while fullscreen)
                foreach (KeyValuePair<TabPage, Session> kv in _sessions)
                {
                    if (kv.Value.Rdp.Parent == _fsPanel) ReturnToTab(kv.Value);
                }
                if (_fsSession != null && _sessions.ContainsValue(_fsSession))
                {
                    _tabs.SelectedTab = _fsSession.Page;
                }
                _fsSession = null;
                _fsPanel.Visible = false;
                _bar.SetHasSessions(false);   // UpdateBarState hides it
                _tabs.Visible = true;
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = _savedBounds;
                _lastWindowState = FormWindowState.Normal;
                Log.W("fullscreen off");
            }
            finally { _fsTransition = false; }
            LayoutTabOverlays();
            RefreshStartPage();
        }

        private void MoveToFullscreen(Session s)
        {
            if (s.Rdp.Parent != _fsPanel)
            {
                _fsPanel.Controls.Add(s.Rdp);   // re-parent: same trick native mstsc uses
                s.Rdp.Dock = DockStyle.Fill;
                // re-parenting recreates the OCX window and the remote framebuffer
                // display goes black — a hide/show cycle restores the rendering
                // (verified: switching away and back used to fix it)
                s.Rdp.Visible = false;
                BeginInvoke((MethodInvoker)delegate
                {
                    s.Rdp.Visible = true;
                    s.Rdp.Focus();
                    RefreshBarChips(true);
                });
            }
            else
            {
                s.Rdp.Visible = true;
                s.Rdp.BringToFront();
                s.Rdp.Focus();
                RefreshBarChips(true);
            }
        }

        private void ReturnToTab(Session s)
        {
            s.Page.Controls.Add(s.Rdp);
            s.Rdp.Dock = DockStyle.Fill;
            s.Rdp.Visible = true;
        }

        private void SwitchFullscreenTo(TabPage page)
        {
            Session s;
            if (!_sessions.TryGetValue(page, out s)) return;
            // Park the previous session INSIDE the fullscreen panel (hidden):
            // its remote keeps the fullscreen resolution, so switching back
            // needs no resize at all. Re-parenting to the tab page would ask
            // the server to shrink and then re-grow on every switch.
            if (_fsSession != null && _fsSession != s && _sessions.ContainsValue(_fsSession))
                _fsSession.Rdp.Visible = false;
            _fsSession = s;
            MoveToFullscreen(s);
        }

        private void CenterBar()
        {
            // horizontal only: the bar window owns its vertical position (auto-hide slide)
            _bar.CenterHorizontally(Screen.FromControl(this));
        }

        private void RefreshBarChips(bool force)
        {
            var chips = new List<ConnectionBarWindow.ChipInfo>();
            var sig = new System.Text.StringBuilder();
            foreach (KeyValuePair<TabPage, Session> kv in _sessions)
            {
                Session s = kv.Value;
                int state = SafeConnected(s.Ocx);
                bool active = _fullscreen && s == _fsSession;
                chips.Add(new ConnectionBarWindow.ChipInfo
                {
                    Name = Convert.ToString(kv.Key.Tag),
                    Page = kv.Key,
                    State = state,
                    Quality = s.Quality,
                    LatencyMs = s.LatencyMs,
                    Active = active
                });
                sig.Append(kv.Key.Tag).Append(':').Append(state).Append(active ? '*' : ' ').Append(s.LatencyMs).Append('|');
            }
            string text = sig.ToString();
            if (!force && text == _chipSig) return;
            _chipSig = text;
            _bar.SetChips(chips);
            CenterBar();
        }

        // Connection bar latency readout: ICMP-probe the fullscreen session's
        // server every 3 s on a worker thread and post the result back. The
        // RDP event's rtt only arrives when conditions CHANGE (a LAN can sit
        // silent for minutes), so a periodic plain echo is what keeps the
        // readout current. Failures show "--"; unknown shows nothing.
        private void TickLatency()
        {
            Session s = _fullscreen ? _fsSession : null;
            if (s == null || s.Ocx == null) return;
            if (SafeConnected(s.Ocx) != 1)
            {
                if (s.LatencyMs != -1) { s.LatencyMs = -1; RefreshBarChips(false); }
                return;
            }
            if (s.LatencyBusy || string.IsNullOrEmpty(s.Server)) return;
            s.LatencyBusy = true;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate(object o)
            {
                var sess = (Session)o;
                IPAddress ip = sess.LatencyIp;
                if (ip == null) ip = ResolveLatencyIp(sess.Server);
                int ms = ip == null ? -2 : LatencyPing.Echo(ip);
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        sess.LatencyBusy = false;
                        sess.LatencyIp = ip;
                        sess.LatencyMs = ms;
                        RefreshBarChips(false);
                    });
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }, s);
        }

        private static IPAddress ResolveLatencyIp(string server)
        {
            IPAddress ip;
            if (IPAddress.TryParse(server, out ip)) return ip;
            try
            {
                foreach (IPAddress a in Dns.GetHostAddresses(server))
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a;
            }
            catch { }
            return null;
        }

        private bool _dialogOpen;

        internal void RequestNewConnection()
        {
            BeginInvoke((MethodInvoker)delegate { OpenConnect(null, null, null); });
        }

        private void OpenConnect(string presetServer, string presetUser, string presetPassword, SessionConfig presetConfig = null)
        {
            if (_dialogOpen)
            {
                Log.W("open dialog requested but one is already up (ignored)");
                return;
            }
            _dialogOpen = true;
            Log.W("connect dialog opening");
            try
            {
                using (var dlg = new ConnectForm(presetServer, presetUser, presetPassword, presetConfig))
                {
                    DialogResult r = dlg.ShowDialog(this);
                    Log.W("connect dialog closed, result=" + r);
                    if (r != DialogResult.OK) return;
                    if (dlg.Server.Length == 0) return;
                    Session open = FindOpenSessionByServer(dlg.Server);
                    if (open != null)
                    {
                        FocusSession(open);
                        // retrying a dropped server from "+" reconnects it instead of a silent no-op
                        if (SafeConnected(open.Ocx) == 0) ReconnectSession(open);
                        return;
                    }
                    // empty password box: try the Credential Manager (seeds via
                    // a previous save or cmdkey /generic:TERMSRV/<host>)
                    CredManStore.Credentials cc = null;
                    string pwd = dlg.Password;
                    if (pwd.Length == 0)
                    {
                        cc = CredManStore.Get(dlg.Server);
                        if (cc != null)
                        {
                            pwd = cc.Password;
                            Log.W("password from credential manager for '" + dlg.Server + "'");
                        }
                    }
                    string connectUser = dlg.UserName;
                    if (connectUser.Length == 0 && cc != null && !string.IsNullOrEmpty(cc.User)) connectUser = cc.User;
                    // Save checkbox writes the Credential Manager (the DPAPI
                    // column is retired for this server once credman holds it;
                    // a failed write keeps the column intact)
                    bool savedToCredman = false;
                    if (dlg.SavePassword)
                        savedToCredman = CredManStore.Set(dlg.Server, dlg.UserName, dlg.Password);
                    AddSession(dlg.Server, connectUser, pwd, dlg.Domain, dlg.SavePassword, dlg.Config, savedToCredman || cc != null);
                }
            }
            finally
            {
                _dialogOpen = false;
            }
        }

        // per-server config from history (cmdline auto-connect path)
        private static SessionConfig LoadConfigFor(string server)
        {
            foreach (HistoryStore.Entry e in HistoryStore.Load())
                if (string.Equals(e.Server, server, StringComparison.OrdinalIgnoreCase))
                    return SessionConfig.Parse(e.Config);
            return new SessionConfig();
        }

        private void AddSession(string server, string user, string password, string domain, bool savePassword, SessionConfig cfg = null, bool clearDpapi = false)
        {
            AxRdpClient rdp;
            try
            {
                // Do NOT force the handle here: creating it before the control is
                // parented leaves it without a real window, and Connect() then
                // fails with "internal error". Handle creation happens after the
                // page is sited (see the BeginInvoke below).
                rdp = new AxRdpClient { Dock = DockStyle.Fill };
            }
            catch (Exception ex)
            {
                Log.W("control create failed: " + ex);
                MessageBox.Show(this, "RDP control could not be created:\n\n" + ex,
                    "RDP ActiveX unavailable", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var page = new TabPage(server) { Padding = new Padding(2), Tag = server };
            page.Controls.Add(rdp);
            _tabs.TabPages.Add(page);
            _tabs.SelectedTab = page;

            // per-tab close mark, drawn as an overlay on the header row
            var closeMark = new Label
            {
                Text = "✕",
                Font = new Font("Segoe UI", 9F),
                ForeColor = Color.FromArgb(130, 130, 130),
                BackColor = Color.Transparent,
                Size = new Size(18, 20),
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand,
                Visible = false
            };
            closeMark.Click += delegate { ConfirmCloseSession(page); };
            closeMark.MouseEnter += delegate { closeMark.ForeColor = Color.FromArgb(196, 43, 28); };
            closeMark.MouseLeave += delegate { closeMark.ForeColor = Color.FromArgb(130, 130, 130); };
            Controls.Add(closeMark);
            closeMark.BringToFront();
            _closeMarks[page] = closeMark;

            var session = new Session { Page = page, Rdp = rdp };
            _sessions.Add(page, session);
            session.Server = server;
            session.UserName = user;
            session.Domain = domain;
            session.Password = password;
            session.SavePassword = savePassword;
            session.Config = cfg ?? LoadConfigFor(server);
            session.ClearDpapiOnLogin = clearDpapi;
            RefreshBarChips(true);
            RefreshStartPage();
            LayoutTabOverlays();

            // Debounce resizes, then ask the server for a new session resolution.
            session.ResizeTimer = new Timer { Interval = 300 };
            session.ResizeTimer.Tick += delegate { session.ResizeTimer.Stop(); UpdateRemoteSize(session); };
            rdp.Resize += delegate { ScheduleRemoteSizeUpdate(session, 300); };
            rdp.GotFocus += delegate { Log.W("rdp GotFocus '" + server + "'"); };
            rdp.LostFocus += delegate { Log.W("rdp LostFocus '" + server + "'"); };

            // Two-phase: wait for the tab to be truly shown & visible before Connect.
            // RDP ActiveX refuses to connect if it (or its parent page) is not
            // visible with a real size — mstsc works because its window is shown.
            page.BeginInvoke((MethodInvoker)delegate
            {
                try
                {
                    // Give layout a chance, then force the full handle chain.
                    Application.DoEvents();
                    var _f = this.Handle;
                    var _t = _tabs.Handle;
                    var _p = page.Handle;
                    page.PerformLayout();
                    rdp.Dock = DockStyle.Fill;
                    rdp.Size = page.ClientSize;
                    rdp.Visible = true;
                    rdp.CreateControl();
                    // While fullscreen the tab strip is hidden and CreateControl()
                    // no-ops for controls under an invisible parent — force the
                    // handle directly so the OCX is instantiated anyway.
                    var _rdpHandle = rdp.Handle;
                    Application.DoEvents();

                    Log.W(string.Format(
                        "state '{0}': formVis={1} tabsVis={2} pageVis={3} rdpVis={4} " +
                        "rdpHwnd={5} rdpSize={6} pageSize={7} selected={8}",
                        server, this.Visible, _tabs.Visible, page.Visible, rdp.Visible,
                        rdp.IsHandleCreated, rdp.Size, page.ClientSize,
                        _tabs.SelectedTab == page));

                    dynamic ocx = rdp.RawOcx;
                    if (ocx == null)
                    {
                        Log.W("GetOcx() returned null");
                        return;
                    }

                    // The control only reports failures through events: hook them
                    // first, otherwise a failed Connect() is completely silent.
                    session.Ocx = ocx;
                    HookEvents(session, this);

                    ConfigureAndConnect(session);
                    if (_fullscreen) SwitchFullscreenTo(page);   // auto-switch to the newly connected session
                }
                catch (Exception ex)
                {
                    Log.W("Connect threw: " + ex);
                    MessageBox.Show(this, ex.ToString(), "Connect failed");
                }
            });
        }

        // Configure everything BEFORE Connect (mstsc's own order), then dial.
        // Shared by the first connect (AddSession) and a manual reconnect: the
        // OCX keeps its state after a disconnect and accepts a fresh Connect()
        // on the same instance (what mstsc does when you retry a dropped tab).
        private void ConfigureAndConnect(Session s)
        {
            dynamic ocx = s.Ocx;
            ocx.Server = s.Server;
            if (s.UserName.Length > 0) ocx.UserName = s.UserName;
            if (s.Domain.Length > 0) ocx.Domain = s.Domain;

            // Log the raw defaults before we touch them (evidence for the docs).
            Log.W(string.Format("defaults '{0}': KeyboardHookMode={1} EnableCredSspSupport={2} AuthenticationLevel={3} RedirectClipboard={4} RedirectPrinters={5}",
                s.Server,
                SafeGet(delegate { return (object)ocx.SecuredSettings.KeyboardHookMode; }),
                SafeGet(delegate { return (object)ocx.AdvancedSettings2.EnableCredSspSupport; }),
                SafeGet(delegate { return (object)ocx.AdvancedSettings2.AuthenticationLevel; }),
                SafeGet(delegate { return (object)ocx.AdvancedSettings2.RedirectClipboard; }),
                SafeGet(delegate { return (object)ocx.AdvancedSettings2.RedirectPrinters; })));

            // Match mstsc defaults: give the control a desktop size. While the
            // form is fullscreen the session lands on the fullscreen panel right
            // after Connect() (auto-switch below), so negotiate the desktop at
            // the monitor's resolution — the hidden tab page's size would
            // letterbox the pre-connection surface inside the screen-sized
            // control until the post-login resize (measured 2026-12-16: desk
            // 1908x1043 on a 1920x1080 monitor = gray border + size jump).
            // Same lw*scale math UpdateRemoteSize applies at login, so the two
            // agree and the login resize becomes a no-op.
            Size desk = s.Rdp.Size;
            if (_fullscreen)
            {
                Rectangle scr = Screen.FromControl(this).Bounds;
                int scale = (int)Math.Round(DeviceDpi * 100.0 / 96.0);
                desk = new Size(scr.Width * scale / 100, scr.Height * scale / 100);
            }
            TrySet(delegate { ocx.DesktopWidth = Math.Max(800, desk.Width); }, "DesktopWidth");
            TrySet(delegate { ocx.DesktopHeight = Math.Max(600, desk.Height); }, "DesktopHeight");
            TrySet(delegate { ocx.ColorDepth = s.Config.ColorDepth; }, "ColorDepth");
            TrySet(delegate { ocx.AdvancedSettings2.SmartSizing = true; }, "SmartSizing");
            TrySet(delegate { ocx.AdvancedSettings2.RDPPort = s.Config.Port; }, "RDPPort");
            // The raw control does NOT request NLA unless told to (mstsc sets
            // enablecredsspsupport:i:1). Without it an NLA-only server rejects
            // the connection with reason 2825 "requires NLA ... not supported".
            TrySet(delegate { ocx.AdvancedSettings2.EnableCredSspSupport = true; }, "EnableCredSspSupport");
            // Server certificate policy (decided 2026-12-17): accept silently.
            // IMsRdpClientAdvancedSettings4.AuthenticationLevel: 0 = no server
            // authentication, 1 = fail the connection when authentication
            // fails, 2 = warn and let the user continue or cancel (mstsc's
            // default). The raw control already defaults to 0 (measured
            // 2026-12-11); set it explicitly so the choice is documented and
            // survives future default changes. Level 2 was rejected: mstsc's
            // "don't ask again" persistence lives in mstsc.exe, not in the
            // bare control, so a self-signed VM would likely prompt on every
            // connect — friction a personal tool doesn't want. (Prompt-per-
            // connect is an untested hypothesis; the silent policy stands on
            // its own for own machines.)
            // https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpclientadvancedsettings4-authenticationlevel
            TrySet(delegate { ocx.AdvancedSettings2.AuthenticationLevel = 0; }, "AuthenticationLevel=0");
            // Measured 2026-12-11: with the default mode (2) the Win key and
            // Win+R stay on the local machine in windowed mode. Mode 1 asks
            // the control to take those combinations and forward them.
            TrySet(delegate { ocx.SecuredSettings.KeyboardHookMode = 1; }, "KeyboardHookMode=1");
            // Redirect flags are per-server config (Advanced section of the
            // connect dialog). Raw OCX defaults, measured 2026-12-17 via COM:
            // RedirectDrives=False (so \\tsclient lists nothing — the shipped
            // default here is True, mstsc-style), RedirectClipboard=True,
            // RedirectPrinters=False.
            TrySet(delegate { ocx.AdvancedSettings2.RedirectDrives = s.Config.RedirectDrives; }, "RedirectDrives");
            TrySet(delegate { ocx.AdvancedSettings2.RedirectClipboard = s.Config.RedirectClipboard; }, "RedirectClipboard");
            TrySet(delegate { ocx.AdvancedSettings2.RedirectPrinters = s.Config.RedirectPrinters; }, "RedirectPrinters");
            if (s.Password.Length > 0)
                TrySet(delegate { ocx.AdvancedSettings2.ClearTextPassword = s.Password; }, "ClearTextPassword");

            // Log the effective config so a mismatch is visible.
            Log.W(string.Format(
                "cfg '{0}': server={1} user='{2}' desk={3}x{4} depth={5}",
                s.Server, SafeGet(() => (string)ocx.Server),
                SafeGet(() => (string)ocx.UserName),
                SafeGet(() => (int)ocx.DesktopWidth),
                SafeGet(() => (int)ocx.DesktopHeight),
                SafeGet(() => (int)ocx.ColorDepth)));

            ocx.Connect();
            Log.W("Connect() returned; Connected=" + SafeConnected(ocx));
        }

        // Manual reconnect from a tab right-click: only meaningful for a session
        // that has dropped (Connected == 0); reuses the same OCX instance.
        private void ReconnectSession(Session s)
        {
            if (s == null || !_sessions.ContainsValue(s) || s.Ocx == null) return;
            int c = SafeConnected(s.Ocx);
            if (c != 0)
            {
                Log.W("reconnect ignored: session is " + (c == 1 ? "connected" : "connecting"));
                return;
            }
            Log.W("manual reconnect: " + Convert.ToString(s.Page.Tag));
            try
            {
                s.LastError = null;
                ConfigureAndConnect(s);
            }
            catch (Exception ex)
            {
                Log.W("reconnect threw: " + ex);
                MessageBox.Show(this, ex.ToString(), "Reconnect failed");
            }
        }

        private static T SafeGet<T>(Func<T> f)
        {
            try { return f(); } catch { return default(T); }
        }

        private void OpenSelectedHistory()
        {
            HistoryStore.Entry e = SelectedHistoryEntry();
            if (e == null) return;
            // same server already open: just switch to it instead of duplicating
            Session open = FindOpenSessionByServer(e.Server);
            if (open != null)
            {
                FocusSession(open);
                // dropped session: clicking its history row brings it back
                if (SafeConnected(open.Ocx) == 0) ReconnectSession(open);
                return;
            }
            CredManStore.Credentials saved = CredManStore.Get(e.Server);
            string pwd = saved != null ? saved.Password : HistoryStore.Decrypt(e.ProtectedPassword);
            if (pwd != null)
            {
                // saved password: one-click connect (Credential Manager first, DPAPI fallback)
                string clickUser = e.User.Length > 0 ? e.User : (saved != null ? saved.User : "");
                AddSession(e.Server, clickUser, pwd, "", true, SessionConfig.Parse(e.Config), saved != null);
            }
            else
                OpenConnect(e.Server, e.User, null);           // no saved password: ask for it
        }

        // The start page (recent connections) is visible while no session is open.
        // windowed-mode overlays: per-tab ✕ and the "+" button after the last tab
        private void LayoutTabOverlays()
        {
            if (_addTabMark == null) return;   // OnResize fires before the overlays exist during construction
            if (_fullscreen || _sessions.Count == 0 || !_tabs.Visible)
            {
                // fullscreen: the connection bar owns the UI; no sessions: the
                // start page owns it (its "New connection" button)
                foreach (Label l in _closeMarks.Values) l.Visible = false;
                _addTabMark.Visible = false;
                return;
            }
            for (int i = 0; i < _tabs.TabPages.Count; i++)
            {
                Rectangle r = _tabs.GetTabRect(i);
                Label mark;
                _closeMarks.TryGetValue(_tabs.TabPages[i], out mark);
                if (mark == null) continue;
                mark.Location = new Point(r.Right - 20, r.Top + (r.Height - mark.Height) / 2);
                mark.Visible = r.Width > 70;
            }
            if (_tabs.TabPages.Count > 0)
            {
                Rectangle last = _tabs.GetTabRect(_tabs.TabPages.Count - 1);
                _addTabMark.Location = new Point(last.Right + 4, last.Top + Math.Max(0, (last.Height - _addTabMark.Height) / 2));
                _addTabMark.Visible = last.Right + _addTabMark.Width + 10 < _tabs.ClientSize.Width;
            }
            else
            {
                _addTabMark.Location = new Point(10, 6);
                _addTabMark.Visible = true;
            }
            foreach (Label l in _closeMarks.Values) l.BringToFront();
            _addTabMark.BringToFront();
        }

        private static Button MakeAccentButton(string text, Size size)
        {
            // native flat button + FlatAppearance states: a KryptonButton's state
            // overrides do not render on a plain (non-KryptonForm) host — white on
            // white. FlatAppearance gives the same accent trio with zero palette
            // context dependency.
            var b = new Button
            {
                Text = text,
                Size = size,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = UiTheme.AccentRest,
                Font = new Font("Segoe UI Semibold", 9.25F),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = UiTheme.AccentHover;   // hover brightens
            b.FlatAppearance.MouseDownBackColor = UiTheme.AccentDown;    // press darkens
            return b;
        }

        private void RefreshStartPage()
        {
            if (_fullscreen) return;
            bool show = _sessions.Count == 0;
            _startPanel.Visible = show;
            _tabs.Visible = !show;
            if (!show) return;

            LayoutTabOverlays();
            _historyList.ClearHover();
            _historyList.BeginUpdate();
            _historyList.Items.Clear();
            List<HistoryStore.Entry> items = HistoryStore.Load();
            foreach (HistoryStore.Entry e in items) _historyList.Items.Add(e);   // carry the whole entry for the handlers
            _historyList.EndUpdate();
            _startCount.Text = items.Count == 0 ? "" : items.Count + (items.Count == 1 ? " machine" : " machines");
            _historyList.Visible = items.Count > 0;
            _emptyPanel.Visible = items.Count == 0;
        }

        private HistoryStore.Entry SelectedHistoryEntry()
        {
            int i = _historyList.SelectedIndex;
            if (i < 0 || i >= _historyList.Items.Count) return null;
            return _historyList.Items[i] as HistoryStore.Entry;
        }

        private void EditSelectedHistory()
        {
            HistoryStore.Entry e = SelectedHistoryEntry();
            if (e == null) return;
            OpenConnect(e.Server, e.User, HistoryStore.Decrypt(e.ProtectedPassword), SessionConfig.Parse(e.Config));
        }

        private void DeleteSelectedHistory()
        {
            HistoryStore.Entry e = SelectedHistoryEntry();
            if (e == null) return;
            DialogResult r = MessageBox.Show(this,
                "Delete the history entry for \"" + e.Server + "\"? (saved password included)",
                "Confirm delete", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            HistoryStore.Remove(e.Server);
            RefreshStartPage();
        }

        private void ClearAllHistory()
        {
            DialogResult r = MessageBox.Show(this,
                "Clear ALL history entries? (saved passwords included)",
                "Confirm clear", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;
            HistoryStore.Clear();
            RefreshStartPage();
        }

        private static void TrySet(Action a, string name)
        {
            try { a(); }
            catch (Exception ex) { Log.W("set " + name + " failed: " + ex.Message); }
        }

        private static int SafeConnected(object ocx)
        {
            try { return (int)((dynamic)ocx).Connected; }
            catch { return -1; }
        }

        // Source interface IID and DISPIDs below were read from the control's
        // type library with tools\dump-tlb.ps1 (not from memory).
        private static readonly Guid EventsIid = new Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
        private const int DispidOnConnecting = 1;
        private const int DispidOnConnected = 2;
        private const int DispidOnLoginComplete = 3;
        private const int DispidOnDisconnected = 4;
        private const int DispidOnFatalError = 10;
        private const int DispidOnWarning = 11;
        private const int DispidOnRemoteDesktopSizeChange = 12;
        private const int DispidOnAuthWarningDisplayed = 18;
        private const int DispidOnAuthWarningDismissed = 19;
        private const int DispidOnLogonError = 22;
        private const int DispidOnAutoReconnected = 33;
        private const int DispidOnNetworkStatusChanged = 32;

        private static void HookEvents(Session s, Form owner)
        {
            string name = Convert.ToString(s.Page.Tag);
            Action<string> log = delegate(string m) { Log.W(name + ": " + m); };
            Action<string> plain = null;
            plain = delegate(string m) { log("event " + m); };
            Action<string, int> code = delegate(string evt, int c)
            {
                log("event " + evt + " code=" + c);
                s.LastError = evt + " " + c;
            };

            // ExtendedDisconnectReason is only valid inside OnDisconnected.
            Action<int> onDisconnected = delegate(int reason)
            {
                int ext = SafeGet(delegate { return (int)((dynamic)s.Ocx).ExtendedDisconnectReason; });
                string desc = SafeGet(delegate { return (string)((dynamic)s.Ocx).GetErrorDescription(reason, ext); });
                log("event OnDisconnected reason=" + reason + " extended=" + ext + " desc='" + desc + "'");
                s.LastError = "error " + reason + ": " + desc;
                // CloseSession unhooks before Disconnect, so an OnDisconnected
                // that still fires means an unexpected drop of a live session
                // (kicked by another connection, network failure, sign-out).
                if (s.LoggedIn)
                {
                    MessageBox.Show(owner,
                        "The session \"" + name + "\" was disconnected:\n\n" + desc
                        + "\n\n(error " + reason + ", extended " + ext + ")",
                        "Session disconnected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };

            Hook(s, DispidOnConnecting, new Action(delegate { plain("OnConnecting"); }));
            Hook(s, DispidOnConnected, new Action(delegate { plain("OnConnected"); }));
            Hook(s, DispidOnLoginComplete, new Action(delegate
            {
                plain("OnLoginComplete");
                s.LastError = null;
                s.LoggedIn = true;
                HistoryStore.Touch(s.Server, s.UserName,
                    s.SavePassword && !s.ClearDpapiOnLogin ? s.Password : null,
                    s.Config.Serialize());   // start-page history; credman-backed servers drop the legacy DPAPI column
                // Not right now: measured E_UNEXPECTED when called at this instant.
                ScheduleRemoteSizeUpdate(s, 1000);
            }));
            Hook(s, DispidOnRemoteDesktopSizeChange, new Action<int, int>(delegate(int w, int h)
            {
                log("event OnRemoteDesktopSizeChange " + w + "x" + h);
                s.SessionW = w;
                s.SessionH = h;
            }));
            Hook(s, DispidOnDisconnected, onDisconnected);
            Hook(s, DispidOnFatalError, new Action<int>(delegate(int c) { code("OnFatalError", c); }));
            Hook(s, DispidOnWarning, new Action<int>(delegate(int c) { code("OnWarning", c); }));
            Hook(s, DispidOnLogonError, new Action<int>(delegate(int c) { code("OnLogonError", c); }));
            Hook(s, DispidOnAuthWarningDisplayed, new Action(delegate { plain("OnAuthenticationWarningDisplayed"); }));
            Hook(s, DispidOnAuthWarningDismissed, new Action(delegate { plain("OnAuthenticationWarningDismissed"); }));
            Hook(s, DispidOnAutoReconnected, new Action(delegate { plain("OnAutoReconnected"); }));
            Hook(s, DispidOnNetworkStatusChanged, new Action<int, int, int>(delegate(int q, int bandwidth, int rtt)
            {
                s.Quality = q;   // connection bar's signal meter reads it on the next refresh
            }));
            log("events hooked: " + s.Hooks.Count);
        }

        // The remote session keeps the resolution it had at Connect() time; the
        // server never learns that our window grew. Ask it to resize (what mstsc
        // does). Measured on this machine: mstscax draws the session 1:1 in
        // physical pixels, so hand it the monitor's DPI scale as well (the scaled
        // path is not verified yet; it is a no-op on a 100% monitor).
        private static void ScheduleRemoteSizeUpdate(Session s, int delayMs)
        {
            s.ResizeTimer.Interval = delayMs;
            s.ResizeTimer.Stop();
            s.ResizeTimer.Start();
        }

        private static void UpdateRemoteSize(Session s)
        {
            try
            {
                dynamic ocx = s.Ocx;
                if (!s.LoggedIn || (int)ocx.Connected != 1) return;
                int lw = s.Rdp.ClientSize.Width, lh = s.Rdp.ClientSize.Height;
                if (lw <= 0 || lh <= 0) return;
                int scale = (int)Math.Round(s.Rdp.DeviceDpi * 100.0 / 96.0);

                // Nothing to do when the session already has this size and scale.
                if (scale == s.SessionScale && lw == s.SessionW && lh == s.SessionH) return;

                int pw = lw * scale / 100, ph = lh * scale / 100;
                ocx.UpdateSessionDisplaySettings(lw, lh, pw, ph, 0, scale, scale);
                s.ResizeRetries = 0;
                s.SessionW = lw;
                s.SessionH = lh;
                s.SessionScale = scale;
                var scr = Screen.FromControl(s.Rdp);
                Log.W(string.Format("{0}: session resized to {1}x{2} (dpi scale {3}%, control dpi {4}, monitor {5} {6}x{7})",
                    s.Page.Tag, lw, lh, scale, s.Rdp.DeviceDpi, scr.DeviceName, scr.Bounds.Width, scr.Bounds.Height));
            }
            catch (Exception ex)
            {
                int hr = ex.HResult;
                for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                    hr = inner.HResult;

                // 0x8000FFFF E_UNEXPECTED: the session is not ready for a resize yet.
                if (hr == unchecked((int)0x8000FFFF) && s.ResizeRetries < 5)
                {
                    s.ResizeRetries++;
                    ScheduleRemoteSizeUpdate(s, 1000);
                    return;
                }
                s.ResizeRetries = 0;
                Log.W(s.Page.Tag + ": UpdateSessionDisplaySettings failed: " + ex.Message);
            }
        }

        private static void Hook(Session s, int dispid, Delegate d)
        {
            try
            {
                // Combine returns void; Remove() needs the very same delegate.
                ComEventsHelper.Combine(s.Ocx, EventsIid, dispid, d);
                s.Hooks.Add(new KeyValuePair<int, Delegate>(dispid, d));
            }
            catch (Exception ex)
            {
                Log.W("hook dispid " + dispid + " failed: " + ex.Message);
            }
        }

        private void CloseSession(TabPage page)
        {
            Session s;
            if (!_sessions.TryGetValue(page, out s))
            {
                _tabs.TabPages.Remove(page);
                page.Dispose();
                return;
            }

            // Unhook before disposing, otherwise the control keeps a reference to
            // our sink and the session object can never be collected.
            int unhookFailures = 0;
            foreach (KeyValuePair<int, Delegate> hook in s.Hooks)
            {
                try { ComEventsHelper.Remove(s.Ocx, EventsIid, hook.Key, hook.Value); }
                catch (Exception ex) { unhookFailures++; Log.W("unhook failed: " + ex.Message); }
            }
            Log.W(string.Format("{0}: session closed (unhooked {1}/{2}, failures {3})",
                s.Page.Tag, s.Hooks.Count - unhookFailures, s.Hooks.Count, unhookFailures));
            s.Hooks.Clear();
            if (s.ResizeTimer != null)
            {
                s.ResizeTimer.Stop();
                s.ResizeTimer.Dispose();
                s.ResizeTimer = null;
            }

            try
            {
                if ((int)((dynamic)s.Ocx).Connected != 0) ((dynamic)s.Ocx).Disconnect();
            }
            catch (Exception ex)
            {
                Log.W("Disconnect failed: " + ex.Message);
            }

            _sessions.Remove(page);
            if (s.Rdp.Parent != null) s.Rdp.Parent.Controls.Remove(s.Rdp);   // may live in the fullscreen panel
            ((IDisposable)s.Rdp).Dispose();
            _tabs.TabPages.Remove(page);
            page.Dispose();

            if (_fullscreen)
            {
                if (_fsSession == s)
                {
                    _fsSession = null;
                    Session next = null;
                    foreach (KeyValuePair<TabPage, Session> kv in _sessions) { next = kv.Value; break; }
                    if (next != null)
                    {
                        _fsSession = next;
                        MoveToFullscreen(next);
                    }
                    else
                    {
                        ExitFullscreen();
                    }
                }
                RefreshBarChips(true);
            }
            Label mark;
            if (_closeMarks.TryGetValue(page, out mark))
            {
                _closeMarks.Remove(page);
                Controls.Remove(mark);
                mark.Dispose();
            }
            RefreshStartPage();
            LayoutTabOverlays();
        }

        private Session FindOpenSessionByServer(string server)
        {
            foreach (KeyValuePair<TabPage, Session> kv in _sessions)
            {
                if (string.Equals(Convert.ToString(kv.Key.Tag), server, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        private void FocusSession(Session s)
        {
            if (s == null || !_sessions.ContainsValue(s)) return;
            if (_fullscreen) SwitchFullscreenTo(s.Page);
            else _tabs.SelectedTab = s.Page;
        }

        // foreground check by process id — immune to the activation flicker that
        // event-driven visibility suffered from (P/Invokes declared with the
        // shortcut-poll members below)
        private bool ForegroundIsOurs()
        {
            IntPtr fg = GetForegroundWindow();
            uint pid;
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out pid);
            return pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        }

        private void ConfirmCloseSession(TabPage page)
        {
            Session s;
            if (!_sessions.TryGetValue(page, out s)) return;
            DialogResult r = MessageBox.Show(this,
                "Close the session \"" + Convert.ToString(page.Tag) + "\"? The remote connection will be disconnected.",
                "Confirm close", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            CloseSession(page);
        }

        private void OnTabMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Middle)
            {
                // middle-click closes the tab, like browsers
                for (int i = 0; i < _tabs.TabPages.Count; i++)
                {
                    if (_tabs.GetTabRect(i).Contains(e.Location))
                    {
                        ConfirmCloseSession(_tabs.TabPages[i]);
                        return;
                    }
                }
                return;
            }
            if (e.Button != MouseButtons.Right) return;
            for (int i = 0; i < _tabs.TabPages.Count; i++)
            {
                if (_tabs.GetTabRect(i).Contains(e.Location))
                {
                    var page = _tabs.TabPages[i];
                    var menu = new ContextMenuStrip();
                    Session s;
                    if (_sessions.TryGetValue(page, out s) && s.Ocx != null && SafeConnected(s.Ocx) == 0)
                        menu.Items.Add("Reconnect", null, delegate { ReconnectSession(s); });
                    menu.Items.Add("Close", null, delegate { CloseSession(page); });
                    menu.Show(_tabs, e.Location);
                    return;
                }
            }
        }

        private void RefreshStatus()
        {
            foreach (Session s in _sessions.Values)
            {
                // Never derive the base name from the (mutable) tab text: keep it in Tag.
                string baseName = Convert.ToString(s.Page.Tag);
                int c = SafeConnected(s.Ocx);

                string state = c == 1 ? "[connected]"
                             : c == 2 ? "[connecting]"
                             : c == 0 ? "[disconnected]"
                             : "[init]";

                string newText = baseName + "  " + state
                               + "  ";
                if (s.Page.Text != newText) s.Page.Text = newText;
            }

            LayoutTabOverlays();

            // A session that reaches "connected" while the shell is maximized
            // goes fullscreen automatically (mstsc behavior).
            if (!_fullscreen && WindowState == FormWindowState.Maximized
                && ActiveSession != null && SafeConnected(ActiveSession.Ocx) == 1)
            {
                EnterFullscreen();
            }

            if (_fullscreen)
            {
                RefreshBarChips(false);
                // visibility / z-order is fully owned by the bar's 250ms state
                // machine (UpdateBarState): focus outside the app hides it, a
                // top-edge hover pulls it back out, focus restores pin semantics
                _bar.SetHasSessions(_sessions.Count > 0);
                _bar.Redraw();   // self-heal: recompose in case a ULW pass was lost
            }
        }
    }
}
