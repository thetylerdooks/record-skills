// Record Skills for Windows: a tray app that records a monitor or a window and
// saves each recording as its own folder (video.mp4 + transcript) in Downloads: "Skill Recorded (11, December)". No server, no
// pairing, no upload, no update: nothing here opens a network connection.
// Compiled with Recorder.cs, SkillsPicker.cs and SkillsOutput.cs: -main:RecordSkills.App -define:RECORD_SKILLS
// (windows/build.mjs). C# 5 / .NET Framework 4.8, in-box csc.exe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Record Skills")]
[assembly: System.Reflection.AssemblyProduct("Record Skills")]
[assembly: System.Reflection.AssemblyDescription("Record Skills")]
[assembly: System.Reflection.AssemblyVersion("0.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("0.1.0.1")]

namespace RecordSkills
{
    static class App
    {
        public const string Name = "Record Skills";
        public const string Version = "0.1.0";
        /// Longest recording: 2 h.
        public const int MaxSeconds = 7200;

        const string InstanceMutex = @"Local\RecordSkills";
        internal enum Launch { Picker, Smoke, Process, SelfTest, Quit, Invalid }

        internal static Launch Classify(string[] args, out int smoke)
        {
            smoke = 0;
            if (Array.IndexOf(args, "--selftest-skills") >= 0) return Launch.SelfTest;
            if (Array.IndexOf(args, "--process") >= 0) return Launch.Process;
            if (Array.IndexOf(args, "--quit") >= 0) return Launch.Quit;
            int at = Array.IndexOf(args, "--smoke");
            if (at < 0) return Launch.Picker;
            return at + 1 < args.Length && int.TryParse(args[at + 1], out smoke) && smoke >= 1 && smoke <= 600
                ? Launch.Smoke : Launch.Invalid;
        }

        [STAThread]
        static int Main(string[] args)
        {
            int smoke;
            Launch launch = Classify(args, out smoke);
            if (launch == Launch.Quit) return SkillsApp.Hub.RequestQuit(InstanceMutex);
            if (launch == Launch.SelfTest) return SkillsOutput.Cli(new[] { "--selftest" });
            if (launch == Launch.Process) return SkillsOutput.Cli(args);
            if (launch == Launch.Invalid)
            {
                Console.Error.WriteLine("--smoke SECONDS (1-600)");
                return 2;
            }
            bool first;
            using (new Mutex(true, InstanceMutex, out first))
            {
                if (!first) return SkillsApp.Hub.Relaunch(launch, SkillsApp.Hub.Title);
                Native.EnableDpiAwareness();
                string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
                Directory.CreateDirectory(data);
                Log.PathName = Path.Combine(data, "record-skills.log");
                Log.Write(Name + " " + Version + " started, dpi " + Native.DpiMode);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate (object s, ThreadExceptionEventArgs e) { Log.Write("ui: " + e.Exception); };
                using (var app = new SkillsApp(data, smoke))
                {
                    Application.Run(app);
                    if (smoke > 0)
                    {
                        if (app.Failed || app.SavedFolder == null) return 1;
                        string message = "saved " + app.SavedFolder;
                        Log.Write(message);
                        Console.WriteLine(message);
                        return 0;
                    }
                    Log.Write("quit");
                    return app.Failed ? 1 : 0;
                }
            }
        }
    }

    /// mic / webcam choices in settings.txt (key=0|1 lines). Defaults: mic on, webcam off.
    class SkillsSettings
    {
        readonly string path;
        public bool Mic = true, Webcam;

        public SkillsSettings(string path)
        {
            this.path = path;
            try
            {
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 1) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    if (k == "mic") Mic = v == "1";
                    else if (k == "webcam") Webcam = v == "1";
                }
            }
            catch (Exception e) { Log.Write("settings: " + e.Message); }
        }

        public event Action MicChanged;

        public void SetMic(bool value)
        {
            Mic = value;
            Save();
            var changed = MicChanged;
            if (changed != null) changed();
        }

        public void Save()
        {
            try { File.WriteAllLines(path, new[] { "mic=" + (Mic ? "1" : "0"), "webcam=" + (Webcam ? "1" : "0") }); }
            catch (Exception e) { Log.Write("settings: " + e.Message); }
        }
    }

    /// The tray app and the recorder's host: status goes to the tray, the finished files go to SkillsOutput.
    sealed class SkillsApp : ApplicationContext, IRecorderHost
    {
        const string Name = App.Name;
        const int HotkeyId = 1;

        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

        /// Never shown: owns the hotkey and is the UI thread's BeginInvoke target.
        internal sealed class Hub : Form
        {
            internal const string Title = "Record Skills {10BDDAFF-8CD5-456A-A91E-D8BD72D32561}";
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
            [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
            [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint pid);
            [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
            static readonly int showPicker = RegisterWindowMessage(Title);
            static readonly int quitMessage = RegisterWindowMessage(Title + " quit");

            internal static int RequestQuit(string mutexName)
            {
                var timer = Stopwatch.StartNew();
                bool sent = false;
                while (timer.ElapsedMilliseconds < 60000)
                {
                    // Don't keep the named object alive while waiting for its owner to exit.
                    Mutex instance;
                    if (!Mutex.TryOpenExisting(mutexName, out instance)) return 0;
                    instance.Dispose();
                    if (!sent && quitMessage != 0)
                    {
                        IntPtr hwnd = FindWindow(null, Title);
                        sent = hwnd != IntPtr.Zero && PostMessage(hwnd, quitMessage, IntPtr.Zero, IntPtr.Zero);
                    }
                    Thread.Sleep(100);
                }
                return 1;
            }

            public event Action Launched;
            public Func<bool> QuitRequested;
            public event Action Hotkey;

            internal void QueueStartup(int smoke, Action startSmoke)
            {
                BeginInvoke(smoke > 0 ? startSmoke : Launched);
            }

            // The mutex can exist briefly before the hidden window. Its caption is independent of the install path.
            internal static int Relaunch(App.Launch launch, string title)
            {
                if (launch != App.Launch.Picker || showPicker == 0) return 1;
                for (int i = 0; i < 60; i++)
                {
                    IntPtr hwnd = FindWindow(null, title);
                    uint pid;
                    if (hwnd != IntPtr.Zero && GetWindowThreadProcessId(hwnd, out pid) != 0)
                    {
                        AllowSetForegroundWindow(pid);
                        if (PostMessage(hwnd, showPicker, IntPtr.Zero, IntPtr.Zero)) return 0;
                    }
                    Thread.Sleep(50);
                }
                return 1;
            }

            protected override void WndProc(ref Message m)
            {
                if (quitMessage != 0 && m.Msg == quitMessage && QuitRequested != null)
                {
                    Log.Write("quit requested by --quit");
                    QuitRequested();
                    return;
                }
                if (m.Msg == 0x0010 /* WM_CLOSE */ && QuitRequested != null)
                {
                    QuitRequested();
                    return;
                }
                if (HandleSessionEnd(ref m, QuitRequested)) return;
                if (showPicker != 0 && m.Msg == showPicker) { var show = Launched; if (show != null) show(); return; }
                if (m.Msg == 0x0312 /* WM_HOTKEY */ && (int)m.WParam == HotkeyId) { var h = Hotkey; if (h != null) h(); }
                base.WndProc(ref m);
            }
        }

        internal static bool HandleSessionEnd(ref Message m, Func<bool> quit)
        {
            if (quit == null) return false;
            switch (m.Msg)
            {
                case 0x0011: // WM_QUERYENDSESSION
                    // Let Windows end the session only once the recording is safe.
                    m.Result = quit() ? new IntPtr(1) : IntPtr.Zero;
                    break;
                case 0x0016: // WM_ENDSESSION
                    if (m.WParam != IntPtr.Zero) quit();
                    break;
                default: return false;
            }
            return true;
        }

        readonly string dataDir;
        readonly SkillsSettings settings;
        readonly Hub hub = new Hub();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly Icon icon;
        readonly Recorder rec;
        readonly bool hotkey;
        Config cfg;
        WindowsFfmpegBackend backend;
        string ffmpeg;
        SkillsPicker picker;
        /// The recording under way (set on the UI thread before Recorder.Start, read by Deliver).
        string title;
        DateTime started;
        /// The folder of the last recording this run saved.
        public string SavedFolder { get; private set; }
        bool finishing, quitting;
        int saving;
        readonly int smokeSeconds;
        public bool Failed { get; private set; }

        public Config Cfg { get { return cfg; } }
        public ICaptureBackend Capture { get { return backend; } }
        public IDeviceCatalog Catalog { get { return backend; } }
        public string WorkDir { get { return Path.Combine(dataDir, "tmp"); } }

        /// smokeSeconds > 0 (--smoke SECONDS): a test run with no input. It records the primary screen without mic or webcam,
        /// stops after that many seconds, saves like a normal recording (no Explorer window) and exits.
        public SkillsApp(string dataDir, int smokeSeconds)
        {
            this.dataDir = dataDir;
            this.smokeSeconds = smokeSeconds;
            settings = new SkillsSettings(Path.Combine(dataDir, "settings.txt"));
            rec = new Recorder(this);
            rec.Finished += delegate { Post(delegate { finishing = false; Refresh(); }); };
            hub.Launched += OnLaunch;
            hub.QuitRequested = RequestShutdown;
            hub.Text = Hub.Title;
            IntPtr handle = hub.Handle;
            hub.Hotkey += OnHotkey;
            hotkey = RegisterHotKey(handle, HotkeyId, 0x0002 | 0x0004 | 0x4000 /* CONTROL | SHIFT | NOREPEAT */, (uint)Keys.R);
            if (!hotkey) Log.Write("hotkey Ctrl+Shift+R not registered (in use by another app): error " + Marshal.GetLastWin32Error());

            icon = MakeIcon();
            tray.Icon = icon;
            tray.ContextMenuStrip = BuildMenu(settings, OpenPicker, OpenLast, Quit,
                delegate { return !rec.Busy; }, delegate { if (picker != null) picker.MicOn = settings.Mic; });
            tray.MouseClick += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) OpenPicker(); };
            Refresh();
            tray.Visible = true;
            hub.QueueStartup(smokeSeconds, StartSmoke);
        }

        internal static bool CanShowOnLaunch(int smoke, bool busy, int saves, bool quitting)
        {
            return smoke == 0 && !busy && saves == 0 && !quitting;
        }

        void OnLaunch()
        {
            if (CanShowOnLaunch(smokeSeconds, rec.Busy, Volatile.Read(ref saving), quitting)) OpenPicker();
            else Log.Write("Launch ignored while recording, saving or quitting.");
        }

        internal static ContextMenuStrip BuildMenu(SkillsSettings settings, Action record, Action openLast, Action quit,
            Func<bool> canRecord, Action syncPicker)
        {
            var menu = new ContextMenuStrip();
            var recordItem = new ToolStripMenuItem("Record...", null, delegate { record(); });
            var mic = new ToolStripMenuItem("Microphone") { CheckOnClick = true, Checked = settings.Mic };
            var cam = new ToolStripMenuItem("Webcam") { CheckOnClick = true, Checked = settings.Webcam };
            mic.Click += delegate { settings.SetMic(mic.Checked); };
            cam.Click += delegate { settings.Webcam = cam.Checked; settings.Save(); };
            Action sync = delegate { mic.Checked = settings.Mic; syncPicker(); };
            settings.MicChanged += sync;
            menu.Disposed += delegate { settings.MicChanged -= sync; };
            menu.Items.Add(recordItem);
            menu.Items.Add(mic);
            menu.Items.Add(cam);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open last recording", null, delegate { openLast(); });
            menu.Items.Add("Quit", null, delegate { quit(); });
            menu.Opening += delegate { recordItem.Enabled = canRecord(); };
            return menu;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (hotkey && !hub.IsDisposed) UnregisterHotKey(hub.Handle, HotkeyId);
                tray.Visible = false;
                if (picker != null) picker.Dispose();
                var menu = tray.ContextMenuStrip;
                tray.ContextMenuStrip = null;
                tray.Dispose();
                if (menu != null) menu.Dispose();
                hub.Dispose();
                icon.Dispose();
            }
            base.Dispose(disposing);
        }

        public static Icon MakeIcon()
        {
            using (Stream ico = typeof(App).Assembly.GetManifestResourceStream("icon.ico"))
                if (ico != null) return new Icon(ico, SystemInformation.SmallIconSize);
            using (var b = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(b))
                using (var back = new SolidBrush(Color.FromArgb(32, 34, 40)))
                using (var dot = new SolidBrush(Color.FromArgb(235, 64, 52)))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    g.FillEllipse(back, 1, 1, 30, 30);
                    g.FillEllipse(dot, 9, 9, 14, 14);
                }
                IntPtr h = b.GetHicon();
                try { using (var source = Icon.FromHandle(h)) return (Icon)source.Clone(); }
                finally { DestroyIcon(h); }
            }
        }

        void Post(Action a)
        {
            try { hub.BeginInvoke(a); } catch { }
        }

        /// Tray text for the current state; leaves once Quit was chosen and nothing is recording or being saved.
        void Refresh()
        {
            bool busy = rec.Busy;
            tray.Text = saving > 0 || (busy && finishing) ? Name + ": Saving..." : busy ? Name + ": recording" : Name;
            if (quitting && !busy && saving == 0) ExitThread();
        }

        void Balloon(string text, ToolTipIcon kind)
        {
            tray.ShowBalloonTip(5000, Name, text, kind);
        }

        void OnHotkey()
        {
            if (rec.Busy) StopRecording();
            else OpenPicker();
        }

        void StopRecording()
        {
            string id = rec.CurrentId;
            if (id != null) ThreadPool.QueueUserWorkItem(delegate { rec.Stop(id); });
        }

        /// ffmpeg\ffmpeg.exe next to the exe, else the first ffmpeg.exe on PATH. Null when there is none.
        static string FindFfmpeg()
        {
            string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            if (File.Exists(local)) return local;
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                string dir = d.Trim().Trim('"');
                if (dir.Length == 0) continue;
                try
                {
                    string p = Path.Combine(dir, "ffmpeg.exe");
                    if (File.Exists(p)) return p;
                }
                catch (ArgumentException) { }
            }
            return null;
        }

        bool Ready()
        {
            if (backend != null) return true;
            ffmpeg = FindFfmpeg();
            if (ffmpeg == null)
            {
                Log.Write("ffmpeg.exe not found next to the exe (ffmpeg\\ffmpeg.exe) or on PATH");
                Balloon("FFmpeg was not found. Run Record Skills Setup again.", ToolTipIcon.Error);
                return false;
            }
            Log.Write("ffmpeg: " + ffmpeg);
            cfg = new Config { Ffmpeg = ffmpeg };
            backend = new WindowsFfmpegBackend(ffmpeg);
            return true;
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

        static void ActivatePicker(SkillsPicker form)
        {
            form.Activate();
            if (!SetForegroundWindow(form.Handle)) Log.Write("Windows declined picker foreground activation.");
        }

        void OpenPicker()
        {
            if (rec.Busy || quitting) return;
            ShowPicker(picker, CreatePicker, ActivatePicker);
        }

        internal static void ShowPicker(SkillsPicker form, Func<SkillsPicker> create, Action<SkillsPicker> activate)
        {
            if (form == null || form.IsDisposed) form = create();
            if (form == null) return;
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            if (!form.Visible) form.Show();
            activate(form);
        }

        SkillsPicker CreatePicker()
        {
            List<MonitorInfo> monitors;
            List<WindowInfo> windows;
            try
            {
                // Listing screens and windows needs only Windows APIs. Check ffmpeg when recording starts.
                var catalog = backend ?? new WindowsFfmpegBackend(null);
                monitors = catalog.Monitors();
                windows = catalog.Windows(monitors);
            }
            catch (Exception e)
            {
                Log.Write("picker: " + e.Message);
                Balloon("Could not list screens and windows: " + e.Message, ToolTipIcon.Error);
                return null;
            }
            var f = new SkillsPicker(monitors, windows, settings, icon);
            picker = f;
            f.QuitRequested = RequestShutdown;
            f.FormClosed += delegate
            {
                picker = null;
                bool go = f.DialogResult == DialogResult.OK && f.Chosen != null;
                var c = f.Chosen;
                string t = f.TitleText;
                bool micOn = f.MicOn;
                if (go && Ready()) Start(c, t, micOn, settings.Webcam);
            };
            return f;
        }

        void StartSmoke()
        {
            if (Ready()) Start(new SkillsPicker.Entry { MonitorId = "primary" }, "Recording", false, false);
            else
            {
                Failed = true;
                Quit();
            }
        }

        void Start(SkillsPicker.Entry what, string titleText, bool micOn, bool webcamOn)
        {
            if (rec.Busy) return;
            title = titleText;
            started = DateTime.Now;
            string id = "rs-" + started.ToString("yyyyMMddHHmmss");
            Log.Write("start " + id + ": " + (what.WindowId != null ? "window " + what.WindowId : "monitor " + what.MonitorId)
                + ", mic " + (micOn ? "on" : "off") + ", webcam " + (webcamOn ? "on" : "off"));
            rec.Start(id, App.MaxSeconds, new Recorder.StartOpts
            {
                Monitor = what.MonitorId,
                Window = what.WindowId,
                Mic = micOn,
                Local = true,
                Cam = new Recorder.WebcamOpts { On = webcamOn },
            }, "");
            if (smokeSeconds > 0)
            {
                var stop = new System.Windows.Forms.Timer { Interval = smokeSeconds * 1000 };
                stop.Tick += delegate { stop.Dispose(); Quit(); };
                stop.Start();
            }
            Refresh();
        }

        static string Reason(string error)
        {
            switch (error)
            {
                case "WINDOW_NOT_FOUND": return "That window is no longer open.";
                case "WINDOW_OFF_SCREEN": return "That window is not on any screen.";
                case "NO_MONITOR": return "No screen to record.";
                case "CAPTURE_FAILED": return "The screen capture failed.";
                case "BUSY": return "A recording is already running.";
                default: return error ?? "unknown error";
            }
        }

        public void SendStatus(string id, string status, string error)
        {
            Log.Write(id + ": " + status + (error != null ? " (" + error + ")" : ""));
            Post(delegate
            {
                if (status == "uploading") finishing = true;
                if (status == "failed")
                {
                    Failed = true;
                    Balloon("Recording failed: " + Reason(error), ToolTipIcon.Error);
                }
                Refresh();
            });
        }

        /// The recorder deletes `video` and `audio` when this returns, so they move to pending\ first; SkillsOutput then
        /// builds the folder on its own thread.
        public void Deliver(string id, string video, string audio, bool hasTranscript, bool hasSystemAudio, string token, double duration, long partBytes)
        {
            string pending = Path.Combine(dataDir, "pending");
            Directory.CreateDirectory(pending);
            string v = Path.Combine(pending, id + ".mp4"), w = null;
            File.Delete(v);
            File.Move(video, v);
            if (hasTranscript && File.Exists(audio))
            {
                w = Path.Combine(pending, id + ".wav");
                File.Delete(w);
                File.Move(audio, w);
            }
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            var job = new SkillsJob
            {
                Video = v,
                Wav = w,
                OutRoot = Downloads(),
                Title = title,
                Started = started,
                Ffmpeg = ffmpeg,
                WhisperCli = Path.Combine(dir, "whisper", "whisper-cli.exe"),
                Model = Path.Combine(dir, "whisper", "ggml-base.en-q5_1.bin"),
                Log = Log.Write,
            };
            Log.Write(id + ": recorded " + duration.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s, " + new FileInfo(v).Length + " bytes; saving");
            Interlocked.Increment(ref saving);
            var t = new Thread(delegate () { Save(id, job); });
            t.Priority = ThreadPriority.BelowNormal;
            t.Start();
        }

        void Save(string id, SkillsJob job)
        {
            string folder = null, failure = null;
            try
            {
                folder = SkillsOutput.Process(job);
                Log.Write(id + ": saved " + folder);
                TryDelete(job.Video);
                TryDelete(job.Wav);
            }
            catch (Exception e)
            {
                failure = e.Message;
                Log.Write(id + ": save failed: " + e + "; the raw recording is kept at " + job.Video);
            }
            Post(delegate
            {
                Interlocked.Decrement(ref saving);
                if (failure != null)
                {
                    Failed = true;
                    Balloon("Saving failed: " + failure, ToolTipIcon.Error);
                }
                else
                {
                    SavedFolder = folder;
                    Balloon("Saved in Downloads: " + Path.GetFileName(folder), ToolTipIcon.Info);
                    if (smokeSeconds == 0) Explorer("/select,\"" + folder + "\"");
                }
                Refresh();
            });
        }

        static void TryDelete(string f)
        {
            try { if (f != null) File.Delete(f); }
            catch (Exception e) { Log.Write("delete " + f + ": " + e.Message); }
        }

        /// The Downloads known folder, which the user may have moved.
        static string Downloads()
        {
            string downloads = null;
            IntPtr p = IntPtr.Zero;
            try
            {
                if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0) downloads = Marshal.PtrToStringUni(p);
            }
            catch (Exception e) { Log.Write("downloads folder: " + e.Message); }
            finally { if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p); }
            if (string.IsNullOrEmpty(downloads)) downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return downloads;
        }

        static void Explorer(string arguments)
        {
            try { Process.Start("explorer.exe", arguments); }
            catch (Exception e) { Log.Write("explorer: " + e.Message); }
        }

        /// Opens the newest "Skill Recorded (...)" folder in Downloads, or Downloads when there is none.
        void OpenLast()
        {
            string downloads = Downloads();
            string last = SkillsOutput.LatestFolder(downloads);
            Explorer("\"" + (last ?? downloads) + "\"");
        }

        bool RequestShutdown()
        {
            Quit();
            return !rec.Busy && Volatile.Read(ref saving) == 0;
        }

        /// Stops a running recording and leaves once it has been saved.
        void Quit()
        {
            if (quitting) return;
            quitting = true;
            if (picker != null) picker.Hide();
            StopRecording();
            Refresh();
        }
    }
}
