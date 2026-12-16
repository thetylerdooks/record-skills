// Headless pictures and layout checks of the Record Skills picker (recorder/SkillsPicker.cs). Not part of the shipped exe:
// scripts/picker-shots.mjs compiles it with the app's sources and -main:RecordSkills.PickerShot.
//   --launch checks startup and relaunch using an isolated hidden hub and offscreen picker.
//   --real-path checks modeless Show, DPI changes and interactions offscreen.
//   --assert checks layout. --shots DIR writes PNGs with synthetic data.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Threading;
using Launch = RecordSkills.App.Launch;

namespace RecordSkills
{
    sealed partial class SkillsPicker
    {
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return cp;
            }
        }
    }

    sealed partial class ChoiceList
    {
        public void DoubleClickRow(int row)
        {
            var b = PartsOf(row).Bounds;
            OnMouseDoubleClick(new MouseEventArgs(MouseButtons.Left, 2, b.Width / 2, b.Top + b.Height / 2, 0));
        }
    }

    static class PickerShot
    {
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wparam, IntPtr lparam);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        const int WM_KEYDOWN = 0x100, WM_MOUSEMOVE = 0x200, GWL_STYLE = -16, WS_VISIBLE = 0x10000000, WS_HSCROLL = 0x100000, WS_VSCROLL = 0x200000;
        const string LongTitle = "Quarterly planning - the very long document title that keeps going well past the edge of any reasonable window - Google Docs - Google Chrome";

        /// Made-up pictures, so the made-up shots show nothing of the real screen.
        sealed class FakeImages : PickerImages
        {
            public override Image Screen(MonitorInfo m)
            {
                if (m.Index == 2) return null;
                var b = new Bitmap(ThumbWidth, ThumbWidth * m.Bounds.Height / m.Bounds.Width);
                using (var g = Graphics.FromImage(b))
                using (var sky = new LinearGradientBrush(new Rectangle(Point.Empty, b.Size), Color.FromArgb(0x2B, 0x4C, 0x7E), Color.FromArgb(0x1F, 0xA8, 0x9A), 35f))
                using (var win = new SolidBrush(Color.FromArgb(0xF5, 0xF3, 0xEE)))
                using (var bar = new SolidBrush(Color.FromArgb(0x11, 0x13, 0x18)))
                {
                    g.FillRectangle(sky, 0, 0, b.Width, b.Height);
                    g.FillRectangle(win, b.Width / 8, b.Height / 6, b.Width / 2, b.Height / 2);
                    g.FillRectangle(bar, b.Width / 8, b.Height / 6, b.Width / 2, b.Height / 14);
                    g.FillRectangle(bar, 0, b.Height - b.Height / 12, b.Width, b.Height / 12);
                }
                return Keep(b);
            }

            public override Image AppIcon(WindowInfo w)
            {
                if (w.App.Length == 0 || w.Exe == "none.exe") return null;
                var b = new Bitmap(IconSize, IconSize);
                int hue = Math.Abs(w.Exe.GetHashCode());
                using (var g = Graphics.FromImage(b))
                using (var f = new Font("Segoe UI Semibold", 34, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    PickerPaint.Begin(g);
                    PickerPaint.Fill(g, new Rectangle(4, 4, 56, 56), 14, Color.FromArgb(60 + hue % 120, 60 + hue / 7 % 120, 90 + hue / 49 % 120));
                    g.DrawString(w.App.Substring(0, 1), f, Brushes.White, new RectangleF(4, 4, 56, 56), fmt);
                }
                return Keep(b);
            }
        }

        static List<MonitorInfo> FakeMonitors()
        {
            return new List<MonitorInfo>
            {
                new MonitorInfo { Id = "m0", Index = 0, FriendlyName = "LG ULTRAGEAR+", Primary = true, Bounds = new Rectangle(0, 0, 5120, 2160) },
                new MonitorInfo { Id = "m1", Index = 1, FriendlyName = "DELL U2723QE", Bounds = new Rectangle(5120, 0, 2160, 3840) },
                new MonitorInfo { Id = "m2", Index = 2, Bounds = new Rectangle(-1920, 0, 1920, 1080) },
            };
        }

        static List<WindowInfo> FakeWindows(int extra)
        {
            var list = new List<WindowInfo>();
            Action<string, string, string> add = delegate (string app, string exe, string title)
            {
                list.Add(new WindowInfo { Id = "w" + list.Count, App = app, Exe = exe, Title = title, Pid = 1 });
            };
            add("Google Chrome", "chrome.exe", LongTitle);
            add("Slack", "slack.exe", "\U0001F680 launch-week — #general \U0001F389\U0001F525");
            add("Notepad", "notepad.exe", "");
            add("Visual Studio Code", "code.exe", "日本語のファイル名.md — プロジェクト — 中文标题 한국어");
            add("Microsoft Word", "winword.exe", "مستند تجريبي طويل جدا - שלום עולם.docx");
            add("An application whose own name is far too long to fit on one line of the list by itself", "none.exe", "Untitled");
            add("File Explorer", "explorer.exe", "Downloads");
            for (int i = 0; i < extra; i++) add("Terminal", "wt.exe", "Session " + (i + 1) + " " + LongTitle);
            return list;
        }

        static SkillsSettings Settings(bool mic)
        {
            return new SkillsSettings(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "record-skills-picker-shot-" + Guid.NewGuid().ToString("N") + ".txt")) { Mic = mic };
        }

        static readonly Point Offscreen = new Point(-32000, -32000);

        static void PrepareOffscreen(SkillsPicker p)
        {
            p.StartPosition = FormStartPosition.Manual;
            p.Location = Offscreen;
            p.Opacity = 0;
            p.ShowInTaskbar = false;
            p.TopMost = false;
        }

        static void ShowOffscreen(SkillsPicker p)
        {
            PrepareOffscreen(p);
            p.Show();
            p.Location = Offscreen;
            Application.DoEvents();
        }

        static ChoiceList ListOf(SkillsPicker p)
        {
            foreach (Control c in p.Controls) { var l = c as ChoiceList; if (l != null) return l; }
            throw new InvalidOperationException("the picker has no ChoiceList");
        }

        static T Find<T>(Control root) where T : Control
        {
            foreach (Control c in root.Controls)
            {
                var t = c as T ?? Find<T>(c);
                if (t != null) return t;
            }
            return null;
        }

        static void Key(Control c, Keys k) { SendMessage(c.Handle, WM_KEYDOWN, (IntPtr)(int)k, IntPtr.Zero); }

        /// What Windows sends a window that lands on a monitor with another scale.
        static void ChangeDpi(SkillsPicker p, int dpi)
        {
            var to = new Native.RECT { Left = Offscreen.X, Top = Offscreen.Y, Right = Offscreen.X + p.Width, Bottom = Offscreen.Y + p.Height };
            IntPtr rect = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Native.RECT)));
            try
            {
                Marshal.StructureToPtr(to, rect, false);
                SendMessage(p.Handle, Native.WM_DPICHANGED, (IntPtr)(dpi << 16 | dpi), rect);
            }
            finally { Marshal.FreeHGlobal(rect); }
        }

        /// The picker's client area as a bitmap (the caption WM_PRINT draws is the classic one, not what Windows shows).
        static Bitmap Client(SkillsPicker p)
        {
            using (var all = new Bitmap(p.Width, p.Height))
            {
                p.DrawToBitmap(all, new Rectangle(Point.Empty, p.Size));
                var o = p.PointToScreen(Point.Empty);
                return all.Clone(new Rectangle(o.X - p.Left, o.Y - p.Top, p.ClientSize.Width, p.ClientSize.Height), PixelFormat.Format32bppArgb);
            }
        }

        static void Save(SkillsPicker p, string dir, string name)
        {
            using (var b = Client(p)) b.Save(Path.Combine(dir, name), ImageFormat.Png);
            Console.WriteLine(Path.Combine(dir, name) + "  " + p.ClientSize.Width + " x " + p.ClientSize.Height);
        }

        static SkillsPicker Fake(Icon icon, int dpi, bool mic, int extraWindows)
        {
            var p = new SkillsPicker(FakeMonitors(), FakeWindows(extraWindows), Settings(mic), icon, new FakeImages());
            ShowOffscreen(p);
            ChangeDpi(p, dpi);
            return p;
        }

        static void Shots(string dir, Icon icon)
        {
            Directory.CreateDirectory(dir);
            foreach (int dpi in new[] { 96, 120, 192 })
                using (var p = Fake(icon, dpi, true, 0)) Save(p, dir, "idle-" + dpi + ".png");
            using (var p = Fake(icon, 120, false, 0)) Save(p, dir, "mic-off-120.png");
            using (var p = Fake(icon, 120, true, 0))
            {
                var list = ListOf(p);
                for (int i = 0; i < 4; i++) Key(list, Keys.Down);
                for (int i = list.RowCount - 1; i >= 0; i--)
                {
                    var parts = list.PartsOf(i);
                    if (list.EntryAt(i) == null || list.EntryAt(i) == p.Chosen || parts.Bounds.Top < 0 || parts.Bounds.Bottom > list.Height) continue;
                    SendMessage(list.Handle, WM_MOUSEMOVE, IntPtr.Zero, (IntPtr)((parts.Bounds.Top + parts.Bounds.Height / 2) << 16 | parts.Bounds.Width / 2));
                    break;
                }
                Save(p, dir, "window-title-120.png");
            }

            using (var p = Fake(icon, 120, true, 0)) Save(p, dir, "installed-window.png");
        }

        sealed class Checks
        {
            public int Passed, Failed;
            string scope = "";

            public void Scope(string s) { scope = s; }

            public void Check(string what, bool ok, string detail = "")
            {
                if (ok) { Passed++; return; }
                Failed++;
                Console.WriteLine("FAIL " + scope + ": " + what + (detail.Length > 0 ? " (" + detail + ")" : ""));
            }
        }

        static bool Near(Color c, Color want, int tolerance)
        {
            return Math.Abs(c.R - want.R) <= tolerance && Math.Abs(c.G - want.G) <= tolerance && Math.Abs(c.B - want.B) <= tolerance;
        }

        /// How many pixels of a control's own drawing are near `want`, and the box they lie in.
        static int Count(Control c, Color want, int tolerance, out Rectangle box)
        {
            int n = 0, l = int.MaxValue, t = int.MaxValue, r = -1, btm = -1;
            using (var b = new Bitmap(c.Width, c.Height))
            {
                c.DrawToBitmap(b, new Rectangle(Point.Empty, c.Size));
                for (int y = 0; y < b.Height; y++)
                    for (int x = 0; x < b.Width; x++)
                    {
                        if (!Near(b.GetPixel(x, y), want, tolerance)) continue;
                        n++;
                        l = Math.Min(l, x); t = Math.Min(t, y); r = Math.Max(r, x); btm = Math.Max(btm, y);
                    }
            }
            box = n == 0 ? Rectangle.Empty : Rectangle.FromLTRB(l, t, r + 1, btm + 1);
            return n;
        }

        static void CheckPicker(Checks t, SkillsPicker p, int dpi, bool expectChoice)
        {
            float s = dpi / 96f;
            var client = p.ClientRectangle;
            var plan = p.Plan;
            var list = ListOf(p);
            var box = Find<TextBox>(p);
            var field = Find<PickerTitleField>(p);
            PickerButton start = null, cancel = null;
            foreach (Control c in p.Controls)
            {
                var b = c as PickerButton;
                if (b == null) continue;
                if (b.Text == "Start recording") start = b; else cancel = b;
            }

            t.Check("no autoscaling", p.AutoScaleMode == AutoScaleMode.None);
            t.Check("client width is 520 DIP", client.Width == (int)Math.Round(520 * s), client.Width.ToString());
            t.Check("client height is at most " + PickerLayout.HeightDip + " DIP and 80 % of the working area",
                client.Height <= (int)Math.Round(PickerLayout.HeightDip * s) && p.Height <= Screen.FromPoint(Cursor.Position).WorkingArea.Height * 0.8, client.Height.ToString());
            t.Check("Start, Cancel, the title box and the list exist", start != null && cancel != null && box != null && field != null);
            if (start == null || cancel == null || box == null || field == null) return;

            var named = new List<KeyValuePair<string, Rectangle>>();
            foreach (Control c in p.Controls)
            {
                named.Add(new KeyValuePair<string, Rectangle>(c.GetType().Name + " '" + c.Text + "'", c.Bounds));
                int style = GetWindowLong(c.Handle, GWL_STYLE);
                t.Check(c.GetType().Name + " '" + c.Text + "' is visible", (style & WS_VISIBLE) != 0 && c.Width > 0 && c.Height > 0);
                t.Check(c.GetType().Name + " '" + c.Text + "' is inside the client", client.Contains(c.Bounds), c.Bounds.ToString());
                t.Check(c.GetType().Name + " '" + c.Text + "' has no native scrollbar", (style & (WS_HSCROLL | WS_VSCROLL)) == 0);
            }
            named.Add(new KeyValuePair<string, Rectangle>("logo", plan.Logo));
            named.Add(new KeyValuePair<string, Rectangle>("wordmark", plan.Wordmark));
            named.Add(new KeyValuePair<string, Rectangle>("hint", plan.Hint));
            named.Add(new KeyValuePair<string, Rectangle>("title label", plan.TitleLabel));
            named.Add(new KeyValuePair<string, Rectangle>("foot", plan.Foot));
            for (int i = 0; i < named.Count; i++)
            {
                t.Check(named[i].Key + " is inside the client", client.Contains(named[i].Value), named[i].Value.ToString());
                for (int j = i + 1; j < named.Count; j++)
                    t.Check(named[i].Key + " and " + named[j].Key + " do not overlap", !named[i].Value.IntersectsWith(named[j].Value), named[i].Value + " " + named[j].Value);
            }

            t.Check("the list fills the space between the hint and the title label", plan.List.Top - plan.Hint.Bottom <= Math.Round(16 * s) && plan.TitleLabel.Top - plan.List.Bottom <= Math.Round(18 * s));
            t.Check("the list is no taller than its rows", list.Height <= Math.Max(list.ContentHeight, (int)Math.Round(PickerLayout.MinListDip * s)));
            t.Check("the title box is visible inside its field", (GetWindowLong(box.Handle, GWL_STYLE) & WS_VISIBLE) != 0 && field.ClientRectangle.Contains(box.Bounds) && box.Height >= box.Font.Height && box.Width > field.Width * 3 / 4, box.Bounds.ToString());

            Rectangle glyphs, fill;
            int white = Count(start, Color.White, 8, out glyphs);
            if (expectChoice)
            {
                int red = Count(start, PickerStyle.Red, 12, out fill);
                t.Check("Start is enabled with a choice", start.Enabled && p.Chosen != null);
                t.Check("Start is filled with the accent", red > start.Width * start.Height / 2, red + " px");
                t.Check("Start's label is drawn in white on the accent", white >= 60 * s * s && glyphs.Width >= 70 * s && glyphs.Height >= 8 * s, white + " px in " + glyphs);
                t.Check("Start's label is inside the button with a margin", Rectangle.Inflate(start.ClientRectangle, -(int)(8 * s), -(int)(8 * s)).Contains(glyphs), glyphs.ToString());
            }
            else
            {
                int faded = Count(start, PickerStyle.Faded, 40, out fill);
                t.Check("Start is disabled without a choice", !start.Enabled && p.Chosen == null);
                t.Check("disabled Start still shows its label", faded >= 40 * s * s && fill.Width >= 70 * s, faded + " px in " + fill);
            }

            int rowWidth = list.Width - (int)Math.Round(ChoiceList.Gutter * s);
            using (var fonts = new PickerStyle(dpi))
            for (int i = 0; i < list.RowCount; i++)
            {
                var e = list.EntryAt(i);
                var parts = list.PartsOf(i);
                string row = "row " + i;
                t.Check(row + " is as wide as the list's rows", parts.Bounds.Left == 0 && parts.Bounds.Width == rowWidth, parts.Bounds.ToString());
                if (e == null) continue;
                t.Check(row + " is 72 or 48 DIP high", parts.Bounds.Height == (int)Math.Round((e.MonitorId != null ? 72 : 48) * s), parts.Bounds.Height.ToString());
                var inside = Rectangle.Inflate(parts.Bounds, -(int)Math.Round(8 * s), 0);
                foreach (var part in new[] { parts.Image, parts.Name, parts.Detail, parts.Tag, parts.Radio })
                    t.Check(row + " keeps every piece inside the row", part.IsEmpty || inside.Contains(part), part + " in " + parts.Bounds);
                foreach (var text in new[] { parts.Name, parts.Detail, parts.Tag })
                    t.Check(row + " text is clear of the picture and the radio dot", text.IsEmpty || (!text.IntersectsWith(parts.Image) && !text.IntersectsWith(parts.Radio)), text.ToString());
                t.Check(row + " name and title do not overlap", parts.Detail.IsEmpty || (!parts.Name.IntersectsWith(parts.Detail) && !parts.Tag.IntersectsWith(parts.Detail)));
                t.Check(row + " name and Main pill do not overlap", parts.Tag.IsEmpty || !parts.Name.IntersectsWith(parts.Tag));
                t.Check(row + " lines are tall enough for their font", parts.Name.Height >= PickerPaint.Measure("Ag", fonts.Strong).Height && (parts.Detail.IsEmpty || parts.Detail.Height >= PickerPaint.Measure("Ag", fonts.Small).Height));
                t.Check(row + " shows the name", parts.Name.Width >= 40 * s, parts.Name.ToString());
            }
        }

        static int Assert(Icon icon)
        {
            var t = new Checks();
            foreach (int dpi in new[] { 96, 120, 144, 192 })
            {
                t.Scope(dpi + " DPI, 3 screens + 7 windows, main screen chosen");
                using (var p = Fake(icon, dpi, true, 0))
                {
                    CheckPicker(t, p, dpi, true);
                    t.Check("the main screen is chosen and the title is empty", p.Chosen != null && p.Chosen.MonitorId == "m0" && p.TitleText.Length == 0 && p.MicOn);
                }

                t.Scope(dpi + " DPI, 3 screens + 47 windows, last window chosen");
                using (var p = Fake(icon, dpi, false, 40))
                {
                    var list = ListOf(p);
                    Key(list, Keys.End);
                    CheckPicker(t, p, dpi, true);
                    var last = list.PartsOf(list.RowCount - 1);
                    t.Check("End chooses the last window and scrolls it into view", p.Chosen == list.EntryAt(list.RowCount - 1) && last.Bounds.Top >= 0 && last.Bounds.Bottom <= list.Height, last.Bounds.ToString());
                    t.Check("the title is the chosen window's", p.TitleText == p.Chosen.Title && p.TitleText.Length > 0 && !p.MicOn);
                    t.Check("the list scrolls (taller content than list)", list.ContentHeight > list.Height);
                    Key(list, Keys.Home);
                    t.Check("Home chooses the first screen and shows the Screens label", p.Chosen.MonitorId == "m0" && list.PartsOf(0).Bounds.Top == 0 && p.TitleText.Length == 0);
                }

                t.Scope(dpi + " DPI, nothing to record");
                using (var p = new SkillsPicker(new List<MonitorInfo>(), new List<WindowInfo>(), Settings(true), icon, new FakeImages()))
                {
                    ShowOffscreen(p);
                    ChangeDpi(p, dpi);
                    CheckPicker(t, p, dpi, false);
                }
            }
            t.Scope("the screen's own DPI, then WM_DPICHANGED");
            using (var p = new SkillsPicker(FakeMonitors(), FakeWindows(0), Settings(true), icon, new FakeImages()))
            {
                ShowOffscreen(p);
                foreach (int dpi in new[] { 192, 96, 144 })
                {
                    ChangeDpi(p, dpi);
                    t.Scope("after WM_DPICHANGED to " + dpi);
                    CheckPicker(t, p, dpi, true);
                    t.Check("the window went where Windows suggested", p.Location == Offscreen, p.Location.ToString());
                }
            }

            t.Scope("title and microphone");
            string saved = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "record-skills-picker-shot-saved.txt");
            using (var p = new SkillsPicker(FakeMonitors(), FakeWindows(0), new SkillsSettings(saved), icon, new FakeImages()))
            {
                ShowOffscreen(p);
                ChangeDpi(p, 120);
                var list = ListOf(p);
                for (int i = 0; i < 3; i++) Key(list, Keys.Down);
                t.Check("a chosen window fills the title", p.Chosen.WindowId == "w0" && p.TitleText == LongTitle);
                Key(list, Keys.Up);
                t.Check("a chosen screen empties the title", p.Chosen.MonitorId == "m2" && p.TitleText.Length == 0);
                Find<TextBox>(p).Text = "  My own title ";
                Key(list, Keys.Down);
                t.Check("a typed title survives another choice", p.Chosen.WindowId == "w0" && p.TitleText == "My own title");
                File.Delete(saved);
                Key(Find<PickerSwitch>(p), Keys.Space);
                t.Check("Space flips the microphone switch and saves it", !p.MicOn && File.Exists(saved) && !new SkillsSettings(saved).Mic);
                p.MicOn = true;
                t.Check("the tray's change shows in the switch", p.MicOn && Find<PickerSwitch>(p).On);
                File.Delete(saved);
            }

            Console.WriteLine((t.Failed == 0 ? "PASS" : "FAIL") + ": picker layout, " + t.Passed + " checks passed, " + t.Failed + " failed");
            return t.Failed == 0 ? 0 : 1;
        }

        static void Command(Control target, Keys key)
        {
            var msg = Message.Create(target.Handle, WM_KEYDOWN, (IntPtr)(int)key, IntPtr.Zero);
            if (!target.PreProcessMessage(ref msg)) throw new InvalidOperationException("Unhandled " + key);
        }

        static PickerButton Button(SkillsPicker p, string text)
        {
            foreach (Control c in p.Controls)
                if (c is PickerButton && c.Text == text) return (PickerButton)c;
            throw new InvalidOperationException("Missing " + text);
        }

        static int LaunchChecks(Icon icon)
        {
            var t = new Checks();
            t.Scope("launch");
            int seconds;
            t.Check("plain", App.Classify(new string[0], out seconds) == Launch.Picker && seconds == 0);
            t.Check("quit", App.Classify(new[] { "--quit" }, out seconds) == Launch.Quit && seconds == 0);
            t.Check("smoke", App.Classify(new[] { "--smoke", "600" }, out seconds) == Launch.Smoke && seconds == 600);
            foreach (string value in new[] { "0", "601", "bad" })
                t.Check("invalid smoke " + value, App.Classify(new[] { "--smoke", value }, out seconds) == Launch.Invalid);
            t.Check("missing duration", App.Classify(new[] { "--smoke" }, out seconds) == Launch.Invalid);
            t.Check("process", App.Classify(new[] { "--process", "--smoke" }, out seconds) == Launch.Process);
            t.Check("selftest", App.Classify(new[] { "--selftest-skills", "--process" }, out seconds) == Launch.SelfTest);
            t.Check("idle", SkillsApp.CanShowOnLaunch(0, false, 0, false));
            t.Check("recording", !SkillsApp.CanShowOnLaunch(0, true, 0, false));
            t.Check("saving", !SkillsApp.CanShowOnLaunch(0, false, 1, false));
            t.Check("quitting", !SkillsApp.CanShowOnLaunch(0, false, 0, true));
            t.Check("smoke running", !SkillsApp.CanShowOnLaunch(1, false, 0, false));

            // Exercise the real receiver and picker lifecycle. Never request foreground rights for the picker.
            string title = "PickerShot-" + Guid.NewGuid().ToString("N");
            string name = @"Local\" + title;
            bool first;
            using (new Mutex(true, name, out first))
            using (var hub = new SkillsApp.Hub { Text = title })
            using (var received = new ManualResetEvent(false))
            {
                int opens = 0, activations = 0, smokes = 0;
                SkillsPicker picker = null;
                Func<SkillsPicker> create = delegate
                {
                    opens++;
                    picker = new SkillsPicker(FakeMonitors(), FakeWindows(0), Settings(true), icon, new FakeImages());
                    PrepareOffscreen(picker);
                    return picker;
                };
                hub.Launched += delegate
                {
                    SkillsApp.ShowPicker(picker, create, delegate(SkillsPicker p)
                    {
                        if (p.Visible && p.Opacity == 0 && p.WindowState == FormWindowState.Normal) activations++;
                    });
                    received.Set();
                };
                IntPtr handle = hub.Handle;
                Action smoke = delegate { smokes++; };
                hub.QueueStartup(0, smoke);
                Application.DoEvents();
                t.Check("startup opens picker", first && opens == 1 && activations == 1 && smokes == 0);
                hub.QueueStartup(1, smoke);
                t.Check("second smoke exits 1", SkillsApp.Hub.Relaunch(Launch.Smoke, title) == 1);
                Application.DoEvents();
                t.Check("smoke never opens picker", smokes == 1 && activations == 1);
                for (int i = 0; i < 3; i++)
                {
                    if (i == 1) { picker.Hide(); picker.WindowState = FormWindowState.Minimized; }
                    if (i == 2) picker.Close();
                    received.Reset();
                    int result = -1;
                    var second = new Thread(delegate ()
                    {
                        bool owner;
                        using (new Mutex(true, name, out owner))
                            if (!owner) result = SkillsApp.Hub.Relaunch(Launch.Picker, title);
                    });
                    second.Start();
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    while (!received.WaitOne(10) && timer.ElapsedMilliseconds < 5000) Application.DoEvents();
                    t.Check("second exits", second.Join(1000) && result == 0);
                    t.Check(new[] { "activate existing", "restore hidden and minimized", "reopen closed" }[i],
                        received.WaitOne(0) && opens == (i == 2 ? 2 : 1) && activations == i + 2 && !hub.Visible);
                }
                picker.Dispose();
            }
            Console.WriteLine("Launch: " + t.Passed + " passed, " + t.Failed + " failed");
            return t.Failed == 0 ? 0 : 1;
        }

        static int RealPath(Icon icon)
        {
            var t = new Checks();
            t.Scope("modeless picker");
            string saved = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Guid.NewGuid().ToString("N") + ".txt");
            var settings = new SkillsSettings(saved);
            string action = "";
            try
            {
                using (var p = new SkillsPicker(FakeMonitors(), FakeWindows(0), settings, icon, new FakeImages()))
                using (var menu = SkillsApp.BuildMenu(settings, delegate { action += "record"; }, delegate { action += "open"; },
                    delegate { action += "quit"; }, delegate { return true; }, delegate { p.MicOn = settings.Mic; }))
                {
                    ShowOffscreen(p);
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    while (timer.ElapsedMilliseconds < 1000)
                    {
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(10);
                    }
                    var box = Find<TextBox>(p);
                    t.Check("Show created the title handle offscreen", p.Visible && p.Location == Offscreen && box.IsHandleCreated && p.Opacity == 0);
                    foreach (var dpi in new[] { 120, 120, 144, 96 })
                    {
                        ChangeDpi(p, dpi);
                        Application.DoEvents();
                        t.Check("live title font at " + dpi, box.Font.Size == 13 * dpi / 96f && box.Font.Height > 0);
                    }
                    var list = ListOf(p);
                    list.Choose(list.EntryAt(2));
                    t.Check("screen selection", p.Chosen.MonitorId == "m1" && p.TitleText == "");
                    list.Choose(list.EntryAt(5));
                    t.Check("window selection", p.Chosen.WindowId == "w0" && p.TitleText == LongTitle);
                    box.SelectAll();
                    foreach (char ch in "New title") SendMessage(box.Handle, 0x102 /* WM_CHAR */, (IntPtr)(int)ch, IntPtr.Zero);
                    list.Choose(list.EntryAt(1));
                    t.Check("typed title survives", p.TitleText == "New title");
                    box.Clear();
                    list.Choose(list.EntryAt(6));
                    t.Check("clearing restores prefill", p.TitleText == list.EntryAt(6).Title);

                    var expected = new[] { "Record...", "Microphone", "Webcam", null, "Open last recording", "Quit" };
                    t.Check("menu length", menu.Items.Count == expected.Length);
                    for (int i = 0; i < expected.Length; i++)
                    {
                        var item = menu.Items[i];
                        t.Check("menu item " + i, expected[i] == null ? item is ToolStripSeparator :
                            item.Text == expected[i] && !System.Text.RegularExpressions.Regex.IsMatch(item.Text, "(?i)b\\x6ft|test"));
                    }
                    var mic = (ToolStripMenuItem)menu.Items[1];
                    Key(Find<PickerSwitch>(p), Keys.Space);
                    t.Check("picker mic persisted and synced", !p.MicOn && !mic.Checked && !new SkillsSettings(saved).Mic);
                    mic.PerformClick();
                    t.Check("tray mic persisted and synced", p.MicOn && mic.Checked && new SkillsSettings(saved).Mic);
                    menu.Items[2].PerformClick();
                    t.Check("webcam persisted", new SkillsSettings(saved).Webcam);
                    foreach (int i in new[] { 0, 4, 5 }) menu.Items[i].PerformClick();
                    t.Check("record, open and quit handlers", action == "recordopenquit");
                    Command(box, Keys.Enter);
                    t.Check("Enter from title", p.IsDisposed && p.DialogResult == DialogResult.OK && p.Chosen.WindowId == "w1");
                }
            }
            finally { File.Delete(saved); }

            using (var p = Fake(icon, 120, true, 0))
            {
                var list = ListOf(p);
                list.Choose(list.EntryAt(6));
                list.DoubleClickRow(5);
                t.Check("double click", p.IsDisposed && p.DialogResult == DialogResult.OK && p.Chosen.WindowId == "w0");
            }
            using (var p = Fake(icon, 120, true, 0))
            {
                Command(ListOf(p), Keys.Enter);
                t.Check("Enter from list", p.IsDisposed && p.DialogResult == DialogResult.OK && p.Chosen.MonitorId == "m0");
            }
            using (var p = Fake(icon, 120, true, 0))
            {
                p.Close();
                t.Check("window close", p.IsDisposed && p.DialogResult == DialogResult.Cancel);
            }
            foreach (string label in new[] { "Start recording", "Cancel" })
            using (var p = Fake(icon, 120, true, 0))
            {
                Button(p, label).PerformClick();
                t.Check(label, p.IsDisposed && p.DialogResult == (label == "Cancel" ? DialogResult.Cancel : DialogResult.OK));
            }
            using (var p = new SkillsPicker(new List<MonitorInfo>(), new List<WindowInfo>(), Settings(true), icon, new FakeImages()))
            {
                ShowOffscreen(p);
                var start = Button(p, "Start recording");
                start.PerformClick();
                Command(ListOf(p), Keys.Enter);
                t.Check("no choice cannot start", !start.Enabled && p.Chosen == null && p.Visible && p.DialogResult == DialogResult.None);
                Command(Find<TextBox>(p), Keys.Escape);
                t.Check("Esc", p.IsDisposed && p.DialogResult == DialogResult.Cancel);
            }
            Console.WriteLine("Picker real path and tray: " + t.Passed + " passed, " + t.Failed + " failed");
            return t.Failed == 0 ? 0 : 1;
        }

        [STAThread]
        static int Main(string[] args)
        {
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                bool failed = false;
                Application.ThreadException += delegate(object sender, System.Threading.ThreadExceptionEventArgs e)
                {
                    failed = true;
                    Console.Error.WriteLine(e.Exception);
                };
                int result = Run(args);
                Application.DoEvents();
                return failed ? 1 : result;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                return 1;
            }
        }

        static int Run(string[] args)
        {
            Native.EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var icon = SkillsApp.MakeIcon())
            {
                if (Array.IndexOf(args, "--launch") >= 0) return LaunchChecks(icon);
                if (Array.IndexOf(args, "--real-path") >= 0) return RealPath(icon);
                int at = Array.IndexOf(args, "--shots");
                if (at >= 0 && at + 1 < args.Length) { Shots(args[at + 1], icon); return 0; }
                if (Array.IndexOf(args, "--assert") >= 0) return Assert(icon);
            }
            Console.Error.WriteLine("--shots DIR | --assert | --real-path | --launch");
            return 2;
        }
    }
}
