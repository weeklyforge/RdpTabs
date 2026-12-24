// RdpTabs v2 shell (M1): WPF chrome + WindowsFormsHost hosting the RDP
// ActiveX. Evolved from the verified spike (#430, card 2026-12-17-03) — the
// hybrid-architecture pitfall list lives in the knowledge note §九.
// M1 scope: main window + session tabs + hosting + focus, with the full
// pipeline ported from v1's RdpTabs.cs (ConfigureAndConnect / event hooks /
// UpdateRemoteSize / HistoryStore / SettingsStore / CredManStore /
// SessionConfig). The toolbar connect row is a placeholder until M2
// replaces it with the real dialog.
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
        private static readonly string Path =
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "v2.log");

        public static void W(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s;
            try { lock (Gate) System.IO.File.AppendAllText(Path, line + "\r\n"); } catch { }
        }
    }

    // Per-server connection knobs (verbatim port from v1 RdpTabs.cs).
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

    // App-level settings (verbatim port from v1): one "key=value" per line in
    // settings.txt next to the exe. Failures fall back to defaults, never fatal.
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
                if (System.IO.File.Exists(StorePath))
                {
                    foreach (string line in System.IO.File.ReadAllLines(StorePath))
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
                using (var w = new System.IO.StreamWriter(StorePath, false))
                    foreach (KeyValuePair<string, string> kv in _map)
                        w.WriteLine(kv.Key + "=" + kv.Value);
            }
            catch (Exception ex) { Log.W("settings save failed: " + ex.Message); }
        }
    }

    // Recent-connection history (verbatim port from v1, Config column
    // included): server<TAB>user<TAB>lastTicks[<TAB>protectedPassword
    // [<TAB>config]]. DPAPI blobs are bound to this Windows user on this
    // machine; NO plaintext passwords.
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
                if (System.IO.File.Exists(StorePath))
                {
                    foreach (string line in System.IO.File.ReadAllLines(StorePath))
                    {
                        string[] parts = line.Split('\t');
                        if (parts.Length < 3) continue;
                        Entry parsed = ParseLine(parts);
                        if (parsed == null) continue;
                        list.Add(parsed);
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
            using (var w = new System.IO.StreamWriter(StorePath, false))
                foreach (Entry e in list)
                {
                    // A missing password must still occupy column 4 when a
                    // config follows: an empty column keeps the config in
                    // column 5. Omitting it shifted the config into the
                    // password column, where Decrypt choked on it as Base-64
                    // (every such row logged "password decrypt failed";
                    // inherited verbatim from v1, found 2026-12-18).
                    string pwd = e.ProtectedPassword ?? "";
                    string cfg = e.Config;
                    if (cfg != null) pwd = "\t" + pwd;
                    else if (e.ProtectedPassword != null) pwd = "\t" + pwd;
                    w.WriteLine(e.Server + "\t" + e.User + "\t" + e.Last.Ticks
                        + pwd + (cfg == null ? "" : "\t" + cfg));
                }
        }

        // Columns: server, user, ticks, [password], [config]. Files written by
        // the column-shift bug hold the config blob in the password slot; put
        // it back and drop the bogus password.
        private static Entry ParseLine(string[] parts)
        {
            long ticks;
            if (!long.TryParse(parts[2], out ticks)) return null;
            string password = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null;
            string config = parts.Length > 4 && parts[4].Length > 0 ? parts[4] : null;
            if (password != null && config == null && password.StartsWith("port="))
            {
                config = password;
                password = null;
            }
            return new Entry
            {
                Server = parts[0],
                User = parts[1],
                Last = new DateTime(ticks),
                ProtectedPassword = password,
                Config = config
            };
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
        // same machine. Returns null when nothing is stored or decryption fails.
        public static string Decrypt(string protectedBase64)
        {
            if (string.IsNullOrEmpty(protectedBase64)) return null;
            try
            {
                return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                    Convert.FromBase64String(protectedBase64), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            }
            catch (Exception ex)
            {
                Log.W("password decrypt failed: " + ex.Message);
                return null;
            }
        }

        private static string Encrypt(string password)
        {
            byte[] blob = System.Security.Cryptography.ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(password), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(blob);
        }
    }

    // Windows Credential Manager (verbatim port from v1): GENERIC
    // TERMSRV/<host> only — mstsc's DOMAIN_PASSWORD entries return an empty
    // blob through CredRead (OS-protected), so GENERIC is the only readable
    // interop surface (cmdkey /generic:TERMSRV/<host> compatible).
    internal static class CredManStore
    {
        public sealed class Credentials
        {
            public string User;
            public string Password;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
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

        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, int type, int flags, out IntPtr credPtr);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite([System.Runtime.InteropServices.In] ref CREDENTIAL cred, int flags);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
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
                CREDENTIAL c = (CREDENTIAL)System.Runtime.InteropServices.Marshal.PtrToStructure(p, typeof(CREDENTIAL));
                if (c.CredentialBlobSize <= 0 || string.IsNullOrEmpty(c.UserName)) return null;
                string password = System.Runtime.InteropServices.Marshal.PtrToStringUni(c.CredentialBlob, c.CredentialBlobSize / 2);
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
                blob = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(password);
                c.Flags = 0;
                c.Type = CRED_TYPE_GENERIC;
                c.TargetName = Target(server);
                c.UserName = string.IsNullOrEmpty(user) ? null : user;
                c.CredentialBlobSize = password.Length * 2;   // UTF-16 bytes
                c.CredentialBlob = blob;
                c.Persist = CRED_PERSIST_LOCAL_MACHINE;
                if (CredWrite(ref c, 0)) return true;
                Log.W("credman write failed '" + Target(server) + "': err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                return false;
            }
            catch (Exception ex)
            {
                Log.W("credman write failed '" + Target(server) + "': " + ex.Message);
                return false;
            }
            finally { if (blob != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(blob); }
        }
    }

    // ICMP round-trip probe behind the bar's latency readout (verbatim port
    // from v1). Uses iphlpapi's IcmpSendEcho (the engine behind ping.exe) —
    // no raw socket, no admin rights, safe on any worker thread.
    internal static class LatencyPing
    {
        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern IntPtr IcmpCreateFile();
        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern bool IcmpCloseHandle(IntPtr handle);
        [System.Runtime.InteropServices.DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint IcmpSendEcho(IntPtr icmpHandle, uint destination, byte[] requestData, ushort requestSize, IntPtr requestOptions, byte[] replyBuffer, uint replySize, int timeout);

        // One echo. Returns round-trip milliseconds (0 = sub-millisecond) or
        // -1 on any failure (timeout, ICMP refused, API error). The reply is
        // parsed by offset, not struct marshalling: ICMP_ECHO_REPLY keeps
        // Status at +4 and RoundTripTime at +8 on both x86 and x64 — the
        // pointer-tail fields that shift with the architecture come after.
        public static int Echo(System.Net.IPAddress ip)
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

    // Same hosting trick as v1 (RdpTabs.cs AxRdpClient): an AxHost subclass
    // whose CLSID is resolved from ProgId candidates at first use — no aximp
    // interop assemblies involved.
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
        public string Server;
        public string UserName;
        public string Domain;
        public string Password;
        public bool SavePassword;
        public SessionConfig Config;
        public bool ClearDpapiOnLogin;   // credential now lives in the Credential Manager: drop the legacy DPAPI column at login
        public AxRdpClient Ax;
        public WindowsFormsHost Host;
        public Button TabButton;
        public TextBlock TabLatencyText;   // the dim latency tail inside the tab; patched in place, never rebuilt
        public bool LoggedIn;
        public bool ConnectStarted;
        public string LastError;
        public int ResizeRetries;
        public int SessionW, SessionH, SessionScale = 100;
        public readonly List<KeyValuePair<int, Delegate>> Hooks = new List<KeyValuePair<int, Delegate>>();
        public WinForms.Timer ResizeTimer;
        public int LatencyMs = -1;     // ICMP round-trip ms, -1 unknown, -2 probe failed
        public System.Net.IPAddress LatencyIp;    // server IP resolved once per session for the latency probe
        public bool LatencyBusy;       // a latency probe is in flight
        public bool Dead;              // OnDisconnected fired and not yet recovered (v2 0.6.25)
        public Grid DeadOverlay;       // the lost-connection panel shown in the cell instead of the host
        public TextBlock DeadReason;   // the reason line inside the overlay, patched in place
        public WinForms.Timer DeadTimer;   // 1.5s grace before the panel is allowed to show
        public bool Connecting;        // a connect attempt is in flight (v2 0.6.26)
        public StackPanel DeadStack;   // the dead content inside DeadOverlay
        public StackPanel ConnectingStack;   // spinner + server + stage + Cancel
        public TextBlock ConnectingStage;    // stage line, patched by the event hooks
        public System.Windows.Media.RotateTransform SpinnerAngle;   // the rotating arc
        public WinForms.Timer LogonBailTimer;   // 10s: logon stuck, the panel steps aside
    }

    // v2 theme: the v1 UiTheme language translated to WPF brushes — white
    // surface, near-black ink, hairline dividers, one accent (#0F6CBD).
    internal static class Theme
    {
        public static readonly Brush Surface = new SolidColorBrush(Color.FromRgb(0xfa, 0xfa, 0xfa));
        public static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0x1b, 0x1b, 0x1b));
        public static readonly Brush InkDim = new SolidColorBrush(Color.FromRgb(0x60, 0x60, 0x60));
        public static readonly Brush Hairline = new SolidColorBrush(Color.FromRgb(0xe5, 0xe5, 0xe5));
        public static readonly Brush Canvas = new SolidColorBrush(Color.FromRgb(0xf3, 0xf4, 0xf6));   // window canvas behind white surfaces
        public static readonly Brush CardHover = new SolidColorBrush(Color.FromRgb(0xf0, 0xf6, 0xfc));
        public const double CardShadowRest = 0.22;   // start-page card drop shadow, at rest / hovered
        public const double CardShadowHover = 0.4;
        public static readonly Brush TextBoxBorder = new SolidColorBrush(Color.FromRgb(0xd9, 0xd9, 0xd9));
        public static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x0F, 0x6C, 0xBD));
        public static readonly Brush RowHover = new SolidColorBrush(Color.FromRgb(0xe9, 0xf1, 0xfa));
        public static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xB4, 0x5F, 0x06));   // dead-session tab tail
    }

    public sealed class BarChip
    {
        public string Name;
        public bool Live;
        public bool Active;
        public int LatencyMs = -1;
    }

    // Fullscreen connection bar (mstsc-style): a near-opaque subtly-gradient
    // dark strip at the monitor top — session pills centered (multi-session
    // switching), pin + connection-quality meter on the left, + / minimize /
    // exit-fullscreen / close on the right (native button order, red close
    // hover). WPF gives per-pixel alpha + rounded corners natively (v1
    // needed UpdateLayeredWindow, knowledge note §七); Focusable=false +
    // ShowActivated=false reproduce v1's WS_EX_NOACTIVATE. Separate topmost
    // HWND (airspace §九-1); topmost follows the foreground with native
    // re-asserts (§九-2/3).
    //
    // Flicker rule (measured 2026-12-18): pills and meter are NEVER rebuilt
    // — state updates go through UpdatePill/SetActivePill/UpdateMeter which
    // patch properties in place. Rebuilding WPF elements on every switch and
    // every 3s latency probe made the bar flash.
    internal sealed class ConnectionBarWindow : Window
    {
        public Action ExitFullscreenRequested;   // □
        public Action MinimizeRequested;         // —
        public Action CloseActiveRequested;      // ✕
        public Func<bool> MainActive;
        public Func<bool> MainVisible;
        public Action<string> SwitchRequested;   // pill click
        public Action NewSessionRequested;       // +
        public Action<string> CloseSessionRequested;   // pill right-click
        private bool _nativeTop;
        private bool _pinned = true;
        private bool _mouseOver;
        private readonly int _fullHeight = 34;
        private readonly int _sliverHeight = 8;
        private SD.Rectangle _monitor = SD.Rectangle.Empty;
        private double _dpiM = 1.0;
        private readonly StackPanel _chipPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        private readonly Grid _meterHost = new Grid
        {
            Width = 20,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        private Border _pinChip;
        private TextBlock _pinGlyph;
        private WinForms.Timer _ticker;
        private bool _closed;
        private string _hoverPill;
        private bool _mainWasActive = true;                 // for the falling edge of the main window's activity
        private int _inactiveSince = Environment.TickCount; // TickCount at that falling edge
        private const int InactiveGraceMs = 400;            // gates the hide once neither rule 1 nor rule 2 applies

        // Is the foreground window this bar itself? Asked of the OS. See rule 1
        // in the ticker for why this, and not the main window, is the test.
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        private bool IsForegroundBar()
        {
            IntPtr self = HwndSourceHandle();
            return self != IntPtr.Zero && self == GetForegroundWindow();
        }

        private sealed class PillRefs
        {
            public Border Border;
            public System.Windows.Shapes.Ellipse Dot;
            public TextBlock Name;
            public bool Live;
            public bool Active;
            public int LatencyMs = -1;
        }

        private readonly Dictionary<string, PillRefs> _pills = new Dictionary<string, PillRefs>();
        private readonly System.Windows.Shapes.Rectangle[] _meterBars = new System.Windows.Shapes.Rectangle[4];

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr a, int x, int y, int cx, int cy, uint flags);
        private static readonly IntPtr HwndTopmost = new IntPtr(-1);
        private static readonly IntPtr HwndNotopmost = new IntPtr(-2);
        private const uint SwpNoActivate = 0x10, SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoZorder = 0x4;

        // mstsc palette: near-black gradient strip, white glyphs, red close
        private static readonly Brush PillIdle = new SolidColorBrush(Color.FromArgb(16, 255, 255, 255));
        private static readonly Brush PillHover = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255));
        private static readonly Brush PillActive = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));
        private static readonly Brush InkBright = new SolidColorBrush(Color.FromArgb(240, 240, 240, 240));
        private static readonly Brush InkDim = new SolidColorBrush(Color.FromArgb(170, 200, 200, 200));
        private static readonly Brush DotLive = new SolidColorBrush(Color.FromRgb(0x7A, 0xC8, 0x5A));
        private static readonly Brush DotDead = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
        private static readonly Brush GlyphIdle = new SolidColorBrush(Color.FromArgb(210, 230, 230, 230));
        private static readonly Brush GlyphPillIdle = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255));
        private static readonly Brush GlyphPillHover = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255));
        private static readonly Brush CloseHover = new SolidColorBrush(Color.FromRgb(0xe8, 0x11, 0x23));
        private static readonly Brush MeterLit = new SolidColorBrush(Color.FromRgb(0xf0, 0xf0, 0xf0));
        private static readonly Brush MeterDim = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255));
        private static readonly Brush AccentChip = new SolidColorBrush(Color.FromArgb(220, 15, 108, 189));
        private static readonly FontFamily BarGlyphFont = new FontFamily("Segoe MDL2 Assets");

        public ConnectionBarWindow(SD.Rectangle monitor)
        {
            _monitor = monitor;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowActivated = false;   // v1 NOACTIVATE: showing must not steal focus
            ShowInTaskbar = false;
            Focusable = false;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 11;

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            _pinChip = MakeGlyphPill("", "Pin (auto-hide: off)", false, delegate { TogglePin(); });
            _pinGlyph = (TextBlock)_pinChip.Child;
            left.Children.Add(_pinChip);
            // meter bars are built once; updates only swap fills (flicker rule)
            for (int i = 0; i < 4; i++)
            {
                _meterBars[i] = new System.Windows.Shapes.Rectangle
                {
                    Width = 3,
                    Height = 4 + i * 3,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(i * 5, 0, 0, 0),
                    Fill = MeterDim
                };
                _meterHost.Children.Add(_meterBars[i]);
            }
            left.Children.Add(_meterHost);

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
            right.Children.Add(MakeGlyphPill("+", "New session", false, delegate { if (NewSessionRequested != null) NewSessionRequested(); }));
            right.Children.Add(MakeGlyphPill("", "Minimize", false, delegate { if (MinimizeRequested != null) MinimizeRequested(); }));
            right.Children.Add(MakeGlyphPill("", "Exit fullscreen", false, delegate { if (ExitFullscreenRequested != null) ExitFullscreenRequested(); }));
            right.Children.Add(MakeGlyphPill("", "Close the session on screen", true, delegate { if (CloseActiveRequested != null) CloseActiveRequested(); }));

            var barPanel = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(left, Dock.Left);
            barPanel.Children.Add(left);
            DockPanel.SetDock(right, Dock.Right);
            barPanel.Children.Add(right);
            // session pills ride the center of the fill area
            var chipHost = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            chipHost.Children.Add(_chipPanel);
            barPanel.Children.Add(chipHost);

            // depth: subtle top-lit vertical gradient over near-black, hairline rim
            var grad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            grad.GradientStops.Add(new GradientStop(Color.FromRgb(0x33, 0x33, 0x33), 0.0));
            grad.GradientStops.Add(new GradientStop(Color.FromRgb(0x1b, 0x1b, 0x1b), 0.45));
            grad.GradientStops.Add(new GradientStop(Color.FromRgb(0x0d, 0x0d, 0x0d), 1.0));
            var root = new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = grad,
                BorderBrush = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 3, 6, 3),
                Child = barPanel
            };
            root.MouseLeftButtonDown += delegate { try { DragMove(); } catch { } };
            root.MouseEnter += delegate { _mouseOver = true; };
            root.MouseLeave += delegate { _mouseOver = false; };
            Content = root;
            // keep top-center as the width changes (sliver toggles etc.)
            SizeChanged += delegate
            {
                Left = (_monitor.Left + (_monitor.Width - (int)(Width * _dpiM)) / 2) / _dpiM;
            };

            // 250ms ticker: topmost per foreground + auto-hide geometry
            _ticker = new WinForms.Timer { Interval = 250 };
            _ticker.Tick += delegate
            {
                if (_closed) return;   // a WM_TIMER queued before OnClosed's Stop still dispatches once
                // the main window minimized or hidden takes the bar with it
                bool mainVisible = MainVisible != null && MainVisible();
                if (!mainVisible)
                {
                    if (IsVisible) Hide();
                    SetNativeTop(false);
                    return;
                }
                bool mainActive = MainActive != null && MainActive();
                bool nearTop = _mouseOver || (WinForms.Cursor.Position.Y - _monitor.Top < 40);
                if (!mainActive)
                {
                    // The main window reports inactive here for three different situations,
                    // which elapsed time cannot tell apart (all last about half a second or
                    // more). The hide must fire for (c) only:
                    //   (a) the cursor is over the bar, or a button is held down on it;
                    //   (b) the user clicked the bar and moved back into the session;
                    //   (c) the user switched to another application.
                    if (_mainWasActive) _inactiveSince = Environment.TickCount;
                    _mainWasActive = false;

                    // 1. Never hide while the foreground window is the bar itself.
                    //    After a click on the bar the OS keeps the bar as the foreground
                    //    window even once the cursor is back inside the session, until the
                    //    session is clicked. Measured 2026-12-18 14:50 (0.6.19 log, every
                    //    hide decision during the bar clicks): foreground hwnd == bar hwnd,
                    //    main window not foreground, cursor already ~200px below the bar.
                    //    Hiding there and re-showing on the next tick when the main window
                    //    came back was needless, and that hide/show pair is the flash
                    //    (phone video 2026-12-18: the bar fades for one frame, is gone ~7
                    //    frames). A real switch-away shows another window as the foreground
                    //    and still hides (166 of 185 decisions in the same log).
                    //    Confirmed flash-free by the user on 0.6.19.
                    //    Note it is the BAR that must be tested, not the main window: the
                    //    main window is not foreground in case (b) either, so a "is the main
                    //    window foreground" rule does not stop the hide (a477574 did exactly
                    //    that and the flash returned on 0.6.16..0.6.18).
                    bool foregroundIsBar = IsForegroundBar();
                    if (foregroundIsBar) return;
                    // 2. The cursor still inside the bar counts as interacting (a
                    //    press-hold on the bar keeps the main window inactive for as
                    //    long as the button is down).
                    var cp = WinForms.Control.MousePosition;
                    double barL = Left * _dpiM, barT = Top * _dpiM, barR = (Left + Width) * _dpiM, barB = (Top + _fullHeight) * _dpiM;
                    bool cursorOnBar = cp.X >= barL - 2 && cp.X <= barR + 2 && cp.Y >= barT - 2 && cp.Y <= barB + 2;
                    bool interacting = _mouseOver || cursorOnBar || WinForms.Form.ActiveForm != null && WinForms.Form.ActiveForm.Handle == HwndSourceHandle();
                    if (!interacting && Environment.TickCount - _inactiveSince >= InactiveGraceMs)
                    {
                        if (IsVisible)
                        {
                            // Keep: one line per hide is what tells "the bar was hidden" apart
                            // from every other candidate cause of a flash (it was dropped with the
                            // probe logging in a477574 and the next report had no evidence).
                            Log.W("bar: HIDE  inactiveFor=" + (Environment.TickCount - _inactiveSince) + "ms  mouseOver=" + _mouseOver);
                            Hide(); SetNativeTop(false);
                        }
                    }
                    return;
                }
                _mainWasActive = true;
                // session owns the foreground: bar rides above it
                if (!IsVisible) { Show(); SetNativeTop(true); }
                int targetH = _pinned ? _fullHeight : (nearTop ? _fullHeight : _sliverHeight);
                if (Height != targetH) Height = targetH;   // same-value Height writes invalidate the layered window too
                IntPtr h = HwndSourceHandle();
                if (h == IntPtr.Zero) return;
                // re-raise EVERY tick: the session surface raises itself above
                // topmost floats on focus (§九-2) — z-order must apply
                SetWindowPos(h, HwndTopmost, 0, 0, 0, 0,
                    SwpNoActivate | SwpNoSize | SwpNoMove);
                _nativeTop = true;
            };
            _ticker.Start();
        }

        // a closed WPF window can never be shown again — stop the ticker at
        // close AND flag it: a WM_TIMER already queued before the Stop still
        // dispatches once, and it must bail instead of Show()ing the corpse
        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            _closed = true;
            if (_ticker != null) _ticker.Stop();
        }

        private void TogglePin()
        {
            _pinned = !_pinned;
            _pinGlyph.Text = _pinned ? "" : "";
            System.Windows.Controls.ToolTipService.SetToolTip(_pinChip,
                _pinned ? "Pin (auto-hide: off)" : "Auto-hide (brush the top edge to open)");
        }

        // a glyph pill (pin / + / — / □ / ✕): hover lightens; the close pill
        // hovers native-mstsc red
        private Border MakeGlyphPill(string glyph, string tooltip, bool danger, Action click)
        {
            var g = new TextBlock
            {
                Text = glyph,
                FontFamily = glyph == "+" ? new FontFamily("Segoe UI") : BarGlyphFont,
                FontSize = 12,
                Foreground = GlyphIdle,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var b = new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = GlyphPillIdle,
                Width = 30,
                Height = 26,
                Child = g,
                ToolTip = tooltip,
                Cursor = Cursors.Hand
            };
            b.MouseLeftButtonDown += delegate(object s2, MouseButtonEventArgs e2)
            { if (click != null) { click(); e2.Handled = true; } };
            if (danger)
            {
                b.MouseEnter += delegate { b.Background = CloseHover; };
                b.MouseLeave += delegate { b.Background = GlyphPillIdle; };
            }
            else
            {
                b.MouseEnter += delegate { b.Background = GlyphPillHover; };
                b.MouseLeave += delegate { b.Background = GlyphPillIdle; };
            }
            return b;
        }

        // create a session pill (idempotent). Visual state arrives via
        // UpdatePill — creation never bakes live/active state in.
        public void EnsurePill(string name)
        {
            if (_pills.ContainsKey(name)) return;
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = DotDead,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var nm = new TextBlock
            {
                Text = name,
                Foreground = InkDim,
                VerticalAlignment = VerticalAlignment.Center
            };
            var rowPanel = new StackPanel { Orientation = Orientation.Horizontal };
            rowPanel.Children.Add(dot);
            rowPanel.Children.Add(nm);
            var b = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = PillIdle,
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand,
                Child = rowPanel
            };
            b.MouseLeftButtonDown += delegate(object s2, MouseButtonEventArgs e2)
            { if (SwitchRequested != null) { SwitchRequested(name); e2.Handled = true; } };
            b.MouseRightButtonDown += delegate(object s2, MouseButtonEventArgs e2)
            { if (CloseSessionRequested != null) { CloseSessionRequested(name); e2.Handled = true; } };
            b.MouseEnter += delegate { _hoverPill = name; UpdatePill(name, _pills[name].Live, _pills[name].Active, _pills[name].LatencyMs); };
            b.MouseLeave += delegate { if (_hoverPill == name) _hoverPill = null; UpdatePill(name, _pills[name].Live, _pills[name].Active, _pills[name].LatencyMs); };
            _pills[name] = new PillRefs { Border = b, Dot = dot, Name = nm };
            _chipPanel.Children.Add(b);
        }

        public void RemovePill(string name)
        {
            PillRefs p;
            if (_pills.TryGetValue(name, out p))
            {
                _chipPanel.Children.Remove(p.Border);
                _pills.Remove(name);
            }
        }

        // patch one pill's visual state in place — never rebuild, and write
        // NOTHING unless something changed: same-value property writes still
        // invalidate the layered window, and the 3s probe drove them 4x/min
        // (the residual bar flicker, measured 2026-12-18)
        public void UpdatePill(string name, bool live, bool active, int latencyMs)
        {
            PillRefs p;
            if (!_pills.TryGetValue(name, out p)) return;
            if (p.Live == live && p.Active == active && p.LatencyMs == latencyMs) return;
            ApplyPill(p, name, live, active, latencyMs);
        }

        // the single writer: diffs each property against the desired state
        private void ApplyPill(PillRefs p, string name, bool live, bool active, int latencyMs)
        {
            p.Live = live;
            p.Active = active;
            p.LatencyMs = latencyMs;
            Brush dotFill = live ? DotLive : DotDead;
            if (!ReferenceEquals(p.Dot.Fill, dotFill)) p.Dot.Fill = dotFill;
            Brush ink = active ? InkBright : InkDim;
            if (!ReferenceEquals(p.Name.Foreground, ink)) p.Name.Foreground = ink;
            Brush back = active ? PillActive : (_hoverPill == name ? PillHover : PillIdle);
            if (!ReferenceEquals(p.Border.Background, back)) p.Border.Background = back;
            string tip = latencyMs >= 0 ? (latencyMs == 0 ? "<1ms" : latencyMs + "ms") : (latencyMs == -2 ? "probe failed" : null);
            // the tooltip is a new string object every call — compare by value
            if (!string.Equals(p.Border.ToolTip as string, tip))
                System.Windows.Controls.ToolTipService.SetToolTip(p.Border, tip);
        }

        // move the active highlight without touching the other pills
        public void SetActivePill(string name)
        {
            foreach (KeyValuePair<string, PillRefs> kv in _pills)
            {
                bool active = kv.Key == name;
                if (kv.Value.Active == active) continue;
                ApplyPill(kv.Value, kv.Key, kv.Value.Live, active, kv.Value.LatencyMs);
            }
        }

        // 4-bar connection-quality meter, v1's measured mapping:
        // <20ms=4 bars, <50=3, <120=2, <300=1, worse/unknown=0 — fills swap
        // in place, the bars themselves are built once in the ctor
        public void UpdateMeter(int latencyMs)
        {
            int lit;
            if (latencyMs < 0) lit = 0;
            else if (latencyMs == 0 || latencyMs < 20) lit = 4;
            else if (latencyMs < 50) lit = 3;
            else if (latencyMs < 120) lit = 2;
            else if (latencyMs < 300) lit = 1;
            else lit = 0;
            if (lit == _meterLit) return;   // unchanged bar count: no writes
            _meterLit = lit;
            for (int i = 0; i < _meterBars.Length; i++)
                if (_meterBars[i] != null)
                    _meterBars[i].Fill = i < lit ? MeterLit : MeterDim;
        }
        private int _meterLit = -1;

        // physical-pixel monitor rect + the window's DPI transform → DIPs,
        // a fixed wide strip centered on the monitor top (the native bar's
        // resting place — width does not chase content)
        public void PlaceAt(SD.Rectangle monitor, double dpiM)
        {
            _monitor = monitor;
            _dpiM = dpiM;
            Width = Math.Min(900, monitor.Width * 50 / 100) / dpiM;
            Height = _pinned ? _fullHeight : _sliverHeight;
            int barPx = (int)(Width * dpiM);
            Left = (monitor.Left + (monitor.Width - barPx) / 2) / dpiM;
            Top = monitor.Top / dpiM;
        }

        private IntPtr HwndSourceHandle()
        {
            var src = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
            return src == null ? IntPtr.Zero : src.Handle;
        }

        // Show without waiting for the next ticker tick (the owner calls it from
        // the main window's Activated: the bar can legitimately be hidden at
        // that moment, and waiting ~250ms for the tick showed as a flash).
        // No-op when already visible or closed.
        public void ShowNowIfHidden()
        {
            if (_closed || IsVisible || (MainVisible != null && !MainVisible())) return;
            Log.W("bar: SHOW  (main re-activated)");
            Show();
            SetNativeTop(true);
        }

        // topmost WITHOUT activation (the managed TopMost setter would steal
        // the foreground from the session — §九-2)
        public void SetNativeTop(bool top)
        {
            IntPtr h = HwndSourceHandle();
            if (h == IntPtr.Zero || _nativeTop == top) return;
            _nativeTop = top;
            SetWindowPos(h, top ? HwndTopmost : HwndNotopmost, 0, 0, 0, 0,
                SwpNoActivate | SwpNoSize | SwpNoMove);
        }

        // Re-raise the bar above the session surface unconditionally and
        // without activating it. Isolated by experiment 2026-12-18 09:31:
        // switching sessions calls main-window Activate(), whose z-order
        // raise puts the fullscreen window over the bar for up to one
        // ticker interval (250ms) — that cover-and-re-raise IS the flicker
        // (clicking the already-shown session's pill skipped Activate and
        // did not flash). Call it right after every Activate().
        public void RaiseAboveSession()
        {
            IntPtr h = HwndSourceHandle();
            if (h == IntPtr.Zero || _closed) return;
            SetWindowPos(h, HwndTopmost, 0, 0, 0, 0,
                SwpNoActivate | SwpNoSize | SwpNoMove);
            _nativeTop = true;
        }
    }

    // The connect dialog — v1 ConnectForm semantics on WPF: recent combo,
    // DPAPI + Credential Manager prefill, save-to-credman, collapsible
    // Advanced section (port / color depth / redirects). Advanced collapses
    // via Visibility so SizeToContent tracks it (no v1-style manual geometry).
    internal sealed class ConnectDialog : Window
    {
        private const double FieldHeight = 26;   // one height for every field in the dialog
        private readonly TextBox _server = new TextBox { MinHeight = FieldHeight };
        private readonly TextBox _user = new TextBox { MinHeight = FieldHeight };
        // PasswordBox = always masked (v1 used UseSystemPasswordChar on a
        // WinForms TextBox; the v2 port was plaintext until 2026-12-18)
        private readonly PasswordBox _pass = new PasswordBox { FontFamily = new FontFamily("Consolas"), MinHeight = FieldHeight };
        private readonly TextBox _domain = new TextBox { MinHeight = FieldHeight };
        private readonly CheckBox _save = new CheckBox { Content = "Save password" };
        // stretched like the text boxes (no fixed width) and given the same
        // MinHeight: content-sized, the combo came out shorter and narrower
        // than the fields below it (reported 2026-12-18)
        private readonly ComboBox _recent = new ComboBox { MinHeight = FieldHeight };
        private readonly List<HistoryStore.Entry> _recentEntries = new List<HistoryStore.Entry>();
        private readonly TextBox _port = new TextBox { Text = "3389", Width = 64 };
        private readonly ComboBox _color = new ComboBox { Width = 64 };
        private readonly CheckBox _cbDrives = new CheckBox { Content = "Drives", Margin = new Thickness(0, 0, 12, 0), IsChecked = true };
        private readonly CheckBox _cbClip = new CheckBox { Content = "Clipboard", Margin = new Thickness(0, 0, 12, 0), IsChecked = true };
        private readonly CheckBox _cbPrn = new CheckBox { Content = "Printers" };
        private readonly StackPanel _advPanel = new StackPanel { Visibility = Visibility.Collapsed };
        private readonly TextBlock _advToggle = new TextBlock
        {
            Text = "▸ Advanced",
            Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x6C, 0xBD)),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        public string Server { get { return _server.Text.Trim(); } }
        public string UserName { get { return _user.Text.Trim(); } }
        public string Password { get { return _pass.Password; } }
        public string Domain { get { return _domain.Text.Trim(); } }
        public bool SavePassword { get { return _save.IsChecked == true; } }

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
                c.RedirectDrives = _cbDrives.IsChecked == true;
                c.RedirectClipboard = _cbClip.IsChecked == true;
                c.RedirectPrinters = _cbPrn.IsChecked == true;
                return c;
            }
        }

        public ConnectDialog(string presetServer, string presetUser, string presetPassword, SessionConfig presetConfig = null)
        {
            Title = "New RDP Connection";
            Width = 460;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(0xfa, 0xfa, 0xfa));

            var grid = new Grid { Margin = new Thickness(20, 16, 20, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int row = 0;

            var recentEntries = HistoryStore.Load();
            foreach (HistoryStore.Entry e in recentEntries)
            {
                _recentEntries.Add(e);
                _recent.Items.Add(e.Server + (string.IsNullOrEmpty(e.User) ? "" : "  ·  " + e.User));
            }
            if (_recentEntries.Count > 0)
            {
                row = AddRow(grid, row, "Recent", _recent);
                int preselect = -1;
                for (int i = 0; i < _recentEntries.Count; i++)
                {
                    HistoryStore.Entry e = _recentEntries[i];
                    if (string.Equals(e.Server, presetServer, StringComparison.OrdinalIgnoreCase) &&
                        (presetUser == null || string.Equals(e.User, presetUser, StringComparison.OrdinalIgnoreCase)))
                        preselect = i;
                }
                if (preselect >= 0) _recent.SelectedIndex = preselect;   // before wiring: no ctor-time fire
            }

            row = AddRow(grid, row, "Server", _server);
            row = AddRow(grid, row, "User name", _user);
            row = AddRow(grid, row, "Password", _pass);
            row = AddRow(grid, row, "Domain", _domain);
            // hairline rest-state borders (v1 TextBox look; the focus accent
            // needs a template restyle — deferred to M4 polish)
            _server.BorderBrush = Theme.TextBoxBorder;
            _user.BorderBrush = Theme.TextBoxBorder;
            _pass.BorderBrush = Theme.TextBoxBorder;
            _domain.BorderBrush = Theme.TextBoxBorder;

            // hint row
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var hint = new TextBlock
            {
                Text = "host or host:port (3389 by default)",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x96, 0x96, 0x96)),
                Margin = new Thickness(0, 2, 0, 6)
            };
            Grid.SetRow(hint, row); Grid.SetColumn(hint, 1);
            grid.Children.Add(hint);
            row++;

            // save + advanced toggle row
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var saveRow = new StackPanel { Orientation = Orientation.Horizontal };
            saveRow.Children.Add(_save);
            _advToggle.MouseLeftButtonDown += delegate { ToggleAdvanced(); };
            saveRow.Children.Add(new TextBlock
            {
                Text = "        ",
                VerticalAlignment = VerticalAlignment.Center
            });
            saveRow.Children.Add(_advToggle);
            Grid.SetRow(saveRow, row); Grid.SetColumn(saveRow, 1);
            grid.Children.Add(saveRow);
            row++;

            // advanced section (collapsed): port / color / redirect checkboxes
            var advLine = new StackPanel { Orientation = Orientation.Horizontal };
            advLine.Children.Add(new TextBlock
            {
                Text = "Port",
                Foreground = Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            advLine.Children.Add(_port);
            advLine.Children.Add(new TextBlock
            {
                Text = "Color",
                Foreground = Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 8, 0)
            });
            _color.Items.Add("32"); _color.Items.Add("24"); _color.Items.Add("16");
            _color.SelectedIndex = 0;
            advLine.Children.Add(_color);
            _advPanel.Children.Add(advLine);
            var advChecks = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            advChecks.Children.Add(_cbDrives);
            advChecks.Children.Add(_cbClip);
            advChecks.Children.Add(_cbPrn);
            _advPanel.Children.Add(advChecks);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // advPanel row (was missing: buttons landed on top of it)
            Grid.SetRow(_advPanel, row); Grid.SetColumn(_advPanel, 1);
            grid.Children.Add(_advPanel);
            row++;

            // buttons row
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0)
            };
            var connect = new Button
            {
                Content = "Connect",
                Padding = new Thickness(18, 5, 18, 5),
                IsDefault = true,
                Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x6C, 0xBD)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0)
            };
            connect.Click += delegate { DialogResult = true; };
            var cancel = new Button
            {
                Content = "Cancel",
                Padding = new Thickness(18, 5, 18, 5),
                Margin = new Thickness(8, 0, 0, 0),
                IsCancel = true
            };
            buttons.Children.Add(connect);
            buttons.Children.Add(cancel);
            Grid.SetRow(buttons, row); Grid.SetColumn(buttons, 0); Grid.SetColumnSpan(buttons, 2);
            grid.Children.Add(buttons);

            Content = grid;

            // preset from the caller (history edit path); defaults otherwise
            if (presetConfig != null)
            {
                _port.Text = presetConfig.Port.ToString();
                _color.SelectedItem = presetConfig.ColorDepth.ToString();
                _cbDrives.IsChecked = presetConfig.RedirectDrives;
                _cbClip.IsChecked = presetConfig.RedirectClipboard;
                _cbPrn.IsChecked = presetConfig.RedirectPrinters;
            }

            // preset identity from the caller (Edit path): the Recent combo
            // shows the entry (SelectedIndex set before the handler is wired,
            // no fire — FillRecent never runs), but the fields were left
            // empty: the Server box came up blank and Connect silently did
            // nothing (measured 2026-12-22)
            if (presetServer != null && presetServer.Length > 0)
            {
                _server.Text = presetServer;
                if (presetUser != null) _user.Text = presetUser;
                if (presetPassword != null) _pass.Password = presetPassword;
            }

            // Credential Manager prefill (v1 ctor semantic): nothing preset and
            // a generic TERMSRV credential exists for the server
            if (presetPassword == null && presetServer != null && presetServer.Length > 0 && _pass.Password.Length == 0)
            {
                CredManStore.Credentials cc = CredManStore.Get(presetServer);
                if (cc != null)
                {
                    _pass.Password = cc.Password;
                    if (_user.Text.Trim().Length == 0 && !string.IsNullOrEmpty(cc.User)) _user.Text = cc.User;
                    _save.IsChecked = true;
                }
            }

            // wire only after every field FillRecent touches exists (v1 rule)
            if (_recentEntries.Count > 0)
                _recent.SelectionChanged += delegate { FillRecent(); };
        }

        // fills identity/password/config from the history entry picked in the
        // Recent combo (v1 FillFromRecent + Credential Manager fallback)
        private void FillRecent()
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
            _pass.Password = pwd ?? "";
            _save.IsChecked = pwd != null;
            SessionConfig c = SessionConfig.Parse(e.Config);
            _port.Text = c.Port.ToString();
            _color.SelectedItem = c.ColorDepth.ToString();
            _cbDrives.IsChecked = c.RedirectDrives;
            _cbClip.IsChecked = c.RedirectClipboard;
            _cbPrn.IsChecked = c.RedirectPrinters;
        }

        private void ToggleAdvanced()
        {
            _advOpen = !_advOpen;
            _advPanel.Visibility = _advOpen ? Visibility.Visible : Visibility.Collapsed;
            _advToggle.Text = _advOpen ? "▾ Advanced" : "▸ Advanced";
        }
        private bool _advOpen;

        private static int AddRow(Grid g, int r, string label, FrameworkElement c)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock
            {
                Text = label,
                Foreground = Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 4, 10, 4)
            };
            c.Margin = new Thickness(0, 4, 0, 4);
            Grid.SetRow(l, r); Grid.SetColumn(l, 0);
            Grid.SetRow(c, r); Grid.SetColumn(c, 1);
            g.Children.Add(l);
            g.Children.Add(c);
            return r + 1;
        }
    }

    public class MainWindow : Window
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint flags);
        private static readonly IntPtr HwndTopmostNative = new IntPtr(-1);

        // forced repaint of the RDP control chain on session show (v2 0.6.28)
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr rect, IntPtr region, uint flags);
        private const uint RdwInvalidate = 0x1, RdwErase = 0x4, RdwAllChildren = 0x80, RdwUpdateNow = 0x100, RdwFrame = 0x400;

        // source interface + DISPIDs, from the control's type library (same
        // values v1 uses)
        private static readonly Guid EventsIid = new Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
        private const int DispidOnConnecting = 1;
        private const int DispidOnConnected = 2;
        private const int DispidOnLoginComplete = 3;
        private const int DispidOnDisconnected = 4;
        private const int DispidOnFatalError = 10;
        private const int DispidOnWarning = 11;
        private const int DispidOnLogonError = 22;
        private const int DispidOnAutoReconnected = 33;
        private const int DispidOnAuthWarningDisplayed = 18;
        private const int DispidOnAuthWarningDismissed = 19;

        private readonly Grid _surface = new Grid();
        // the tab strip lives inside _tabScroll: it is as wide as its tabs,
        // the viewport clips the rest (a bare StackPanel clipped the overflow
        // with no way to reach those tabs)
        private readonly StackPanel _tabStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)   // 8 before the action buttons
        };
        private readonly List<Session> _sessions = new List<Session>();
        private ScrollViewer _tabScroll;
        private Button _homeTab;
        private bool _homeActive = true;   // the start page lives in the strip's fixed first tab
        private Border _head;
        private ConnectionBarWindow _bar;
        private WinForms.NotifyIcon _tray;
        private bool _forceExit;
        private WinForms.Timer _latencyTimer;
        // start page per-row latency tails (v2 0.6.24): probe state outlives
        // the row rebuild; the tail TextBlock is re-registered on every
        // RefreshStartPage and patched in place — a probe never rebuilds a row
        private WinForms.Timer _homeLatencyTimer;
        private readonly Dictionary<string, HomeLatency> _homeLatency =
            new Dictionary<string, HomeLatency>(StringComparer.OrdinalIgnoreCase);

        // 400ms dot-cycle for the tab tails of connecting sessions (v2 0.6.26):
        // one app-level timer, runs only while some session is connecting
        private WinForms.Timer _connectingTailTimer;
        private int _tailDots;   // cycle phase

        // one saved entry's probe state: Ms -1 = not probed yet, -2 = no
        // answer, >= 0 = round-trip ms; Text is the row's tail element
        private sealed class HomeLatency
        {
            public int Ms = -1;
            public System.Net.IPAddress Ip;
            public bool Busy;
            public TextBlock Text;
        }
        private DateTime _lastEsc = DateTime.MinValue;
        private readonly StackPanel _startPage = new StackPanel { Margin = new Thickness(24) };
        private readonly StackPanel _startRows = new StackPanel();
        private static readonly SD.Color[] AvatarHues =
        {
            SD.Color.FromArgb(255, 62, 124, 168),
            SD.Color.FromArgb(255, 59, 138, 110),
            SD.Color.FromArgb(255, 124, 107, 174)
        };
        private int _counter;
        private bool _fullscreen;
        private WindowStyle _prevStyle;
        private ResizeMode _prevResize;
        private double _prevLeft, _prevTop, _prevWidth, _prevHeight;
        private static readonly Brush Accent =
            new SolidColorBrush(Color.FromRgb(0x0F, 0x6C, 0xBD));

        public MainWindow()
        {
            string ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString();
            Title = "RdpTabs v2 " + ver;
            Width = 1260;
            Height = 700;
            Background = Theme.Canvas;   // light grey canvas: white start-page cards read as cards on it

            var root = new DockPanel();

            // one header row for windowed mode: tabs on the left, scrolling
            // when they outgrow the row; the two actions pinned on the right
            // so they stay reachable. The row also carries "+", the only way
            // to open the connect dialog, so it stays up on the start page.
            // It replaces the toolbar row + the tab band (two full rows,
            // empty on the right) and the status bar (a mirror of v2.log's
            // last line); layout confirmed by the user 2026-12-21.
            _tabScroll = new ScrollViewer
            {
                // the tabs' 12 left inset sits outside the viewport: scrolling
                // back to the first tab then ends at offset 0. Inside the
                // strip, BringIntoView lined that tab up with the viewport's
                // edge and the inset was scrolled away (measured 2026-12-21)
                Margin = new Thickness(12, 0, 0, 0),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _tabStrip
            };
            // the wheel scrolls the strip sideways: ScrollViewer does not turn
            // the wheel into horizontal scrolling on its own here (measured
            // 2026-12-21 with a raised wheel event: the offset did not move)
            _tabScroll.PreviewMouseWheel += delegate(object s2, MouseWheelEventArgs e2)
            {
                if (_tabScroll.ScrollableWidth <= 0) return;
                _tabScroll.ScrollToHorizontalOffset(_tabScroll.HorizontalOffset - e2.Delta);
                e2.Handled = true;
            };
            // a narrower window can push the active tab out of the viewport
            _tabScroll.SizeChanged += delegate { EnsureTabVisible(VisibleSession()); };
            // the fixed first tab carries the start page (the recent-connections
            // list): before this the list was unreachable once any session was
            // open — UpdateShellState gated it on "no sessions" (v1 semantic).
            // User decision 2026-12-21: fixed, non-closable, selected like a tab.
            _homeTab = new Button
            {
                Content = "Home",
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 4, 6, 4),   // same geometry as a session tab
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = "Recent connections"
            };
            _homeTab.Click += delegate { ShowHome(); };
            _tabStrip.Children.Add(_homeTab);
            StyleTabs(null);   // a fresh Button carries the system grey, not the inactive-tab white
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            actions.Children.Add(MakeHeaderGlyph("+", "Segoe UI", 14, FontWeights.SemiBold, "New session", delegate { OpenConnect(); }));
            actions.Children.Add(MakeHeaderGlyph("", "Segoe MDL2 Assets", 13, FontWeights.Normal, "Toggle fullscreen", delegate { ToggleFullscreen(); }));
            var row = new DockPanel();
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            row.Children.Add(_tabScroll);
            _head = new Border
            {
                Background = Theme.Surface,
                BorderBrush = Theme.Hairline,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Height = 37,   // 36 of row + the hairline
                Child = row
            };
            DockPanel.SetDock(_head, Dock.Top);
            root.Children.Add(_head);

            // RDP surface area: all session hosts stacked, one visible; the
            // start page replaces it while no session is open
            var fill = new Grid();
            _surface.Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x10));
            _startPage.Background = Brushes.Transparent;   // sits on the window's light-grey canvas
            fill.Children.Add(_surface);
            fill.Children.Add(_startPage);
            root.Children.Add(fill);
            Content = root;

            _startPage.Children.Add(new TextBlock
            {
                Text = "Recent connections",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12),
                Foreground = Theme.Ink
            });
            _startPage.Children.Add(_startRows);
            RefreshStartPage();
            UpdateShellState();

            // fullscreen topmost follows the foreground (v1 SetTopmost
            // semantic): while the session owns the foreground it is a true
            // fullscreen (local taskbar suppressed); Alt+Tab away drops it so
            // other windows can come forward; clicking back restores it.
            //
            // On re-activation, do two things for the bar at once:
            //  - show it if it was hidden: the bar may legitimately be hidden at
            //    that instant (a press on the bar keeps this window inactive for
            //    as long as the button is down; measured 2026-12-18 14:13: hidden
            //    4ms before Activated). Waiting for the bar's next 250ms tick to
            //    show it read as a flash.
            //  - raise it: Topmost = true is a z-order raise that puts this
            //    window over the bar (measured 2026-12-18 13:49).
            Activated += delegate
            {
                if (_fullscreen) Topmost = true;
                if (_fullscreen && _bar != null)
                {
                    _bar.ShowNowIfHidden();
                    _bar.RaiseAboveSession();
                }
            };
            Deactivated += delegate
            {
                if (_fullscreen) Topmost = false;
            };

            // focus trail: every keyboard-focus change and mouse press lands
            // in the log (pitfall 1 evidence)
            GotKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            { Log.W("kbFocus -> " + Describe(e.NewFocus)); };
            LostKeyboardFocus += delegate(object s, KeyboardFocusChangedEventArgs e)
            { Log.W("kbFocus lost " + Describe(e.OldFocus)); };
            PreviewMouseDown += delegate(object s, MouseButtonEventArgs e)
            { Log.W("mousedown on " + e.OriginalSource.GetType().Name); };

            // resident tray icon (v1 semantic): left-click opens the app,
            // menu has Open / Exit
            _tray = new WinForms.NotifyIcon
            {
                Icon = SD.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location),
                Text = "RdpTabs v2",
                Visible = true
            };
            _tray.MouseClick += delegate(object s2, WinForms.MouseEventArgs e2)
            {
                if (e2.Button == WinForms.MouseButtons.Left) ShowFromTray();
            };
            var trayMenu = new WinForms.ContextMenuStrip();
            trayMenu.Items.Add("Open", null, delegate { ShowFromTray(); });
            trayMenu.Items.Add("Check for updates", null, delegate { CheckForUpdates(false); });
            trayMenu.Items.Add("Exit", null, delegate { _forceExit = true; Close(); });
            _tray.ContextMenuStrip = trayMenu;

            // 3s ICMP latency probe for every session (v2 0.6.32; was the
            // visible one only — v1 semantic — which froze background tabs)
            _latencyTimer = new WinForms.Timer { Interval = 3000 };
            _latencyTimer.Tick += delegate { TickLatency(); };
            _latencyTimer.Start();

            // 10s ICMP probe for the start page's rows (v2 0.6.24): gated on
            // the start page being the visible surface — a session tab means
            // zero probe traffic (TickHomeLatency returns at once)
            _homeLatencyTimer = new WinForms.Timer { Interval = 10000 };
            _homeLatencyTimer.Tick += delegate { TickHomeLatency(true); };
            _homeLatencyTimer.Start();

            // 400ms tail dots while a connect attempt is in flight (v2 0.6.26):
            // patches the tail TextBlocks in place, no rebuilds; the timer
            // parks itself when no session is connecting any more
            _connectingTailTimer = new WinForms.Timer { Interval = 400 };
            _connectingTailTimer.Tick += delegate
            {
                _tailDots = (_tailDots + 1) % 3;
                string dots = new string('.', _tailDots + 1);
                bool any = false;
                foreach (Session s in _sessions)
                {
                    if (!s.Connecting) continue;
                    any = true;
                    if (s.TabLatencyText != null && s.TabLatencyText.Text != dots) s.TabLatencyText.Text = dots;
                }
                if (!any) _connectingTailTimer.Stop();
            };

            // self-update (v2 0.6.33, v1 semantic): a downloaded-but-unapplied
            // update still waits here; a silent check runs once per start,
            // after the UI has settled
            CleanupOldBinary();
            Dispatcher.BeginInvoke(new Action(delegate { OfferPendingUpdate(); }),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var updateTimer = new WinForms.Timer { Interval = 3000 };
            updateTimer.Tick += delegate
            {
                updateTimer.Stop();
                updateTimer.Dispose();
                CheckForUpdates(true);
            };
            updateTimer.Start();
        }

        private static string Describe(object o)
        {
            FrameworkElement fe = o as FrameworkElement;
            if (fe == null) return o == null ? "null" : o.GetType().Name;
            string n = fe.Name;
            return fe.GetType().Name + (string.IsNullOrEmpty(n) ? "" : "#" + n);
        }

        // Esc exits fullscreen; debounced because the same keypress can arrive
        // through more than one path. Only meaningful while a WPF element owns
        // the keyboard — when the RDP has focus, Esc belongs to the remote.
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

        // per-server config from history
        private static SessionConfig LoadConfigFor(string server)
        {
            foreach (HistoryStore.Entry e in HistoryStore.Load())
                if (string.Equals(e.Server, server, StringComparison.OrdinalIgnoreCase))
                    return SessionConfig.Parse(e.Config);
            return new SessionConfig();
        }

        // v1 OpenConnect semantic: modal dialog, dedupe to the open session,
        // credman prefill/save, per-server config from the dialog. Presets
        // arrive from the start page's Edit action.
        private void OpenConnect(string presetServer = null, string presetUser = null, string presetPassword = null, SessionConfig presetConfig = null)
        {
            var dlg = new ConnectDialog(presetServer, presetUser, presetPassword, presetConfig);
            dlg.Owner = this;
            dlg.Topmost = true;   // float above the topmost fullscreen window
            if (dlg.ShowDialog() != true) return;
            if (dlg.Server.Length == 0) return;
            Session open = FindOpenSessionByServer(dlg.Server);
            if (open != null)
            {
                ShowSession(open);
                Activate();
                Log.W("session for '" + dlg.Server + "' already open, switched to it");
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
            bool savedToCredman = false;
            if (dlg.SavePassword)
                savedToCredman = CredManStore.Set(dlg.Server, dlg.UserName, dlg.Password);
            AddSession(dlg.Server, connectUser, pwd, dlg.Domain, dlg.SavePassword, dlg.Config, savedToCredman || cc != null);
        }

        private Session FindOpenSessionByServer(string server)
        {
            foreach (Session s in _sessions)
                if (string.Equals(s.Server, server, StringComparison.OrdinalIgnoreCase))
                    return s;
            return null;
        }

        // the session whose surface is on screen: its host — or, while the
        // session is dead, the lost-connection panel standing in for it
        private bool IsShown(Session s)
        {
            if (s.Host.Visibility == Visibility.Visible) return true;
            return s.DeadOverlay != null && s.DeadOverlay.Visibility == Visibility.Visible;
        }

        private Session VisibleSession()
        {
            foreach (Session s in _sessions)
                if (IsShown(s)) return s;
            return null;
        }

        // two-tone tab title: name + latency tail (v1 semantic — unknown shows
        // nothing, a failed probe shows --). Patches the one latency TextBlock
        // in place: the old version rebuilt the whole content on every probe,
        // and hard-coded a grey that vanished on the blue selected tab
        // (reported 2026-12-18). A dead session shows "down" in amber (v2
        // 0.6.25); a connecting one shows dots that the 400ms timer cycles
        // (v2 0.6.26); recovery drops the tint.
        private void UpdateTabText(Session s)
        {
            TextBlock tb = s.TabLatencyText;
            if (tb == null) return;
            string text;
            if (s.Dead) text = "down";
            else if (s.Connecting) text = "...";
            else if (s.LatencyMs >= 0) text = (s.LatencyMs == 0 ? "<1" : s.LatencyMs.ToString()) + "ms";
            else if (s.LatencyMs == -2) text = "--";
            else text = null;
            // dead: the tail takes a local amber brush; recovering must drop
            // the local value — assigning null would hide the text (a local
            // null is "no brush", not "inherit")
            object localFg = tb.ReadLocalValue(TextBlock.ForegroundProperty);
            if (s.Dead)
            {
                if (!ReferenceEquals(localFg, Theme.Warn)) tb.Foreground = Theme.Warn;
            }
            else if (localFg != DependencyProperty.UnsetValue) tb.ClearValue(TextBlock.ForegroundProperty);
            if (text == null)
            {
                tb.Visibility = Visibility.Collapsed;
                return;
            }
            tb.Visibility = Visibility.Visible;
            if (tb.Text != text) tb.Text = text;
        }

        // 3s tick: probe every session's server on worker threads and marshal
        // each result back to the UI thread (v2 0.6.32 — the v1 semantic
        // probed the visible session only, which froze every background tab
        // at its last visible value; N sessions now cost N short echoes per
        // tick, still nothing next to the RDP streams themselves)
        private void TickLatency()
        {
            foreach (Session s in _sessions)
            {
                if (s.Ax == null) continue;
                bool connected = false;
                try { connected = s.LoggedIn && (int)((dynamic)s.Ax.RawOcx).Connected == 1; } catch { }
                if (!connected)
                {
                    if (s.LatencyMs != -1) { s.LatencyMs = -1; RefreshBar(); UpdateTabText(s); }
                    continue;
                }
                if (s.LatencyBusy || string.IsNullOrEmpty(s.Server)) continue;
                s.LatencyBusy = true;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate(object o)
                {
                    var sess = (Session)o;
                    System.Net.IPAddress ip = sess.LatencyIp;
                    if (ip == null) ip = ResolveLatencyIp(sess.Server);
                    int ms = ip == null ? -2 : LatencyPing.Echo(ip);
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            sess.LatencyBusy = false;
                            sess.LatencyIp = ip;
                            sess.LatencyMs = ms;
                            RefreshBar();
                            UpdateTabText(sess);
                        }), System.Windows.Threading.DispatcherPriority.Background);
                    }
                    catch (System.ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }, s);
            }
        }

        // ---- version + self-update against GitHub Releases (v2 0.6.33, the
        // v1 semantic verbatim: redirect lookup, silent download, one-file
        // swap) ----
        // Release flow: push a tag v2.N.N -> CI builds v2/build.ps1 with that
        // version and attaches v2/bin/RdpTabs.exe to the release (asset name
        // matches v1's, so the download URL pattern is identical). The
        // updater resolves the latest tag via the releases/latest REDIRECT
        // (302 Location), not the REST API: unauthenticated API quota is
        // 60/h per exit IP, which dies instantly on shared proxy exits.
        // /releases/latest is the newest release across branches: after the
        // first v2 release a v1 install comparing 1.x < 2.x offers this exe
        // (the migration path); a hypothetical later v1 release compares
        // lower and reads as "up to date" here — safe both ways.

        private const string RepoSlug = "weeklyforge/RdpTabs";
        private bool _downloading;

        private static string AppVersion()
        {
            return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        }

        private static void CleanupOldBinary()
        {
            try
            {
                string old = WinForms.Application.ExecutablePath + ".old";
                if (System.IO.File.Exists(old)) System.IO.File.Delete(old);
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
                    if (!silent) Dispatcher.BeginInvoke(new Action(delegate
                    {
                        MessageBox.Show(this, "Update check failed:\n\n" + error,
                            "Check for updates", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }));
                    return;
                }
                if (latest == null)
                {
                    if (!silent) Dispatcher.BeginInvoke(new Action(delegate
                    {
                        MessageBox.Show(this, "No releases found in " + RepoSlug + ".",
                            "Check for updates", MessageBoxButton.OK, MessageBoxImage.Information);
                    }));
                    return;
                }
                if (CompareVersions(latest, AppVersion()) > 0)
                {
                    Dispatcher.BeginInvoke(new Action(delegate { DownloadUpdate(latest); }));
                }
                else if (!silent)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        MessageBox.Show(this, "You are running the latest version (" + AppVersion() + ").",
                            "Check for updates", MessageBoxButton.OK, MessageBoxImage.Information);
                    }));
                }
            });
        }

        // "/owner/slug/releases/tag/v2.6.33" -> "2.6.33"; "/owner/slug/releases"
        // (no release yet) -> null. A v1 tag parses too — CompareVersions decides.
        // instance methods so the headless check's reflection helper can drive them
        private string ParseLatestLocation(string location)
        {
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
                location ?? "", "/tag/v?([0-9.]+)$");
            return m.Success ? m.Groups[1].Value : null;
        }

        private string FetchLatestTag()
        {
            // /releases/latest 302s to /releases/tag/vX.Y.Z (or to /releases
            // when no release exists). The redirect is not API-rate-limited.
            System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(
                "https://github.com/" + RepoSlug + "/releases/latest");
            req.UserAgent = "RdpTabs-Updater";
            req.AllowAutoRedirect = false;
            using (System.Net.HttpWebResponse resp = (System.Net.HttpWebResponse)req.GetResponse())
            {
                return ParseLatestLocation(resp.Headers["Location"]);
            }
        }

        private int CompareVersions(string a, string b)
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
            string tmp = WinForms.Application.ExecutablePath + ".new";
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string url = FetchAssetUrl(latest);
                    Log.W("downloading update " + latest + " from " + url);
                    using (System.Net.WebClient wc = new System.Net.WebClient())
                    {
                        wc.Headers.Add("User-Agent", "RdpTabs-Updater");
                        wc.DownloadFile(url, tmp);
                    }
                    System.Reflection.AssemblyName.GetAssemblyName(tmp);   // throws on a partial/corrupt file
                    Log.W("update " + latest + " downloaded, offering restart");
                    Dispatcher.BeginInvoke(new Action(delegate { OfferRestart(latest); }));
                }
                catch (Exception ex)
                {
                    Log.W("update download failed: " + ex);   // full text: the WebClient exception message is generic, the inner one is not
                    Dispatcher.BeginInvoke(new Action(delegate { HandleUpdateFailure(latest, ex); }));
                    try { System.IO.File.Delete(tmp); } catch { }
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
                    "Update failed", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            MessageBoxResult r = MessageBox.Show(this,
                "The install directory is not writable, so the update cannot be saved:\n" +
                AppDomain.CurrentDomain.BaseDirectory + "\n\n" +
                "Grant write access now? Windows will ask for admin approval once.",
                "Update failed", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            if (!RepairExeDirAcl() || !ExeDirWritable())
            {
                MessageBox.Show(this,
                    "Still not writable — fix the folder permissions manually:\n" +
                    AppDomain.CurrentDomain.BaseDirectory,
                    "Update failed", MessageBoxButton.OK, MessageBoxImage.Error);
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
                using (System.IO.File.Open(probe, System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.Write, System.IO.FileShare.None)) { }
                try { System.IO.File.Delete(probe); } catch { }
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
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls.exe", args)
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
            MessageBoxResult r = MessageBox.Show(this,
                "RdpTabs " + latest + " has been downloaded.\n\nRestart now to apply the update?",
                "Update ready", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) ApplyUpdate();
        }

        // rename dance: the running exe cannot be overwritten but can be
        // renamed. Both moves retry briefly (antivirus scanners hold a lock on
        // a freshly written exe) and roll back if the second move fails -
        // otherwise the exe disappears from disk entirely (seen once in v1:
        // move1 ok, move2 threw on an AV lock, the app survived only via the
        // renamed file and nothing could start it again).
        private void ApplyUpdate()
        {
            string exe = WinForms.Application.ExecutablePath;
            string bak = exe + ".old";
            string tmp = exe + ".new";
            try
            {
                if (!System.IO.File.Exists(tmp)) throw new Exception("downloaded file " + tmp + " is gone");
                if (System.IO.File.Exists(bak)) System.IO.File.Delete(bak);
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
                System.Diagnostics.Process.Start(exe);
                _forceExit = true;
                Close();   // the _forceExit funnel tears the sessions down cleanly
            }
            catch (Exception ex)
            {
                Log.W("update apply failed: " + ex.Message);
                MessageBox.Show(this, "Update failed:\n\n" + ex.Message,
                    "Update failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static void MoveWithRetry(string from, string to)
        {
            for (int i = 0; ; i++)
            {
                try { System.IO.File.Move(from, to); return; }
                catch (System.IO.IOException ex)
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
            string tmp = WinForms.Application.ExecutablePath + ".new";
            try
            {
                if (!System.IO.File.Exists(tmp)) return;
                System.Reflection.AssemblyName.GetAssemblyName(tmp);
            }
            catch
            {
                try { System.IO.File.Delete(tmp); } catch { }
                return;
            }
            MessageBoxResult r = MessageBox.Show(this,
                "A downloaded update is waiting to be applied.\n\nRestart now to apply it?",
                "Update ready", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) ApplyUpdate();
        }

        // ---- lost-connection state (v2 0.6.25) ----

        // the overlay panel: heading, reason line, Reconnect / Close tab.
        // Built once per session (AddSession); its visibility is driven by
        // the dead state alone, never by a rebuild.
        private Grid BuildDeadOverlay(Session s)
        {
            var title = new TextBlock
            {
                Text = "Connection lost",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Ink,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var reason = new TextBlock
            {
                Text = "",
                FontSize = 12,
                Foreground = Theme.InkDim,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                MaxWidth = 560,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            };
            s.DeadReason = reason;
            var reconnect = new Button
            {
                Content = "Reconnect",
                Padding = new Thickness(18, 5, 18, 5),
                Background = Theme.Accent,
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            reconnect.Click += delegate { ReconnectSession(s); };
            var close = new Button
            {
                Content = "Close tab",
                Padding = new Thickness(18, 5, 18, 5),
                Margin = new Thickness(8, 0, 0, 0),
                Cursor = Cursors.Hand
            };
            close.Click += delegate { CloseSession(s); };
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 16, 0, 0)
            };
            buttons.Children.Add(reconnect);
            buttons.Children.Add(close);
            var dead = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden };
            dead.Children.Add(title);
            dead.Children.Add(reason);
            dead.Children.Add(buttons);
            s.DeadStack = dead;

            // the connecting block (v2 0.6.26): a rotating open arc, the
            // server, the stage line and a Cancel button
            var arc = new System.Windows.Shapes.Path();
            arc.Stroke = Theme.Accent;
            arc.StrokeThickness = 3;
            arc.StrokeStartLineCap = PenLineCap.Round;
            arc.StrokeEndLineCap = PenLineCap.Round;
            arc.Width = 36;
            arc.Height = 36;
            arc.HorizontalAlignment = HorizontalAlignment.Center;
            var fig = new PathFigure(new Point(18, 3),
                new PathSegmentCollection { new ArcSegment(new Point(18, 33), new Size(15, 15), 0, false, SweepDirection.Clockwise, true) },
                false);
            arc.Data = new PathGeometry(new PathFigureCollection { fig });
            var spin = new RotateTransform(0);
            spin.CenterX = 18;
            spin.CenterY = 18;
            arc.RenderTransform = spin;
            s.SpinnerAngle = spin;
            var server = new TextBlock
            {
                Text = s.Server,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Ink,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 14, 0, 0)
            };
            var stage = new TextBlock
            {
                Text = "",
                FontSize = 12,
                Foreground = Theme.InkDim,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0)
            };
            s.ConnectingStage = stage;
            var cancel = new Button
            {
                Content = "Cancel",
                Padding = new Thickness(18, 5, 18, 5),
                Margin = new Thickness(0, 16, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Cursor = Cursors.Hand
            };
            cancel.Click += delegate { CancelConnecting(s); };
            var connecting = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Hidden
            };
            connecting.Children.Add(arc);
            connecting.Children.Add(server);
            connecting.Children.Add(stage);
            connecting.Children.Add(cancel);
            s.ConnectingStack = connecting;

            var g = new Grid { Background = Theme.Surface, Visibility = Visibility.Hidden };
            g.Children.Add(dead);
            g.Children.Add(connecting);
            return g;
        }

        // OnDisconnected's UI half, kept out of the event handler so the
        // headless check can drive the state machine without a live control.
        // The 1.5s grace timer only arms the panel: an auto-reconnect inside
        // the window recovers silently (RecoverSession stops the timer).
        private void MarkDead(Session s, string reason)
        {
            bool wasConnecting = s.Connecting;
            ExitConnecting(s);   // a failed attempt resolves its spinner in the same breath
            s.Dead = true;
            if (s.DeadReason != null) s.DeadReason.Text = reason;
            if (s.DeadStack != null && s.DeadStack.Visibility != Visibility.Visible) s.DeadStack.Visibility = Visibility.Visible;
            if (s.ConnectingStack != null && s.ConnectingStack.Visibility != Visibility.Hidden) s.ConnectingStack.Visibility = Visibility.Hidden;
            UpdateTabText(s);
            if (wasConnecting && !_homeActive && IsShown(s))
            {
                // a failed attempt: the result replaces the spinner at once —
                // no grace wait on a click the user just made
                ShowDeadSurface(s);
            }
            else if (s.DeadTimer != null) { s.DeadTimer.Stop(); s.DeadTimer.Start(); }
            RefreshBar();
        }

        // the grace window ran out while still dead: show the panel, but only
        // if this session is the surface on screen — a background dead tab
        // gets its panel when it is next opened (ShowSession)
        private void OnDeadGraceElapsed(Session s)
        {
            if (!_sessions.Contains(s) || !s.Dead) return;   // closed meanwhile: a stale tick is a no-op
            if (_homeActive || !IsShown(s)) return;
            ShowDeadSurface(s);
        }

        private void ShowDeadSurface(Session s)
        {
            if (s.Host.Visibility != Visibility.Hidden) s.Host.Visibility = Visibility.Hidden;
            if (s.DeadOverlay != null && s.DeadOverlay.Visibility != Visibility.Visible)
                s.DeadOverlay.Visibility = Visibility.Visible;
        }

        private void ShowLiveSurface(Session s)
        {
            if (s.Host.Visibility != Visibility.Visible) s.Host.Visibility = Visibility.Visible;
            if (s.DeadOverlay != null && s.DeadOverlay.Visibility != Visibility.Hidden)
                s.DeadOverlay.Visibility = Visibility.Hidden;
        }

        // OnConnected / OnAutoReconnected: live again — the panel never shows,
        // or goes away if the grace had already elapsed
        private void RecoverSession(Session s)
        {
            s.Dead = false;
            if (s.DeadTimer != null) s.DeadTimer.Stop();
            UpdateTabText(s);
            if (!s.Connecting && !_homeActive && IsShown(s)) ShowLiveSurface(s);
            RefreshBar();
        }

        // the connecting half of the overlay (v2 0.6.26): armed by the
        // credential gate in ConfigureAndConnect. A session without a
        // password never enters here — it may need the control's own logon
        // prompt, and the panel must not hide that prompt.
        private void EnterConnecting(Session s)
        {
            s.Connecting = true;
            if (s.ConnectingStage != null) s.ConnectingStage.Text = "Connecting to " + s.Server + " …";
            if (s.DeadStack != null && s.DeadStack.Visibility != Visibility.Hidden) s.DeadStack.Visibility = Visibility.Hidden;
            if (s.ConnectingStack != null && s.ConnectingStack.Visibility != Visibility.Visible) s.ConnectingStack.Visibility = Visibility.Visible;
            if (s.SpinnerAngle != null)
            {
                var spin = new System.Windows.Media.Animation.DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(900)));
                spin.RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever;
                s.SpinnerAngle.BeginAnimation(RotateTransform.AngleProperty, spin);
            }
            if (!_homeActive && IsShown(s))
            {
                if (s.Host.Visibility != Visibility.Hidden) s.Host.Visibility = Visibility.Hidden;
                if (s.DeadOverlay != null && s.DeadOverlay.Visibility != Visibility.Visible) s.DeadOverlay.Visibility = Visibility.Visible;
            }
            UpdateTabText(s);
            if (_connectingTailTimer != null && !_connectingTailTimer.Enabled) _connectingTailTimer.Start();
        }

        // OnConnected: the transport is up, logon continues — the panel stays
        // up with the next stage line. The 10s bail timer is the insurance
        // against a logon that never completes: the panel then steps aside and
        // the session's own surface takes over (that is not a failure).
        private void MarkAuthenticating(Session s)
        {
            if (!s.Connecting) return;
            if (s.ConnectingStage != null) s.ConnectingStage.Text = "Authenticating …";
            if (s.LogonBailTimer != null) { s.LogonBailTimer.Stop(); s.LogonBailTimer.Start(); }
        }

        // resolve to the live surface: OnLoginComplete (logon done, the
        // desktop is about to paint) and the bail timer both land here
        private void ResolveConnecting(Session s)
        {
            if (!s.Connecting) return;
            ExitConnecting(s);
            if (!_homeActive && IsShown(s)) ShowLiveSurface(s);
        }

        // the connecting state stops (flag + animation + timers); surface
        // swaps stay with the callers
        private void ExitConnecting(Session s)
        {
            if (!s.Connecting) return;
            s.Connecting = false;
            if (s.LogonBailTimer != null) s.LogonBailTimer.Stop();
            if (s.SpinnerAngle != null) s.SpinnerAngle.BeginAnimation(RotateTransform.AngleProperty, null);
            UpdateTabText(s);
            bool any = false;
            foreach (Session o in _sessions) if (o.Connecting) any = true;
            if (!any && _connectingTailTimer != null) _connectingTailTimer.Stop();
        }

        // the panel's Cancel button: stop the attempt, land on the dead panel
        // at once — no grace wait on a result the user just asked for
        private void CancelConnecting(Session s)
        {
            try { ((dynamic)s.Ax.RawOcx).Disconnect(); } catch { }
            MarkDead(s, "cancelled");
        }

        // the overlay's Reconnect button, state half (headless-check seam:
        // no network here). Re-arms ConfigureAndConnect's guard; the dead
        // surface steps back out at once so the control's own reconnect
        // surface is what the user sees during the attempt.
        private void PrepareReconnect(Session s)
        {
            s.Dead = false;
            if (s.DeadTimer != null) s.DeadTimer.Stop();
            if (!_homeActive && IsShown(s)) ShowLiveSurface(s);
            UpdateTabText(s);
            s.ConnectStarted = false;
        }

        // the overlay's Reconnect button. The credential chain mirrors
        // OneClickConnect exactly: the session password, then the credman
        // TERMSRV entry, else the prefilled dialog instead of a silent
        // failure — a dead session must never lose its way back in.
        private void ReconnectSession(Session s)
        {
            if (s == null || !_sessions.Contains(s)) return;
            PrepareReconnect(s);
            if (s.Password.Length == 0)
            {
                CredManStore.Credentials cc = CredManStore.Get(s.Server);
                if (cc != null)
                {
                    if (s.UserName.Length == 0) s.UserName = cc.User;
                    s.Password = cc.Password;
                    s.ClearDpapiOnLogin = true;   // OneClickConnect semantic: credman-sourced stays credman-backed
                }
            }
            if (s.Password.Length == 0)
            {
                OpenConnect(s.Server, s.UserName, null, s.Config);
                return;
            }
            // v2 0.6.30: a control wedged by an earlier drop (measured:
            // reason=1 internal-error disconnect, then a synchronous COM
            // E_FAIL from Connect() over an hour later) needs its state
            // reset — Disconnect first; a clean control treats it as a
            // no-op. This runs while the session is still idle-disconnected
            // (no ConnectStarted, no Connecting), so any OnDisconnected
            // noise the reset fires is swallowed by the idle-noise guard
            // in the event handler.
            try
            {
                dynamic ocx = s.Ax.RawOcx;
                int pre = SafeConnected(ocx);
                ocx.Disconnect();
                Log.W(s.Name + " pre-connect Disconnect; Connected " + pre + " -> " + SafeConnected(ocx));
            }
            catch (Exception ex) { Log.W(s.Name + " pre-connect Disconnect failed: " + ex.Message); }
            ConfigureAndConnect(s);
        }

        // start page tails (v2 0.6.24): while the start page is the visible
        // surface, probe every saved entry. probeKnown = the 10s round (every
        // entry) vs a rebuild's catch-up round (entries with no result yet).
        // A probe never touches the row tree: it patches the tail TextBlock in
        // place (flicker rule, 2026-12-18).
        private void TickHomeLatency(bool probeKnown)
        {
            if (!_homeActive || _fullscreen) return;
            foreach (string server in new List<string>(_homeLatency.Keys))
            {
                HomeLatency hl;
                if (!_homeLatency.TryGetValue(server, out hl)) continue;
                if (hl.Text == null) continue;              // no row on screen
                if (hl.Busy) continue;                       // previous probe still running
                if (!probeKnown && hl.Ms != -1) continue;    // already has a result
                hl.Busy = true;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    System.Net.IPAddress ip = hl.Ip;
                    if (ip == null) ip = ResolveLatencyIp(server);
                    int ms = ip == null ? -2 : LatencyPing.Echo(ip);
                    // on the start page any failed probe reads the same as an
                    // unresolvable host (--): "cannot reach it" beats "blank"
                    if (ms == -1) ms = -2;
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            hl.Busy = false;
                            hl.Ip = ip;
                            hl.Ms = ms;
                            ApplyHomeLatencyText(hl);
                        }), System.Windows.Threading.DispatcherPriority.Background);
                    }
                    catch (System.ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                });
            }
        }

        // same two-tone tail semantics as the session tabs: >= 0 shows Nms,
        // 0 shows <1ms, -2 shows --, unknown shows nothing
        private void ApplyHomeLatencyText(HomeLatency hl)
        {
            TextBlock tb = hl.Text;
            if (tb == null) return;
            string text;
            if (hl.Ms >= 0) text = (hl.Ms == 0 ? "<1" : hl.Ms.ToString()) + "ms";
            else if (hl.Ms == -2) text = "--";
            else text = null;
            if (text == null) { tb.Visibility = Visibility.Collapsed; return; }
            tb.Visibility = Visibility.Visible;
            if (tb.Text != text) tb.Text = text;
        }

        private static System.Net.IPAddress ResolveLatencyIp(string server)
        {
            System.Net.IPAddress ip;
            if (System.Net.IPAddress.TryParse(server, out ip)) return ip;
            try
            {
                foreach (System.Net.IPAddress a in System.Net.Dns.GetHostAddresses(server))
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a;
            }
            catch { }
            return null;
        }

        // one-click from a start-page row: saved password (DPAPI or credman)
        // connects straight away; without one, the dialog opens prefilled
        private void OneClickConnect(HistoryStore.Entry e)
        {
            Session open = FindOpenSessionByServer(e.Server);
            if (open != null) { ShowSession(open); Activate(); return; }
            CredManStore.Credentials cc = null;
            string pwd = HistoryStore.Decrypt(e.ProtectedPassword);
            if (string.IsNullOrEmpty(pwd))
            {
                cc = CredManStore.Get(e.Server);
                if (cc != null) pwd = cc.Password;
            }
            if (string.IsNullOrEmpty(pwd))
            {
                OpenConnect(e.Server, e.User, null, SessionConfig.Parse(e.Config));
                return;
            }
            string clickUser = !string.IsNullOrEmpty(e.User) ? e.User : (cc != null ? cc.User : "");
            AddSession(e.Server, clickUser, pwd, "", true, SessionConfig.Parse(e.Config), cc != null);
        }

        private void CloseSession(Session s)
        {
            if (s == null) return;
            bool live = false;
            try { live = s.LoggedIn && (int)((dynamic)s.Ax.RawOcx).Connected == 1; } catch { }
            if (live)
            {
                var r = MessageBox.Show(this, "The session \"" + s.Server + "\" is connected.\n\nDisconnect and close it?",
                    "Confirm close", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) return;
            }
            // unhook first (v1 semantic: a stray OnDisconnected after close
            // must not fire into a dead session), then disconnect
            foreach (KeyValuePair<int, Delegate> h in s.Hooks)
            {
                try { System.Runtime.InteropServices.ComEventsHelper.Remove(s.Ax.RawOcx, EventsIid, h.Key, h.Value); } catch { }
            }
            s.Hooks.Clear();
            try { ((dynamic)s.Ax.RawOcx).Disconnect(); } catch { }
            if (s.DeadTimer != null) s.DeadTimer.Stop();   // a stale grace tick must not fire into a closed session
            ExitConnecting(s);   // stops the bail timer and the spinner if an attempt was in flight
            _surface.Children.Remove(s.Host);
            if (s.DeadOverlay != null) _surface.Children.Remove(s.DeadOverlay);
            _sessions.Remove(s);
            _tabStrip.Children.Remove(s.TabButton);
            if (_bar != null) _bar.RemovePill(s.Server);   // bar exists only in fullscreen
            Log.W("session " + s.Name + " closed");
            if (_sessions.Count > 0) ShowSession(_sessions[_sessions.Count - 1]);
            else ShowHome();   // last session closed: land on home (user default, 2026-12-21)
            UpdateShellState();
            RefreshBar();
        }

        // v2 0.6.31: real-exit teardown. A reason=1-dead control has
        // destroyed its own window (measured 2026-12-23: Connect and even
        // Disconnect both E_FAIL on it), and when WPF then tears down the
        // HwndSource, the host disposal path can request a handle rebuild on
        // that control — the uncaught NotSupportedException popped the
        // WinForms crash dialog at close. Retire every control ourselves
        // while the window is still alive: stop the timers, drop the COM
        // hooks, disconnect, dispose the AxHost — nothing left for the
        // teardown to fight over. Every step is a catch-all: a wedged
        // control may refuse any of this.
        private void TeardownSessions()
        {
            foreach (Session s in new List<Session>(_sessions))
            {
                try { if (s.DeadTimer != null) s.DeadTimer.Stop(); } catch { }
                try { if (s.LogonBailTimer != null) s.LogonBailTimer.Stop(); } catch { }
                try { if (s.ResizeTimer != null) s.ResizeTimer.Stop(); } catch { }
                try
                {
                    foreach (KeyValuePair<int, Delegate> h in s.Hooks)
                        System.Runtime.InteropServices.ComEventsHelper.Remove(s.Ax.RawOcx, EventsIid, h.Key, h.Value);
                    s.Hooks.Clear();
                }
                catch { }
                try { ((dynamic)s.Ax.RawOcx).Disconnect(); } catch { }
                try { s.Ax.Dispose(); } catch { }
                try { s.Host.Child = null; } catch { }
                Log.W(s.Name + " teardown");
            }
        }

        // start page rows: one card per history entry — avatar chip with a
        // hue derived from the server name (v1 language), name/user, time,
        // hover reveals Edit/Delete
        private void RefreshStartPage()
        {
            _startRows.Children.Clear();
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (HistoryStore.Entry e in HistoryStore.Load())
            {
                live.Add(e.Server);
                var row = new Border
                {
                    Padding = new Thickness(14, 10, 14, 10),
                    Margin = new Thickness(0, 0, 0, 8),
                    CornerRadius = new CornerRadius(8),
                    Background = Brushes.White,
                    // no outline: a soft drop shadow separates the card from the
                    // grey canvas (the hairline box on near-white read as a dull
                    // grey slab, reported 2026-12-18)
                    Effect = new System.Windows.Media.Effects.DropShadowEffect
                    {
                        Color = Color.FromArgb(0x14, 0x1f, 0x2a, 0x37),
                        Direction = 270,
                        ShadowDepth = 1,
                        BlurRadius = 4,
                        Opacity = Theme.CardShadowRest   // halved from 0.5/0.9 after "too heavy" (2026-12-18)
                    },
                    Cursor = Cursors.Hand
                };
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                SD.Color hue = AvatarHues[Math.Abs(e.Server.GetHashCode()) % AvatarHues.Length];
                var avatar = new Grid { Width = 36, Height = 36 };
                avatar.Children.Add(new System.Windows.Shapes.Ellipse { Fill = new SolidColorBrush(Color.FromRgb(hue.R, hue.G, hue.B)) });
                avatar.Children.Add(new TextBlock
                {
                    Text = e.Server.Length > 0 ? e.Server.Substring(0, 1).ToUpperInvariant() : "?",
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
                Grid.SetColumn(avatar, 0);
                g.Children.Add(avatar);

                var nameCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
                nameCol.Children.Add(new TextBlock
                {
                    Text = e.Server,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x1b, 0x1b, 0x1b))
                });
                nameCol.Children.Add(new TextBlock
                {
                    Text = e.User,
                    FontSize = 11,
                    Foreground = Brushes.Gray,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                Grid.SetColumn(nameCol, 1);
                g.Children.Add(nameCol);

                var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var editLabel = new TextBlock
                {
                    Text = "Edit",
                    Foreground = Accent,
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0),
                    Visibility = Visibility.Collapsed
                };
                editLabel.MouseLeftButtonDown += delegate(object s2, MouseButtonEventArgs e2)
                {
                    // the card itself connects on this same press (row handler
                    // OneClickConnect): ShowDialog() pumps inside this handler,
                    // and the bubble RESUMES when the dialog closes — Edit +
                    // Cancel connected (measured 2026-12-22, log 09:05:17
                    // mousedown -> 09:05:23 session created). Stop the route.
                    e2.Handled = true;
                    OpenConnect(e.Server, e.User, HistoryStore.Decrypt(e.ProtectedPassword), SessionConfig.Parse(e.Config));
                };
                var deleteLabel = new TextBlock
                {
                    Text = "Delete",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xc4, 0x2b, 0x1c)),
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed
                };
                deleteLabel.MouseLeftButtonDown += delegate(object s2, MouseButtonEventArgs e2)
                {
                    // same modal-pump bubble resume as Edit: without the stop,
                    // Delete + No would still one-click-connect the entry
                    e2.Handled = true;
                    if (MessageBox.Show(this, "Delete the history entry for \"" + e.Server + "\"? (saved password included)",
                        "Confirm delete", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    {
                        HistoryStore.Remove(e.Server);
                        RefreshStartPage();
                    }
                };
                // the latency tail leads the right-hand stack: resident (no
                // hover needed), left of the timestamp; Edit/Delete pop in
                // between it and the timestamp on hover
                var latencyLabel = new TextBlock
                {
                    Foreground = Brushes.Gray,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0),
                    Visibility = Visibility.Collapsed
                };
                HomeLatency hl;
                if (!_homeLatency.TryGetValue(e.Server, out hl))
                {
                    hl = new HomeLatency();
                    _homeLatency[e.Server] = hl;
                }
                hl.Text = latencyLabel;
                ApplyHomeLatencyText(hl);   // a rebuilt row shows the result it already had
                right.Children.Add(latencyLabel);
                right.Children.Add(editLabel);
                right.Children.Add(deleteLabel);
                right.Children.Add(new TextBlock
                {
                    Text = e.Last.ToString("yyyy-MM-dd HH:mm"),
                    Foreground = Brushes.Gray,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 0, 0)
                });
                Grid.SetColumn(right, 2);
                g.Children.Add(right);

                row.Child = g;
                var cardShadow = (System.Windows.Media.Effects.DropShadowEffect)row.Effect;
                row.MouseEnter += delegate
                {
                    row.Background = Theme.CardHover;
                    cardShadow.Opacity = Theme.CardShadowHover;   // the card lifts a little on hover
                    editLabel.Visibility = Visibility.Visible;
                    deleteLabel.Visibility = Visibility.Visible;
                };
                row.MouseLeave += delegate
                {
                    row.Background = Brushes.White;
                    cardShadow.Opacity = Theme.CardShadowRest;
                    editLabel.Visibility = Visibility.Collapsed;
                    deleteLabel.Visibility = Visibility.Collapsed;
                };
                row.MouseLeftButtonDown += delegate { OneClickConnect(e); };
                _startRows.Children.Add(row);
            }
            if (_startRows.Children.Count == 0)
                _startRows.Children.Add(new TextBlock
                {
                    Text = "No saved connections yet — connect once and it lands here.",
                    Foreground = Brushes.Gray
                });
            // drop probe state for deleted entries; entries with no result yet
            // (first paint, a fresh save) probe at once instead of waiting 10s
            var stale = new List<string>();
            foreach (string server in _homeLatency.Keys)
                if (!live.Contains(server)) stale.Add(server);
            foreach (string server in stale)
            {
                _homeLatency[server].Text = null;   // an in-flight probe patches a detached element, harmlessly
                _homeLatency.Remove(server);
            }
            TickHomeLatency(false);
        }

        private void UpdateShellState()
        {
            // fullscreen hides ALL shell chrome — adding a session from the
            // bar's + must not bring the tab strip back (measured 2026-12-17)
            // the header carries "+" (the only new-session entry), so it is
            // up whenever the shell is windowed, start page included
            _head.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
            UpdatePageVisibility();
            RefreshStartPage();
            RefreshBar();
        }

        // home vs session surface gating, split out of UpdateShellState: a tab
        // switch flips only these two properties and must not rebuild the
        // start page rows (RefreshStartPage) on every switch
        private void UpdatePageVisibility()
        {
            Visibility surface = !_homeActive || _fullscreen ? Visibility.Visible : Visibility.Collapsed;
            Visibility start = _homeActive && !_fullscreen ? Visibility.Visible : Visibility.Collapsed;
            if (_surface.Visibility != surface) _surface.Visibility = surface;
            if (_startPage.Visibility != start) _startPage.Visibility = start;
        }

        // rebuild pills + meter from the live session list
        // rebuild pills + meter from the live session list — incremental:
        // EnsurePill/UpdatePill are idempotent property patches, so switching
        // tabs and latency probes never rebuild elements (flicker fix)
        private void RefreshBar()
        {
            if (_bar == null) return;
            string activeName = null;
            int activeLat = -1;
            foreach (Session s in _sessions)
            {
                bool live = false;
                try { live = s.LoggedIn && (int)((dynamic)s.Ax.RawOcx).Connected == 1; } catch { }
                bool active = IsShown(s);
                _bar.EnsurePill(s.Server);
                _bar.UpdatePill(s.Server, live, active, s.LatencyMs);
                if (active) { activeName = s.Server; activeLat = s.LatencyMs; }
            }
            _bar.SetActivePill(activeName);
            _bar.UpdateMeter(activeLat);
        }

        private void ShowFromTray()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        // v1 FormClosing semantic: live sessions ask (disconnect+close / hide
        // to tray / stay), idle sessions hide to tray instead of exiting
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_forceExit)
            {
                TeardownSessions();
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
                base.OnClosing(e);
                return;
            }
            int live = 0;
            foreach (Session s in _sessions)
            {
                try { if (s.LoggedIn && (int)((dynamic)s.Ax.RawOcx).Connected == 1) live++; } catch { }
            }
            if (live > 0)
            {
                var r = MessageBox.Show(this, live + " session(s) are connected.\n\nYes = disconnect and close\nNo = hide to tray\nCancel = stay",
                    "Confirm exit", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (r == MessageBoxResult.Cancel) { e.Cancel = true; return; }
                if (r == MessageBoxResult.No) { e.Cancel = true; Hide(); return; }
                foreach (Session s in _sessions) { try { ((dynamic)s.Ax.RawOcx).Disconnect(); } catch { } }
                TeardownSessions();
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
                base.OnClosing(e);
                return;
            }
            if (_sessions.Count > 0)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            base.OnClosing(e);
        }

        private void AddSession(string server, string user, string password, string domain, bool savePassword, SessionConfig cfg, bool clearDpapi)
        {
            AxRdpClient ax;
            try
            {
                ax = new AxRdpClient();
            }
            catch (Exception ex)
            {
                Log.W("control create failed: " + ex);
                MessageBox.Show(this, "RDP control could not be created:\n\n" + ex,
                    "RDP ActiveX unavailable", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            _counter++;
            string name = "S" + _counter;

            ax.GotFocus += delegate { Log.W(name + " ax GotFocus"); };
            ax.LostFocus += delegate { Log.W(name + " ax LostFocus"); };
            var host = new WindowsFormsHost { Child = ax, Background = Brushes.Black };
            var s = new Session
            {
                Name = name,
                Server = server,
                UserName = user,
                Domain = domain,
                Password = password,
                SavePassword = savePassword,
                Config = cfg ?? LoadConfigFor(server),
                ClearDpapiOnLogin = clearDpapi,
                Ax = ax,
                Host = host
            };
            host.SizeChanged += delegate { ScheduleRemoteSizeUpdate(s, 300); };
            _surface.Children.Add(host);
            _sessions.Add(s);

            // lost-connection panel (v2 0.6.25): built once, hidden, placed
            // above the host in the same grid cell. It can only render while
            // the host is hidden — that is what sidesteps the airspace rule
            // (a WPF element can never paint on top of WindowsFormsContent).
            s.DeadOverlay = BuildDeadOverlay(s);
            _surface.Children.Add(s.DeadOverlay);
            s.DeadTimer = new WinForms.Timer { Interval = 1500 };
            s.DeadTimer.Tick += delegate { s.DeadTimer.Stop(); OnDeadGraceElapsed(s); };
            s.LogonBailTimer = new WinForms.Timer { Interval = 10000 };
            s.LogonBailTimer.Tick += delegate { s.LogonBailTimer.Stop(); ResolveConnecting(s); };   // logon stuck: the panel steps aside

            AddTab(s);

            Log.W("session " + name + " created for '" + server + "' config: " + s.Config.Serialize());
            if (_bar != null) _bar.EnsurePill(server);   // bar exists only in fullscreen
            ShowSession(s);
            UpdateShellState();
            RefreshBar();

            s.ResizeTimer = new WinForms.Timer { Interval = 300 };
            s.ResizeTimer.Tick += delegate { s.ResizeTimer.Stop(); UpdateRemoteSize(s); };

            bool started = false;
            host.Loaded += delegate
            {
                if (started) return;
                started = true;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    ConfigureAndConnect(s);
                }), System.Windows.Threading.DispatcherPriority.Background);
            };
        }

        // One tab per session, added to the strip. A DockPanel hosts the three
        // parts so the name gets whatever width is left under the 240 cap and
        // trims with an ellipsis: a horizontal StackPanel measures its children
        // with no width limit, so nothing would trim.
        private void AddTab(Session s)
        {
            // one tab = name + latency + close, inside a single button (the
            // old layout had the name and a separate square x button side by
            // side, with a gap between them). Content elements are created
            // once; UpdateTabText patches the latency TextBlock in place.
            var tabName = new TextBlock
            {
                Text = s.Server,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var tabLatency = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(7, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };
            var tabClose = new TextBlock
            {
                Text = "✕",
                FontSize = 10,
                Margin = new Thickness(9, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.55
            };
            var tabPanel = new DockPanel();
            DockPanel.SetDock(tabClose, Dock.Right);      // docked first: the rightmost slot
            DockPanel.SetDock(tabLatency, Dock.Right);
            tabPanel.Children.Add(tabClose);
            tabPanel.Children.Add(tabLatency);
            tabPanel.Children.Add(tabName);               // last child fills what is left
            var btn = new Button
            {
                Content = tabPanel,
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 4, 6, 4),   // no left margin: the first tab starts at the strip's left edge
                MaxWidth = 240,                       // a long host name must not take the whole strip
                ToolTip = s.Server,                   // the full name when the tab trims it
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            // A WPF Button captures the mouse on press and swallows the
            // release itself, so an inner element never sees MouseLeftButtonUp
            // (the first version hung the close on that and the x did nothing;
            // logged 2026-12-18 10:32 — every x click ended in a switch).
            // Route through the button's own Click instead: the x marks the
            // press in a local flag, Click decides close vs switch.
            // The press must NOT be marked Handled: the Button only raises
            // Click when it sees the press (second attempt set Handled and got
            // 9 presses, 0 Clicks — logged 2026-12-18 10:33).
            // Confirmed working by the user on 0.6.3 (x closes, name switches).
            bool closePressed = false;
            tabClose.MouseLeftButtonDown += delegate(object s2, MouseButtonEventArgs e2)
            {
                closePressed = true;
            };
            btn.Click += delegate
            {
                bool close = closePressed;
                closePressed = false;   // always consume: a press on the x followed by a drag-out release never fires Click, and a stale flag would close the session on the next plain tab click
                if (close) CloseSession(s);
                else ShowSession(s);
            };
            btn.MouseLeave += delegate { closePressed = false; };   // left the tab while pressed: not a close click
            s.TabButton = btn;
            s.TabLatencyText = tabLatency;
            _tabStrip.Children.Add(btn);
        }

        // scroll the session's tab into the visible part of the strip; a tab
        // that is already fully visible does not scroll. Deferred to after the
        // next layout pass: a tab created this instant has no layout yet.
        private void EnsureTabVisible(Session s)
        {
            if (s == null) return;
            EnsureTabVisible(s.TabButton);
        }

        private void EnsureTabVisible(Button tab)
        {
            if (tab == null) return;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                // the callback is deferred: the tab may have been closed and
                // removed from the strip in the meantime (a stale SizeChanged
                // or pre-close queue) — bail instead of TransformToAncestor
                // off the tree
                if (!_tabStrip.Children.Contains(tab)) return;
                // BringIntoView scrolls minimally: picking the first session tab
                // from an overflowed strip would leave home clipped off the left
                // edge. While everything from home up to the tab fits the
                // viewport, scroll all the way back instead — home stays
                // anchored in view (measured 2026-12-21).
                if (tab == _homeTab)
                {
                    _tabScroll.ScrollToHorizontalOffset(0);
                    return;
                }
                Rect tabR = tab.TransformToAncestor(_tabScroll).TransformBounds(new Rect(0, 0, tab.ActualWidth, tab.ActualHeight));
                double right = tabR.Right + _tabScroll.HorizontalOffset;   // content-space right edge
                bool visible = tabR.Left >= 0 && tabR.Right <= _tabScroll.ActualWidth;
                if (!visible && right <= _tabScroll.ActualWidth)
                {
                    _tabScroll.ScrollToHorizontalOffset(0);
                    return;
                }
                tab.BringIntoView();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        // header glyph button (+ / fullscreen): the glyph alone at rest, a
        // soft rounded highlight on hover, the fullscreen bar's pills in the
        // light theme. It fires on a completed click (press and release
        // inside), not on the press: fullscreen puts the session under the
        // cursor at once, and a release landing there is not ours to send.
        private static Border MakeHeaderGlyph(string glyph, string fontFamily, double size, FontWeight weight, string tooltip, Action click)
        {
            var g = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily(fontFamily),
                FontSize = size,
                FontWeight = weight,
                Foreground = Theme.Ink,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var b = new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                Width = 30,
                Height = 26,
                Margin = new Thickness(2, 0, 2, 0),   // 4 between the two pills
                Child = g,
                ToolTip = tooltip,
                Cursor = Cursors.Hand
            };
            bool pressed = false;
            b.MouseLeftButtonDown += delegate(object s2, MouseButtonEventArgs e2)
            {
                pressed = true;
                e2.Handled = true;
            };
            b.MouseLeftButtonUp += delegate(object s2, MouseButtonEventArgs e2)
            {
                if (!pressed) return;
                pressed = false;
                e2.Handled = true;
                if (click != null) click();
            };
            b.MouseEnter += delegate { b.Background = Theme.RowHover; };
            b.MouseLeave += delegate { pressed = false; b.Background = Brushes.Transparent; };
            return b;
        }

        private void ShowSession(Session s)
        {
            Log.W("switch -> " + s.Name + " (Visibility toggle)");
            // write only what changes: re-assigning Visibility on the shown
            // host and same-value button brushes each force a layout/render
            // pass (bar flicker on tab switch, measured 2026-12-18)
            foreach (Session o in _sessions)
            {
                // a dead or connecting session shows the overlay panel instead
                // of its host — WPF can only paint where the host is hidden
                // (airspace), so the pair swaps as one unit
                Visibility want = o == s && !o.Dead && !o.Connecting ? Visibility.Visible : Visibility.Hidden;
                if (o.Host.Visibility != want) o.Host.Visibility = want;
                if (o.DeadOverlay == null) continue;
                Visibility wantOver = o == s && (o.Dead || o.Connecting) ? Visibility.Visible : Visibility.Hidden;
                if (o.DeadOverlay.Visibility != wantOver) o.DeadOverlay.Visibility = wantOver;
            }
            if (_homeActive)
            {
                _homeActive = false;
                UpdatePageVisibility();
            }
            StyleTabs(s);
            RefreshBar();
            EnsureTabVisible(s);   // no-op unless the strip overflows
            // v1 select semantic (v2 0.6.27/28): after a Hidden->Visible
            // cycle the OCX surface is not invalidated by the WPF host and
            // the control does not reliably repaint — the nudge forces a
            // full-chain redraw and moves keyboard focus in (the log showed
            // tab clicks leaving "kbFocus -> Button" while the surface
            // stayed black until a click inside fired ax GotFocus)
            if (!s.Dead && !s.Connecting)
                Dispatcher.BeginInvoke(new Action(delegate { NudgeRepaintFocus(s); }),
                    System.Windows.Threading.DispatcherPriority.Background);
        }

        // the repaint/focus nudge on session show (v1 select semantic), two
        // halves, evidence-driven:
        // — redraw: the WinForms host in v1 generated WM_PAINT down the
        //   control chain on Visible=true; the WPF WindowsFormsHost does
        //   not. After a Hidden->Visible cycle nothing invalidates the OCX
        //   surface, so it stays black. Focus alone was measured
        //   insufficient on 2026-12-23 (GotFocus fired on every switch,
        //   black remained) — RedrawWindow with UPDATENOW forces the
        //   synchronous full-chain repaint instead.
        // — focus: puts the keyboard in the session right after the switch.
        private void NudgeRepaintFocus(Session s)
        {
            if (s == null || s.Ax == null) return;   // the headless check's fakes carry no control
            if (!_sessions.Contains(s) || s.Dead || s.Connecting) return;
            if (_homeActive || !IsShown(s)) return;
            try
            {
                RedrawWindow(s.Ax.Handle, IntPtr.Zero, IntPtr.Zero,
                    RdwInvalidate | RdwErase | RdwAllChildren | RdwFrame | RdwUpdateNow);
                s.Ax.Focus();
                Log.W(s.Name + " ax repaint nudge");
            }
            catch (Exception ex) { Log.W(s.Name + " repaint nudge failed: " + ex.Message); }
        }

        // the start page as a pseudo-tab: every session host hidden, home
        // highlighted, the rows back
        private void ShowHome()
        {
            if (_homeActive) return;
            Log.W("switch -> home");
            _homeActive = true;
            foreach (Session o in _sessions)
            {
                if (o.Host.Visibility != Visibility.Hidden) o.Host.Visibility = Visibility.Hidden;
                if (o.DeadOverlay != null && o.DeadOverlay.Visibility != Visibility.Hidden)
                    o.DeadOverlay.Visibility = Visibility.Hidden;
            }
            StyleTabs(null);
            UpdatePageVisibility();
            EnsureTabVisible(_homeTab);
            // landing on home starts a fresh probe round at once (the tails
            // kept their last result while a session tab was up)
            TickHomeLatency(true);
        }

        // one styling pass over every button in the strip, home included:
        // the active entry (a session, or home with active == null) is bold
        // accent, the rest white. Writes only what changed (flicker rule,
        // knowledge note §九-13).
        private void StyleTabs(Session active)
        {
            foreach (object b in _tabStrip.Children)
            {
                var bt = b as Button;
                if (bt == null) continue;
                bool on = active == null ? bt == _homeTab : bt == active.TabButton;
                FontWeight fw = on ? FontWeights.Bold : FontWeights.Normal;
                Brush back = on ? Accent : Brushes.White;
                Brush fore = on ? Brushes.White : Brushes.Black;
                if (bt.FontWeight != fw) bt.FontWeight = fw;
                if (!ReferenceEquals(bt.Background, back)) bt.Background = back;
                if (!ReferenceEquals(bt.Foreground, fore)) bt.Foreground = fore;
            }
            // the latency tail is a shade lighter than the name on either
            // background: grey on white, translucent white on the accent tab
            foreach (Session o in _sessions)
            {
                if (o.TabLatencyText == null) continue;
                Brush dim = active != null && o == active ? TabLatencyOnAccent : Theme.InkDim;
                if (!ReferenceEquals(o.TabLatencyText.Foreground, dim)) o.TabLatencyText.Foreground = dim;
            }
        }
        private static readonly Brush TabLatencyOnAccent = new SolidColorBrush(Color.FromArgb(0xB8, 0xff, 0xff, 0xff));

        // Everything the connection needs is configured BEFORE Connect (v1's
        // order), shared by first connect and manual reconnect.
        private void ConfigureAndConnect(Session s)
        {
            if (s.ConnectStarted) return;
            s.ConnectStarted = true;
            try
            {
                dynamic ocx = s.Ax.RawOcx;
                if (s.Hooks.Count == 0) HookEvents(s);   // a reconnect re-enters here; the COM events must not double-register
                ocx.Server = s.Server;
                if (s.UserName.Length > 0) ocx.UserName = s.UserName;
                if (s.Domain.Length > 0) ocx.Domain = s.Domain;

                // Log the raw defaults before we touch them (evidence trail).
                Log.W(string.Format("defaults '{0}': KeyboardHookMode={1} EnableCredSspSupport={2} AuthenticationLevel={3} RedirectClipboard={4} RedirectPrinters={5} MaxReconnectAttempts={6}",
                    s.Server,
                    SafeGet(delegate { return (object)ocx.SecuredSettings.KeyboardHookMode; }),
                    SafeGet(delegate { return (object)ocx.AdvancedSettings2.EnableCredSspSupport; }),
                    SafeGet(delegate { return (object)ocx.AdvancedSettings2.AuthenticationLevel; }),
                    SafeGet(delegate { return (object)ocx.AdvancedSettings2.RedirectClipboard; }),
                    SafeGet(delegate { return (object)ocx.AdvancedSettings2.RedirectPrinters; }),
                    SafeGet(delegate { return (object)ocx.AdvancedSettings2.MaxReconnectAttempts; })));

                // v1 negotiates the desktop at the window/fullscreen size; M2
                // ports that negotiation — for M1 the visible control size is
                // the truth (it is the tab-sized window at this stage).
                TrySet(delegate { ocx.DesktopWidth = Math.Max(800, s.Ax.Width); }, "DesktopWidth");
                TrySet(delegate { ocx.DesktopHeight = Math.Max(600, s.Ax.Height); }, "DesktopHeight");
                TrySet(delegate { ocx.ColorDepth = s.Config.ColorDepth; }, "ColorDepth");
                TrySet(delegate { ocx.AdvancedSettings2.SmartSizing = true; }, "SmartSizing");
                TrySet(delegate { ocx.AdvancedSettings2.RDPPort = s.Config.Port; }, "RDPPort");
                // Without CredSspSupport an NLA-only server rejects the
                // connection with reason 2825 (v1, measured 2026-12-11).
                TrySet(delegate { ocx.AdvancedSettings2.EnableCredSspSupport = true; }, "EnableCredSspSupport");
                // built-in auto-reconnect on dropped links (v2 0.6.25): 20 is
                // mstsc's own value. Transient blips self-heal with no UI; a
                // final death lands on the lost-connection panel.
                TrySet(delegate { ocx.AdvancedSettings2.MaxReconnectAttempts = 20; }, "MaxReconnectAttempts=20");
                // Server certificate policy (v1, decided 2026-12-17): accept
                // silently — 0 = no server authentication, 2 = mstsc's warn
                // prompt, rejected because the bare control does not persist
                // accepted fingerprints (would prompt every connect).
                TrySet(delegate { ocx.AdvancedSettings2.AuthenticationLevel = 0; }, "AuthenticationLevel=0");
                // Win key / Win+R forward to the remote (v1, measured
                // 2026-12-11; default mode 2 keeps them local).
                TrySet(delegate { ocx.SecuredSettings.KeyboardHookMode = 1; }, "KeyboardHookMode=1");
                // Redirect flags are per-server config (Advanced section, M2).
                // Raw OCX defaults, measured 2026-12-17 via COM: RedirectDrives
                // =False, RedirectClipboard=True, RedirectPrinters=False.
                TrySet(delegate { ocx.AdvancedSettings2.RedirectDrives = s.Config.RedirectDrives; }, "RedirectDrives");
                TrySet(delegate { ocx.AdvancedSettings2.RedirectClipboard = s.Config.RedirectClipboard; }, "RedirectClipboard");
                TrySet(delegate { ocx.AdvancedSettings2.RedirectPrinters = s.Config.RedirectPrinters; }, "RedirectPrinters");
                if (s.Password.Length > 0)
                    TrySet(delegate { ocx.AdvancedSettings2.ClearTextPassword = s.Password; }, "ClearTextPassword");

                Log.W(string.Format("cfg '{0}': server={1} user='{2}' desk={3}x{4} depth={5} port={6}",
                    s.Server, SafeGet(delegate { return (object)ocx.Server; }),
                    SafeGet(delegate { return (object)ocx.UserName; }),
                    SafeGet(delegate { return (int)ocx.DesktopWidth; }),
                    SafeGet(delegate { return (int)ocx.DesktopHeight; }),
                    SafeGet(delegate { return (int)ocx.ColorDepth; }),
                    SafeGet(delegate { return (int)ocx.AdvancedSettings2.RDPPort; })));

                // the connecting panel only covers attempts that carry a
                // password (v2 0.6.26): a session without one may need the
                // control's own logon prompt, and the panel must never hide it
                if (s.Password.Length > 0) EnterConnecting(s);
                ocx.Connect();
                Log.W(s.Name + " Connect() returned; Connected=" + SafeConnected(ocx));
            }
            catch (Exception ex)
            {
                FailConnect(s, ex.Message);
                MessageBox.Show(this, ex.Message, "connect failed");
            }
        }

        // v2 0.6.30: a synchronous Connect() failure (COM E_FAIL from a
        // control wedged by an earlier drop, measured 2026-12-23) used to
        // leave the connecting panel spinning forever — nothing else resolves
        // that state, the bail timer arms only at OnConnected. MarkDead's
        // wasConnecting path replaces the spinner with the dead panel in the
        // same breath and carries the reason text.
        private void FailConnect(Session s, string message)
        {
            Log.W(s.Name + " connect FAILED: " + message);
            string reason = message.Length > 90 ? message.Substring(0, 90) : message;
            MarkDead(s, "connect failed: " + reason);
        }

        // Connection-state events (verbatim port from v1's HookEvents; the
        // disconnect MessageBox becomes a log line in M1).
        private void HookEvents(Session s)
        {
            Action<string> plain = delegate(string m) { Log.W(s.Name + " event " + m); };
            Action<string, int> code = delegate(string evt, int c)
            {
                Log.W(s.Name + " event " + evt + " code=" + c);
                s.LastError = evt + " " + c;
            };
            Hook(s, DispidOnConnecting, new Action(delegate { plain("OnConnecting"); }));
            Hook(s, DispidOnConnected, new Action(delegate
            {
                plain("OnConnected");
                if (s.Connecting) MarkAuthenticating(s);
                RecoverSession(s);
            }));
            Hook(s, DispidOnLoginComplete, new Action(delegate
            {
                plain("OnLoginComplete");
                s.LastError = null;
                s.LoggedIn = true;
                // start-page history; credman-backed servers drop the legacy
                // DPAPI column (v1 semantic)
                HistoryStore.Touch(s.Server, s.UserName,
                    s.SavePassword && !s.ClearDpapiOnLogin ? s.Password : null,
                    s.Config.Serialize());
                ScheduleRemoteSizeUpdate(s, 1000);
                ResolveConnecting(s);   // logon done: the desktop is about to paint, the panel stands down
            }));
            Hook(s, DispidOnDisconnected, new Action<int>(delegate(int reason)
            {
                int ext = -1;
                string desc = "";
                try { ext = (int)((dynamic)s.Ax.RawOcx).ExtendedDisconnectReason; } catch { }
                try { desc = (string)((dynamic)s.Ax.RawOcx).GetErrorDescription(reason, ext); } catch { }
                Log.W(s.Name + " event OnDisconnected reason=" + reason + " extended=" + ext + " desc='" + desc + "'");
                // v2 0.6.30: with no attempt in flight and nothing dead, a
                // disconnect is idle noise — e.g. the control's own teardown
                // from the pre-connect Disconnect reset, arriving in the
                // window between a death and its Reconnect click. Ignoring it
                // keeps the panel state the user is looking at.
                if (!s.Connecting && !s.Dead && !s.ConnectStarted)
                {
                    Log.W(s.Name + " idle disconnect noise, ignored");
                    return;
                }
                s.LastError = "error " + reason + ": " + desc;
                s.LoggedIn = false;
                MarkDead(s, s.LastError);
            }));
            Hook(s, DispidOnFatalError, new Action<int>(delegate(int c) { code("OnFatalError", c); }));
            Hook(s, DispidOnWarning, new Action<int>(delegate(int c) { code("OnWarning", c); }));
            Hook(s, DispidOnLogonError, new Action<int>(delegate(int c) { code("OnLogonError", c); }));
            Hook(s, DispidOnAuthWarningDisplayed, new Action(delegate { plain("OnAuthenticationWarningDisplayed"); }));
            Hook(s, DispidOnAuthWarningDismissed, new Action(delegate { plain("OnAuthenticationWarningDismissed"); }));
            Hook(s, DispidOnAutoReconnected, new Action(delegate
            {
                plain("OnAutoReconnected");
                RecoverSession(s);
            }));
            Log.W(s.Name + " events hooked: " + s.Hooks.Count);
        }

        private static void Hook(Session s, int dispid, Delegate d)
        {
            try
            {
                // Combine returns void; Remove() needs the very same delegate.
                System.Runtime.InteropServices.ComEventsHelper.Combine(s.Ax.RawOcx, EventsIid, dispid, d);
                s.Hooks.Add(new KeyValuePair<int, Delegate>(dispid, d));
            }
            catch (Exception ex)
            {
                Log.W("hook dispid " + dispid + " failed: " + ex.Message);
            }
        }

        private static void TrySet(Action a, string name)
        {
            try { a(); }
            catch (Exception ex) { Log.W("set " + name + " failed: " + ex.Message); }
        }

        private static string SafeGet(Func<object> f)
        {
            try { object v = f(); return v == null ? "?" : v.ToString(); }
            catch { return "?"; }
        }

        private static int SafeConnected(dynamic ocx)
        {
            try { return (int)ocx.Connected; }
            catch { return -1; }
        }

        private static void ScheduleRemoteSizeUpdate(Session s, int delayMs)
        {
            if (s.ResizeTimer == null) return;
            s.ResizeTimer.Interval = delayMs;
            s.ResizeTimer.Stop();
            s.ResizeTimer.Start();
        }

        // The remote session keeps the resolution it had at Connect() time;
        // ask the server to resize when our surface changes (v1 verbatim,
        // control references swapped).
        private static void UpdateRemoteSize(Session s)
        {
            try
            {
                dynamic ocx = s.Ax.RawOcx;
                if (!s.LoggedIn || (int)ocx.Connected != 1) return;
                int lw = s.Ax.ClientSize.Width, lh = s.Ax.ClientSize.Height;
                if (lw <= 0 || lh <= 0) return;
                int scale = (int)Math.Round(s.Ax.DeviceDpi * 100.0 / 96.0);

                // Nothing to do when the session already has this size and scale.
                if (scale == s.SessionScale && lw == s.SessionW && lh == s.SessionH) return;

                int pw = lw * scale / 100, ph = lh * scale / 100;
                ocx.UpdateSessionDisplaySettings(lw, lh, pw, ph, 0, scale, scale);
                s.ResizeRetries = 0;
                s.SessionW = lw;
                s.SessionH = lh;
                s.SessionScale = scale;
                var scr = WinForms.Screen.FromControl(s.Ax);
                Log.W(string.Format("{0}: session resized to {1}x{2} (dpi scale {3}%, control dpi {4}, monitor {5} {6}x{7})",
                    s.Name, lw, lh, scale, s.Ax.DeviceDpi, scr.DeviceName, scr.Bounds.Width, scr.Bounds.Height));
            }
            catch (Exception ex)
            {
                int hr = ex.HResult;
                for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                    hr = inner.HResult;

                // 0x8000FFFF E_UNEXPECTED: the session is not ready for a
                // resize yet — retry a few times (v1 semantic).
                if (hr == unchecked((int)0x8000FFFF) && s.ResizeRetries < 5)
                {
                    s.ResizeRetries++;
                    ScheduleRemoteSizeUpdate(s, 1000);
                    return;
                }
                s.ResizeRetries = 0;
                Log.W(s.Name + ": UpdateSessionDisplaySettings failed: " + ex.Message);
            }
        }

        // home has no fullscreen meaning: fullscreen lands on the most recent
        // session (user-confirmed default, 2026-12-21); with no session open
        // the surface stays the black backdrop it has always been
        private void LeaveHomeForFullscreen()
        {
            if (_homeActive && _sessions.Count > 0) ShowSession(_sessions[_sessions.Count - 1]);
        }

        // the bar's ✕ (v2 0.6.29): close the session on screen; with none —
        // an empty fullscreen after the last tab closed — leave fullscreen
        // instead of doing nothing (reported 2026-12-23: zero sessions, the
        // ✕ was a silent no-op because CloseSession(null) returns)
        private void CloseActiveOrLeaveFullscreen()
        {
            Session t = VisibleSession();
            if (t != null) { CloseSession(t); return; }
            if (_fullscreen) ToggleFullscreen();
        }

        private void ToggleFullscreen()
        {
            _fullscreen = !_fullscreen;
            if (_fullscreen)
            {
                LeaveHomeForFullscreen();
                _prevStyle = WindowStyle;
                _prevResize = ResizeMode;
                _prevLeft = Left; _prevTop = Top; _prevWidth = Width; _prevHeight = Height;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                // real fullscreen: hide ALL shell chrome (UpdateShellState
                // gates it on _fullscreen) — the RDP surface is the screen
                UpdateShellState();
                // span the WHOLE monitor, local taskbar included — a maximized
                // borderless window only covers the work area (§九-4). Native
                // physical-pixel bounds + TOPMOST in one call, immune to any
                // WPF DIP rounding on mixed-DPI screens.
                var interop = new System.Windows.Interop.WindowInteropHelper(this);
                var scr = WinForms.Screen.FromHandle(interop.Handle);
                var src = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
                double m = src == null ? 1.0 : src.CompositionTarget.TransformToDevice.M11;
                Left = scr.Bounds.Left / m;
                Top = scr.Bounds.Top / m;
                Width = scr.Bounds.Width / m;
                Height = scr.Bounds.Height / m;
                SetWindowPos(interop.Handle, HwndTopmostNative,
                    scr.Bounds.Left, scr.Bounds.Top, scr.Bounds.Width, scr.Bounds.Height, 0);
                // hold the local taskbar down while we own the foreground —
                // the Activated/Deactivated handlers gate it afterwards
                Topmost = true;
                Log.W("fullscreen ON: monitor " + scr.DeviceName + " " + scr.Bounds.Width + "x" + scr.Bounds.Height + " dpiXf=" + m.ToString("F2"));
                _bar = new ConnectionBarWindow(scr.Bounds);
                _bar.ExitFullscreenRequested = delegate { if (_fullscreen) ToggleFullscreen(); };
                _bar.MinimizeRequested = delegate { WindowState = WindowState.Minimized; };
                _bar.MainActive = delegate { return IsActive; };
                _bar.MainVisible = delegate { return IsVisible && WindowState != WindowState.Minimized; };
                _bar.SwitchRequested = delegate(string srv)
                {
                    Session t = FindOpenSessionByServer(srv);
                    if (t == null) return;
                    if (IsShown(t)) return;   // already on screen: nothing to do
                    ShowSession(t);
                    Activate();
                    // Activate() raises the fullscreen window over the bar —
                    // put the bar back on top now, not on the next ticker tick
                    if (_bar != null) _bar.RaiseAboveSession();
                };
                _bar.CloseSessionRequested = delegate(string srv)
                {
                    Session t = FindOpenSessionByServer(srv);
                    if (t != null) CloseSession(t);
                };
                _bar.NewSessionRequested = delegate { OpenConnect(); };
                _bar.CloseActiveRequested = CloseActiveOrLeaveFullscreen;
                RefreshBar();
                _bar.PlaceAt(scr.Bounds, m);
                _bar.Show();
                Activate();   // hand the foreground back: bar.Show() steals it...
                _bar.SetNativeTop(true);   // ...then raise the bar above the session again
            }
            else
            {
                WindowStyle = _prevStyle;
                ResizeMode = _prevResize;
                Left = _prevLeft; Top = _prevTop; Width = _prevWidth; Height = _prevHeight;
                Topmost = false;
                UpdateShellState();
                if (_bar != null) { _bar.Close(); _bar = null; }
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
            var app = new Application();
            // last-ditch net: a stray tick must not take the whole shell
            // down — log it and keep running
            app.DispatcherUnhandledException += delegate(object s2, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e2)
            {
                Log.W("dispatcher unhandled: " + e2.Exception);
                e2.Handled = true;
            };
            // v2 0.6.31: the same net for the WinForms side. An exception
            // inside a hosted control's callback (AxRdpClient teardown at
            // close, measured 2026-12-23: a reason=1-dead control destroyed
            // its own window, so the host disposal path's handle request
            // threw NotSupportedException) bypasses the dispatcher handler
            // and pops the WinForms crash dialog instead. Log it, keep
            // running — never show the dialog.
            WinForms.Application.ThreadException += delegate(object s2, System.Threading.ThreadExceptionEventArgs e2)
            {
                Log.W("winforms thread exception: " + e2.Exception);
            };
            var w = new MainWindow();
            app.Run(w);
        }
    }
}
