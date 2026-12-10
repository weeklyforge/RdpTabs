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
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RdpTabs
{
    internal static class Log
    {
        private static readonly string Path =
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rdptabs.log");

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
            Log.W("==== start ====");
            Log.W("process bits: " + (IntPtr.Size == 8 ? "64-bit" : "32-bit")
                  + "  Is64BitProcess=" + Environment.Is64BitProcess);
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

    internal sealed class ConnectForm : Form
    {
        private readonly TextBox _server;
        private readonly TextBox _user;
        private readonly TextBox _password;
        private readonly TextBox _domain;

        public string Server { get { return _server.Text.Trim(); } }
        public string UserName { get { return _user.Text.Trim(); } }
        public string Password { get { return _password.Text; } }
        public string Domain { get { return _domain.Text.Trim(); } }

        public ConnectForm(string presetServer)
        {
            Text = "New RDP Connection";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(380, 200);

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 4,
                Padding = new Padding(10)
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            _server = new TextBox { Text = presetServer ?? "" };
            _user = new TextBox();
            _password = new TextBox { UseSystemPasswordChar = true };
            _domain = new TextBox();

            AddRow(table, "Server", _server, 0);
            AddRow(table, "User", _user, 1);
            AddRow(table, "Password", _password, 2);
            AddRow(table, "Domain", _domain, 3);

            var ok = new Button { Text = "Connect", DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            var flow = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft,
                Dock = DockStyle.Bottom,
                Padding = new Padding(10)
            };
            flow.Controls.Add(cancel);
            flow.Controls.Add(ok);
            AcceptButton = ok;
            CancelButton = cancel;

            Controls.Add(table);
            Controls.Add(flow);
        }

        private static void AddRow(TableLayoutPanel table, string label, Control input, int row)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            table.Controls.Add(new Label
            {
                Text = label,
                TextAlign = ContentAlignment.MiddleLeft,
                Dock = DockStyle.Fill
            }, 0, row);
            table.Controls.Add(input, 1, row);
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly TabControl _tabs;
        private readonly Timer _statusTimer;
        private readonly string _autoServer;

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
        }

        private readonly Dictionary<TabPage, Session> _sessions = new Dictionary<TabPage, Session>();

        public MainForm(string[] args)
        {
            _autoServer = (args != null && args.Length > 0) ? args[0] : null;

            Text = "RdpTabs prototype (WinForms + TabControl + RDP ActiveX)";
            ClientSize = new Size(1100, 700);
            StartPosition = FormStartPosition.CenterScreen;

            var menu = new MenuStrip();
            var mConn = new ToolStripMenuItem("Connection");
            var miNew = new ToolStripMenuItem("New...", null, delegate { OpenConnect(null); })
            {
                ShortcutKeys = Keys.Control | Keys.N
            };
            mConn.DropDownItems.Add(miNew);
            menu.Items.Add(mConn);

            _tabs = new TabControl { Dock = DockStyle.Fill };
            _tabs.MouseClick += OnTabMouseClick;

            _statusTimer = new Timer { Interval = 1000 };
            _statusTimer.Tick += delegate { RefreshStatus(); };
            _statusTimer.Start();

            Controls.Add(_tabs);
            Controls.Add(menu);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_autoServer != null)
                AddSession(_autoServer, "", "", "");   // command-line auto-connect
            else
                OpenConnect(null);
        }

        private void OpenConnect(string preset)
        {
            using (var dlg = new ConnectForm(preset))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (dlg.Server.Length == 0) return;
                AddSession(dlg.Server, dlg.UserName, dlg.Password, dlg.Domain);
            }
        }

        private void AddSession(string server, string user, string password, string domain)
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
            var session = new Session { Page = page, Rdp = rdp };
            _sessions.Add(page, session);

            // Debounce resizes, then ask the server for a new session resolution.
            session.ResizeTimer = new Timer { Interval = 300 };
            session.ResizeTimer.Tick += delegate { session.ResizeTimer.Stop(); UpdateRemoteSize(session); };
            rdp.Resize += delegate { session.ResizeTimer.Stop(); session.ResizeTimer.Start(); };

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
                    HookEvents(session);

                    // Configure everything BEFORE Connect (mstsc's own order).
                    ocx.Server = server;
                    if (user.Length > 0) ocx.UserName = user;
                    if (domain.Length > 0) ocx.Domain = domain;

                    // Match mstsc defaults: give the control a desktop size.
                    TrySet(delegate { ocx.DesktopWidth = Math.Max(800, rdp.Width); }, "DesktopWidth");
                    TrySet(delegate { ocx.DesktopHeight = Math.Max(600, rdp.Height); }, "DesktopHeight");
                    TrySet(delegate { ocx.ColorDepth = 32; }, "ColorDepth");
                    TrySet(delegate { ocx.AdvancedSettings2.SmartSizing = true; }, "SmartSizing");
                    TrySet(delegate { ocx.AdvancedSettings2.RDPPort = 3389; }, "RDPPort");
                    // The raw control does NOT request NLA unless told to (mstsc sets
                    // enablecredsspsupport:i:1). Without it an NLA-only server rejects
                    // the connection with reason 2825 "requires NLA ... not supported".
                    TrySet(delegate { ocx.AdvancedSettings2.EnableCredSspSupport = true; }, "EnableCredSspSupport");
                    if (password.Length > 0)
                        TrySet(delegate { ocx.AdvancedSettings2.ClearTextPassword = password; }, "ClearTextPassword");

                    // Log the effective config so a mismatch is visible.
                    Log.W(string.Format(
                        "cfg '{0}': server={1} user='{2}' desk={3}x{4} depth={5}",
                        server, SafeGet(() => (string)ocx.Server),
                        SafeGet(() => (string)ocx.UserName),
                        SafeGet(() => (int)ocx.DesktopWidth),
                        SafeGet(() => (int)ocx.DesktopHeight),
                        SafeGet(() => (int)ocx.ColorDepth)));

                    ocx.Connect();
                    Log.W("Connect() returned; Connected=" + SafeConnected(ocx));
                }
                catch (Exception ex)
                {
                    Log.W("Connect threw: " + ex);
                    MessageBox.Show(this, ex.ToString(), "Connect failed");
                }
            });
        }

        private static T SafeGet<T>(Func<T> f)
        {
            try { return f(); } catch { return default(T); }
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

        private static void HookEvents(Session s)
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
            };

            Hook(s, DispidOnConnecting, new Action(delegate { plain("OnConnecting"); }));
            Hook(s, DispidOnConnected, new Action(delegate { plain("OnConnected"); }));
            Hook(s, DispidOnLoginComplete, new Action(delegate
            {
                plain("OnLoginComplete");
                s.LastError = null;
                s.LoggedIn = true;
                UpdateRemoteSize(s);   // align the session with the current window size
            }));
            Hook(s, DispidOnRemoteDesktopSizeChange, new Action<int, int>(delegate(int w, int h)
            {
                log("event OnRemoteDesktopSizeChange " + w + "x" + h);
            }));
            Hook(s, DispidOnDisconnected, onDisconnected);
            Hook(s, DispidOnFatalError, new Action<int>(delegate(int c) { code("OnFatalError", c); }));
            Hook(s, DispidOnWarning, new Action<int>(delegate(int c) { code("OnWarning", c); }));
            Hook(s, DispidOnLogonError, new Action<int>(delegate(int c) { code("OnLogonError", c); }));
            Hook(s, DispidOnAuthWarningDisplayed, new Action(delegate { plain("OnAuthenticationWarningDisplayed"); }));
            Hook(s, DispidOnAuthWarningDismissed, new Action(delegate { plain("OnAuthenticationWarningDismissed"); }));
            Hook(s, DispidOnAutoReconnected, new Action(delegate { plain("OnAutoReconnected"); }));
            log("events hooked: " + s.Hooks.Count);
        }

        // The remote session keeps the resolution it had at Connect() time; the
        // server never learns that our window grew. Ask it to resize (what mstsc
        // does). Measured on this machine: mstscax draws the session 1:1 in
        // physical pixels, so hand it the monitor's DPI scale as well (the scaled
        // path is not verified yet; it is a no-op on a 100% monitor).
        private static void UpdateRemoteSize(Session s)
        {
            try
            {
                dynamic ocx = s.Ocx;
                if (!s.LoggedIn || (int)ocx.Connected != 1) return;
                int lw = s.Rdp.ClientSize.Width, lh = s.Rdp.ClientSize.Height;
                if (lw <= 0 || lh <= 0) return;
                int scale = (int)Math.Round(s.Rdp.DeviceDpi * 100.0 / 96.0);
                int pw = lw * scale / 100, ph = lh * scale / 100;
                ocx.UpdateSessionDisplaySettings(lw, lh, pw, ph, 0, scale, scale);
                Log.W(string.Format("{0}: session resized to {1}x{2} (dpi scale {3}%)",
                    s.Page.Tag, lw, lh, scale));
            }
            catch (Exception ex)
            {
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
            foreach (KeyValuePair<int, Delegate> hook in s.Hooks)
            {
                try { ComEventsHelper.Remove(s.Ocx, EventsIid, hook.Key, hook.Value); }
                catch (Exception ex) { Log.W("unhook failed: " + ex.Message); }
            }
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
            page.Controls.Remove(s.Rdp);
            ((IDisposable)s.Rdp).Dispose();
            _tabs.TabPages.Remove(page);
            page.Dispose();
        }

        private void OnTabMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            for (int i = 0; i < _tabs.TabPages.Count; i++)
            {
                if (_tabs.GetTabRect(i).Contains(e.Location))
                {
                    var page = _tabs.TabPages[i];
                    var menu = new ContextMenuStrip();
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
                               + (s.LastError == null ? "" : " - " + s.LastError);
                if (s.Page.Text != newText) s.Page.Text = newText;
            }
        }
    }
}
