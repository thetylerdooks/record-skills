// Record Skills' picker window: what to record, a title, the microphone switch, Start. The design is docs/record-skills-ui.md
// (the Mac app implements the same spec). Every size below is in DIPs (pixels at 96 DPI) and goes through PickerStyle.S()
// exactly once: no WinForms autoscaling is involved anywhere.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RecordSkills
{
    /// Colours and fonts of the picker at one DPI. Light theme in a light palette: Paper, Ink, Graphite, Teal, Tally Red.
    sealed class PickerStyle : IDisposable
    {
        public static readonly Color Paper = PillLayout.Paper, Ink = PillLayout.Ink, Red = PillLayout.Red;
        public static readonly Color Card = Color.White, Line = Color.FromArgb(0xE2, 0xDE, 0xD5), LineStrong = Color.FromArgb(0xC4, 0xBF, 0xB3);
        public static readonly Color Graphite = Color.FromArgb(0x5B, 0x60, 0x6B), Teal = Color.FromArgb(0x1F, 0xA8, 0x9A);
        public static readonly Color TealTint = Mix(Card, Teal, 0.10), Hover = Color.FromArgb(0xFB, 0xFA, 0xF7), Faded = Color.FromArgb(0xA3, 0xA8, 0xB3);

        public readonly int Dpi;
        public readonly float Scale;
        public readonly Font Base, Strong, Small, SmallStrong, Title, Button;

        public PickerStyle(int dpi)
        {
            Dpi = dpi;
            Scale = dpi / 96f;
            Base = Make("Segoe UI", 13);
            Strong = Make("Segoe UI Semibold", 13);
            Small = Make("Segoe UI", 12);
            SmallStrong = Make("Segoe UI Semibold", 12);
            Title = Make("Segoe UI Semibold", 20);
            Button = Make("Segoe UI Semibold", 15);
        }

        Font Make(string family, float dip) { return new Font(family, dip * Scale, FontStyle.Regular, GraphicsUnit.Pixel); }

        public int S(float dip) { return (int)Math.Round(dip * Scale); }

        /// A hairline: 1 DIP, never thinner than one pixel.
        public int Hair { get { return Math.Max(1, S(1)); } }

        public static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        public void Dispose()
        {
            foreach (var f in new[] { Base, Strong, Small, SmallStrong, Title, Button }) f.Dispose();
        }
    }

    /// Rounded shapes and one-line text, shared by the picker's controls.
    static class PickerPaint
    {
        public const TextFormatFlags Line = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter;

        public static void Begin(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Max(0.01f, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var p = Round(r, radius))
            using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        /// An outline of `width` drawn wholly inside r.
        public static void Stroke(Graphics g, RectangleF r, float radius, Color c, float width)
        {
            r.Inflate(-width / 2, -width / 2);
            using (var p = Round(r, radius - width / 2))
            using (var pen = new Pen(c, width)) g.DrawPath(pen, p);
        }

        public static void Text(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags align)
        {
            TextRenderer.DrawText(g, s, f, r, c, Line | align);
        }

        public static Size Measure(string s, Font f)
        {
            return TextRenderer.MeasureText(s, f, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
    }

    /// The pictures in the list: a thumbnail of each screen and the icon of each window's app, made once when the picker
    /// opens. The picker disposes it, and with it every image it returned.
    class PickerImages : IDisposable
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, int[] ids, uint count, uint flags);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

        /// Large enough for a 96 x 54 DIP thumbnail and a 32 DIP icon at 200 %; drawn scaled down below that.
        public const int ThumbWidth = 192, ThumbHeight = 108, IconSize = 64;

        readonly List<Image> made = new List<Image>();
        readonly Dictionary<string, Image> icons = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);

        protected Image Keep(Image i)
        {
            made.Add(i);
            return i;
        }

        /// What the monitor shows right now, scaled down. Null when the screen cannot be read.
        public virtual Image Screen(MonitorInfo m)
        {
            try
            {
                double k = Math.Min((double)ThumbWidth / m.Bounds.Width, (double)ThumbHeight / m.Bounds.Height);
                var small = new Bitmap(Math.Max(1, (int)Math.Round(m.Bounds.Width * k)), Math.Max(1, (int)Math.Round(m.Bounds.Height * k)), PixelFormat.Format32bppRgb);
                Keep(small);
                using (var full = new Bitmap(m.Bounds.Width, m.Bounds.Height, PixelFormat.Format32bppRgb))
                {
                    using (var g = Graphics.FromImage(full)) g.CopyFromScreen(m.Bounds.Location, Point.Empty, m.Bounds.Size);
                    using (var g = Graphics.FromImage(small))
                    using (var wrap = new ImageAttributes())
                    {
                        wrap.SetWrapMode(WrapMode.TileFlipXY);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        g.DrawImage(full, new Rectangle(Point.Empty, small.Size), 0, 0, full.Width, full.Height, GraphicsUnit.Pixel, wrap);
                    }
                }
                return small;
            }
            catch (Exception e)
            {
                Log.Write("picker: no thumbnail of " + m.Id + ": " + e.Message);
                return null;
            }
        }

        /// The icon of the exe that owns the window. Null when the process cannot be read (elevated), when the window is
        /// hosted by another process than WindowInfo.Exe (a UWP app in its frame host) or when the exe has no icon.
        public virtual Image AppIcon(WindowInfo w)
        {
            string path;
            try
            {
                using (var p = Process.GetProcessById(w.Pid)) path = p.MainModule.FileName;
            }
            catch (Exception) { return null; }
            if (!string.Equals(Path.GetFileName(path), w.Exe, StringComparison.OrdinalIgnoreCase)) return null;
            Image icon;
            if (icons.TryGetValue(path, out icon)) return icon;
            var handle = new IntPtr[1];
            if (PrivateExtractIcons(path, 0, IconSize, IconSize, handle, new int[1], 1, 0) == 1 && handle[0] != IntPtr.Zero)
            {
                try { using (var i = Icon.FromHandle(handle[0])) icon = Keep(i.ToBitmap()); }
                finally { DestroyIcon(handle[0]); }
            }
            icons[path] = icon;
            return icon;
        }

        public void Dispose()
        {
            foreach (var i in made) i.Dispose();
            made.Clear();
            icons.Clear();
        }
    }

    /// The scrolling list of choices: a "Screens" section of cards with a thumbnail, then a "Windows" section of rows with
    /// the app's icon. One choice is selected at a time. It only scrolls vertically; a long text ends in an ellipsis.
    sealed partial class ChoiceList : Control
    {
        /// Free strip on the right of the rows, in DIPs, where the scrollbar thumb appears when the list scrolls.
        public const int Gutter = 16;
        const string ScreensHeader = "Screens", WindowsHeader = "Windows", EmptyHeader = "No screens or windows were found.";

        /// Where the pieces of one row are, in the control's pixels. Tag is empty when the row has no "Main" pill.
        public struct Parts
        {
            public Rectangle Bounds, Image, Name, Detail, Tag, Radio;
        }

        sealed class Row
        {
            public string Header;
            public SkillsPicker.Entry Entry;
            public int Top, Height;
        }

        readonly List<Row> rows = new List<Row>();
        readonly Image appIcon;
        PickerStyle st;
        int selected = -1, hover = -1, scroll, content, dragAt = -1;

        public event EventHandler SelectionChanged, Picked;

        public ChoiceList(List<SkillsPicker.Entry> screens, List<SkillsPicker.Entry> windows, Image appIcon)
        {
            this.appIcon = appIcon;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = "What to record";
            if (screens.Count > 0) rows.Add(new Row { Header = ScreensHeader });
            foreach (var e in screens) rows.Add(new Row { Entry = e });
            if (windows.Count > 0) rows.Add(new Row { Header = WindowsHeader });
            foreach (var e in windows) rows.Add(new Row { Entry = e });
            if (rows.Count == 0) rows.Add(new Row { Header = EmptyHeader });
        }

        public int RowCount { get { return rows.Count; } }
        public int ContentHeight { get { return content; } }
        public SkillsPicker.Entry Selected { get { return selected < 0 ? null : rows[selected].Entry; } }
        int RowWidth { get { return Width - st.S(Gutter); } }
        int MaxScroll { get { return Math.Max(0, content - Height); } }

        /// The choice in a row, null for a section label.
        public SkillsPicker.Entry EntryAt(int row) { return rows[row].Entry; }

        public void Restyle(PickerStyle style)
        {
            st = style;
            int y = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (i > 0) y += st.S(r.Header != null ? 14 : rows[i - 1].Header != null ? 0 : 6);
                r.Top = y;
                r.Height = st.S(r.Header != null ? 26 : r.Entry.MonitorId != null ? 72 : 48);
                y += r.Height;
            }
            content = y;
            SetScroll(scroll);
            Invalidate();
        }

        public void Choose(SkillsPicker.Entry e)
        {
            int i = rows.FindIndex(delegate (Row r) { return r.Entry == e; });
            if (i >= 0) SelectRow(i);
        }

        void SelectRow(int i)
        {
            if (i == selected) return;
            selected = i;
            AccessibleDescription = rows[i].Entry.Label;
            // The first choice of a section brings its label into view with it.
            int top = rows[i - 1].Header != null ? rows[i - 1].Top : rows[i].Top, bottom = rows[i].Top + rows[i].Height;
            if (top < scroll) SetScroll(top);
            else if (bottom > scroll + Height) SetScroll(bottom - Height);
            Invalidate();
            var h = SelectionChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        /// Moves the selection `by` choices (section labels are skipped), stopping at the ends.
        void Step(int by)
        {
            int at = selected, i = selected;
            for (int left = Math.Abs(by); left > 0;)
            {
                i += Math.Sign(by);
                if (i < 0 || i >= rows.Count) break;
                if (rows[i].Entry == null) continue;
                at = i;
                left--;
            }
            if (at >= 0) SelectRow(at);
        }

        void SetScroll(int to)
        {
            to = Math.Max(0, Math.Min(MaxScroll, to));
            if (to == scroll) return;
            scroll = to;
            Invalidate();
        }

        public Parts PartsOf(int row)
        {
            var r = rows[row];
            var e = r.Entry;
            var p = new Parts { Bounds = new Rectangle(0, r.Top - scroll, RowWidth, r.Height) };
            if (e == null) return p;
            var b = p.Bounds;
            int radio = st.S(18);
            p.Radio = new Rectangle(b.Right - st.S(16) - radio, b.Y + (b.Height - radio) / 2, radio, radio);
            int textRight = p.Radio.Left - st.S(12), x;
            bool screen = e.MonitorId != null;
            if (screen)
            {
                var box = new Rectangle(b.X + st.S(10), b.Y + st.S(9), st.S(96), st.S(54));
                p.Image = box;
                if (e.Image != null)
                {
                    double k = Math.Min((double)box.Width / e.Image.Width, (double)box.Height / e.Image.Height);
                    int w = Math.Max(1, (int)Math.Round(e.Image.Width * k)), h = Math.Max(1, (int)Math.Round(e.Image.Height * k));
                    p.Image = new Rectangle(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
                }
                x = box.Right + st.S(14);
            }
            else
            {
                int icon = st.S(32);
                p.Image = new Rectangle(b.X + st.S(12), b.Y + (b.Height - icon) / 2, icon, icon);
                x = p.Image.Right + st.S(12);
            }
            int nameH = st.S(20), detailH = st.S(18);
            if (string.IsNullOrEmpty(e.Detail)) p.Name = new Rectangle(x, b.Y, textRight - x, b.Height);
            else
            {
                int top = b.Y + (b.Height - nameH - detailH) / 2;
                p.Name = new Rectangle(x, top, textRight - x, nameH);
                p.Detail = new Rectangle(x, top + nameH, textRight - x, detailH);
            }
            if (e.Main)
            {
                int tagW = PickerPaint.Measure(SkillsPicker.MainTag, st.SmallStrong).Width + st.S(16), gap = st.S(8);
                p.Name.Width = Math.Max(0, Math.Min(PickerPaint.Measure(e.Name, st.Strong).Width, p.Name.Width - gap - tagW));
                p.Tag = new Rectangle(p.Name.Right + gap, p.Name.Y, tagW, nameH);
            }
            return p;
        }

        /// Scrollbar thumb; empty when everything fits.
        Rectangle Thumb()
        {
            if (MaxScroll == 0) return Rectangle.Empty;
            int h = Math.Max(st.S(28), (int)((long)Height * Height / content));
            return new Rectangle(RowWidth + st.S(7), (int)((long)scroll * (Height - h) / MaxScroll), st.S(4), h);
        }

        int RowAt(Point p)
        {
            if (p.X >= RowWidth) return -1;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Entry != null && p.Y >= rows[i].Top - scroll && p.Y < rows[i].Top - scroll + rows[i].Height) return i;
            return -1;
        }

        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            PickerPaint.Begin(g);
            g.Clear(PickerStyle.Paper);
            for (int i = 0; i < rows.Count; i++)
            {
                var p = PartsOf(i);
                if (p.Bounds.Bottom <= 0 || p.Bounds.Top >= Height) continue;
                if (rows[i].Entry == null) PickerPaint.Text(g, rows[i].Header, st.SmallStrong, new Rectangle(st.S(2), p.Bounds.Y, p.Bounds.Width - st.S(2), p.Bounds.Height - st.S(4)), PickerStyle.Graphite, TextFormatFlags.Left);
                else PaintChoice(g, rows[i].Entry, p, i == selected, i == hover);
            }
            // Rows that continue past an edge fade into the window instead of being cut.
            int fade = st.S(20);
            if (scroll > 0) Fade(g, new Rectangle(0, 0, RowWidth, fade), 270);
            if (scroll < MaxScroll) Fade(g, new Rectangle(0, Height - fade, RowWidth, fade), 90);
            var thumb = Thumb();
            if (!thumb.IsEmpty) PickerPaint.Fill(g, thumb, thumb.Width / 2f, dragAt >= 0 ? PickerStyle.Graphite : PickerStyle.LineStrong);
        }

        static void Fade(Graphics g, Rectangle r, float towards)
        {
            using (var b = new LinearGradientBrush(Rectangle.Inflate(r, 0, 1), Color.FromArgb(0, PickerStyle.Paper), PickerStyle.Paper, towards)) g.FillRectangle(b, r);
        }

        void PaintChoice(Graphics g, SkillsPicker.Entry e, Parts p, bool on, bool hot)
        {
            float radius = st.S(12);
            PickerPaint.Fill(g, p.Bounds, radius, on ? PickerStyle.TealTint : hot ? PickerStyle.Hover : PickerStyle.Card);
            if (on) PickerPaint.Stroke(g, p.Bounds, radius, PickerStyle.Teal, st.S(2));
            else PickerPaint.Stroke(g, p.Bounds, radius, hot ? PickerStyle.LineStrong : PickerStyle.Line, st.Hair);
            Color back = on ? PickerStyle.TealTint : hot ? PickerStyle.Hover : PickerStyle.Card;

            if (e.MonitorId != null) PaintThumbnail(g, e.Image, p.Image);
            else g.DrawImage(e.Image ?? appIcon, p.Image);

            PickerPaint.Text(g, e.Name, st.Strong, p.Name, PickerStyle.Ink, TextFormatFlags.Left);
            if (!p.Detail.IsEmpty) PickerPaint.Text(g, e.Detail, st.Small, p.Detail, PickerStyle.Graphite, TextFormatFlags.Left);
            if (!p.Tag.IsEmpty)
            {
                Color pill = PickerStyle.Mix(back, PickerStyle.Teal, 0.16);
                PickerPaint.Fill(g, p.Tag, p.Tag.Height / 2f, pill);
                PickerPaint.Text(g, SkillsPicker.MainTag, st.SmallStrong, p.Tag, PickerStyle.Mix(PickerStyle.Teal, PickerStyle.Ink, 0.45), TextFormatFlags.HorizontalCenter);
            }

            if (on)
            {
                PickerPaint.Fill(g, p.Radio, p.Radio.Width / 2f, PickerStyle.Teal);
                var dot = RectangleF.Inflate(p.Radio, -st.S(5.5f), -st.S(5.5f));
                PickerPaint.Fill(g, dot, dot.Width / 2, Color.White);
            }
            else
            {
                PickerPaint.Fill(g, p.Radio, p.Radio.Width / 2f, PickerStyle.Card);
                PickerPaint.Stroke(g, p.Radio, p.Radio.Width / 2f, PickerStyle.LineStrong, st.S(1.5f));
            }
        }

        /// The screen's thumbnail with rounded corners, or a monitor glyph when there is none.
        void PaintThumbnail(Graphics g, Image image, Rectangle r)
        {
            float radius = st.S(6);
            if (image != null)
            {
                using (var shape = PickerPaint.Round(r, radius))
                using (var picture = new TextureBrush(image, WrapMode.TileFlipXY))
                {
                    picture.TranslateTransform(r.X, r.Y);
                    picture.ScaleTransform((float)r.Width / image.Width, (float)r.Height / image.Height);
                    g.FillPath(picture, shape);
                }
                PickerPaint.Stroke(g, r, radius, PickerStyle.LineStrong, st.Hair);
                return;
            }
            PickerPaint.Fill(g, r, radius, PickerStyle.Paper);
            PickerPaint.Stroke(g, r, radius, PickerStyle.Line, st.Hair);
            int w = st.S(34), h = st.S(22), stem = st.S(5);
            var screen = new Rectangle(r.X + (r.Width - w) / 2, r.Y + (r.Height - h - stem) / 2, w, h);
            PickerPaint.Stroke(g, screen, st.S(3), PickerStyle.Graphite, st.S(2));
            using (var b = new SolidBrush(PickerStyle.Graphite))
            {
                g.FillRectangle(b, screen.X + w / 2 - st.S(1), screen.Bottom, st.S(2), stem - st.S(2));
                g.FillRectangle(b, screen.X + w / 2 - st.S(7), screen.Bottom + stem - st.S(2), st.S(14), st.S(2));
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button != MouseButtons.Left) return;
            var thumb = Thumb();
            if (!thumb.IsEmpty && e.X >= RowWidth)
            {
                // Outside the thumb the click brings the thumb's middle under the pointer, and the drag goes on from there.
                dragAt = thumb.Contains(e.Location) ? e.Y - thumb.Y : thumb.Height / 2;
                DragTo(e.Y);
                return;
            }
            int i = RowAt(e.Location);
            if (i >= 0) SelectRow(i);
        }

        void DragTo(int y)
        {
            int travel = Height - Thumb().Height;
            if (travel > 0) SetScroll((int)((long)(y - dragAt) * MaxScroll / travel));
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragAt >= 0) { DragTo(e.Y); return; }
            int i = RowAt(e.Location);
            if (i == hover) return;
            hover = i;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragAt < 0) return;
            dragAt = -1;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = -1;
            Invalidate();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            int row = RowAt(e.Location);
            if (e.Button != MouseButtons.Left || row < 0) return;
            SelectRow(row);
            var h = Picked;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            SetScroll(scroll - e.Delta * st.S(54) / 120);
            hover = RowAt(PointToClient(Cursor.Position));
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Up: case Keys.Down: case Keys.Home: case Keys.End: case Keys.PageUp: case Keys.PageDown: return true;
                default: return base.IsInputKey(keyData);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int page = Math.Max(1, Height / st.S(54));
            switch (e.KeyCode)
            {
                case Keys.Up: Step(-1); break;
                case Keys.Down: Step(1); break;
                case Keys.PageUp: Step(-page); break;
                case Keys.PageDown: Step(page); break;
                case Keys.Home: Step(-rows.Count); break;
                case Keys.End: Step(rows.Count); break;
                default: return;
            }
            e.Handled = true;
        }
    }

    /// The title box: a native text box inside a rounded white field, with a cue while it is empty.
    sealed class PickerTitleField : Control
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wparam, string lparam);
        const int EM_SETCUEBANNER = 0x1501;
        const string Cue = "Goes in the transcript heading";

        public readonly TextBox Box = new TextBox { BorderStyle = BorderStyle.None, MaxLength = 120, AccessibleName = SkillsPicker.TitleLabel };
        PickerStyle st;

        public PickerTitleField()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Box.BackColor = PickerStyle.Card;
            Box.ForeColor = PickerStyle.Ink;
            Box.HandleCreated += delegate { SendMessage(Box.Handle, EM_SETCUEBANNER, (IntPtr)1, Cue); };
            Box.GotFocus += delegate { Invalidate(); };
            Box.LostFocus += delegate { Invalidate(); };
            Controls.Add(Box);
        }

        public void Restyle(PickerStyle style)
        {
            st = style;
            Box.Font = st.Base;
            Place();
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (st != null) Place();
        }

        void Place()
        {
            int inset = st.S(14), h = Box.PreferredHeight;
            Box.SetBounds(inset, (Height - h) / 2, Math.Max(0, Width - 2 * inset), h);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Box.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            PickerPaint.Begin(g);
            g.Clear(PickerStyle.Paper);
            float radius = st.S(10);
            PickerPaint.Fill(g, ClientRectangle, radius, PickerStyle.Card);
            if (Box.Focused) PickerPaint.Stroke(g, ClientRectangle, radius, PickerStyle.Teal, st.S(2));
            else PickerPaint.Stroke(g, ClientRectangle, radius, PickerStyle.LineStrong, st.Hair);
        }
    }

    /// A labelled on/off switch across its whole width: the label on the left, the track and knob on the right.
    sealed class PickerSwitch : Control
    {
        PickerStyle st;
        bool on;

        /// Raised when the user flips the switch (not when On is assigned).
        public event EventHandler Toggled;

        public PickerSwitch(string label)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Text = label;
            TabStop = true;
            AccessibleRole = AccessibleRole.CheckButton;
            AccessibleName = label;
            Describe();
        }

        public bool On
        {
            get { return on; }
            set
            {
                if (on == value) return;
                on = value;
                Describe();
                Invalidate();
            }
        }

        void Describe() { AccessibleDescription = on ? "On" : "Off"; }

        public void Restyle(PickerStyle style)
        {
            st = style;
            Invalidate();
        }

        /// The track, right-aligned and centred vertically.
        public Rectangle Track
        {
            get
            {
                int w = st.S(40), h = st.S(22);
                return new Rectangle(Width - w - st.S(2), (Height - h) / 2, w, h);
            }
        }

        void Flip()
        {
            On = !on;
            var h = Toggled;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Left) Flip();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode != Keys.Space) return;
            Flip();
            e.Handled = true;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            PickerPaint.Begin(g);
            g.Clear(PickerStyle.Paper);
            var track = Track;
            PickerPaint.Text(g, Text, st.Strong, new Rectangle(0, 0, track.Left - st.S(12), Height), PickerStyle.Ink, TextFormatFlags.Left);
            PickerPaint.Fill(g, track, track.Height / 2f, on ? PickerStyle.Teal : PickerStyle.LineStrong);
            int knob = track.Height - 2 * st.S(3);
            var k = new Rectangle(on ? track.Right - st.S(3) - knob : track.Left + st.S(3), track.Top + st.S(3), knob, knob);
            PickerPaint.Fill(g, k, knob / 2f, Color.White);
            if (Focused && ShowFocusCues) PickerPaint.Stroke(g, Rectangle.Inflate(track, st.S(2), st.S(2)), track.Height / 2f + st.S(2), PickerStyle.Ink, st.Hair);
        }
    }

    /// A button drawn here, so its label cannot go missing: the big primary one (Start recording) or a quiet text one (Cancel).
    sealed class PickerButton : Control
    {
        readonly bool primary;
        PickerStyle st;
        bool hot, down;

        public PickerButton(string label, bool primary)
        {
            this.primary = primary;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            SetStyle(ControlStyles.StandardDoubleClick, false);
            Text = label;
            TabStop = true;
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleName = label;
        }

        public void Restyle(PickerStyle style)
        {
            st = style;
            Invalidate();
        }

        /// The quiet button's width: its label plus 8 DIP on each side.
        public int TextWidth { get { return PickerPaint.Measure(Text, st.Base).Width + 2 * st.S(8); } }

        void Set(ref bool flag, bool value)
        {
            if (flag == value) return;
            flag = value;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Set(ref hot, true); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Set(ref hot, false); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Set(ref down, e.Button == MouseButtons.Left); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Set(ref down, false); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        public void PerformClick()
        {
            if (Enabled) OnClick(EventArgs.Empty);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode != Keys.Space) return;
            PerformClick();
            e.Handled = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            PickerPaint.Begin(g);
            g.Clear(PickerStyle.Paper);
            bool ring = Focused && ShowFocusCues;
            if (primary)
            {
                float radius = st.S(12);
                Color fill = !Enabled ? PickerStyle.Line : PickerStyle.Mix(PickerStyle.Red, PickerStyle.Ink, down ? 0.22 : hot ? 0.10 : 0);
                PickerPaint.Fill(g, ClientRectangle, radius, fill);
                if (ring)
                {
                    PickerPaint.Stroke(g, ClientRectangle, radius, PickerStyle.Ink, st.S(2));
                    PickerPaint.Stroke(g, Rectangle.Inflate(ClientRectangle, -st.S(2), -st.S(2)), radius - st.S(2), Color.White, st.Hair);
                }
                PickerPaint.Text(g, Text, st.Button, ClientRectangle, Enabled ? Color.White : PickerStyle.Faded, TextFormatFlags.HorizontalCenter);
                return;
            }
            if (hot || down) PickerPaint.Fill(g, ClientRectangle, st.S(8), down ? PickerStyle.Line : PickerStyle.Mix(PickerStyle.Paper, PickerStyle.Line, 0.6));
            if (ring) PickerPaint.Stroke(g, ClientRectangle, st.S(8), PickerStyle.Ink, st.Hair);
            PickerPaint.Text(g, Text, st.Base, ClientRectangle, hot || down || ring ? PickerStyle.Ink : PickerStyle.Graphite, TextFormatFlags.HorizontalCenter);
        }
    }

    /// Where everything in the picker is, in pixels at one scale. The list gets the height its rows need, up to what is
    /// left of the 660 DIP window (or of maxClientHeight, when the screen is small); everything else has a fixed height.
    sealed class PickerLayout
    {
        public const int WidthDip = 520, HeightDip = 660, Pad = 24, MinListDip = 120;

        public readonly Size Client;
        public readonly Rectangle Logo, Wordmark, Hint, List, TitleLabel, Title, Mic, Start, Foot, Cancel;

        public PickerLayout(PickerStyle st, int listContent, int maxClientHeight, int cancelWidth)
        {
            int w = st.S(WidthDip), pad = st.S(Pad), inner = w - 2 * pad;
            Logo = new Rectangle(pad, st.S(22), st.S(26), st.S(26));
            Wordmark = new Rectangle(Logo.Right + st.S(10), st.S(20), inner - Logo.Width - st.S(10), st.S(30));
            Hint = new Rectangle(pad, Wordmark.Bottom + st.S(6), inner, st.S(20));
            int top = Hint.Bottom + st.S(14);
            int[] gap = { st.S(16), st.S(6), st.S(12), st.S(14), st.S(10), st.S(16) };
            int[] high = { st.S(20), st.S(40), st.S(32), st.S(48), st.S(28) };
            int below = 0;
            foreach (int n in gap) below += n;
            foreach (int n in high) below += n;
            int room = Math.Min(st.S(HeightDip), maxClientHeight) - top - below;
            List = new Rectangle(pad, top, inner + st.S(ChoiceList.Gutter), Math.Max(st.S(MinListDip), Math.Min(listContent, room)));
            int y = List.Bottom + gap[0];
            TitleLabel = new Rectangle(pad, y, inner, high[0]);
            y += high[0] + gap[1];
            Title = new Rectangle(pad, y, inner, high[1]);
            y += high[1] + gap[2];
            Mic = new Rectangle(pad, y, inner, high[2]);
            y += high[2] + gap[3];
            Start = new Rectangle(pad, y, inner, high[3]);
            y += high[3] + gap[4];
            Cancel = new Rectangle(w - pad + st.S(8) - cancelWidth, y, cancelWidth, high[4]);
            Foot = new Rectangle(pad, y, Cancel.Left - st.S(8) - pad, high[4]);
            Client = new Size(w, y + high[4] + gap[5]);
        }
    }

    /// What to record: the screens, then the open windows; a title for the transcript; the microphone; Start. Esc cancels.
    sealed partial class SkillsPicker : Form
    {
        public const string MainTag = "Main", TitleLabel = "Title (optional)";
        const string HintText = "Pick what to record, then press Start.", FootText = "Ctrl+Shift+R stops the recording";

        public class Entry
        {
            public string Label, MonitorId, WindowId, Title;
            /// As shown: the screen or app name, the line under it ("5120 x 2160" or the window title), the Main pill and
            /// the thumbnail or icon (null: a glyph or the app's own icon is drawn).
            public string Name, Detail;
            public bool Main;
            public Image Image;
            public override string ToString() { return Label; }
        }

        readonly PickerImages images;
        readonly Bitmap appIcon;
        readonly ChoiceList list;
        readonly PickerTitleField title = new PickerTitleField();
        readonly PickerSwitch mic = new PickerSwitch("Microphone");
        readonly PickerButton start = new PickerButton("Start recording", true), cancel = new PickerButton("Cancel", false);
        PickerStyle st;
        bool titleTyped, filling;

        public Entry Chosen { get { return list.Selected; } }
        public string TitleText { get { return title.Box.Text.Trim(); } }
        public bool MicOn { get { return mic.On; } set { mic.On = value; } }
        public PickerLayout Plan { get; private set; }

        /// The picker disposes `images`.
        public SkillsPicker(List<MonitorInfo> monitors, List<WindowInfo> windows, SkillsSettings settings, Icon icon, PickerImages images = null)
        {
            this.images = images ?? new PickerImages();
            appIcon = icon.ToBitmap();
            Text = App.Name;
            Icon = icon;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = PickerStyle.Paper;
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;

            var screens = new List<Entry>();
            var apps = new List<Entry>();
            Entry first = null;
            int own;
            using (var process = Process.GetCurrentProcess()) own = process.Id;
            foreach (var m in monitors)
            {
                string name = string.IsNullOrEmpty(m.FriendlyName) ? "Screen " + (m.Index + 1) : m.FriendlyName, size = m.Bounds.Width + " x " + m.Bounds.Height;
                var e = new Entry
                {
                    MonitorId = m.Id, Name = name, Detail = size, Main = m.Primary, Image = this.images.Screen(m),
                    Label = "Screen " + (m.Index + 1) + (string.IsNullOrEmpty(m.FriendlyName) ? "" : ": " + m.FriendlyName) + " (" + size + (m.Primary ? ", main" : "") + ")",
                };
                screens.Add(e);
                if (m.Primary) first = e;
            }
            foreach (var w in windows)
            {
                if (w.Pid == own) continue;
                string t = (w.Title ?? "").Trim();
                apps.Add(new Entry { WindowId = w.Id, Title = t, Name = w.App, Detail = t, Image = this.images.AppIcon(w), Label = t.Length == 0 ? w.App : w.App + " - " + t });
            }
            if (first == null) first = screens.Count > 0 ? screens[0] : apps.Count > 0 ? apps[0] : null;

            list = new ChoiceList(screens, apps, appIcon) { TabIndex = 0 };
            title.TabIndex = 1;
            title.Box.TabIndex = 0;
            mic.TabIndex = 2;
            start.TabIndex = 3;
            cancel.TabIndex = 4;
            mic.On = settings.Mic;
            Controls.AddRange(new Control[] { list, title, mic, start, cancel });

            list.SelectionChanged += delegate
            {
                start.Enabled = true;
                if (titleTyped) return;
                filling = true;
                title.Box.Text = Chosen.Title ?? "";
                filling = false;
            };
            title.Box.TextChanged += delegate { if (!filling) titleTyped = title.Box.Text.Length > 0; };
            mic.Toggled += delegate { settings.SetMic(mic.On); };
            list.Picked += delegate { Go(); };
            start.Click += delegate { Go(); };
            cancel.Click += delegate { Close(); };

            start.Enabled = false;
            Point cursor = Cursor.Position;
            ApplyDpi(Native.DpiAt(cursor), Screen.FromPoint(cursor).WorkingArea, null);
            if (first != null) list.Choose(first);
            ActiveControl = list;
        }

        /// The one place sizes come from: fonts and every rectangle are rebuilt for this DPI, the window takes the size of
        /// its content (at most 80 % of the screen's working area high) and goes to `at`, or to the middle of `area`.
        void ApplyDpi(int dpi, Rectangle area, Point? at)
        {
            var old = st;
            // Control.Font keeps the existing instance when the new font compares equal.
            if (old == null || old.Dpi != dpi) st = new PickerStyle(dpi);
            list.Restyle(st);
            title.Restyle(st);
            mic.Restyle(st);
            start.Restyle(st);
            cancel.Restyle(st);
            Plan = new PickerLayout(st, list.ContentHeight, (int)(area.Height * 0.8) - (Height - ClientSize.Height), cancel.TextWidth);
            ClientSize = Plan.Client;
            // The caption is sized for the window's own DPI, which ClientSize (system DPI) may have got wrong.
            if (IsHandleCreated && ClientSize != Plan.Client) Size = new Size(Width + Plan.Client.Width - ClientSize.Width, Height + Plan.Client.Height - ClientSize.Height);
            list.Bounds = Plan.List;
            title.Bounds = Plan.Title;
            mic.Bounds = Plan.Mic;
            start.Bounds = Plan.Start;
            cancel.Bounds = Plan.Cancel;
            Location = at ?? new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
            if (old != null && old != st) old.Dispose();
            Invalidate(true);
        }

        void Go()
        {
            if (Chosen == null) return;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.None) DialogResult = DialogResult.Cancel;
            base.OnFormClosing(e);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var screen = Screen.FromRectangle(Bounds);
            ApplyDpi(Native.DpiForWindow(Handle, screen.Bounds.Location), screen.WorkingArea, null);
        }

        internal Func<bool> QuitRequested;

        protected override void WndProc(ref Message m)
        {
            if (SkillsApp.HandleSessionEnd(ref m, QuitRequested)) return;
            if (m.Msg == Native.WM_DPICHANGED)
            {
                var to = ((Native.RECT)Marshal.PtrToStructure(m.LParam, typeof(Native.RECT))).ToRectangle();
                ApplyDpi((int)((long)m.WParam & 0xFFFF), Screen.FromRectangle(to).WorkingArea, to.Location);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape || (keyData == Keys.Enter && cancel.Focused))
            {
                Close();
                return true;
            }
            if (keyData == Keys.Enter)
            {
                Go();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            PickerPaint.Begin(g);
            PickerPaint.Fill(g, Plan.Logo, Plan.Logo.Width / 2f, PickerStyle.Ink);
            var dot = RectangleF.Inflate(Plan.Logo, -st.S(7.5f), -st.S(7.5f));
            PickerPaint.Fill(g, dot, dot.Width / 2, PickerStyle.Red);
            PickerPaint.Text(g, App.Name, st.Title, Plan.Wordmark, PickerStyle.Ink, TextFormatFlags.Left);
            PickerPaint.Text(g, HintText, st.Base, Plan.Hint, PickerStyle.Graphite, TextFormatFlags.Left);
            PickerPaint.Text(g, TitleLabel, st.Strong, Plan.TitleLabel, PickerStyle.Ink, TextFormatFlags.Left);
            PickerPaint.Text(g, FootText, st.Small, Plan.Foot, PickerStyle.Graphite, TextFormatFlags.Left);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && st != null)
            {
                images.Dispose();
                appIcon.Dispose();
                st.Dispose();
                st = null;
            }
        }
    }
}
