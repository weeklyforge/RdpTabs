// RdpTabs v2 shell (M1 skeleton): WPF chrome + WindowsFormsHost hosting the
// RDP ActiveX. Evolved from the verified spike (#430, card 2026-12-17-03) —
// the hybrid-architecture pitfall list lives in the knowledge note §九.
// M1 scope: main window + session tabs + hosting + focus. The full pipeline
// (ConfigureAndConnect/HistoryStore/SettingsStore/CredManStore/SessionConfig)
// ports over from RdpTabs.cs next; the toolbar connect form below is a
// placeholder until M2 replaces it with the real dialog.
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Forms.Integration;
using WinForms = System.Windows.Forms;
using SD = System.Drawing;

namespace RdpTabsV2
{
    internal static class Log
    {
        private static readonly object Gate = new object();
        public static Action<string> Sink;   // status bar updater (UI thread)
        private static readonly string Path =
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "spike.log");

        public static void W(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s;
            try { lock (Gate) System.IO.File.AppendAllText(Path, line + "\r\n"); } catch { }
            Action<string> sink = Sink;
            if (sink != null) sink(s);
        }
    }

    // Read-only slice of the product's history store: the spike never writes
    // history, it just lets you pick a known server like the real app does.
    // Reads the PRODUCT's bin\history.txt so your saved entries (DPAPI
    // passwords included — same Windows user) show up here.
    internal static class HistoryStore
    {
        public sealed class Entry
        {
            public string Server;
            public string User;
            public DateTime Last;
            public string ProtectedPassword;
        }

        private static readonly string StorePath =
            System.IO.Path.Combine(@"D:\Development\MyWorkspace\RdpTabs\bin", "history.txt");

        public static List<Entry> Load()
        {
            var list = new List<Entry>();
            try
            {
                if (System.IO.File.Exists(StorePath))
                {
                    foreach (string line in System.IO.File.ReadAllLines(StorePath))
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
                            ProtectedPassword = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null
                        });
                    }
                    list.Sort(delegate(Entry a, Entry b) { return b.Last.CompareTo(a.Last); });
                }
            }
            catch (Exception ex) { Log.W("history load failed: " + ex.Message); }
            return list;
        }

        public static string Decrypt(string protectedBase64)
        {
            if (string.IsNullOrEmpty(protectedBase64)) return null;
            try
            {
                return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                    Convert.FromBase64String(protectedBase64), null,
                    System.Security.Cryptography.DataProtectionScope.CurrentUser));
            }
            catch { return null; }
        }
    }

    // Same hosting trick as the product (RdpTabs.cs AxRdpClient): an AxHost
    // subclass whose CLSID is resolved from ProgId candidates at first use —
    // no aximp interop assemblies involved.
    internal sealed class AxRdpClient : WinForms.AxHost
    {
        private static string _clsid;
        private static readonly string[] ProgIdCandidates =
        {
            "MsTscAx.MsTscAx.12", "MsTscAx.MsTscAx.11", "MsTscAx.MsTscAx.10",
            "MsRDP.MsRDP.11", "MsRDP.MsRDP.10", "MsRDP.MsRDP.9", "MsRDP.MsRDP.8"
        };

        private static string RdpClsid
        {
            get
            {
                if (_clsid == null)
                {
                    var tried = new System.Text.StringBuilder();
                    foreach (string progId in ProgIdCandidates)
                    {
                        string clsid;
                        using (Microsoft.Win32.RegistryKey k =
                            Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(progId + @"\CLSID"))
                        { clsid = k == null ? null : (string)k.GetValue(null); }
                        if (string.IsNullOrEmpty(clsid)) { tried.Append(progId).Append("=nokey; "); continue; }
                        try
                        {
                            object probe = Activator.CreateInstance(
                                Type.GetTypeFromCLSID(new Guid(clsid)));
                            System.Runtime.InteropServices.Marshal.ReleaseComObject(probe);
                            _clsid = clsid;
                            Log.W("RDP ActiveX selected: " + progId + " " + clsid);
                            break;
                        }
                        catch (Exception ex)
                        {
                            tried.Append(progId).Append("=err; ");
                            Log.W("progid " + progId + " not activatable: " + ex.Message);
                        }
                    }
                    if (_clsid == null)
                        throw new InvalidOperationException("no activatable RDP ActiveX. Tried: " + tried);
                }
                return _clsid;
            }
        }

        public AxRdpClient() : base(RdpClsid) { }
        public object RawOcx { get { return GetOcx(); } }
    }

    internal sealed class Session
    {
        public string Name;
        public AxRdpClient Ax;
        public WindowsFormsHost Host;
        public Button TabButton;
        public bool LoggedIn;
        public bool ConnectStarted;
        public int ResizeRetries;
        public readonly List<KeyValuePair<int, Delegate>> Hooks = new List<KeyValuePair<int, Delegate>>();
        public WinForms.Timer ResizeTimer;
    }

    // Minimal mstsc-style connection bar stand-in. It MUST be a separate
    // always-on-top HWND: WPF elements cannot overlay the hosted RDP
    // (airspace — the very constraint #397 rejected this route for), so the
    // product's separate-window connection bar architecture carries over to
    // a WPF shell unchanged.
    internal sealed class ExitBarForm : WinForms.Form
    {
        public Action ExitRequested;
        // the spike main window's IsActive, wired by the owner
        public Func<bool> MainActive;
        private bool _nativeTop;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr a, int x, int y, int cx, int cy, uint flags);
        private static readonly IntPtr HwndTopmost = new IntPtr(-1);
        private static readonly IntPtr HwndNotopmost = new IntPtr(-2);
        private const uint SwpNoActivate = 0x10, SwpNoSize = 0x1, SwpNoMove = 0x2;

        public ExitBarForm()
        {
            FormBorderStyle = WinForms.FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = WinForms.FormStartPosition.Manual;
            Size = new SD.Size(240, 30);
            KeyPreview = true;
            var btn = new WinForms.Button { Text = "Exit fullscreen (Esc)", Dock = WinForms.DockStyle.Fill };
            btn.Click += delegate { if (ExitRequested != null) ExitRequested(); };
            Controls.Add(btn);
            KeyDown += delegate(object s, WinForms.KeyEventArgs e)
            {
                if (e.KeyCode == WinForms.Keys.Escape && ExitRequested != null) ExitRequested();
            };
            // the RDP session surface raises its own z-order above topmost
            // floats when it takes focus (the product's connection bar fights
            // the same war with its 250ms state machine) — re-assert, but
            // ONLY while our app owns the foreground: when another app is
            // active it must be able to cover us (product SetTopmost semantic)
            var keepTop = new WinForms.Timer { Interval = 500 };
            keepTop.Tick += delegate
            {
                bool over = Bounds.Contains(WinForms.Cursor.Position);
                bool barActive = WinForms.Form.ActiveForm == this;
                SetNativeTop(over || barActive || (MainActive != null && MainActive()));
            };
            keepTop.Start();
        }

        // topmost WITHOUT activation. The managed TopMost setter goes through
        // SetWindowPos without SWP_NOACTIVATE, so every transition steals the
        // foreground from the RDP — the exact focus theft this spike chased.
        public void SetNativeTop(bool top)
        {
            if (_nativeTop == top || !IsHandleCreated) return;
            _nativeTop = top;
            SetWindowPos(Handle, top ? HwndTopmost : HwndNotopmost, 0, 0, 0, 0,
                SwpNoActivate | SwpNoSize | SwpNoMove);
        }
    }

    public class MainWindow : Window
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint flags);
        private static readonly IntPtr HwndTopmostNative = new IntPtr(-1);

        private readonly Grid _surface = new Grid();
        private readonly StackPanel _tabStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 4, 8, 4)
        };
        private readonly List<Session> _sessions = new List<Session>();
        private readonly ComboBox _recent = new ComboBox
        {
            Width = 175,
            Margin = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        private readonly List<HistoryStore.Entry> _recentEntries = new List<HistoryStore.Entry>();
        private readonly TextBox _server = new TextBox { Width = 140, Margin = new Thickness(4, 4, 4, 4) };
        private readonly TextBox _user = new TextBox { Width = 110, Margin = new Thickness(4, 4, 4, 4) };
        private readonly TextBox _pass = new TextBox { Width = 110, Margin = new Thickness(4, 4, 4, 4) };
        private readonly TextBlock _status = new TextBlock
        {
            Margin = new Thickness(8, 3, 8, 3),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44))
        };
        private StackPanel _tool;
        private Border _head;
        private Border _statusBorder;
        private DateTime _lastEsc = DateTime.MinValue;
        private int _counter;
        private bool _fullscreen;
        private WindowStyle _prevStyle;
        private ResizeMode _prevResize;
        private double _prevLeft, _prevTop, _prevWidth, _prevHeight;
        private ExitBarForm _exitBar;
        // source interface + DISPIDs, from the control's type library (same
        // values the product uses)
        private static readonly Guid EventsIid = new Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
        private const int DispidOnConnecting = 1;
        private const int DispidOnConnected = 2;
        private const int DispidOnLoginComplete = 3;
        private const int DispidOnDisconnected = 4;
        private const int DispidOnFatalError = 10;
        private const int DispidOnLogonError = 22;
        private static readonly Brush Accent =
            new SolidColorBrush(Color.FromRgb(0x0F, 0x6C, 0xBD));

        public MainWindow()
        {
            Title = "RdpTabs v2 spike (WPF shell + WinForms RDP host)";
            Width = 1260;
            Height = 700;
            Background = new SolidColorBrush(Color.FromRgb(0xfa, 0xfa, 0xfa));

            var root = new DockPanel();

            // toolbar row
            _tool = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8)
            };
            var recentEntries = HistoryStore.Load();
            foreach (HistoryStore.Entry e in recentEntries)
            {
                _recentEntries.Add(e);
                _recent.Items.Add(e.Server + (string.IsNullOrEmpty(e.User) ? "" : "  ·  " + e.User));
            }
            if (_recentEntries.Count > 0) _recent.SelectedIndex = 0;   // preselect before wiring: no ctor-time fire
            _recent.SelectionChanged += delegate { FillRecent(); };
            _tool.Children.Add(new TextBlock
            {
                Text = "recent",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gray
            });
            _tool.Children.Add(_recent);
            _tool.Children.Add(new TextBlock
            {
                Text = "server",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gray
            });
            _tool.Children.Add(_server);
            _tool.Children.Add(new TextBlock
            {
                Text = "user",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gray
            });
            _tool.Children.Add(_user);
            _tool.Children.Add(new TextBlock
            {
                Text = "password",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gray
            });
            _pass.FontFamily = new FontFamily("Consolas");
            _tool.Children.Add(_pass);
            var add = new Button { Content = "New session (connect)", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4) };
            add.Click += delegate { AddSession(); };
            _tool.Children.Add(add);
            var fs = new Button { Content = "Toggle fullscreen", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4) };
            fs.Click += delegate { ToggleFullscreen(); };
            _tool.Children.Add(fs);
            var hint = new TextBlock
            {
                Text = "1) switch tabs / click toolbar<->RDP / type in RDP   2) fullscreen   3) drag across screens",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
                Foreground = Brushes.Gray
            };
            _tool.Children.Add(hint);
            DockPanel.SetDock(_tool, Dock.Top);
            root.Children.Add(_tool);

            // session tab strip
            _head = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xef, 0xef, 0xef)),
                Child = _tabStrip
            };
            DockPanel.SetDock(_head, Dock.Top);
            root.Children.Add(_head);

            // status bar
            _statusBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xef, 0xef, 0xef)),
                Child = _status
            };
            DockPanel.SetDock(_statusBorder, Dock.Bottom);
            root.Children.Add(_statusBorder);

            // NOTE: no global Esc here on purpose. A thread-level key filter
            // would also see Esc pressed INSIDE the remote session (terminal
            // workflows use it constantly) and tear fullscreen down mid-work —
            // measured 18:39 in this very log. Fullscreen exits via the exit
            // bar (button / Esc on the bar) or Esc while a WPF element has
            // keyboard focus (OnPreviewKeyDown below).

            // RDP surface area: all session hosts stacked, one visible
            root.Children.Add(_surface);
            _surface.Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x10));
            Content = root;

            Log.Sink = delegate(string s) { _status.Text = s; };

            // fullscreen topmost follows the foreground (product SetTopmost
            // semantic): while the session owns the foreground it is a true
            // fullscreen (local taskbar suppressed); Alt+Tab away drops it so
            // other windows can come forward; clicking back restores it
            Activated += delegate { if (_fullscreen) Topmost = true; };
            Deactivated += delegate { if (_fullscreen) Topmost = false; };

            // focus trail: every keyboard-focus change and mouse press lands
            // in the log — this is pitfall 1's evidence
            GotKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            { Log.W("kbFocus -> " + Describe(e.NewFocus)); };
            LostKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            { Log.W("kbFocus lost " + Describe(e.OldFocus)); };
            PreviewMouseDown += delegate(object s, MouseButtonEventArgs e)
            { Log.W("mousedown on " + e.OriginalSource.GetType().Name); };
        }

        private static string Describe(object o)
        {
            FrameworkElement fe = o as FrameworkElement;
            if (fe == null) return o == null ? "null" : o.GetType().Name;
            string n = fe.Name;
            return fe.GetType().Name + (string.IsNullOrEmpty(n) ? "" : "#" + n);
        }

        // Esc exits fullscreen; debounced because the same keypress can arrive
        // through both the thread filter and the WPF keyboard path
        private void EscExit()
        {
            if (!_fullscreen) return;
            if ((DateTime.Now - _lastEsc).TotalMilliseconds < 300) return;
            _lastEsc = DateTime.Now;
            ToggleFullscreen();
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (e.Key == Key.Escape) EscExit();
        }

        // recent pick: fill the three boxes (password via the store's DPAPI blob)
        private void FillRecent()
        {
            if (_recent.SelectedIndex < 0 || _recent.SelectedIndex >= _recentEntries.Count) return;
            HistoryStore.Entry e = _recentEntries[_recent.SelectedIndex];
            _server.Text = e.Server;
            _user.Text = e.User;
            string pwd = HistoryStore.Decrypt(e.ProtectedPassword);
            if (!string.IsNullOrEmpty(pwd)) _pass.Text = pwd;
        }

        private void AddSession()
        {
            string server = _server.Text.Trim();
            if (server.Length == 0) { Log.W("server required"); return; }
            _counter++;
            string name = "S" + _counter;

            AxRdpClient ax = new AxRdpClient();
            ax.GotFocus += delegate { Log.W(name + " ax GotFocus"); };
            ax.LostFocus += delegate { Log.W(name + " ax LostFocus"); };
            var host = new WindowsFormsHost { Child = ax, Background = Brushes.Black };
            var s = new Session { Name = name, Ax = ax, Host = host };
            host.SizeChanged += delegate { ScheduleResize(s); };
            _surface.Children.Add(host);
            _sessions.Add(s);

            var btn = new Button
            {
                Content = name,
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(2, 0, 2, 0)
            };
            btn.Click += delegate { ShowSession(s); };
            s.TabButton = btn;
            _tabStrip.Children.Add(btn);

            Log.W("session " + name + " created for '" + server + "'");
            ShowSession(s);

            bool started = false;
            host.Loaded += delegate
            {
                if (started) return;
                started = true;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    Connect(s, server, _user.Text.Trim(), _pass.Text);
                }), System.Windows.Threading.DispatcherPriority.Background);
            };
        }

        private void ShowSession(Session s)
        {
            Log.W("switch -> " + s.Name + " (Visibility toggle)");
            foreach (Session o in _sessions)
                o.Host.Visibility = o == s ? Visibility.Visible : Visibility.Hidden;
            foreach (object b in _tabStrip.Children)
            {
                var bt = (Button)b;
                bool active = bt == s.TabButton;
                bt.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
                bt.Background = active ? Accent : Brushes.White;
                bt.Foreground = active ? Brushes.White : Brushes.Black;
            }
        }

        private void Connect(Session s, string server, string user, string pass)
        {
            if (s.ConnectStarted) return;
            s.ConnectStarted = true;
            try
            {
                dynamic ocx = s.Ax.RawOcx;
                HookEvents(s);
                ocx.Server = server;
                if (!string.IsNullOrEmpty(user)) ocx.UserName = user;
                ocx.DesktopWidth = Math.Max(800, s.Ax.Width);
                ocx.DesktopHeight = Math.Max(600, s.Ax.Height);
                ocx.ColorDepth = 32;
                ocx.AdvancedSettings2.SmartSizing = true;
                ocx.AdvancedSettings2.RedirectDrives = true;   // \\tsclient shares, same as the product
                ocx.AdvancedSettings2.RDPPort = 3389;
                ocx.AdvancedSettings2.EnableCredSspSupport = true;
                // Win key / Win+R forward to the remote (product default since
                // 2026-12-11; default mode 2 keeps them on the local machine)
                ocx.SecuredSettings.KeyboardHookMode = 1;
                if (!string.IsNullOrEmpty(pass)) ocx.AdvancedSettings2.ClearTextPassword = pass;
                ocx.Connect();
                Log.W(s.Name + " Connect() returned, ax=" + s.Ax.Width + "x" + s.Ax.Height);
            }
            catch (Exception ex)
            {
                Log.W(s.Name + " connect FAILED: " + ex.Message);
                MessageBox.Show(this, ex.Message, "connect failed");
            }
        }

        // Connection-state events land in the log: this is what tells a real
        // rendering failure (OnConnected but white surface) apart from the
        // single-session kick (OnDisconnected reason/desc) or a bad logon
        // (OnLogonError). Same ComEventsHelper mechanism as the product.
        private void HookEvents(Session s)
        {
            Action<string> plain = delegate(string m) { Log.W(s.Name + " event " + m); };
            Hook(s, DispidOnConnecting, new Action(delegate { plain("OnConnecting"); }));
            Hook(s, DispidOnConnected, new Action(delegate { plain("OnConnected"); }));
            Hook(s, DispidOnLoginComplete, new Action(delegate
            {
                plain("OnLoginComplete");
                s.LoggedIn = true;
                ScheduleResize(s);
            }));
            Hook(s, DispidOnDisconnected, new Action<int>(delegate(int reason)
            {
                int ext = -1;
                string desc = "";
                try { ext = (int)((dynamic)s.Ax.RawOcx).ExtendedDisconnectReason; } catch { }
                try { desc = (string)((dynamic)s.Ax.RawOcx).GetErrorDescription(reason, ext); } catch { }
                Log.W(s.Name + " event OnDisconnected reason=" + reason + " extended=" + ext + " desc='" + desc + "'");
                s.LoggedIn = false;
            }));
            Hook(s, DispidOnFatalError, new Action<int>(delegate(int c) { plain("OnFatalError code=" + c); }));
            Hook(s, DispidOnLogonError, new Action<int>(delegate(int c) { plain("OnLogonError code=" + c); }));
            Log.W(s.Name + " events hooked: " + s.Hooks.Count);
        }

        private static void Hook(Session s, int dispid, Delegate d)
        {
            try
            {
                System.Runtime.InteropServices.ComEventsHelper.Combine(s.Ax.RawOcx, EventsIid, dispid, d);
                s.Hooks.Add(new KeyValuePair<int, Delegate>(dispid, d));
            }
            catch (Exception ex) { Log.W("hook dispid " + dispid + " failed: " + ex.Message); }
        }

        private void ScheduleResize(Session s)
        {
            if (s.ResizeTimer == null)
            {
                s.ResizeTimer = new WinForms.Timer { Interval = 300 };
                s.ResizeTimer.Tick += delegate { s.ResizeTimer.Stop(); DoResize(s); };
            }
            s.ResizeTimer.Stop();
            s.ResizeTimer.Start();
        }

        private void DoResize(Session s)
        {
            try
            {
                dynamic ocx = s.Ax.RawOcx;
                int lw = Math.Max(200, s.Ax.Width);
                int lh = Math.Max(150, s.Ax.Height);
                int scale = (int)Math.Round(s.Ax.DeviceDpi * 100.0 / 96.0);
                if (!s.LoggedIn || (int)ocx.Connected != 1)
                {
                    Log.W(s.Name + " size: ax=" + lw + "x" + lh + " dpi=" + s.Ax.DeviceDpi + " (not live, skip resize)");
                    return;
                }
                ocx.UpdateSessionDisplaySettings(lw, lh, lw * scale / 100, lh * scale / 100, 0, scale, scale);
                s.ResizeRetries = 0;
                Log.W(s.Name + " session resized to " + lw + "x" + lh + " (dpi scale " + scale + "%)");
            }
            catch (System.Runtime.InteropServices.COMException cex)
            {
                // E_UNEXPECTED: session not ready for a resize yet — retry a
                // few times like the product does
                if (cex.HResult == unchecked((int)0x8000FFFF) && s.ResizeRetries < 5)
                {
                    s.ResizeRetries++;
                    Log.W(s.Name + " resize E_UNEXPECTED, retry " + s.ResizeRetries + "/5");
                    ScheduleResize(s);
                    return;
                }
                Log.W(s.Name + " resize failed: " + cex.Message);
            }
            catch (Exception ex)
            {
                Log.W(s.Name + " resize failed: " + ex.Message);
            }
        }

        private void ToggleFullscreen()
        {
            _fullscreen = !_fullscreen;
            if (_fullscreen)
            {
                _prevStyle = WindowStyle;
                _prevResize = ResizeMode;
                _prevLeft = Left; _prevTop = Top; _prevWidth = Width; _prevHeight = Height;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                // hold the local taskbar down for the whole fullscreen session
                Topmost = true;
                // real fullscreen: hide the shell chrome — the RDP surface is
                // the whole screen, remote taskbar lands where the remote puts it
                _tool.Visibility = Visibility.Collapsed;
                _head.Visibility = Visibility.Collapsed;
                _statusBorder.Visibility = Visibility.Collapsed;
                // span the WHOLE monitor, local taskbar included — a maximized
                // borderless window only covers the work area, which reads as
                // "not really fullscreen". Physical px → DIPs via the window's
                // current DPI transform.
                var interop = new System.Windows.Interop.WindowInteropHelper(this);
                var scr = WinForms.Screen.FromHandle(interop.Handle);
                var src = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
                double m = src == null ? 1.0 : src.CompositionTarget.TransformToDevice.M11;
                Left = scr.Bounds.Left / m;
                Top = scr.Bounds.Top / m;
                Width = scr.Bounds.Width / m;
                Height = scr.Bounds.Height / m;
                // native final say: physical-pixel bounds + TOPMOST in one
                // call — immune to any WPF DIP rounding on mixed-DPI screens
                SetWindowPos(interop.Handle, HwndTopmostNative,
                    scr.Bounds.Left, scr.Bounds.Top, scr.Bounds.Width, scr.Bounds.Height, 0);
                Log.W("fullscreen ON: monitor " + scr.DeviceName + " " + scr.Bounds.Width + "x" + scr.Bounds.Height + " dpiXf=" + m.ToString("F2"));
                _exitBar = new ExitBarForm();
                _exitBar.ExitRequested = delegate { if (_fullscreen) ToggleFullscreen(); };
                _exitBar.MainActive = delegate { return IsActive; };
                _exitBar.Location = new SD.Point(scr.Bounds.Left + (scr.Bounds.Width - _exitBar.Width) / 2, scr.Bounds.Top);
                _exitBar.Show();
                _exitBar.SetNativeTop(true);
                Activate();   // hand the foreground back: bar.Show() steals it, the RDP must keep it
            }
            else
            {
                WindowStyle = _prevStyle;
                ResizeMode = _prevResize;
                Left = _prevLeft; Top = _prevTop; Width = _prevWidth; Height = _prevHeight;
                Topmost = false;
                if (_exitBar != null) { _exitBar.Close(); _exitBar.Dispose(); _exitBar = null; }
                _tool.Visibility = Visibility.Visible;
                _head.Visibility = Visibility.Visible;
                _statusBorder.Visibility = Visibility.Visible;
                Log.W("fullscreen OFF");
            }
        }
    }

    internal static class App
    {
        [STAThread]
        private static void Main()
        {
            WinForms.Application.EnableVisualStyles();
            var w = new MainWindow();
            new Application().Run(w);
        }
    }
}
