using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RdpTabsV2
{
    // Headless layout check for the windowed header row (v2\tests\check.ps1 builds
    // and runs it; it is not part of the product build). It builds the real
    // MainWindow off-screen, drives it through reflection and asserts on measured
    // layout, so an overflow or click/close regression shows up without a person.
    // Nothing appears on screen: the window is placed far off-screen with no
    // taskbar button, and the tray icon is hidden right after construction.
    // Exit code 0 = every assertion passed. C# 5 only: the in-box csc compiles it.
    internal static class HeaderCheck
    {
        static int _failed;
        static readonly Color AccentColor = (Color)ColorConverter.ConvertFromString("#0F6CBD");

        static string R(double d) { return d.ToString("0.##", CultureInfo.InvariantCulture); }

        static void Assert(bool ok, string what)
        {
            Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what);
            if (!ok) _failed++;
        }

        static void Section(string name, Action body)
        {
            Console.WriteLine("-- " + name);
            try { body(); }
            catch (Exception ex)
            {
                Assert(false, "threw " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        static object Field(object o, string name)
        {
            FieldInfo f = o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (f == null) throw new MissingFieldException(o.GetType().Name, name);
            return f.GetValue(o);
        }

        static void SetField(object o, string name, object value)
        {
            FieldInfo f = o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (f == null) throw new MissingFieldException(o.GetType().Name, name);
            f.SetValue(o, value);
        }

        static object Call(object o, string name, params object[] args)
        {
            MethodInfo m = null;
            foreach (MethodInfo c in o.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic))
            {
                if (c.Name != name) continue;
                ParameterInfo[] p = c.GetParameters();
                if (p.Length != args.Length) continue;
                bool ok = true;
                for (int i = 0; i < p.Length; i++)
                {
                    if (args[i] == null) { if (p[i].ParameterType.IsValueType) ok = false; }
                    else if (!p[i].ParameterType.IsAssignableFrom(args[i].GetType())) ok = false;
                    if (!ok) break;
                }
                if (ok) { m = c; break; }
            }
            if (m == null) throw new MissingMethodException(o.GetType().Name, name);
            try { return m.Invoke(o, args); }
            catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
        }

        static T Find<T>(DependencyObject d) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                DependencyObject c = VisualTreeHelper.GetChild(d, i);
                T t = c as T;
                if (t != null) return t;
                T deep = Find<T>(c);
                if (deep != null) return deep;
            }
            return null;
        }

        static Border ByToolTip(DependencyObject d, string text)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                DependencyObject c = VisualTreeHelper.GetChild(d, i);
                FrameworkElement fe = c as FrameworkElement;
                Border b = c as Border;
                if (b != null && fe != null && (fe.ToolTip as string) == text) return b;
                Border deep = ByToolTip(c, text);
                if (deep != null) return deep;
            }
            return null;
        }

        static Rect RectIn(FrameworkElement e, Visual ancestor)
        {
            return e.TransformToAncestor(ancestor).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));
        }

        static bool Inside(ScrollViewer scroll, FrameworkElement tab)
        {
            if (tab == null) return false;
            Rect r = RectIn(tab, scroll);
            return r.Left >= -0.01 && r.Right <= scroll.ActualWidth + 0.01;
        }

        static bool ValidTail(string text)
        {
            return text == "--" || (text != null && text.EndsWith("ms"));
        }

        static bool IsAccent(Button tab)
        {
            SolidColorBrush br = tab.Background as SolidColorBrush;
            return br != null && br.Color == AccentColor;
        }

        static TextBlock CloseGlyph(Button tab)
        {
            Panel p = tab.Content as Panel;
            if (p == null) return null;
            foreach (UIElement c in p.Children)
            {
                TextBlock t = c as TextBlock;
                if (t != null && t.FontSize == 10) return t;
            }
            return null;
        }

        // run what EnsureTabVisible queued for after the next layout pass
        static void Pump(Dispatcher d)
        {
            d.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate { }));
        }

        // the log file appends across check runs; read only from an offset
        static string ReadLogFrom(string path, long offset)
        {
            using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
            {
                fs.Seek(offset, System.IO.SeekOrigin.Begin);
                using (var r = new System.IO.StreamReader(fs))
                    return r.ReadToEnd();
            }
        }

        static Session Fake(string server)
        {
            return new Session { Name = server, Server = server, Host = new System.Windows.Forms.Integration.WindowsFormsHost() };
        }

        static void Wheel(ScrollViewer scroll, int delta)
        {
            scroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        }

        [STAThread]
        static int Main()
        {
            try { return Run(); }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR " + ex);
                return 2;
            }
        }

        static int Run()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            // fixture for section 9: one saved entry (server, user, ticks), no
            // password/config columns — the exact shape HistoryStore writes
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "history.txt"),
                "check-latency.host\tuser\t" + DateTime.Now.Ticks);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var w = new MainWindow { Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false, Width = 600, Height = 300 };
            var tray = (System.Windows.Forms.NotifyIcon)Field(w, "_tray");
            tray.Visible = false;
            w.Show();
            w.UpdateLayout();

            var root = (DockPanel)w.Content;
            Border head = null;
            int topRows = 0, bottomRows = 0;
            foreach (UIElement c in root.Children)
            {
                Dock d = DockPanel.GetDock(c);
                if (d == Dock.Top) { topRows++; if (head == null && c is Border) head = (Border)c; }
                if (d == Dock.Bottom) bottomRows++;
            }
            Console.WriteLine("window " + R(root.ActualWidth) + " x " + R(root.ActualHeight) + " DIP");

            Border plus = null, fs = null;
            Button home = null;
            Rect rp = Rect.Empty, rf = Rect.Empty;

            Section("1 one header row, no status bar", delegate
            {
                Assert(head != null, "header row exists");
                Assert(topRows == 1, "exactly one row above the session (actual " + topRows + ")");
                Assert(bottomRows == 0, "no status bar below the session (actual " + bottomRows + ")");
                FrameworkElement fill = (FrameworkElement)root.Children[root.Children.Count - 1];
                Assert(Math.Abs(RectIn(fill, root).Bottom - root.ActualHeight) < 0.01, "session area reaches the bottom of the window");
                Assert(head != null && head.ActualHeight >= 36.99 && head.ActualHeight <= 37.01, "header row is 37 DIP tall including the hairline (actual " + (head == null ? "-1" : R(head.ActualHeight)) + ")");
            });

            Section("2 the two actions, pinned right", delegate
            {
                plus = ByToolTip(root, "New session");
                fs = ByToolTip(root, "Toggle fullscreen");
                Assert(plus != null && fs != null, "the two header actions exist (+ / fullscreen)");
                if (plus == null || fs == null) return;
                rp = RectIn(plus, root);
                rf = RectIn(fs, root);
                Assert(rp.Width > 0 && Math.Abs(rf.Right - (root.ActualWidth - 8)) < 0.6, "fullscreen button ends 8 DIP from the right edge (gap " + R(root.ActualWidth - rf.Right) + ")");
                Assert(Math.Abs(rf.Left - rp.Right - 4) < 0.6, "4 DIP between the two buttons (actual " + R(rf.Left - rp.Right) + ")");
                Assert(rp.Width <= 30.01 && rp.Height <= 26.01 && rf.Width <= 30.01 && rf.Height <= 26.01,
                    "buttons are 30 x 26 (actual " + R(rp.Width) + " x " + R(rp.Height) + ", " + R(rf.Width) + " x " + R(rf.Height) + ")");
                Assert(head != null && rp.Top >= 0 && rf.Bottom <= head.ActualHeight, "buttons sit inside the row");
                Assert(Math.Abs(RectIn(plus, root).Left - (root.ActualWidth - 8 - 30 - 4 - 30)) < 0.6, "+ sits 4 left of the fullscreen button");
            });

            StackPanel strip = (StackPanel)Field(w, "_tabStrip");

            Section("3 the fixed home tab", delegate
            {
                home = (Button)Field(w, "_homeTab");
                Assert(home != null, "the home tab exists");
                if (home == null) return;
                Assert(strip.Children.Count == 1 && strip.Children[0] == home, "home is the strip's first and only entry before sessions");
                Assert(home.Content as string == "Home", "the home tab reads Home; string content means no close glyph");
                Assert((home.ToolTip as string) == "Recent connections", "the home tooltip names what it shows");
                Assert(IsAccent(home), "home is the selected tab at startup");
                FrameworkElement start = (FrameworkElement)Field(w, "_startPage");
                FrameworkElement surface = (FrameworkElement)Field(w, "_surface");
                Assert(start.Visibility == Visibility.Visible && surface.Visibility == Visibility.Collapsed, "the start page is up under home");
                Assert(head.Visibility == Visibility.Visible, "the header row is up");
            });

            List<Session> tabs = new List<Session>();
            ScrollViewer scroll = null;

            Section("4 overflow: scroll, keep the active tab in view", delegate
            {
                for (int i = 1; i <= 12; i++) { Session s = Fake("10.0.0." + i); tabs.Add(s); Call(w, "AddTab", s); }
                w.UpdateLayout(); Pump(w.Dispatcher); w.UpdateLayout();
                Assert(strip.Children.Count == 13, "12 tabs added after home (strip has " + strip.Children.Count + ")");
                scroll = Find<ScrollViewer>(root);
                Assert(scroll != null, "tab strip sits inside a ScrollViewer");
                if (scroll == null) return;
                Console.WriteLine("      viewport " + R(scroll.ActualWidth) + " DIP, scrollable " + R(scroll.ScrollableWidth) + " DIP");
                Assert(scroll.ScrollableWidth > 0, "12 tabs overflow a 600 DIP window");
                Assert(scroll.HorizontalOffset == 0, "the strip starts at the left");
                Rect homeRect = RectIn(home, root);
                Assert(Math.Abs(homeRect.Left - 12) < 0.01, "the home tab starts 12 DIP from the left edge (actual " + R(homeRect.Left) + ")");
                // the text line is 15.96 DIP, so the tab measures 23.96, not a round 24
                Assert(Math.Abs(homeRect.Top - 6) < 0.1 && Math.Abs(homeRect.Height - 24) < 0.1, "the home tab is 24 DIP tall and centred in the row (top " + R(homeRect.Top) + ", height " + R(homeRect.Height) + ")");
                Assert(plus != null && RectIn(plus, root) == rp, "the buttons did not move when the tabs overflowed");
                Assert(plus != null && RectIn(scroll, root).Right <= RectIn(plus, root).Left + 0.01, "the tab viewport stops before the buttons");
                Assert(!Inside(scroll, tabs[11].TabButton), "the last tab is out of view before scrolling");
                Call(w, "EnsureTabVisible", tabs[11]); Pump(w.Dispatcher); w.UpdateLayout();
                Assert(Inside(scroll, tabs[11].TabButton), "EnsureTabVisible brings the last tab into view (offset " + R(scroll.HorizontalOffset) + ")");
                Assert(scroll.HorizontalOffset > 0, "the offset moved right");

                double before = scroll.HorizontalOffset;
                Wheel(scroll, 120);
                w.UpdateLayout();
                Assert(scroll.HorizontalOffset < before, "wheel up scrolls the tabs left (" + R(before) + " -> " + R(scroll.HorizontalOffset) + ")");
                before = scroll.HorizontalOffset;
                Wheel(scroll, -120);
                w.UpdateLayout();
                Assert(scroll.HorizontalOffset > before, "wheel down scrolls the tabs right (" + R(before) + " -> " + R(scroll.HorizontalOffset) + ")");
                // the wheel must not carry past either end
                Wheel(scroll, 100000);
                w.UpdateLayout();
                Assert(scroll.HorizontalOffset == 0, "wheel up stops at the left end (offset " + R(scroll.HorizontalOffset) + ")");
                Wheel(scroll, -100000);
                w.UpdateLayout();
                Assert(Math.Abs(scroll.HorizontalOffset - scroll.ScrollableWidth) < 0.01, "wheel down stops at the right end (offset " + R(scroll.HorizontalOffset) + ")");
                if (plus != null)
                {
                    Rect rp3 = RectIn(plus, root);
                    Assert(rp3 == rp, "the buttons did not move while scrolling");
                }

                Call(w, "EnsureTabVisible", tabs[0]); Pump(w.Dispatcher); w.UpdateLayout();
                Assert(scroll.HorizontalOffset == 0, "scrolling back to the first session tab re-anchors home at offset 0 (offset " + R(scroll.HorizontalOffset) + ")");
                Assert(Inside(scroll, tabs[0].TabButton) && Inside(scroll, home), "the first session tab and home are both in view");
            });

            Section("5 a narrower window keeps the active tab in view", delegate
            {
                if (scroll == null) return;
                List<Session> sessions = (List<Session>)Field(w, "_sessions");
                Call(w, "EnsureTabVisible", tabs[11]); Pump(w.Dispatcher); w.UpdateLayout();
                sessions.Add(tabs[11]);   // VisibleSession() reads this list
                try
                {
                    double o1 = scroll.HorizontalOffset;
                    w.Width = 420; w.UpdateLayout(); Pump(w.Dispatcher); w.UpdateLayout();
                    Assert(Inside(scroll, tabs[11].TabButton), "narrowing the window keeps the active tab in view (offset " + R(o1) + " -> " + R(scroll.HorizontalOffset) + ")");
                    w.Width = 600; w.UpdateLayout(); Pump(w.Dispatcher); w.UpdateLayout();
                }
                finally { sessions.Remove(tabs[11]); }
            });

            Session longS = null;

            Section("6 long host name", delegate
            {
                longS = Fake(new string('w', 150) + ".example.internal");
                Call(w, "AddTab", longS); w.UpdateLayout();
                Assert(longS.TabButton.ActualWidth <= 240.01, "a long host name caps its tab at 240 DIP (actual " + R(longS.TabButton.ActualWidth) + ")");
                Assert(longS.TabButton.ActualWidth > 200, "...and the cap is actually reached");
                Assert((longS.TabButton.ToolTip as string) == longS.Server, "tab tooltip carries the full name");
            });

            Section("7 tab click / close still behave", delegate
            {
                Session a = Fake("click-a"), b = Fake("click-b");
                List<Session> sessions7 = (List<Session>)Field(w, "_sessions");
                sessions7.Add(a); sessions7.Add(b);   // real sessions live here (AddSession); the close flow reads it
                Call(w, "AddTab", a); Call(w, "AddTab", b); w.UpdateLayout();
                a.TabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, a.TabButton));
                Assert(IsAccent(a.TabButton) && !IsAccent(b.TabButton), "plain click switches to the tab");
                b.TabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, b.TabButton));
                Assert(IsAccent(b.TabButton) && !IsAccent(a.TabButton) && strip.Children.Contains(b.TabButton), "plain click on another tab keeps it");
                TextBlock x = CloseGlyph(b.TabButton);
                Assert(x != null, "tab has a close glyph");
                if (x == null) return;
                x.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                b.TabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, b.TabButton));
                Assert(!strip.Children.Contains(b.TabButton), "press on x + click closes the tab");
                Assert(strip.Children.Contains(a.TabButton), "...and only that tab");
                Assert(!IsAccent(home), "the home tab yields the highlight to a session");
                home.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, home));
                w.UpdateLayout();
                Assert(IsAccent(home) && !IsAccent(a.TabButton), "clicking home takes the highlight back");
                Call(w, "CloseSession", a);
                Assert(!strip.Children.Contains(a.TabButton), "closing the last session removes its tab");
                Assert(IsAccent(home), "closing the last session lands on home");
                FrameworkElement start7 = (FrameworkElement)Field(w, "_startPage");
                Assert(start7.Visibility == Visibility.Visible, "...and the start page is back");
            });

            Section("8 fullscreen gating, home landing, log mirror", delegate
            {
                Assert(head != null, "header row exists");
                if (head == null) return;
                // fullscreen landing: home yields to the most recent session
                List<Session> sessions = (List<Session>)Field(w, "_sessions");
                Session land = Fake("fs-land");
                Call(w, "AddTab", land);
                sessions.Add(land);
                SetField(w, "_homeActive", true);
                Call(w, "LeaveHomeForFullscreen");
                Assert(land.Host.Visibility == Visibility.Visible, "entering fullscreen from home lands on the most recent session");
                Assert(!IsAccent(home) && IsAccent(land.TabButton), "...and the highlight moved with it");
                SetField(w, "_homeActive", true); Call(w, "UpdateShellState");   // back to home for the gating checks
                SetField(w, "_fullscreen", true); Call(w, "UpdateShellState");
                Assert(head.Visibility == Visibility.Collapsed, "fullscreen: header row hidden");
                FrameworkElement start8 = (FrameworkElement)Field(w, "_startPage");
                FrameworkElement surface8 = (FrameworkElement)Field(w, "_surface");
                Assert(start8.Visibility == Visibility.Collapsed && surface8.Visibility == Visibility.Visible, "fullscreen: the start page is down, the surface is up");
                // switching sessions in fullscreen still reaches EnsureTabVisible
                Call(w, "EnsureTabVisible", longS); Pump(w.Dispatcher); w.UpdateLayout();
                Assert(true, "EnsureTabVisible on the collapsed header is harmless");
                SetField(w, "_fullscreen", false); Call(w, "UpdateShellState");
                Assert(head.Visibility == Visibility.Visible, "windowed again: header row back");
                Assert(start8.Visibility == Visibility.Visible, "windowed again: home still selected, the start page is back");
                sessions.Remove(land);
                strip.Children.Remove(land.TabButton);
                Assert(typeof(Log).GetField("Sink", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) == null, "no log mirror hook left in Log");
            });

            Section("9 start page latency tails", delegate
            {
                FrameworkElement start9 = (FrameworkElement)Field(w, "_startPage");
                StackPanel rows = (StackPanel)Field(w, "_startRows");
                System.Collections.IDictionary lat = (System.Collections.IDictionary)Field(w, "_homeLatency");
                Assert(start9.Visibility == Visibility.Visible, "the start page is up (home selected)");
                Assert(rows.Children.Count >= 1 && rows.Children[0] is Border,
                    "the fixture entry rendered as a card row (rows " + rows.Children.Count + ")");
                if (rows.Children.Count == 0 || !(rows.Children[0] is Border)) return;
                object hl = lat.Contains("check-latency.host") ? lat["check-latency.host"] : null;
                Assert(hl != null, "the fixture entry registered its probe state");
                if (hl == null) return;
                TextBlock tail = (TextBlock)hl.GetType().GetField("Text").GetValue(hl);
                Assert(tail != null, "the row's tail TextBlock is registered");
                if (tail == null) return;
                // the ctor's catch-up round may already have probed (and the
                // pumps above drained its callback), so at this point the tail
                // is either still hidden (unprobed) or shows a valid value
                Assert(tail.Visibility == Visibility.Collapsed || ValidTail(tail.Text),
                    "the tail is hidden or a valid value (actual \"" + tail.Text + "\")");
                // right column order: [latency][edit][delete][timestamp] — the
                // tail leads and the timestamp closes, Edit/Delete sit between
                Grid g = (Grid)((Border)rows.Children[0]).Child;
                StackPanel rightCol = null;
                foreach (UIElement c in g.Children)
                {
                    StackPanel sp = c as StackPanel;
                    if (sp != null && sp.Orientation == Orientation.Horizontal) { rightCol = sp; break; }
                }
                Assert(rightCol != null, "the row has a horizontal right column");
                if (rightCol == null) return;
                int iLat = rightCol.Children.IndexOf(tail);
                TextBlock stamp = null;
                foreach (UIElement c in rightCol.Children)
                {
                    TextBlock t = c as TextBlock;
                    if (t != null && t != tail && ((t.Text ?? "").Length == 16)) stamp = t;   // "yyyy-MM-dd HH:mm"
                }
                Assert(stamp != null, "the timestamp TextBlock is present");
                int iStamp = stamp == null ? -1 : rightCol.Children.IndexOf(stamp);
                Assert(iLat >= 0 && iStamp > iLat, "the tail sits left of the timestamp (lat " + iLat + ", stamp " + iStamp + ")");
                Assert(tail.Margin.Right == 12, "12 DIP between the tail and the timestamp column");
                // unknown (-1) -> Nms; failed (-2) -> "--"; both patch the same
                // element in place (reference unchanged = no rebuild)
                System.Reflection.FieldInfo msField = hl.GetType().GetField("Ms");
                msField.SetValue(hl, 42);
                Call(w, "ApplyHomeLatencyText", hl);
                Assert(tail.Text == "42ms" && tail.Visibility == Visibility.Visible, "42ms renders after injecting the result");
                msField.SetValue(hl, 0);
                Call(w, "ApplyHomeLatencyText", hl);
                Assert(tail.Text == "<1ms", "sub-millisecond reads <1ms");
                msField.SetValue(hl, -2);
                Call(w, "ApplyHomeLatencyText", hl);
                Assert(tail.Text == "--" && tail.Visibility == Visibility.Visible, "a failed probe reads --");
                msField.SetValue(hl, -1);
                Call(w, "ApplyHomeLatencyText", hl);
                Assert(tail.Visibility == Visibility.Collapsed, "back to unknown hides the tail again");
                Assert(lat.Contains("check-latency.host") && (TextBlock)hl.GetType().GetField("Text").GetValue(hl) == tail,
                    "the tail element was patched in place, never rebuilt (same reference)");
                // a rebuilt row re-adopts the tail and shows the result it had
                Call(w, "RefreshStartPage");
                hl = lat["check-latency.host"];
                TextBlock tail2 = (TextBlock)hl.GetType().GetField("Text").GetValue(hl);
                Assert(tail2 != null && tail2 != tail, "RefreshStartPage re-registers a fresh tail element");
                msField.SetValue(hl, 7);
                Call(w, "ApplyHomeLatencyText", hl);
                Assert(tail2.Text == "7ms", "the rebuilt row shows the carried-over result");
                // the gating: with home inactive the 10s tick must be a no-op.
                // The rebuild's catch-up round may still be in flight — wait
                // it out before asserting, or its Busy flag reads as a poke
                for (int i = 0; i < 100; i++)
                {
                    bool flying = false;
                    foreach (object v in lat.Values) if ((bool)v.GetType().GetField("Busy").GetValue(v)) flying = true;
                    if (!flying) break;
                    w.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate { }));
                    System.Threading.Thread.Sleep(50);
                }
                SetField(w, "_homeActive", false);
                Call(w, "TickHomeLatency", true);
                bool poked = false;
                foreach (object v in lat.Values) if ((bool)v.GetType().GetField("Busy").GetValue(v)) poked = true;
                Assert(!poked, "TickHomeLatency is a no-op while a session tab is up");
                SetField(w, "_homeActive", true);
                Assert(lat.Count > 0, "probe states survived the gating check");
            });

            Section("10 lost-connection state machine", delegate
            {
                List<Session> sessions10 = (List<Session>)Field(w, "_sessions");
                Panel surface10 = (Panel)Field(w, "_surface");
                // a real AddSession: the overlay, the timer and the tab all
                // come from the production wiring. ConnectStarted is preset so
                // the deferred ConfigureAndConnect returns at once — no COM
                // events, no network attempt inside the check.
                Call(w, "AddSession", "check-dead.host", "user", "pw", "", false, null, false);
                Session d = null;
                foreach (Session q in sessions10) if (q.Server == "check-dead.host") d = q;
                Assert(d != null && d.DeadOverlay != null, "AddSession built the lost-connection overlay");
                if (d == null || d.DeadOverlay == null) return;
                Assert(surface10.Children.Contains(d.DeadOverlay) && d.DeadOverlay.Visibility == Visibility.Hidden,
                    "the overlay sits in the session cell, hidden while alive");
                Assert(d.DeadTimer != null, "the grace timer exists");
                d.ConnectStarted = true;   // Session fields are public: plain assignment, no reflection
                Pump(w.Dispatcher); w.UpdateLayout();

                Call(w, "MarkDead", d, "error 2308: socket closed");
                Assert(d.Dead, "MarkDead flags the session dead");
                Assert(d.DeadReason.Text == "error 2308: socket closed", "the overlay carries the reason line");
                Assert(d.TabLatencyText.Text == "down", "the tab tail reads down");
                SolidColorBrush fg = d.TabLatencyText.Foreground as SolidColorBrush;
                Assert(fg != null && fg.Color == ((SolidColorBrush)Theme.Warn).Color, "the dead tail is amber");
                Assert(d.DeadTimer.Enabled, "MarkDead arms the grace timer");

                Call(w, "OnDeadGraceElapsed", d);
                Assert(d.Host.Visibility == Visibility.Hidden && d.DeadOverlay.Visibility == Visibility.Visible,
                    "the elapsed grace swaps the host for the panel");

                Call(w, "RecoverSession", d);
                Assert(!d.Dead, "recovery clears the dead flag");
                Assert(d.DeadOverlay.Visibility == Visibility.Hidden && d.Host.Visibility == Visibility.Visible,
                    "recovery brings the host back and hides the panel");
                Assert(d.TabLatencyText.ReadLocalValue(TextBlock.ForegroundProperty) == DependencyProperty.UnsetValue,
                    "recovery drops the amber tint");
                Assert(d.TabLatencyText.Visibility == Visibility.Collapsed || ValidTail(d.TabLatencyText.Text),
                    "the tail returns to its latency form (or stays hidden)");

                // switching away and back keeps the panel for a dead session
                Call(w, "MarkDead", d, "error 777: died again");
                Call(w, "OnDeadGraceElapsed", d);
                Assert(d.DeadOverlay.Visibility == Visibility.Visible, "a second death re-arms the panel");
                Call(w, "ShowSession", tabs[0]); w.UpdateLayout();
                Assert(d.DeadOverlay.Visibility == Visibility.Hidden && d.Host.Visibility == Visibility.Hidden,
                    "switching away hides both halves of a dead session");
                Call(w, "ShowSession", d); w.UpdateLayout();
                Assert(d.DeadOverlay.Visibility == Visibility.Visible && d.Host.Visibility == Visibility.Hidden,
                    "returning to a dead tab shows the panel, not the host");

                // PrepareReconnect: state only — no events re-registered, the
                // connect guard re-armed, the live surface steps back in
                int hooksBefore = d.Hooks.Count;
                Call(w, "PrepareReconnect", d);
                Assert(!d.Dead && d.ConnectStarted == false,
                    "PrepareReconnect clears dead and re-arms the connect guard");
                Assert(d.Hooks.Count == hooksBefore, "PrepareReconnect does not re-register COM events");
                Assert(d.DeadOverlay.Visibility == Visibility.Hidden && d.Host.Visibility == Visibility.Visible,
                    "PrepareReconnect steps the live surface back in");

                // closing a dead session: no confirm dialog (live is false),
                // panel and timer go with it
                Call(w, "MarkDead", d, "error 7: closing while dead");
                Call(w, "CloseSession", d);
                Assert(!surface10.Children.Contains(d.Host) && !surface10.Children.Contains(d.DeadOverlay),
                    "closing removes the host and the overlay");
                Assert(!d.DeadTimer.Enabled, "closing stops the grace timer");
                Assert(!sessions10.Contains(d), "the session list no longer holds the closed session");

                // a stale grace tick after close must be a silent no-op
                Call(w, "OnDeadGraceElapsed", d);
                Assert(!surface10.Children.Contains(d.DeadOverlay), "a stale grace tick after close does nothing");
            });

            Section("11 connecting panel", delegate
            {
                List<Session> sessions11 = (List<Session>)Field(w, "_sessions");
                Panel surface11 = (Panel)Field(w, "_surface");
                Call(w, "AddSession", "check-connect.host", "user", "pw", "", false, null, false);
                Session c = null;
                foreach (Session q in sessions11) if (q.Server == "check-connect.host") c = q;
                Assert(c != null && c.ConnectingStack != null, "AddSession built the connecting block");
                if (c == null || c.ConnectingStack == null) return;
                Assert(c.ConnectingStack.Parent == c.DeadOverlay && c.DeadStack.Parent == c.DeadOverlay,
                    "both stacks live in the one overlay");
                Assert(!c.Connecting && c.Host.Visibility == Visibility.Visible,
                    "the skipped attempt leaves the live surface up");
                Assert(c.ConnectingStack.Visibility == Visibility.Hidden && c.DeadStack.Visibility == Visibility.Hidden,
                    "both stacks start hidden");
                c.ConnectStarted = true;
                Pump(w.Dispatcher); w.UpdateLayout();

                Call(w, "EnterConnecting", c);
                Assert(c.Connecting, "EnterConnecting flags the attempt");
                Assert(c.Host.Visibility == Visibility.Hidden && c.DeadOverlay.Visibility == Visibility.Visible,
                    "the connecting panel replaces the host");
                Assert(c.ConnectingStack.Visibility == Visibility.Visible && c.DeadStack.Visibility == Visibility.Hidden,
                    "the connecting stack is the one on duty");
                Assert(c.ConnectingStage.Text == "Connecting to check-connect.host …", "the stage line names the server");
                string t = c.TabLatencyText.Text;
                Assert(t == "..." || t == ".." || t == ".", "the tail shows the connecting dots (actual \"" + t + "\")");

                Call(w, "MarkAuthenticating", c);
                Assert(c.ConnectingStage.Text == "Authenticating …", "the stage line advances to authenticating");
                Assert(c.LogonBailTimer.Enabled, "the logon bail timer is armed");

                Call(w, "ShowSession", tabs[0]); w.UpdateLayout();
                Assert(c.Host.Visibility == Visibility.Hidden && c.DeadOverlay.Visibility == Visibility.Hidden,
                    "switching away hides both halves of a connecting session");
                Call(w, "ShowSession", c); w.UpdateLayout();
                Assert(c.DeadOverlay.Visibility == Visibility.Visible && c.Host.Visibility == Visibility.Hidden,
                    "returning to a connecting tab restores the panel");

                Call(w, "ResolveConnecting", c);
                Assert(!c.Connecting && !c.LogonBailTimer.Enabled, "ResolveConnecting clears the attempt and the bail timer");
                Assert(c.Host.Visibility == Visibility.Visible && c.DeadOverlay.Visibility == Visibility.Hidden,
                    "the live surface is back");

                Call(w, "EnterConnecting", c);
                Call(w, "CancelConnecting", c);
                Assert(!c.Connecting && c.Dead, "cancel flags the session dead");
                Assert(c.DeadReason.Text == "cancelled", "the dead panel carries the cancel reason");
                Assert(c.DeadStack.Visibility == Visibility.Visible && c.ConnectingStack.Visibility == Visibility.Hidden,
                    "the dead stack replaced the spinner at once (no grace)");
                Assert(c.DeadOverlay.Visibility == Visibility.Visible && c.Host.Visibility == Visibility.Hidden,
                    "the panel stays up after cancel");
                Call(w, "RecoverSession", c);

                // 0.6.30: a synchronous connect failure (COM E_FAIL from a
                // wedged control) lands on the dead panel — was: the spinner
                // spun forever, nothing resolved that state
                Call(w, "EnterConnecting", c);
                Call(w, "FailConnect", c, "test E_FAIL from a COM component");
                Assert(!c.Connecting, "a failed connect resolves the connecting state");
                Assert(c.Dead && c.DeadReason.Text == "connect failed: test E_FAIL from a COM component",
                    "the dead panel carries the failure reason");
                Assert(c.DeadStack.Visibility == Visibility.Visible && c.ConnectingStack.Visibility == Visibility.Hidden,
                    "the dead stack replaced the spinner at once (no grace)");
                Assert(c.DeadOverlay.Visibility == Visibility.Visible && c.Host.Visibility == Visibility.Hidden,
                    "the failed attempt lands on the dead panel");
                Call(w, "RecoverSession", c);

                Call(w, "EnterConnecting", c);
                Call(w, "CloseSession", c);
                Assert(!c.Connecting && !c.LogonBailTimer.Enabled, "closing resolves a connecting session (bail timer off)");
                Assert(!surface11.Children.Contains(c.Host) && !surface11.Children.Contains(c.DeadOverlay),
                    "closing removes the host and the overlay");
                Assert(!sessions11.Contains(c), "the session list no longer holds it");
            });

            Section("12 focus nudge on session show", delegate
            {
                List<Session> sessions12 = (List<Session>)Field(w, "_sessions");
                string logPath = System.IO.Path.Combine(dir, "v2.log");
                // the log appends across check runs — count nudges from this
                // run's start offset only
                long mark = new System.IO.FileInfo(logPath).Length;
                Call(w, "AddSession", "check-focus.host", "user", "pw", "", false, null, false);
                Session f = null;
                foreach (Session q in sessions12) if (q.Server == "check-focus.host") f = q;
                Assert(f != null && f.Ax != null, "the focus-nudge session exists with a real control");
                if (f == null || f.Ax == null) return;
                f.ConnectStarted = true;   // no network inside the check
                Pump(w.Dispatcher); w.UpdateLayout();
                string log = ReadLogFrom(logPath, mark);
                string needle = f.Name + " ax repaint nudge";
                int count = log.Split(new[] { needle }, StringSplitOptions.None).Length - 1;
                Assert(count == 1, "AddSession alone nudged the new session (found " + count + ")");
                Call(w, "ShowSession", f); w.UpdateLayout(); Pump(w.Dispatcher);
                log = ReadLogFrom(logPath, mark);
                count = log.Split(new[] { needle }, StringSplitOptions.None).Length - 1;
                Assert(count >= 2, "ShowSession nudges the shown session's control (found " + count + ")");
                Call(w, "ShowSession", tabs[0]); w.UpdateLayout(); Pump(w.Dispatcher);
                Assert(true, "ShowSession on a control-less fake does not throw");
            });

            Section("13 bar close with no sessions", delegate
            {
                List<Session> sessions13 = (List<Session>)Field(w, "_sessions");
                // empty fullscreen: the bar X must leave fullscreen (it used
                // to be a silent no-op: CloseSession(VisibleSession()) with
                // VisibleSession()==null returned at once)
                SetField(w, "_fullscreen", true);
                Call(w, "UpdateShellState");
                Assert(head.Visibility == Visibility.Collapsed, "fullscreen up: header hidden");
                Call(w, "CloseActiveOrLeaveFullscreen");
                Assert((bool)Field(w, "_fullscreen") == false, "the bar X with no sessions exits fullscreen");
                Assert(head.Visibility == Visibility.Visible, "...and the windowed header is back");
                // the test never entered fullscreen for real, so the saved
                // geometry is zeros — put the off-screen window back
                w.Left = -20000; w.Top = -20000; w.Width = 600; w.Height = 300;
                w.UpdateLayout();
                // with a session on screen the X closes it and stays fullscreen
                SetField(w, "_fullscreen", true);
                Call(w, "UpdateShellState");
                Session z = Fake("bar-close.host");
                Call(w, "AddTab", z);
                sessions13.Add(z);
                z.Host.Visibility = Visibility.Visible;   // VisibleSession reads this
                Call(w, "CloseActiveOrLeaveFullscreen");
                Assert((bool)Field(w, "_fullscreen") == true, "with a session on screen the X does not leave fullscreen");
                Assert(!sessions13.Contains(z), "the X closed the shown session");
                Assert(!strip.Children.Contains(z.TabButton), "...and removed its tab");
                SetField(w, "_fullscreen", false);
                Call(w, "UpdateShellState");
            });

            Section("14 shutdown teardown", delegate
            {
                List<Session> sessions14 = (List<Session>)Field(w, "_sessions");
                Call(w, "AddSession", "check-teardown.host", "user", "pw", "", false, null, false);
                Session t = null;
                foreach (Session q in sessions14) if (q.Server == "check-teardown.host") t = q;
                Assert(t != null && t.Ax != null, "the teardown session exists with a real control");
                if (t == null || t.Ax == null) return;
                t.ConnectStarted = true;
                Pump(w.Dispatcher); w.UpdateLayout();
                Call(w, "HookEvents", t);   // hooks register at connect time (ConfigureAndConnect), not at AddSession
                Assert(t.Hooks.Count > 0, "the fresh session carries its COM hooks");
                Call(w, "TeardownSessions");
                Assert(!t.DeadTimer.Enabled && !t.LogonBailTimer.Enabled && !t.ResizeTimer.Enabled,
                    "teardown stops every session timer");
                Assert(t.Hooks.Count == 0, "teardown drops the COM hooks");
                Assert(t.Ax.IsDisposed, "teardown disposes the control itself");
                Assert(t.Host.Child == null, "the host releases the disposed control");
                Call(w, "TeardownSessions");
                Assert(true, "teardown is idempotent (second call does not throw)");
            });

            Section("15 the latency probe covers every session", delegate
            {
                List<Session> sessions15 = (List<Session>)Field(w, "_sessions");
                Call(w, "AddSession", "check-lat1.host", "user", "pw", "", false, null, false);
                Call(w, "AddSession", "check-lat2.host", "user", "pw", "", false, null, false);
                Session l1 = null, l2 = null;
                foreach (Session q in sessions15)
                {
                    if (q.Server == "check-lat1.host") l1 = q;
                    if (q.Server == "check-lat2.host") l2 = q;
                }
                Assert(l1 != null && l2 != null && l1.Ax != null && l2.Ax != null,
                    "the two probe sessions exist with real controls");
                if (l1 == null || l2 == null || l1.Ax == null || l2.Ax == null) return;
                l1.ConnectStarted = true; l2.ConnectStarted = true;   // no network inside the check
                l1.LatencyMs = 15; l2.LatencyMs = 23;   // frozen values from their last visible moment
                Call(w, "ShowSession", l1); w.UpdateLayout(); Pump(w.Dispatcher);
                // only l1 is on screen — the old visible-only tick reset just
                // this one and left l2 frozen
                Call(w, "TickLatency");
                Assert(l1.LatencyMs == -1, "the visible session's frozen value is cleared");
                Assert(l2.LatencyMs == -1, "the background session's frozen value is cleared too");
            });

            Section("16 update-check helpers", delegate
            {
                // pure parts of the self-updater (network paths stay out of
                // the headless check; the CI job pins the rest)
                Assert((int)Call(w, "CompareVersions", "2.6.34", "2.6.33") > 0,
                    "CompareVersions orders patch bumps");
                Assert((int)Call(w, "CompareVersions", "1.0.19", "2.6.33") < 0,
                    "a v1 tag compares lower (the v1->v2 migration path)");
                Assert((int)Call(w, "CompareVersions", "2.6.33", "2.6.33") == 0,
                    "equal versions compare zero");
                Assert((int)Call(w, "CompareVersions", "2.7", "2.6.99") > 0,
                    "missing segments pad with zeros");
                Assert((string)Call(w, "ParseLatestLocation", "/weeklyforge/RdpTabs/releases/tag/v2.6.33") == "2.6.33",
                    "the redirect Location parses to the bare version");
                Assert((string)Call(w, "ParseLatestLocation", "/weeklyforge/RdpTabs/releases/tag/v1.0.19") == "1.0.19",
                    "a v1 tag still parses (the compare decides)");
                Assert(Call(w, "ParseLatestLocation", "/weeklyforge/RdpTabs/releases") == null,
                    "no release yet parses to null");
            });

            try { Snapshot(w, root, System.IO.Path.Combine(dir, "header.png")); }
            catch (Exception ex) { Console.WriteLine("snapshot skipped: " + ex.Message); }

            tray.Dispose();
            Console.WriteLine(_failed == 0 ? "ALL PASS" : _failed + " FAILED");
            Environment.Exit(_failed == 0 ? 0 : 1);   // bypasses OnClosing: with sessions it hides to tray instead of exiting
            System.IO.File.Delete(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "history.txt"));
            return 0;
        }

        // the rows as the user sees them, 2x for legibility, for a visual review:
        // overflow at the start (first tab active), then scrolled to the end
        // (long-name tab trimmed)
        static void Snapshot(Window w, DockPanel root, string path)
        {
            ScrollViewer scroll = Find<ScrollViewer>(root);
            var strip = (StackPanel)typeof(MainWindow).GetField("_tabStrip", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(w);
            if (scroll == null || strip.Children.Count < 2) return;
            ((Button)strip.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent, strip.Children[1]));   // [0] is home; select a session tab
            const double width = 600, scale = 2;
            int y = 0;
            var dv = new DrawingVisual();
            DrawingContext dc = dv.RenderOpen();
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width + 8, 300));
            string[] labels = { "overflow, at the start", "overflow, scrolled to the end" };
            double[] offsets = { 0, double.MaxValue };
            for (int i = 0; i < 2; i++)
            {
                scroll.ScrollToHorizontalOffset(offsets[i]);
                w.UpdateLayout();
                dc.DrawText(Label(labels[i]), new Point(4, y)); y += 18;
                dc.DrawRectangle(Brushes.White, new Pen(Brushes.Black, 1), new Rect(4, y, width, 50));
                dc.DrawImage(Grab(root, width, 50, scale), new Rect(4, y, width, 50)); y += 60;
            }
            dc.Close();
            var rtb = new RenderTargetBitmap((int)((width + 8) * scale), (int)(y * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (System.IO.FileStream fs = System.IO.File.Create(path)) enc.Save(fs);
            Console.WriteLine("snapshot " + path);
        }

        static FormattedText Label(string text)
        {
            return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                11, Brushes.Black, 1.0);
        }

        static RenderTargetBitmap Grab(Visual v, double w, double h, double scale)
        {
            var rtb = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            rtb.Render(v);
            return rtb;
        }
    }
}
