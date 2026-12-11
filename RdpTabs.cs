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
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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

    internal sealed class ConnectForm : Form
    {
        private readonly TextBox _server;
        private readonly TextBox _user;
        private readonly TextBox _password;
        private readonly TextBox _domain;
        private CheckBox _savePwd;
        private ComboBox _recent;
        private readonly List<HistoryStore.Entry> _recentEntries = new List<HistoryStore.Entry>();

        public string Server { get { return _server.Text.Trim(); } }
        public string UserName { get { return _user.Text.Trim(); } }
        public string Password { get { return _password.Text; } }
        public string Domain { get { return _domain.Text.Trim(); } }
        public bool SavePassword { get { return _savePwd != null && _savePwd.Checked; } }

        private static readonly Color Ink = Color.FromArgb(31, 31, 31);
        private static readonly Color SecondaryInk = Color.FromArgb(96, 96, 96);
        private static readonly Color HintInk = Color.FromArgb(150, 150, 150);
        private static readonly Color Divider = Color.FromArgb(229, 229, 229);

        public ConnectForm(string presetServer, string presetUser, string presetPassword)
        {
            Text = "New RDP Connection";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.White;
            ClientSize = new Size(440, 348);

            Controls.Add(new Label
            {
                Text = "Connect to a remote desktop",
                Font = new Font("Segoe UI", 12F),
                ForeColor = Ink,
                BackColor = Color.Transparent,
                Location = new Point(20, 16),
                AutoSize = true
            });

            var recentLabel = new Label
            {
                Text = "Recent",
                ForeColor = SecondaryInk,
                BackColor = Color.Transparent,
                Location = new Point(20, 48),
                Size = new Size(92, 20),
                TextAlign = ContentAlignment.MiddleRight
            };
            _recent = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(122, 44),
                Size = new Size(298, 24),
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
                _recent.SelectedIndexChanged += delegate { FillFromRecent(); };
                if (preselect >= 0) _recent.SelectedIndex = preselect;   // fills the fields from history
            }

            _server = MakeField("Server", 102, presetServer ?? "", 1);
            _user = MakeField("User name", 144, presetUser ?? "", 2);
            _password = MakeField("Password", 186, presetPassword ?? "", 3);
            _password.UseSystemPasswordChar = true;
            _domain = MakeField("Domain", 228, "", 4);

            _savePwd = new CheckBox
            {
                Text = "Save password",
                ForeColor = SecondaryInk,
                BackColor = Color.Transparent,
                Location = new Point(122, 262),
                AutoSize = true,
                TabIndex = 6,
                Checked = !string.IsNullOrEmpty(presetPassword)
            };
            Controls.Add(_savePwd);

            Controls.Add(new Label
            {
                Text = "host or host:port (3389 by default)",
                Font = new Font("Segoe UI", 8.25F),
                ForeColor = HintInk,
                BackColor = Color.Transparent,
                Location = new Point(122, 129),
                AutoSize = true
            });

            var connect = new Button
            {
                Text = "Connect",
                DialogResult = DialogResult.OK,
                Location = new Point(226, 290),
                Size = new Size(92, 30),
                TabIndex = 7,
                UseVisualStyleBackColor = true
            };
            var cancel = new Button
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Location = new Point(326, 290),
                Size = new Size(92, 30),
                TabIndex = 8,
                UseVisualStyleBackColor = true
            };
            Controls.Add(connect);
            Controls.Add(cancel);
            AcceptButton = connect;
            CancelButton = cancel;

            Controls.Add(new Label { Location = new Point(20, 284), Size = new Size(398, 1), BackColor = Divider });
        }

        // fills Server/User/Password from the history entry picked in the Recent combo
        private void FillFromRecent()
        {
            if (_recent.SelectedIndex < 0 || _recent.SelectedIndex >= _recentEntries.Count) return;
            HistoryStore.Entry e = _recentEntries[_recent.SelectedIndex];
            _server.Text = e.Server;
            _user.Text = e.User;
            string pwd = HistoryStore.Decrypt(e.ProtectedPassword);
            _password.Text = pwd ?? "";
            _savePwd.Checked = pwd != null;
        }

        private TextBox MakeField(string label, int y, string text, int tabIndex)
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
            var box = new TextBox
            {
                Text = text,
                Location = new Point(122, y),
                Size = new Size(298, 25),
                TabIndex = tabIndex
            };
            Controls.Add(box);
            return box;
        }
    }

    // Fullscreen connection bar modeled after the native mstsc bar: a dark
    // rounded strip floating at the top of the screen. Session tabs (with a
    // live state dot) sit on the LEFT — several at once — and the caption
    // buttons (minimize / restore / close) sit on the right. Pure mouse UI:
    // it does not touch the keyboard or the control's input grab in any way.
    // Recent-connection history for the start page. Plain text, one entry per
    // line: server<TAB>user<TAB>lastTicks[<TAB>protectedPassword]. The optional
    // 4th field is a DPAPI (CurrentUser) encrypted password in base64 — bound to
    // this Windows user on this machine, NOT portable. NO plaintext passwords.
    internal static class HistoryStore
    {
        public sealed class Entry
        {
            public string Server;
            public string User;
            public DateTime Last;
            public string ProtectedPassword;   // DPAPI blob, null = not saved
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
                            ProtectedPassword = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null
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
        public static void Touch(string server, string user, string password)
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
                    ProtectedPassword = string.IsNullOrEmpty(password) ? null : Encrypt(password)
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
                        + (e.ProtectedPassword == null ? "" : "\t" + e.ProtectedPassword));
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

    // Fullscreen connection bar modeled 1:1 on the native mstsc bar: a dark
    // rounded strip floating at the top with a pin (auto-hide toggle), a
    // connection-quality signal meter fed by the control's
    // OnNetworkStatusChanged event, the active session name centered, and the
    // minimize / restore / close caption buttons on the right. Our addition:
    // session tab chips on the LEFT so several sessions stay one click away.
    // The bar can be dragged horizontally along the top edge.
    internal sealed class ConnectionBar : Panel
    {
        public sealed class ChipInfo
        {
            public string Name;
            public TabPage Page;   // object identity: duplicate server names are legal
            public int State;      // 0 disconnected, 1 connected, 2 connecting
            public int Quality;    // raw qualityLevel from OnNetworkStatusChanged, -1 = unknown
            public bool Active;
        }

        public Action<TabPage> SwitchRequested;
        public Action CloseActiveRequested;       // caption ✕: close the session on screen
        public Action<TabPage> ChipCloseRequested; // tab right-click: close that session
        public Action NewRequested;
        public Action MinimizeRequested;
        public Action RestoreRequested;

        private static readonly Color BarBack = Color.FromArgb(18, 18, 18);
        private static readonly Color ChipBack = Color.FromArgb(52, 52, 52);
        private static readonly Color ChipActive = Color.FromArgb(78, 78, 78);
        private static readonly Color ChipInk = Color.FromArgb(235, 235, 235);
        private static readonly Color GlyphInk = Color.FromArgb(230, 230, 230);
        private static readonly Color GlyphDim = Color.FromArgb(140, 140, 140);
        private static readonly Color DotOn = Color.FromArgb(122, 200, 90);
        private static readonly Color DotConnecting = Color.FromArgb(230, 190, 80);
        private static readonly Color DotOff = Color.FromArgb(150, 150, 150);
        private static readonly Color ChipHover = Color.FromArgb(66, 66, 66);
        private static readonly Font GlyphFont = new Font("Segoe MDL2 Assets", 8.5F);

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
        private Rectangle _plusRect;
        private Button _btnMin;
        private Button _btnRestore;
        private Button _btnClose;
        private Button _pin;
        private readonly SignalMeter _signal;
        private readonly Label _title;
        private readonly Timer _hoverTimer;
        private static readonly Font BarTextFont = new Font("Segoe UI", 8.5F);
        private static readonly Font PlusFont = new Font("Segoe UI", 10F, FontStyle.Bold);

        private bool _autoHide;          // pin state: bar slides up, a sliver stays grabbable
        private bool _dragging;
        private int _dragStartCursorX;
        private int _dragStartLeft;

        public ConnectionBar()
        {
            // all painting is anti-aliased (Region clipping produces jagged corners)
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            BackColor = Color.Black;   // matches the fullscreen panel behind the rounded corners
            Height = 32;

            _pin = new Button
            {
                FlatStyle = FlatStyle.Flat,
                Size = new Size(24, 29),
                Location = new Point(10, 1),
                Font = GlyphFont,
                Text = char.ConvertFromUtf32(0xE718),   // Pin
                ForeColor = GlyphInk,
                BackColor = BarBack,
                TabStop = false
            };
            _pin.FlatAppearance.BorderSize = 0;
            _pin.FlatAppearance.MouseOverBackColor = Color.FromArgb(50, 50, 50);
            _pin.Click += delegate { SetAutoHide(!_autoHide); };
            Controls.Add(_pin);

            _signal = new SignalMeter();
            _signal.Location = new Point(38, 10);
            Controls.Add(_signal);

            _title = new Label
            {
                Text = "",
                ForeColor = GlyphInk,
                BackColor = Color.Transparent,
                AutoSize = true,
                Visible = false
            };
            _title.MouseDown += OnDragMouseDown;
            _title.MouseMove += delegate { DragMove(); };
            _title.MouseUp += delegate { _dragging = false; };
            Controls.Add(_title);

            _btnMin = CaptionButton(0xE921, delegate { if (MinimizeRequested != null) MinimizeRequested(); }, false);
            _btnRestore = CaptionButton(0xE923, delegate { if (RestoreRequested != null) RestoreRequested(); }, false);
            _btnClose = CaptionButton(0xE8BB, delegate { if (CloseActiveRequested != null) CloseActiveRequested(); }, true);
            Controls.Add(_btnMin);
            Controls.Add(_btnRestore);
            Controls.Add(_btnClose);

            _hoverTimer = new Timer { Interval = 250 };
            _hoverTimer.Tick += delegate { UpdateSlide(); };
            _hoverTimer.Start();
        }

        private void SetAutoHide(bool on)
        {
            _autoHide = on;
            // native-style two-state pin: upright = bar stays, tilted = bar slides away
            _pin.Text = char.ConvertFromUtf32(on ? 0xE840 : 0xE718);
            _pin.ForeColor = on ? GlyphDim : GlyphInk;
        }

        // pin semantics: with auto-hide on, the bar slides up leaving a 12 px
        // sliver; hovering that sliver pulls it back down. Timer-based so child
        // controls and hidden states are handled uniformly.
        private void UpdateSlide()
        {
            if (Parent == null || !Visible || _dragging) return;
            Rectangle r = RectangleToScreen(new Rectangle(0, 0, Width, Height));
            bool over = r.Contains(Cursor.Position);
            int target;
            if (!_autoHide)
            {
                target = 0;   // flush with the top edge, like native
            }
            else
            {
                // hysteresis: a cursor parked on the very top pixel row is outside
                // the revealed bar but inside the hidden sliver — without the band
                // it flickers hide/show forever
                if (Top >= 0) r.Inflate(2, 6);
                over = r.Contains(Cursor.Position);
                target = over ? 0 : -(Height - 12);
            }
            if (Top != target) Top = target;
        }

        private void OnDragMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (_autoHide && Top < 0) return;   // hidden: not draggable until revealed
            _dragging = true;
            _dragStartCursorX = Cursor.Position.X;
            _dragStartLeft = Left;
        }

        private void DragMove()
        {
            if (!_dragging || Parent == null) return;
            int newLeft = _dragStartLeft + (Cursor.Position.X - _dragStartCursorX);
            Left = Math.Max(0, Math.Min(Parent.ClientSize.Width - Width, newLeft));
        }

        private ChipHit ChipAt(Point p)
        {
            foreach (ChipHit c in _chips)
                if (c.Rect.Contains(p)) return c;
            return null;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && _plusRect.Contains(e.Location))
            {
                if (NewRequested != null) NewRequested();
                return;
            }
            ChipHit c = ChipAt(e.Location);
            if (e.Button == MouseButtons.Left && c != null)
            {
                if (SwitchRequested != null) SwitchRequested(c.Page);
                return;   // chip click; drag starts on the bar background only
            }
            if (e.Button == MouseButtons.Right && c != null)
            {
                var menu = new ContextMenuStrip();
                TabPage pg = c.Page;
                menu.Items.Add("Close", null, delegate { if (ChipCloseRequested != null) ChipCloseRequested(pg); });
                menu.Show(this, e.Location);
                return;
            }
            OnDragMouseDown(this, e);   // background: start the horizontal drag
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            DragMove();
            ChipHit c = ChipAt(e.Location);
            if (c != _hoverChip)
            {
                if (_hoverChip != null) _hoverChip.Hover = false;
                _hoverChip = c;
                if (c != null) c.Hover = true;
                Invalidate();
            }
            Cursor = c != null ? Cursors.Hand : Cursors.Default;
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _dragging = false;
            base.OnMouseUp(e);
        }

        private Button CaptionButton(int glyph, EventHandler onClick, bool danger)
        {
            var b = new Button
            {
                FlatStyle = FlatStyle.Flat,
                Size = new Size(34, 29),
                Font = GlyphFont,
                Text = char.ConvertFromUtf32(glyph),
                ForeColor = GlyphInk,
                BackColor = BarBack,
                TabStop = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = danger ? Color.FromArgb(196, 43, 28) : Color.FromArgb(50, 50, 50);
            b.Click += onClick;
            return b;
        }

        // Records chip hit-zones and lays out the child controls. The chips
        // themselves are painted in OnPaint (anti-aliased, no Region jaggies).
        public void SetChips(IList<ChipInfo> chips)
        {
            _chips.Clear();
            _hoverChip = null;

            int x = 62;   // pin + signal meter
            string activeName = null;
            int activeQuality = -1;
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
                if (c.Active) { activeName = c.Name; activeQuality = c.Quality; }
                x += w + 4;
            }
            _plusRect = new Rectangle(x, 5, 24, 22);
            x += 24 + 6;

            // caption buttons pinned to the right edge, inset 1px vertically so
            // the rim stroke stays continuous (no dashed border behind buttons);
            // x also clears the corner arcs at both ends
            Width = Math.Max(x + 3 * 34 + 20,
                Parent == null ? 0 : Math.Min(Parent.ClientSize.Width * 42 / 100, 900));
            if (Parent != null && Width > Parent.ClientSize.Width - 20)
                Width = Parent.ClientSize.Width - 20;
            _btnMin.Location = new Point(Width - 118, 1);
            _btnRestore.Location = new Point(Width - 82, 1);
            _btnClose.Location = new Point(Width - 46, 1);

            // signal meter shows the ACTIVE session's quality
            _signal.Bars = activeQuality < 0 ? 4 : Math.Min(4, Math.Max(0, activeQuality));
            _signal.Invalidate();

            // active session name centered in the leftover space (hidden when crowded)
            _title.Text = activeName ?? "";
            if (_title.Text.Length > 0)
            {
                int titleW = TextRenderer.MeasureText(_title.Text, _title.Font).Width;
                int space = (Width - 114) - x;
                if (space > titleW + 12)
                {
                    _title.Visible = true;
                    _title.Location = new Point(x + (space - titleW) / 2, 7);
                }
                else _title.Visible = false;
            }
            else _title.Visible = false;
            Invalidate();
        }

        private static Color DotFor(int state)
        {
            return state == 1 ? DotOn : state == 2 ? DotConnecting : DotOff;
        }

        // anti-aliased rounded bar + chips. Region clipping produced jagged
        // corners, so everything here is painted with SmoothingMode.AntiAlias;
        // the area outside the rounded path is filled black to blend seamlessly
        // with the fullscreen panel behind.
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var back = new SolidBrush(Color.Black))
                e.Graphics.FillRectangle(back, ClientRectangle);
            using (var path = RoundedRegion(0, 0, Width, Height, 10))
            {
                using (var b = new SolidBrush(BarBack)) e.Graphics.FillPath(b, path);
                using (var p = new Pen(Color.FromArgb(88, 88, 88), 1)) e.Graphics.DrawPath(p, path);
            }
            foreach (ChipHit c in _chips)
            {
                using (var cp = RoundedRegion(c.Rect.X, c.Rect.Y, c.Rect.Width, c.Rect.Height, 6))
                using (var b = new SolidBrush(c.Active ? ChipActive : (c.Hover ? ChipHover : ChipBack)))
                    e.Graphics.FillPath(b, cp);
                using (var b = new SolidBrush(DotFor(c.State)))
                    e.Graphics.FillRectangle(b, c.Rect.X + 7, c.Rect.Y + 8, 6, 6);
                TextRenderer.DrawText(e.Graphics, c.Name, BarTextFont,
                    new Rectangle(c.Rect.X + 17, c.Rect.Y, c.Rect.Width - 20, c.Rect.Height),
                    ChipInk, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }
            TextRenderer.DrawText(e.Graphics, "+", PlusFont, _plusRect, GlyphInk,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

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

        // 4-segment ascending meter; Bars = segments lit (0..4, saturating).
        // qualityLevel semantics are NOT verified (range unknown) — the raw value
        // is clamped into 0..4 by the owner and unknown state shows a full meter.
        private sealed class SignalMeter : Panel
        {
            public int Bars = 4;
            public SignalMeter() { Size = new Size(22, 12); BackColor = BarBack; }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                int[] heights = { 4, 7, 10, 12 };
                for (int i = 0; i < 4; i++)
                {
                    bool lit = i < Bars;
                    using (var b = new SolidBrush(lit ? Color.FromArgb(225, 225, 225) : Color.FromArgb(88, 88, 88)))
                        e.Graphics.FillRectangle(b, 2 + i * 4, 12 - heights[i], 3, heights[i]);
                }
            }
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly TabControl _tabs;
        private readonly Timer _statusTimer;
        private readonly string _autoServer;
        private readonly Panel _fsPanel;
        private readonly ConnectionBar _bar;
        private readonly Panel _startPanel;
        private readonly ListView _historyList;
        private readonly Label _noHistory;
        private readonly Dictionary<TabPage, Label> _closeMarks = new Dictionary<TabPage, Label>();
        private Label _addTabMark;
        private bool _fullscreen;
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
            public string Password;
            public bool SavePassword;
            public int ResizeRetries;
            public int SessionW, SessionH, SessionScale = 100;
            public int Quality = -1;   // last OnNetworkStatusChanged qualityLevel, -1 = unknown
        }

        private readonly Dictionary<TabPage, Session> _sessions = new Dictionary<TabPage, Session>();

        public MainForm(string[] args)
        {
            _autoServer = (args != null && args.Length > 0) ? args[0] : null;

            Text = "RdpTabs prototype (WinForms + TabControl + RDP ActiveX)";
            ClientSize = new Size(1100, 700);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);

            // start page: recent connections, shown while no session is open
            _startPanel = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Color.White };
            var startHeading = new Label
            {
                Text = "Recent connections",
                Font = new Font("Segoe UI", 12F),
                ForeColor = Color.FromArgb(31, 31, 31),
                BackColor = Color.Transparent,
                Location = new Point(0, 12),
                AutoSize = true
            };
            _historyList = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                Dock = DockStyle.Fill
            };
            _historyList.Columns.Add("Server", 220);
            _historyList.Columns.Add("User", 180);
            _historyList.Columns.Add("Last connected", 160);
            _historyList.ItemActivate += delegate { OpenSelectedHistory(); };
            _historyList.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Delete) DeleteSelectedHistory();
            };
            _historyList.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right) return;
                ListViewItem hit = _historyList.HitTest(e.Location).Item;
                if (hit != null) hit.Selected = true;   // right-click selects, then menu acts on it
            };
            var historyMenu = new ContextMenuStrip();
            historyMenu.Items.Add("Connect", null, delegate { OpenSelectedHistory(); });
            historyMenu.Items.Add("Edit...", null, delegate { EditSelectedHistory(); });
            historyMenu.Items.Add("Delete", null, delegate { DeleteSelectedHistory(); });
            historyMenu.Items.Add(new ToolStripSeparator());
            historyMenu.Items.Add("Clear all", null, delegate { ClearAllHistory(); });
            _historyList.ContextMenuStrip = historyMenu;
            _noHistory = new Label
            {
                Text = "No recent connections. Use the \"New connection\" button above to start.",
                ForeColor = Color.FromArgb(150, 150, 150),
                BackColor = Color.Transparent,
                Location = new Point(0, 48),
                AutoSize = true
            };
            var startInner = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.White,
                Padding = new Padding(24, 56, 24, 20)
            };
            startInner.Controls.Add(_historyList);
            var newConnBtn = new Button
            {
                Text = "New connection",
                Size = new Size(120, 30),
                Location = new Point(76, 10),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                UseVisualStyleBackColor = true
            };
            newConnBtn.Click += delegate { OpenConnect(null, null, null); };
            startInner.Controls.Add(newConnBtn);
            startInner.Controls.Add(startHeading);
            startInner.Controls.Add(_noHistory);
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

            _shortcutTimer = new Timer();
            StartShortcutTimer();

            _fsPanel = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Color.Black };
            _bar = new ConnectionBar();
            _bar.SwitchRequested = delegate(TabPage page) { SwitchFullscreenTo(page); };
            _bar.CloseActiveRequested = delegate { if (_fsSession != null) ConfirmCloseSession(_fsSession.Page); };
            _bar.ChipCloseRequested = delegate(TabPage page) { ConfirmCloseSession(page); };
            _bar.NewRequested = delegate { OpenConnect(null, null, null); };
            _bar.MinimizeRequested = delegate { WindowState = FormWindowState.Minimized; };
            _bar.RestoreRequested = delegate { ExitFullscreen(); };   // un-maximize == leave fullscreen

            Controls.Add(_startPanel);
            Controls.Add(_fsPanel);
            Controls.Add(_tabs);
            Controls.Add(_bar);
            _bar.BringToFront();
            _bar.Visible = false;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_autoServer != null)
                AddSession(_autoServer, "", "", "", false);   // command-line auto-connect
            RefreshStartPage();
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
            if (_bar != null && _bar.Visible) CenterBar();
            LayoutTabOverlays();
            if (_fsTransition) { _lastWindowState = WindowState; return; }
            if (WindowState == _lastWindowState) return;
            FormWindowState prev = _lastWindowState;
            _lastWindowState = WindowState;
            if (WindowState == FormWindowState.Maximized && prev == FormWindowState.Normal && !_fullscreen)
                EnterFullscreen();                    // maximize == go fullscreen (mstsc style)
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
                MoveToFullscreen(s);
                _bar.Visible = true;
                _bar.BringToFront();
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
                _bar.Visible = false;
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
            }
            s.Rdp.Visible = true;
            s.Rdp.BringToFront();
            s.Rdp.Focus();
            RefreshBarChips(true);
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
            // horizontal only: the bar owns its vertical position (auto-hide slide)
            _bar.Left = Math.Max(0, (ClientSize.Width - _bar.Width) / 2);
        }

        private void RefreshBarChips(bool force)
        {
            var chips = new List<ConnectionBar.ChipInfo>();
            var sig = new System.Text.StringBuilder();
            foreach (KeyValuePair<TabPage, Session> kv in _sessions)
            {
                Session s = kv.Value;
                int state = SafeConnected(s.Ocx);
                bool active = _fullscreen && s == _fsSession;
                chips.Add(new ConnectionBar.ChipInfo
                {
                    Name = Convert.ToString(kv.Key.Tag),
                    Page = kv.Key,
                    State = state,
                    Quality = s.Quality,
                    Active = active
                });
                sig.Append(kv.Key.Tag).Append(':').Append(state).Append(active ? '*' : ' ').Append('|');
            }
            string text = sig.ToString();
            if (!force && text == _chipSig) return;
            _chipSig = text;
            _bar.SetChips(chips);
            CenterBar();
        }

        private bool _dialogOpen;

        internal void RequestNewConnection()
        {
            BeginInvoke((MethodInvoker)delegate { OpenConnect(null, null, null); });
        }

        private void OpenConnect(string presetServer, string presetUser, string presetPassword)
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
                using (var dlg = new ConnectForm(presetServer, presetUser, presetPassword))
                {
                    DialogResult r = dlg.ShowDialog(this);
                    Log.W("connect dialog closed, result=" + r);
                    if (r != DialogResult.OK) return;
                    if (dlg.Server.Length == 0) return;
                    Session open = FindOpenSessionByServer(dlg.Server);
                    if (open != null) { FocusSession(open); return; }   // same server already open: switch to it
                    AddSession(dlg.Server, dlg.UserName, dlg.Password, dlg.Domain, dlg.SavePassword);
                }
            }
            finally
            {
                _dialogOpen = false;
            }
        }

        private void AddSession(string server, string user, string password, string domain, bool savePassword)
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
            session.Password = password;
            session.SavePassword = savePassword;
            RefreshBarChips(true);
            RefreshStartPage();
            LayoutTabOverlays();

            // Debounce resizes, then ask the server for a new session resolution.
            session.ResizeTimer = new Timer { Interval = 300 };
            session.ResizeTimer.Tick += delegate { session.ResizeTimer.Stop(); UpdateRemoteSize(session); };
            rdp.Resize += delegate { ScheduleRemoteSizeUpdate(session, 300); };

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
                    HookEvents(session);

                    // Configure everything BEFORE Connect (mstsc's own order).
                    ocx.Server = server;
                    if (user.Length > 0) ocx.UserName = user;
                    if (domain.Length > 0) ocx.Domain = domain;

                    // Log the raw defaults before we touch them (evidence for the docs).
                    Log.W(string.Format("defaults '{0}': KeyboardHookMode={1} EnableCredSspSupport={2} AuthenticationLevel={3}",
                        server,
                        SafeGet(delegate { return (object)ocx.SecuredSettings.KeyboardHookMode; }),
                        SafeGet(delegate { return (object)ocx.AdvancedSettings2.EnableCredSspSupport; }),
                        SafeGet(delegate { return (object)ocx.AdvancedSettings2.AuthenticationLevel; })));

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
                    // Measured 2026-12-11: with the default mode (2) the Win key and
                    // Win+R stay on the local machine in windowed mode. Mode 1 asks
                    // the control to take those combinations and forward them.
                    TrySet(delegate { ocx.SecuredSettings.KeyboardHookMode = 1; }, "KeyboardHookMode=1");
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

        private void OpenSelectedHistory()
        {
            if (_historyList.SelectedItems.Count == 0) return;
            var e = _historyList.SelectedItems[0].Tag as HistoryStore.Entry;
            if (e == null) return;
            // same server already open: just switch to it instead of duplicating
            Session open = FindOpenSessionByServer(e.Server);
            if (open != null) { FocusSession(open); return; }
            string pwd = HistoryStore.Decrypt(e.ProtectedPassword);
            if (pwd != null)
                AddSession(e.Server, e.User, pwd, "", true);   // saved password: one-click connect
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

        private void RefreshStartPage()
        {
            if (_fullscreen) return;
            bool show = _sessions.Count == 0;
            _startPanel.Visible = show;
            _tabs.Visible = !show;
            if (!show) return;

            LayoutTabOverlays();
            _historyList.Items.Clear();
            List<HistoryStore.Entry> items = HistoryStore.Load();
            _noHistory.Visible = items.Count == 0;
            _historyList.Visible = items.Count > 0;
            foreach (HistoryStore.Entry e in items)
            {
                var it = new ListViewItem(e.Server);
                it.Tag = e;   // carry the whole entry (incl. protected password) for the double-click handler
                it.SubItems.Add(e.User);
                it.SubItems.Add(e.Last.ToString("yyyy-MM-dd HH:mm"));
                _historyList.Items.Add(it);
            }
        }

        private void EditSelectedHistory()
        {
            if (_historyList.SelectedItems.Count == 0) return;
            var e = _historyList.SelectedItems[0].Tag as HistoryStore.Entry;
            if (e == null) return;
            OpenConnect(e.Server, e.User, HistoryStore.Decrypt(e.ProtectedPassword));
        }

        private void DeleteSelectedHistory()
        {
            if (_historyList.SelectedItems.Count == 0) return;
            var e = _historyList.SelectedItems[0].Tag as HistoryStore.Entry;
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
                HistoryStore.Touch(s.Server, s.UserName, s.SavePassword ? s.Password : null);   // start-page history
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
                               + (s.LastError == null ? "" : " - " + s.LastError) + "  ";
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

            if (_fullscreen) RefreshBarChips(false);
        }
    }
}
