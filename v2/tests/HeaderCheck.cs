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
            MethodInfo m = o.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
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

            Section("3 start page state", delegate
            {
                Assert(strip.Children.Count == 0, "no tabs");
                Assert(head != null && head.Visibility == Visibility.Visible, "header row is up on the start page (it carries +)");
            });

            List<Session> tabs = new List<Session>();
            ScrollViewer scroll = null;

            Section("4 overflow: scroll, keep the active tab in view", delegate
            {
                for (int i = 1; i <= 12; i++) { Session s = Fake("10.0.0." + i); tabs.Add(s); Call(w, "AddTab", s); }
                w.UpdateLayout(); Pump(w.Dispatcher); w.UpdateLayout();
                Assert(strip.Children.Count == 12, "12 tabs added (strip has " + strip.Children.Count + ")");
                scroll = Find<ScrollViewer>(root);
                Assert(scroll != null, "tab strip sits inside a ScrollViewer");
                if (scroll == null) return;
                Console.WriteLine("      viewport " + R(scroll.ActualWidth) + " DIP, scrollable " + R(scroll.ScrollableWidth) + " DIP");
                Assert(scroll.ScrollableWidth > 0, "12 tabs overflow a 600 DIP window");
                Assert(scroll.HorizontalOffset == 0, "the strip starts at the left");
                Session first = tabs[0];
                Rect firstTab = RectIn(first.TabButton, root);
                Assert(Math.Abs(firstTab.Left - 12) < 0.01, "the first tab starts 12 DIP from the left edge (actual " + R(firstTab.Left) + ")");
                // the text line is 15.96 DIP, so the tab measures 23.96, not a round 24
                Assert(Math.Abs(firstTab.Top - 6) < 0.1 && Math.Abs(firstTab.Height - 24) < 0.1, "the tab is 24 DIP tall and centred in the row (top " + R(firstTab.Top) + ", height " + R(firstTab.Height) + ")");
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
                Assert(scroll.HorizontalOffset == 0 && Inside(scroll, tabs[0].TabButton), "EnsureTabVisible returns to the first tab, left inset included");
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
            });

            Section("8 fullscreen gating and the log mirror", delegate
            {
                Assert(head != null, "header row exists");
                if (head == null) return;
                SetField(w, "_fullscreen", true); Call(w, "UpdateShellState");
                Assert(head.Visibility == Visibility.Collapsed, "fullscreen: header row hidden");
                // switching sessions in fullscreen still reaches EnsureTabVisible
                Call(w, "EnsureTabVisible", longS); Pump(w.Dispatcher); w.UpdateLayout();
                Assert(true, "EnsureTabVisible on the collapsed header is harmless");
                SetField(w, "_fullscreen", false); Call(w, "UpdateShellState");
                Assert(head.Visibility == Visibility.Visible, "windowed again: header row back");
                Assert(typeof(Log).GetField("Sink", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) == null, "no log mirror hook left in Log");
            });

            try { Snapshot(w, root, System.IO.Path.Combine(dir, "header.png")); }
            catch (Exception ex) { Console.WriteLine("snapshot skipped: " + ex.Message); }

            tray.Dispose();
            Console.WriteLine(_failed == 0 ? "ALL PASS" : _failed + " FAILED");
            Environment.Exit(_failed == 0 ? 0 : 1);   // bypasses OnClosing: with sessions it hides to tray instead of exiting
            return 0;
        }

        // the rows as the user sees them, 2x for legibility, for a visual review:
        // overflow at the start (first tab active), then scrolled to the end
        // (long-name tab trimmed)
        static void Snapshot(Window w, DockPanel root, string path)
        {
            ScrollViewer scroll = Find<ScrollViewer>(root);
            var strip = (StackPanel)typeof(MainWindow).GetField("_tabStrip", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(w);
            if (scroll == null || strip.Children.Count == 0) return;
            ((Button)strip.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent, strip.Children[0]));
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
