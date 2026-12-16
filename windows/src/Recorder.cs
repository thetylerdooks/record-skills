// Record Skills for Windows: the shared screen/window recorder (capture, ffmpeg, audio, control pill, webcam bubble).
// C# 5 / .NET Framework 4.8, built with the in-box csc.exe by windows/build.mjs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;


namespace RecordSkills
{
    static class Native
    {
        public const uint WDA_NONE = 0x0, WDA_MONITOR = 0x1, WDA_EXCLUDEFROMCAPTURE = 0x11;
        public const int WM_DPICHANGED = 0x02E0, WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] static extern IntPtr GetThreadDpiAwarenessContext();
        [DllImport("user32.dll")] static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
        [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int value);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] static extern uint GetMessagePos();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int CX, CY; }
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
            public Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT dst, ref SIZE size, IntPtr hdcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

        /// Screen position of the mouse message being handled. Cursor.Position is where the pointer is *now*: when the UI
        /// thread is busy (camera frames), a click whose pointer has already moved on would look like a drag.
        public static Point MessagePos()
        {
            uint p = GetMessagePos();
            return new Point((short)(p & 0xFFFF), (short)(p >> 16));
        }

        /// Left, right or middle button held anywhere on the desktop (not just over our windows).
        public static bool AnyMouseButtonDown()
        {
            return ((GetAsyncKeyState(0x01) | GetAsyncKeyState(0x02) | GetAsyncKeyState(0x04)) & 0x8000) != 0;
        }

        public static string DpiMode = "unknown";

        /// Per-monitor-v2 DPI awareness so window positions and sizes are physical pixels on every monitor, also with mixed
        /// scaling. The exe manifest asks for it already (Win10 1703+); the calls cover hosts that ignore the manifest and
        /// fall back to per-monitor (8.1+) and then system awareness.
        public static void EnableDpiAwareness()
        {
            try
            {
                if (SetProcessDpiAwarenessContext((IntPtr)(-4))) { DpiMode = "per-monitor-v2"; return; }
                if (AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), (IntPtr)(-4))) { DpiMode = "per-monitor-v2 (manifest)"; return; }
            }
            catch (EntryPointNotFoundException) { }
            try { if (SetProcessDpiAwareness(2) == 0) { DpiMode = "per-monitor"; return; } }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            DpiMode = SetProcessDPIAware() ? "system" : "unchanged";
        }

        /// Effective DPI of the monitor nearest to a point (96 = 100 %).
        public static int DpiAt(Point p)
        {
            try
            {
                uint x, y;
                IntPtr m = MonitorFromPoint(new POINT(p.X, p.Y), 2 /* MONITOR_DEFAULTTONEAREST */);
                if (m != IntPtr.Zero && GetDpiForMonitor(m, 0, out x, out y) == 0 && x > 0) return (int)x;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return (int)g.DpiX;
        }

        public static int DpiForWindow(IntPtr hwnd, Point fallbackAt)
        {
            try { uint d = GetDpiForWindow(hwnd); if (d > 0) return (int)d; }
            catch (EntryPointNotFoundException) { }
            return DpiAt(fallbackAt);
        }

        static bool affinityLogged;

        /// Keeps a window out of screen captures. WDA_EXCLUDEFROMCAPTURE needs Windows 10 2004+; older builds get
        /// WDA_MONITOR (the window shows as a black box in captures instead of its contents). Returns the mode used.
        public static string ExcludeFromCapture(IntPtr hwnd)
        {
            if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) return "exclude";
            int err = Marshal.GetLastWin32Error();
            bool mon = SetWindowDisplayAffinity(hwnd, WDA_MONITOR);
            if (!affinityLogged)
            {
                affinityLogged = true;
                Log.Write("WDA_EXCLUDEFROMCAPTURE unavailable (error " + err + ", Windows " + Environment.OSVersion.Version + "); "
                    + (mon ? "using WDA_MONITOR" : "WDA_MONITOR failed too: UI may appear in recordings"));
            }
            return mon ? "monitor" : "none";
        }

        /// Test-only (--pill-preview --shot): lets screen captures see the window again, for a screenshot of the pill.
        public static bool IncludeInCapture(IntPtr hwnd) { return SetWindowDisplayAffinity(hwnd, WDA_NONE); }

        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);

        /// The window's extended style (GWL_EXSTYLE).
        public static int ExStyle(IntPtr hwnd) { return GetWindowLong(hwnd, -20); }

        /// Quotes one argument for the Windows command line (CommandLineToArgvW / MSVCRT rules).
        public static string QuoteArg(string s)
        {
            var sb = new StringBuilder("\"");
            int bs = 0;
            foreach (char c in s)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"') { sb.Append('\\', bs * 2 + 1).Append('"'); bs = 0; continue; }
                sb.Append('\\', bs).Append(c);
                bs = 0;
            }
            return sb.Append('\\', bs * 2).Append('"').ToString();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimits
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimits
        {
            public BasicLimits Basic;
            public ulong R0, W0, O0, R1, W1, O1; // IO_COUNTERS
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtendedLimits info, uint len);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);

        static IntPtr job;

        /// ffmpeg children live in a kill-on-close job: if the app dies, ffmpeg dies with it.
        public static void AddToKillJob(Process p)
        {
            try
            {
                if (job == IntPtr.Zero)
                {
                    job = CreateJobObject(IntPtr.Zero, null);
                    var info = new ExtendedLimits();
                    info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf(typeof(ExtendedLimits)));
                }
                AssignProcessToJobObject(job, p.Handle);
            }
            catch (Exception e) { Log.Write("job object: " + e.Message); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct StartupInfo
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcess(string app, StringBuilder cmdLine, IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags,
            IntPtr env, string cwd, ref StartupInfo si, out ProcessInformation pi);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        /// Starts a console program with no window and outside this process's job (CREATE_BREAKAWAY_FROM_JOB, e.g. the
        /// logon task's job), so it outlives this process; without breakaway when the job does not allow it. No handles
        /// inherited, not waited for. Returns the pid; throws Win32Exception when it did not start.
        public static int StartDetachedHidden(string commandLine)
        {
            const uint CreateNoWindow = 0x08000000, CreateBreakawayFromJob = 0x01000000, CreateNewProcessGroup = 0x00000200;
            int err = 0;
            foreach (uint extra in new[] { CreateBreakawayFromJob, 0u })
            {
                var si = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)), dwFlags = 0x1 /* STARTF_USESHOWWINDOW */, wShowWindow = 0 /* SW_HIDE */ };
                ProcessInformation pi;
                if (CreateProcess(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow | CreateNewProcessGroup | extra,
                    IntPtr.Zero, Path.GetTempPath(), ref si, out pi))
                {
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                    return pi.dwProcessId;
                }
                err = Marshal.GetLastWin32Error();
            }
            throw new System.ComponentModel.Win32Exception(err);
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_Size(out int len, ref Guid cls, string deviceId, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List(ref Guid cls, string deviceId, char[] buffer, int len, int flags);

        /// Paths of the present device interfaces of one class, sorted and joined (a few ms, no child process), or null.
        public static string DeviceInterfaces(Guid cls)
        {
            try
            {
                int len;
                if (CM_Get_Device_Interface_List_Size(out len, ref cls, null, 0 /* PRESENT */) != 0) return null;
                var buf = new char[Math.Max(1, len)];
                if (CM_Get_Device_Interface_List(ref cls, null, buf, buf.Length, 0) != 0) return null;
                var l = new List<string>(new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries));
                l.Sort(StringComparer.OrdinalIgnoreCase);
                return string.Join("|", l);
            }
            catch { return null; }
        }

        public static void TrimWorkingSet()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
        }
    }

    static class Log
    {
        static readonly object Gate = new object();
        public static string PathName;

        // Never pass secrets here. Tokens/keys are never formatted into messages.
        public static void Write(string msg)
        {
            if (PathName == null) return;
            lock (Gate)
            {
                try
                {
                    var fi = new FileInfo(PathName);
                    if (fi.Exists && fi.Length > 1024 * 1024) fi.Delete();
                    File.AppendAllText(PathName, DateTime.UtcNow.ToString("o") + " " + msg + Environment.NewLine);
                }
                catch { }
            }
        }
    }

    /// Test hooks, active only when RECORD_SKILLS_E2E_DIR is set: window rectangles and self-renders for the e2e checks.
    static class E2e
    {
        static readonly string Dir = Environment.GetEnvironmentVariable("RECORD_SKILLS_E2E_DIR");

        public static bool On { get { return !string.IsNullOrEmpty(Dir); } }

        public static void Write(string name, string text)
        {
            if (!On) return;
            try { Directory.CreateDirectory(Dir); File.WriteAllText(Path.Combine(Dir, name), text); }
            catch (Exception e) { Log.Write("e2e: " + e.Message); }
        }

        public static void Save(Bitmap bmp, string name)
        {
            if (!On || bmp == null) return;
            try { Directory.CreateDirectory(Dir); bmp.Save(Path.Combine(Dir, name), System.Drawing.Imaging.ImageFormat.Png); }
            catch (Exception e) { Log.Write("e2e save: " + e.Message); }
        }

        public static void Snapshot(Control c, string name)
        {
            if (!On) return;
            try
            {
                Directory.CreateDirectory(Dir);
                using (var bmp = new Bitmap(c.Width, c.Height))
                {
                    c.DrawToBitmap(bmp, new Rectangle(0, 0, c.Width, c.Height));
                    bmp.Save(Path.Combine(Dir, name), System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch (Exception e) { Log.Write("e2e snapshot: " + e.Message); }
        }
    }

    /// Minimal flat JSON object reader/writer (strings, numbers, booleans, null).
    static class Json
    {
        public static Dictionary<string, string> ParseFlat(string s)
        {
            var d = new Dictionary<string, string>();
            int i = 0;
            Ws(s, ref i);
            Expect(s, ref i, '{');
            Ws(s, ref i);
            if (Peek(s, i) == '}') return d;
            while (true)
            {
                Ws(s, ref i);
                string k = Str(s, ref i);
                Ws(s, ref i);
                Expect(s, ref i, ':');
                Ws(s, ref i);
                string v;
                char c = Peek(s, i);
                if (c == '"') v = Str(s, ref i);
                else
                {
                    int st = i;
                    while (i < s.Length && ",} \t\r\n".IndexOf(s[i]) < 0) i++;
                    v = s.Substring(st, i - st);
                    if (v.Length == 0 || v[0] == '{' || v[0] == '[') throw new FormatException("nested json");
                    if (v == "null") v = null;
                }
                d[k] = v;
                Ws(s, ref i);
                if (Peek(s, i) == ',') { i++; continue; }
                Expect(s, ref i, '}');
                return d;
            }
        }

        static char Peek(string s, int i) { if (i >= s.Length) throw new FormatException("eof"); return s[i]; }
        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
        static void Expect(string s, ref int i, char c) { if (Peek(s, i) != c) throw new FormatException("expected " + c); i++; }

        static string Str(string s, ref int i)
        {
            Expect(s, ref i, '"');
            var sb = new StringBuilder();
            while (true)
            {
                char c = Peek(s, i++);
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                char e = Peek(s, i++);
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u': sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
        }

        public static string Esc(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }

    /// Persisted config. Secrets (device token, command key) are DPAPI-protected for the current user.
    /// v2 (0.6.0): `config_version=2` first, the machine-wide settings, then one block per paired account
    /// (`account.<n>.server/account_id/device_id/device_token/device_secret`). A v1 file (one account in the top-level
    /// server/account_id/device_id/device_token/device_secret keys) is read as one account and written back as v2.
    ///
    class Config
    {
        /// One Record Skills account this install is paired with: to that account it is its own device (own id, token and
        /// command key, own WebSocket).
        public class Account
        {
            public string Server, AccountId, DeviceId, DeviceToken, DeviceSecret;

            public bool Same(Account o)
            {
                return o != null && Server == o.Server && AccountId == o.AccountId && DeviceId == o.DeviceId && DeviceToken == o.DeviceToken
                    && DeviceSecret == o.DeviceSecret;
            }
        }

        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RecordSkills.v1");
        public List<Account> Accounts = new List<Account>();
        public string Ffmpeg, Encoder;
        public int Fps = 30;
        /// VideoChain path: "auto" (default), or "gpu" / "cpu" to force one (config video_path, --video-path).
        public string VideoPath = "auto";
        public string Dir;
        // UI preferences (non-secret), changed from the bubble/pill and persisted with SetPrefs.
        public bool Webcam, Mirror = true;
        /// "circle" or "rect" (the bubble's shape, chosen in its controls).
        public string Shape = "circle";
        public string Camera;
        public int WebcamPx = WebcamBubble.DefaultPx;
        public int? BubbleX, BubbleY;
        /// Where the control pill was dropped, per monitor id: offset of the pill from the monitor's top-left (pill_at_<id>=x,y).
        public Dictionary<string, Point> PillAt = new Dictionary<string, Point>();
        static readonly object FileGate = new object();

        public const string VersionLine = "config_version=2";
        /// The per-account keys: top-level in a v1 file, `account.<n>.<key>` in v2.
        public static readonly string[] AccountKeys = { "server", "account_id", "device_id", "device_token", "device_secret" };
        const string AccountPrefix = "account.";

        public string FilePath { get { return ConfigPath(Dir); } }

        static string ConfigPath(string dir) { return Path.Combine(dir, "config.dat"); }

        public static string Protect(string s)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s ?? ""), Entropy, DataProtectionScope.CurrentUser));
        }

        static string Unprotect(string s)
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), Entropy, DataProtectionScope.CurrentUser));
        }

        /// Every read-modify-write of config.dat: the in-process gate, then config.lock opened exclusively (the running
        /// app and an --enroll run of another process both rewrite the file). Without a usable lock file the body still
        /// runs under the in-process gate.
        static T Locked<T>(string dir, Func<T> body)
        {
            lock (FileGate)
            {
                FileStream held = null;
                if (Directory.Exists(dir))
                {
                    string lockPath = Path.Combine(dir, "config.lock");
                    for (int i = 0; i < 400 && held == null; i++)
                    {
                        try { held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                        catch (IOException e)
                        {
                            int code = e.HResult & 0xFFFF;
                            if (code != 32 && code != 33) break; // only a sharing violation means "someone else holds it"
                            Thread.Sleep(25);
                        }
                        catch (UnauthorizedAccessException) { break; }
                    }
                }
                try { return body(); }
                finally { if (held != null) held.Dispose(); }
            }
        }

        /// Writes path.tmp and swaps it in (File.Replace): a crash mid-write never leaves a half-written file.
        static void Replace(string path, IEnumerable<string> lines)
        {
            string tmp = path + ".tmp";
            File.WriteAllLines(tmp, lines);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        /// The machine-wide lines of a new file (same keys and order as the v1 file had).
        static List<string> DefaultLines(string ffmpeg)
        {
            return new List<string>
            {
                "ffmpeg=" + ffmpeg, "encoder=", "fps=30", "webcam=0", "camera=", "webcam_px=" + WebcamBubble.DefaultPx, "mirror=1",
                "webcam_shape=circle", "auto_open_link=true",
            };
        }

        public static string Key(string line)
        {
            int eq = line.IndexOf('=');
            return eq < 0 ? line : line.Substring(0, eq);
        }

        /// A line that belongs to an account (v1 top-level account keys, v2 account blocks) or the version marker.
        static bool IsAccountLine(string line)
        {
            string k = Key(line);
            return k == "config_version" || k.StartsWith(AccountPrefix) || Array.IndexOf(AccountKeys, k) >= 0;
        }

        static List<string> AccountLines(List<Account> accounts)
        {
            var o = new List<string>();
            for (int i = 0; i < accounts.Count; i++)
            {
                var a = accounts[i];
                string p = AccountPrefix + i + ".";
                o.Add(p + "server=" + a.Server);
                o.Add(p + "account_id=" + a.AccountId);
                o.Add(p + "device_id=" + a.DeviceId);
                o.Add(p + "device_token=" + Protect(a.DeviceToken));
                o.Add(p + "device_secret=" + Protect(a.DeviceSecret));
            }
            return o;
        }

        /// The v2 file: the version line, every machine-wide line of `lines` byte-for-byte, then the accounts.
        static List<string> V2Lines(IEnumerable<string> lines, List<Account> accounts)
        {
            var o = new List<string> { VersionLine };
            foreach (var l in lines) if (!IsAccountLine(l)) o.Add(l);
            o.AddRange(AccountLines(accounts));
            return o;
        }

        /// The accounts in config.dat's lines, in file order: the v2 blocks, else (v1) the top-level keys. An entry missing
        /// a field, or whose secret does not decrypt for this user, is skipped (logged; it could never connect).
        static List<Account> ParseAccounts(IList<string> lines)
        {
            var v1 = new Dictionary<string, string>();
            var blocks = new SortedDictionary<int, Dictionary<string, string>>();
            foreach (var line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                if (Array.IndexOf(AccountKeys, k) >= 0) { v1[k] = v; continue; }
                if (!k.StartsWith(AccountPrefix)) continue;
                string rest = k.Substring(AccountPrefix.Length);
                int dot = rest.IndexOf('.'), n;
                if (dot < 0 || !int.TryParse(rest.Substring(0, dot), out n) || n < 0) continue;
                string field = rest.Substring(dot + 1);
                if (Array.IndexOf(AccountKeys, field) < 0) continue;
                if (!blocks.ContainsKey(n)) blocks[n] = new Dictionary<string, string>();
                blocks[n][field] = v;
            }
            var raw = new List<Dictionary<string, string>>();
            if (lines.Contains(VersionLine)) raw.AddRange(blocks.Values);
            else if (v1.Count > 0) raw.Add(v1);
            var o = new List<Account>();
            for (int i = 0; i < raw.Count; i++)
            {
                var b = raw[i];
                string s, a, d, t, x;
                if (!b.TryGetValue("server", out s) || !b.TryGetValue("account_id", out a) || !b.TryGetValue("device_id", out d)
                    || !b.TryGetValue("device_token", out t) || !b.TryGetValue("device_secret", out x) || a.Length == 0 || d.Length == 0)
                {
                    Log.Write("config: account " + i + " incomplete; skipped");
                    continue;
                }
                try
                {
                    var acct = new Account { Server = s, AccountId = a, DeviceId = d, DeviceToken = Unprotect(t), DeviceSecret = Unprotect(x) };
                    if (acct.DeviceToken.Length == 0 || o.Exists(e => e.AccountId == a)) continue;
                    o.Add(acct);
                }
                catch (Exception e) { Log.Write("config: account " + a + " unreadable; skipped: " + e.GetType().Name); }
            }
            return o;
        }

        /// nonce-<device id>.txt: each account's last accepted command nonce (its DeviceHub signs with its own counter).
        public static string NoncePath(string dir, string deviceId)
        {
            return Path.Combine(dir, "nonce-" + System.Text.RegularExpressions.Regex.Replace(deviceId ?? "", "[^A-Za-z0-9]", "") + ".txt");
        }

        /// The v1 nonce.txt belongs to the v1 account: it moves with the migration so a replay is still refused.
        static void MigrateNonce(string dir, List<Account> accounts)
        {
            string old = Path.Combine(dir, "nonce.txt");
            if (accounts.Count == 0 || !File.Exists(old)) return;
            string to = NoncePath(dir, accounts[0].DeviceId);
            try { if (File.Exists(to)) File.Delete(to); File.Move(old, to); }
            catch { try { File.Delete(old); } catch { } }
        }

        static void DeleteQuietly(string path) { try { File.Delete(path); } catch { } }

        /// Adds the account an enroll returned (true), or refreshes the entry of the same account (false): every other
        /// account and every machine-wide line stay as they are. A new file gets the default settings. ffmpeg (the
        /// install's ffmpeg) replaces the machine-wide value when given.
        public static bool UpsertAccount(string dir, Account a, string ffmpeg)
        {
            return Locked(dir, () =>
            {
                string path = ConfigPath(dir);
                var lines = File.Exists(path) ? new List<string>(File.ReadAllLines(path)) : DefaultLines(ffmpeg ?? "");
                if (ffmpeg != null)
                {
                    int at = lines.FindIndex(l => Key(l) == "ffmpeg");
                    if (at >= 0) lines[at] = "ffmpeg=" + ffmpeg; else lines.Add("ffmpeg=" + ffmpeg);
                }
                var accounts = ParseAccounts(lines);
                if (!lines.Contains(VersionLine)) MigrateNonce(dir, accounts);
                int i = accounts.FindIndex(e => e.AccountId == a.AccountId);
                if (i >= 0)
                {
                    if (accounts[i].DeviceId != a.DeviceId) DeleteQuietly(NoncePath(dir, accounts[i].DeviceId));
                    accounts[i] = a;
                }
                else accounts.Add(a);
                DeleteQuietly(NoncePath(dir, a.DeviceId));
                Replace(path, V2Lines(lines, accounts));
                return i < 0;
            });
        }

        /// Drops one account (its entry and nonce file); the accounts left. Only the entry of that device: an entry the
        /// same account got from a newer pairing (another device id) stays. Nothing changes when it is not listed.
        public static List<Account> RemoveAccount(string dir, string accountId, string deviceId)
        {
            return Locked(dir, () =>
            {
                string path = ConfigPath(dir);
                if (!File.Exists(path)) return new List<Account>();
                var lines = File.ReadAllLines(path);
                var accounts = ParseAccounts(lines);
                int i = accounts.FindIndex(e => e.AccountId == accountId && e.DeviceId == deviceId);
                if (i < 0) return accounts;
                var gone = accounts[i];
                accounts.RemoveAt(i);
                Replace(path, V2Lines(lines, accounts));
                DeleteQuietly(NoncePath(dir, gone.DeviceId));
                return accounts;
            });
        }

        /// The device_token an enroll sends: only the token held for the account the installer names (--account), so one
        /// account's token never goes out with another account's pairing code. null = pair without a token.
        public static string EnrollToken(List<Account> accounts, string account)
        {
            if (string.IsNullOrEmpty(account) || accounts == null) return null;
            var a = accounts.Find(e => e.AccountId == account);
            return a == null ? null : a.DeviceToken;
        }

        /// Updates non-secret keys in place. Every other line (including the accounts and their DPAPI blobs) is kept
        /// byte-for-byte, and the file is swapped atomically so a crash mid-write cannot lose the device credentials.
        public void SetPrefs(params string[] kv)
        {
            if (Dir == null) return;
            try
            {
                Locked(Dir, () =>
                {
                    var lines = new List<string>(File.ReadAllLines(FilePath));
                    for (int i = 0; i + 1 < kv.Length; i += 2)
                    {
                        if (IsAccountLine(kv[i] + "=")) continue; // never rewritten from here
                        string line = kv[i] + "=" + (kv[i + 1] ?? "").Replace("\r", "").Replace("\n", "");
                        int at = lines.FindIndex(l => l.StartsWith(kv[i] + "="));
                        if (at >= 0) lines[at] = line; else lines.Add(line);
                    }
                    Replace(FilePath, lines);
                    return true;
                });
            }
            catch (Exception e) { Log.Write("config prefs not saved: " + e.Message); }
        }

        /// null when config.dat does not exist. A v1 file is migrated: its one account is written back as v2 (same account,
        /// device id, token and secret: it stays paired) and nonce.txt moves to that account's nonce file.
        public static Config Load(string dir)
        {
            return Locked(dir, () =>
            {
                var c = new Config { Dir = dir };
                if (!File.Exists(c.FilePath)) return null;
                var lines = File.ReadAllLines(c.FilePath);
                c.Parse(lines);
                if (Array.IndexOf(lines, VersionLine) < 0 && c.Accounts.Count > 0)
                {
                    try
                    {
                        MigrateNonce(dir, c.Accounts);
                        Replace(c.FilePath, V2Lines(lines, c.Accounts));
                        Log.Write("config: migrated to v2 (" + c.Accounts.Count + " account)");
                    }
                    catch (Exception e) { Log.Write("config: v2 migration not written: " + e.Message); }
                }
                return c;
            });
        }

        /// The accounts and the machine-wide settings of config.dat's lines.
        void Parse(string[] lines)
        {
            Accounts = ParseAccounts(lines);
            bool havePx = false;
            int legacyPx = -1;
            foreach (var line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                int n;
                if (k == "ffmpeg") Ffmpeg = v;
                else if (k == "encoder" && v.Length > 0) Encoder = v;
                else if (k == "fps") { if (int.TryParse(v, out n)) Fps = Math.Max(15, Math.Min(60, n)); }
                else if (k == "video_path") VideoPath = VideoChain.Normalize(v);
                else if (k == "webcam") Webcam = v == "1" || v == "true";
                else if (k == "camera" && v.Length > 0) Camera = v;
                else if (k == "webcam_px") { if (int.TryParse(v, out n)) { WebcamPx = WebcamBubble.ClampPx(n); havePx = true; } }
                else if (k == "webcam_size") legacyPx = WebcamBubble.PxForName(v); // pre-0.2 configs: small/medium/large
                else if (k == "mirror") Mirror = v != "0" && v != "false";
                else if (k == "webcam_shape") Shape = v == "rect" ? "rect" : "circle";
                else if (k == "bubble_x") { if (int.TryParse(v, out n)) BubbleX = n; }
                else if (k == "bubble_y") { if (int.TryParse(v, out n)) BubbleY = n; }
                else if (k.StartsWith("pill_at_") && k.Length > 8)
                {
                    var xy = v.Split(',');
                    int py;
                    if (xy.Length == 2 && int.TryParse(xy[0], out n) && int.TryParse(xy[1], out py)) PillAt[k.Substring(8)] = new Point(n, py);
                }
            }
            if (!havePx && legacyPx > 0) WebcamPx = legacyPx;
        }

        /// Settings changeable with `RecordSkills.exe --set key=value` (non-secret, read when used, so a running app
        /// picks them up without a restart).
        public static readonly string[] Settable = { "auto_open_link" };

        /// Normalized value for a settable key, or null when the key or value is not allowed.
        public static string NormalizeSetting(string key, string value)
        {
            if (Array.IndexOf(Settable, key) < 0 || value == null) return null;
            string v = value.Trim().ToLowerInvariant();
            if (v == "true" || v == "1" || v == "on" || v == "yes") return "true";
            if (v == "false" || v == "0" || v == "off" || v == "no") return "false";
            return null;
        }

        /// A boolean setting straight from config.dat (default when absent or unreadable).
        public bool ReadBool(string key, bool def)
        {
            if (Dir == null) return def;
            try
            {
                var lines = Locked(Dir, () => File.ReadAllLines(FilePath));
                foreach (var line in lines)
                    if (line.StartsWith(key + "=")) return NormalizeSetting(key, line.Substring(key.Length + 1)) != "false";
            }
            catch (Exception e) { Log.Write("config read: " + e.Message); }
            return def;
        }
    }

    /// Verifies signed commands: HMAC, account/device binding, expiry and a monotonic nonce (replay protection).
    class Display
    {
        public string DeviceName;
        public Rectangle Bounds, WorkArea;
        public bool Primary;
    }

    static class Displays
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX
        {
            public int Size;
            public Native.RECT Monitor, Work;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);

        /// Live list (not cached like Screen.AllScreens, which needs a SystemEvents window to notice changes).
        public static List<Display> All()
        {
            var list = new List<Display>();
            MonitorEnumProc proc = delegate (IntPtr m, IntPtr hdc, IntPtr r, IntPtr d)
            {
                var mi = new MONITORINFOEX();
                mi.Size = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (GetMonitorInfo(m, ref mi))
                    list.Add(new Display { DeviceName = mi.Device, Bounds = mi.Monitor.ToRectangle(), WorkArea = mi.Work.ToRectangle(), Primary = (mi.Flags & 1) != 0 });
                return true;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            GC.KeepAlive(proc);
            return list;
        }

        /// GDI device name (\\.\DISPLAY1) of a monitor handle, or null.
        public static string DeviceNameOf(IntPtr monitor)
        {
            var mi = new MONITORINFOEX();
            mi.Size = Marshal.SizeOf(typeof(MONITORINFOEX));
            return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref mi) ? mi.Device : null;
        }

        public static List<Rectangle> Bounds()
        {
            var r = new List<Rectangle>();
            foreach (var d in All()) r.Add(d.Bounds);
            return r;
        }

        public static Point Center(Rectangle r) { return new Point(r.X + r.Width / 2, r.Y + r.Height / 2); }

        /// Moves r inside area (top-left wins when r is larger than area).
        public static Point KeepInside(Rectangle r, Rectangle area)
        {
            int x = Math.Max(area.Left, Math.Min(area.Right - r.Width, r.X));
            int y = Math.Max(area.Top, Math.Min(area.Bottom - r.Height, r.Y));
            return new Point(x, y);
        }

        /// A saved window position is used only while its centre is on a connected monitor (then kept fully inside that
        /// monitor); otherwise (monitor unplugged, resolution changed) the caller's default is used.
        public static Point Restore(List<Rectangle> screens, int? x, int? y, Size size, Point fallback)
        {
            if (!x.HasValue || !y.HasValue) return fallback;
            var r = new Rectangle(x.Value, y.Value, size.Width, size.Height);
            foreach (var s in screens) if (s.Contains(Center(r))) return KeepInside(r, s);
            return fallback;
        }

        /// Same relative spot on another monitor (keeps "bottom-left" bottom-left when the recorded monitor changes).
        public static Point Remap(Point p, Size size, Rectangle from, Rectangle to)
        {
            double fx = from.Width > size.Width ? (p.X - from.Left) / (double)(from.Width - size.Width) : 0;
            double fy = from.Height > size.Height ? (p.Y - from.Top) / (double)(from.Height - size.Height) : 0;
            fx = Math.Max(0, Math.Min(1, fx));
            fy = Math.Max(0, Math.Min(1, fy));
            return new Point(to.Left + (int)Math.Round(fx * Math.Max(0, to.Width - size.Width)), to.Top + (int)Math.Round(fy * Math.Max(0, to.Height - size.Height)));
        }

        /// The monitor holding a point, else the one whose centre is nearest; null only when the list is empty.
        public static Display Nearest(List<Display> all, Point c)
        {
            Display best = null;
            long bestD = long.MaxValue;
            foreach (var d in all)
            {
                if (d.Bounds.Contains(c)) return d;
                var dc = Center(d.Bounds);
                long dist = (long)(dc.X - c.X) * (dc.X - c.X) + (long)(dc.Y - c.Y) * (dc.Y - c.Y);
                if (dist < bestD) { bestD = dist; best = d; }
            }
            return best;
        }

        /// Keeps a window rectangle fully on the monitor holding its centre (or the nearest one).
        public static Point OnScreen(Rectangle r) { return OnScreen(All(), r); }

        public static Point OnScreen(List<Display> all, Rectangle r)
        {
            var best = Nearest(all, Center(r));
            return best == null ? r.Location : KeepInside(r, best.Bounds);
        }
    }

    /// DXGI outputs in the order ffmpeg's ddagrab indexes them (output_idx = output index on the default adapter 0).
    static class Dxgi
    {
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIFactory1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
            void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
            [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIAdapter1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
            [PreserveSig] int EnumOutputs(uint index, out IDXGIOutput output);
        }

        [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIOutput
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
            [PreserveSig] int GetDesc(out OutputDesc desc);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public Native.RECT Desktop;
            public int Attached, Rotation;
            public IntPtr Monitor;
        }

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1([In] ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 factory);

        public class Output { public int Adapter, Index; public string DeviceName; }

        public static List<Output> Outputs()
        {
            var list = new List<Output>();
            try
            {
                var iid = typeof(IDXGIFactory1).GUID;
                IDXGIFactory1 f;
                if (CreateDXGIFactory1(ref iid, out f) != 0 || f == null) return list;
                try
                {
                    for (uint a = 0; a < 16; a++)
                    {
                        IDXGIAdapter1 ad;
                        if (f.EnumAdapters1(a, out ad) != 0 || ad == null) break;
                        try
                        {
                            for (uint o = 0; o < 16; o++)
                            {
                                IDXGIOutput op;
                                if (ad.EnumOutputs(o, out op) != 0 || op == null) break;
                                try
                                {
                                    OutputDesc d;
                                    if (op.GetDesc(out d) == 0) list.Add(new Output { Adapter = (int)a, Index = (int)o, DeviceName = d.DeviceName });
                                }
                                finally { Marshal.ReleaseComObject(op); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(ad); }
                    }
                }
                finally { Marshal.ReleaseComObject(f); }
            }
            catch (Exception e) { Log.Write("dxgi enumeration: " + e.Message); }
            return list;
        }
    }

    /// Monitor model names ("DELL U2720Q") and device paths from the display configuration API (Windows 7+).
    static class MonitorNames
    {
        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, IntPtr pathInfo, ref uint modes, IntPtr modeInfo, IntPtr topology);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(IntPtr packet);

        const int PathSize = 72, ModeSize = 64, SourceNameSize = 84, TargetNameSize = 420;

        /// GDI device name (\\.\DISPLAY1) -> { friendly name, monitor device path }. Empty on any failure.
        public static Dictionary<string, string[]> Query()
        {
            var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            IntPtr paths = IntPtr.Zero, modes = IntPtr.Zero, pkt = IntPtr.Zero;
            try
            {
                uint np, nm;
                if (GetDisplayConfigBufferSizes(2 /* QDC_ONLY_ACTIVE_PATHS */, out np, out nm) != 0) return map;
                paths = Marshal.AllocHGlobal((int)Math.Max(1, np) * PathSize);
                modes = Marshal.AllocHGlobal((int)Math.Max(1, nm) * ModeSize);
                if (QueryDisplayConfig(2, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;
                pkt = Marshal.AllocHGlobal(TargetNameSize);
                var zero = new byte[TargetNameSize];
                for (int i = 0; i < np; i++)
                {
                    IntPtr p = paths + i * PathSize;
                    long srcAdapter = Marshal.ReadInt64(p, 0), tgtAdapter = Marshal.ReadInt64(p, 20);
                    int srcId = Marshal.ReadInt32(p, 8), tgtId = Marshal.ReadInt32(p, 28);
                    Marshal.Copy(zero, 0, pkt, TargetNameSize);
                    Marshal.WriteInt32(pkt, 0, 1); // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
                    Marshal.WriteInt32(pkt, 4, SourceNameSize);
                    Marshal.WriteInt64(pkt, 8, srcAdapter);
                    Marshal.WriteInt32(pkt, 16, srcId);
                    if (DisplayConfigGetDeviceInfo(pkt) != 0) continue;
                    string gdi = Marshal.PtrToStringUni(pkt + 20);
                    Marshal.Copy(zero, 0, pkt, TargetNameSize);
                    Marshal.WriteInt32(pkt, 0, 2); // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME
                    Marshal.WriteInt32(pkt, 4, TargetNameSize);
                    Marshal.WriteInt64(pkt, 8, tgtAdapter);
                    Marshal.WriteInt32(pkt, 16, tgtId);
                    if (map.ContainsKey(gdi)) continue; // duplicated/cloned display: first target wins
                    if (DisplayConfigGetDeviceInfo(pkt) != 0) { map[gdi] = new string[2]; continue; }
                    map[gdi] = new[] { Marshal.PtrToStringUni(pkt + 36), Marshal.PtrToStringUni(pkt + 164) };
                }
            }
            catch (Exception e) { Log.Write("display config: " + e.Message); }
            finally
            {
                if (paths != IntPtr.Zero) Marshal.FreeHGlobal(paths);
                if (modes != IntPtr.Zero) Marshal.FreeHGlobal(modes);
                if (pkt != IntPtr.Zero) Marshal.FreeHGlobal(pkt);
            }
            return map;
        }
    }

    /// Core Audio (MMDevice + WASAPI) via COM interop: the Windows default recording device (Sound settings > Input) and
    /// loopback capture of the default output device (system audio).
    static class AudioEndpoints
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, int stateMask, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            void GetCount(); void GetAt();
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint padding);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }

        [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Fmt; public int Pid; }

        [StructLayout(LayoutKind.Explicit)]
        struct PropVariant
        {
            [FieldOffset(0)] public ushort Vt;
            [FieldOffset(8)] public IntPtr Ptr;
            [FieldOffset(16)] public IntPtr Pad; // 24 bytes on x64/ARM64 (16 on x86; the extra space is harmless)
        }

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant v);

        const int ERender = 0, ECapture = 1, EConsole = 0;

        static string FriendlyName(IMMDevice dev)
        {
            IPropertyStore ps = null;
            try
            {
                if (dev.OpenPropertyStore(0 /* STGM_READ */, out ps) != 0 || ps == null) return null;
                var key = new PropertyKey { Fmt = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 }; // PKEY_Device_FriendlyName
                PropVariant v;
                if (ps.GetValue(ref key, out v) != 0) return null;
                try { return v.Vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(v.Ptr) : null; }
                finally { PropVariantClear(ref v); }
            }
            finally { if (ps != null) Marshal.ReleaseComObject(ps); }
        }

        /// The default endpoint for a flow, or null (hr says why: E_NOTFOUND 0x80070490 = there is none).
        static IMMDevice Default(int flow, out int hr)
        {
            object en = new MMDeviceEnumerator();
            try
            {
                IMMDevice dev;
                hr = ((IMMDeviceEnumerator)en).GetDefaultAudioEndpoint(flow, EConsole, out dev);
                return hr == 0 ? dev : null;
            }
            finally { Marshal.ReleaseComObject(en); }
        }

        /// Friendly name of the default capture endpoint, e.g. "Microphone (HyperX Cloud Alpha Wireless)", or null.
        public static string DefaultMicName()
        {
            IMMDevice dev = null;
            try
            {
                int hr;
                dev = Default(ECapture, out hr);
                return dev == null ? null : FriendlyName(dev);
            }
            catch (Exception e) { Log.Write("default mic lookup: " + e.Message); return null; }
            finally { if (dev != null) Marshal.ReleaseComObject(dev); }
        }

        /// Ids and names of the active capture endpoints, sorted and joined, or null. Changes when a mic is plugged in,
        /// removed, enabled, disabled or renamed (what dshow lists as audio devices).
        public static string CaptureSignature()
        {
            object en = null;
            IMMDeviceCollection col = null;
            try
            {
                en = new MMDeviceEnumerator();
                uint n;
                if (((IMMDeviceEnumerator)en).EnumAudioEndpoints(ECapture, 1 /* DEVICE_STATE_ACTIVE */, out col) != 0 || col == null || col.GetCount(out n) != 0) return null;
                var l = new List<string>();
                for (uint i = 0; i < n; i++)
                {
                    IMMDevice dev;
                    if (col.Item(i, out dev) != 0 || dev == null) return null;
                    try
                    {
                        string id;
                        if (dev.GetId(out id) != 0) return null;
                        l.Add(id + "=" + FriendlyName(dev));
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
                l.Sort(StringComparer.Ordinal);
                return string.Join("|", l);
            }
            catch (Exception e) { Log.Write("capture endpoints: " + e.Message); return null; }
            finally
            {
                if (col != null) Marshal.ReleaseComObject(col);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        /// One WASAPI loopback session on the default render endpoint (shared mode, its mix format, 200 ms buffer, polled).
        public sealed class Loopback : IDisposable
        {
            static readonly Guid SubFloat = new Guid("00000003-0000-0010-8000-00aa00389b71"), SubPcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
            const int StreamFlagsLoopback = 0x00020000, BufferEmpty = 0x08890001;
            IMMDevice dev;
            IAudioClient client;
            IAudioCaptureClient cap;
            public string Id, Name;
            public int Rate, Channels, Bits, Block;
            public bool Float;
            byte[] raw = new byte[0];
            float[] st = new float[0];

            /// Id of the current default output device, or null when there is none.
            public static string DefaultId()
            {
                IMMDevice d = null;
                try
                {
                    int hr;
                    d = Default(ERender, out hr);
                    string id = null;
                    if (d != null) d.GetId(out id);
                    return id;
                }
                catch { return null; }
                finally { if (d != null) Marshal.ReleaseComObject(d); }
            }

            /// Opens loopback capture on the default output device; null (and why) when there is none or it fails.
            public static Loopback OpenDefault(out string why)
            {
                why = null;
                Loopback l = null;
                try
                {
                    int hr;
                    var d = Default(ERender, out hr);
                    if (d == null) { why = hr == unchecked((int)0x80070490) ? "none" : "0x" + hr.ToString("x8"); return null; }
                    l = new Loopback { dev = d };
                    d.GetId(out l.Id);
                    l.Name = FriendlyName(d) ?? "output device";
                    Guid iid = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                    object o;
                    Check(d.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out o), "Activate");
                    l.client = (IAudioClient)o;
                    IntPtr fmt;
                    Check(l.client.GetMixFormat(out fmt), "GetMixFormat");
                    try
                    {
                        l.ParseFormat(fmt);
                        Check(l.client.Initialize(0 /* shared */, StreamFlagsLoopback, 2000000, 0, fmt, IntPtr.Zero), "Initialize");
                    }
                    finally { Marshal.FreeCoTaskMem(fmt); }
                    Guid ci = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
                    Check(l.client.GetService(ref ci, out o), "GetService");
                    l.cap = (IAudioCaptureClient)o;
                    Check(l.client.Start(), "Start");
                    return l;
                }
                catch (Exception e)
                {
                    why = e.Message;
                    if (l != null) l.Dispose();
                    return null;
                }
            }

            static void Check(int hr, string what) { if (hr < 0) throw new Exception(what + " 0x" + hr.ToString("x8")); }

            void ParseFormat(IntPtr p)
            {
                int tag = (ushort)Marshal.ReadInt16(p, 0);
                Channels = Marshal.ReadInt16(p, 2);
                Rate = Marshal.ReadInt32(p, 4);
                Block = Marshal.ReadInt16(p, 12);
                Bits = Marshal.ReadInt16(p, 14);
                Guid sub = tag == 0xFFFE ? (Guid)Marshal.PtrToStructure(IntPtr.Add(p, 24), typeof(Guid)) : Guid.Empty;
                Float = tag == 3 || sub == SubFloat;
                bool pcm = tag == 1 || sub == SubPcm;
                if (Channels < 1 || Rate < 8000 || Block < Channels * 2 || (!Float && !pcm) || (Float && Bits != 32) || (!Float && Bits != 16 && Bits != 24 && Bits != 32))
                    throw new Exception("unsupported mix format (tag " + tag + ", " + Bits + " bit, " + Channels + " ch)");
            }

            public string Describe() { return Rate + " Hz, " + Channels + " ch, " + Bits + "-bit " + (Float ? "float" : "PCM"); }

            /// Reads every waiting packet and hands it on as stereo float at the device rate with its QPC time (100 ns
            /// units; 0 when the device flags it as unreliable). Throws when the device is gone.
            public void Drain(Action<float[], int, int, ulong> sink)
            {
                uint next;
                Check(cap.GetNextPacketSize(out next), "GetNextPacketSize");
                while (next > 0)
                {
                    IntPtr data;
                    uint frames, flags;
                    ulong pos, qpc;
                    int hr = cap.GetBuffer(out data, out frames, out flags, out pos, out qpc);
                    Check(hr, "GetBuffer");
                    if (hr == BufferEmpty || frames == 0) { if (hr == 0) cap.ReleaseBuffer(frames); break; }
                    Convert(data, (int)frames, (flags & 2 /* SILENT */) != 0);
                    cap.ReleaseBuffer(frames);
                    sink(st, (int)frames, Rate, (flags & 4 /* TIMESTAMP_ERROR */) != 0 ? 0 : qpc);
                    Check(cap.GetNextPacketSize(out next), "GetNextPacketSize");
                }
            }

            /// Any channel layout -> stereo (centre and surrounds folded in at -3 dB).
            void Convert(IntPtr data, int frames, bool silent)
            {
                if (st.Length < frames * 2) st = new float[frames * 2];
                if (silent) { Array.Clear(st, 0, frames * 2); return; }
                int bytes = frames * Block;
                if (raw.Length < bytes) raw = new byte[bytes];
                Marshal.Copy(data, raw, 0, bytes);
                for (int i = 0; i < frames; i++)
                {
                    int o = i * Block;
                    float l = Sample(o, 0), r = Channels > 1 ? Sample(o, 1) : l;
                    if (Channels >= 3) { float c = Sample(o, 2) * 0.707f; l += c; r += c; }
                    if (Channels >= 6) { l += Sample(o, 4) * 0.707f; r += Sample(o, 5) * 0.707f; }
                    st[2 * i] = l;
                    st[2 * i + 1] = r;
                }
            }

            float Sample(int o, int ch)
            {
                int b = o + ch * (Bits / 8);
                if (Float) return BitConverter.ToSingle(raw, b);
                if (Bits == 16) return BitConverter.ToInt16(raw, b) / 32768f;
                if (Bits == 24) return ((raw[b] | raw[b + 1] << 8 | raw[b + 2] << 16) << 8 >> 8) / 8388608f;
                return BitConverter.ToInt32(raw, b) / 2147483648f;
            }

            public void Dispose()
            {
                try { if (client != null) client.Stop(); } catch { }
                if (cap != null) { Marshal.ReleaseComObject(cap); cap = null; }
                if (client != null) { Marshal.ReleaseComObject(client); client = null; }
                if (dev != null) { Marshal.ReleaseComObject(dev); dev = null; }
            }
        }
    }

    /// An open top-level window. Bounds are DWM extended frame bounds in physical pixels (what is visible on screen;
    /// the restored rectangle while minimized). Id = hash of hwnd + pid + exe: stable for the window's lifetime.
    class WindowInfo
    {
        public string Id, App, Exe, Title, MonitorId;
        public IntPtr Hwnd;
        public int Pid;
        public bool Minimized;
        public Rectangle Bounds;
    }

    struct WindowState
    {
        public bool Alive, Minimized;
        public Rectangle Bounds;
    }

    /// Win32 window enumeration and control (only used for window recordings and the inventory).
    static class WindowsApi
    {
        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr data);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Native.RECT r);
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint to, bool on);
        [DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr h, uint min, uint max, uint remove);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Native.RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr proc, int flags, StringBuilder sb, ref int size);

        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPLACEMENT
        {
            public int Length, Flags, ShowCmd;
            public Native.POINT Min, Max;
            public Native.RECT Normal;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr W, L; public uint Time; public Native.POINT Pt; }

        const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14;
        static readonly string[] ShellClasses = { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };
        static readonly Dictionary<string, string> AppNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string Text(IntPtr h)
        {
            int n = GetWindowTextLength(h);
            if (n <= 0) return "";
            var sb = new StringBuilder(Math.Min(n, 1024) + 1);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static int PidOf(IntPtr h) { uint pid; GetWindowThreadProcessId(h, out pid); return (int)pid; }

        static bool Cloaked(IntPtr h)
        {
            int v;
            try { return DwmGetWindowAttribute(h, DWMWA_CLOAKED, out v, 4) == 0 && v != 0; }
            catch (DllNotFoundException) { return false; }
        }

        /// What the user sees: DWM extended frame bounds (no invisible resize borders), else GetWindowRect.
        static Rectangle FrameBounds(IntPtr h)
        {
            Native.RECT r;
            try { if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(Native.RECT))) == 0) return r.ToRectangle(); }
            catch (DllNotFoundException) { }
            return GetWindowRect(h, out r) ? r.ToRectangle() : Rectangle.Empty;
        }

        static Rectangle RestoredBounds(IntPtr h)
        {
            var wp = new WINDOWPLACEMENT { Length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
            return GetWindowPlacement(h, ref wp) ? wp.Normal.ToRectangle() : Rectangle.Empty;
        }

        static string ImagePath(int pid)
        {
            IntPtr p = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (p == IntPtr.Zero) return null; // elevated or protected process
            try
            {
                var sb = new StringBuilder(1024);
                int n = sb.Capacity;
                return QueryFullProcessImageName(p, 0, sb, ref n) ? sb.ToString() : null;
            }
            finally { CloseHandle(p); }
        }

        /// "Google Chrome" from the exe's version info (FileDescription, else ProductName), else the exe name.
        static string AppName(string path, string exe)
        {
            if (path == null) return exe.Length > 0 ? Path.GetFileNameWithoutExtension(exe) : "";
            string name;
            if (AppNames.TryGetValue(path, out name)) return name;
            try
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                name = !string.IsNullOrWhiteSpace(v.FileDescription) ? v.FileDescription.Trim() : !string.IsNullOrWhiteSpace(v.ProductName) ? v.ProductName.Trim() : null;
            }
            catch { name = null; }
            if (string.IsNullOrEmpty(name)) name = Path.GetFileNameWithoutExtension(exe);
            AppNames[path] = name;
            return name;
        }

        /// Alt-Tab style list in z-order (topmost first): visible, not cloaked (other virtual desktops, suspended UWP),
        /// not tool windows, unowned (or app windows), with a title, not the shell and not this process (pill, bubble).
        public static List<WindowInfo> List(List<MonitorInfo> monitors, int max)
        {
            var list = new List<WindowInfo>();
            int self = Process.GetCurrentProcess().Id;
            EnumWindowsProc proc = delegate (IntPtr h, IntPtr d)
            {
                if (list.Count >= max) return false;
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    int ex = GetWindowLong(h, GWL_EXSTYLE);
                    if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
                    if (GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero && (ex & WS_EX_APPWINDOW) == 0) return true;
                    int pid = PidOf(h);
                    if (pid == self || Cloaked(h)) return true;
                    string title = Text(h);
                    if (title.Trim().Length == 0 || Array.IndexOf(ShellClasses, ClassOf(h)) >= 0) return true;
                    // UWP apps live in ApplicationFrameHost: name them after the hosted app's process.
                    string path = ImagePath(pid);
                    if (path != null && Path.GetFileName(path).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        IntPtr core = FindWindowEx(h, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                        string inner = core != IntPtr.Zero ? ImagePath(PidOf(core)) : null;
                        if (inner != null) path = inner;
                    }
                    string exe = path != null ? Path.GetFileName(path) : "";
                    bool min = IsIconic(h);
                    var w = new WindowInfo
                    {
                        Hwnd = h, Pid = pid, Exe = exe, App = AppName(path, exe), Title = title, Minimized = min,
                        Bounds = min ? RestoredBounds(h) : FrameBounds(h),
                    };
                    w.Id = DeviceMatch.WindowId(h, pid, exe);
                    string dev = Displays.DeviceNameOf(MonitorFromWindow(h, 2 /* MONITOR_DEFAULTTONEAREST; restored rect when minimized */));
                    var mon = dev == null ? null : monitors.Find(m => string.Equals(m.DeviceName, dev, StringComparison.OrdinalIgnoreCase));
                    w.MonitorId = mon != null ? mon.Id : "";
                    list.Add(w);
                }
                catch (Exception e) { Log.Write("window enumeration: " + e.Message); }
                return true;
            };
            EnumWindows(proc, IntPtr.Zero);
            GC.KeepAlive(proc);
            return list;
        }

        /// Live state of a listed window. Not alive once it is closed or its handle was reused by another process.
        public static WindowState Probe(WindowInfo w)
        {
            var s = new WindowState();
            if (!IsWindow(w.Hwnd) || PidOf(w.Hwnd) != w.Pid) return s;
            s.Alive = true;
            s.Minimized = IsIconic(w.Hwnd) || !IsWindowVisible(w.Hwnd) || Cloaked(w.Hwnd);
            s.Bounds = s.Minimized ? RestoredBounds(w.Hwnd) : FrameBounds(w.Hwnd);
            return s;
        }

        /// Restores a minimized window and brings it to the front. Windows only lets the foreground process change the
        /// foreground window, so this attaches to the foreground thread's input first; if that is refused the window is at
        /// least raised above the other windows (no activation). No input is injected.
        public static string BringToFront(WindowInfo w)
        {
            IntPtr h = w.Hwnd;
            if (IsIconic(h))
            {
                ShowWindowAsync(h, 9 /* SW_RESTORE */);
                for (int i = 0; i < 20 && IsIconic(h); i++) Thread.Sleep(50);
            }
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == h) return "already in front";
            MSG m;
            PeekMessage(out m, IntPtr.Zero, 0, 0, 0); // give this thread an input queue so it can attach
            uint dummy, fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out dummy) : 0, me = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
            try
            {
                BringWindowToTop(h);
                Native.SetForegroundWindow(h);
            }
            finally { if (attached) AttachThreadInput(me, fgThread, false); }
            if (Native.GetForegroundWindow() == h) return "foreground";
            const uint flags = 0x0001 | 0x0002 | 0x0010; // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
            SetWindowPos(h, (IntPtr)(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, flags);
            SetWindowPos(h, (IntPtr)(-2) /* HWND_NOTOPMOST */, 0, 0, 0, 0, flags);
            return "raised (foreground refused)";
        }
    }

    /// A monitor the app can record. Index is the inventory position: DXGI order (adapter-major), so for monitors on
    /// the default adapter it equals ddagrab's output_idx. OutputIdx is -1 when ddagrab cannot reach it (gdigrab is used).
    class MonitorInfo
    {
        public string Id, DeviceName, FriendlyName, Label;
        public int Index, OutputIdx = -1, Rank, Dpi = 96;
        public bool Primary;
        public Rectangle Bounds, WorkArea;
    }

    /// A DirectShow microphone or camera. Path is the unique device moniker ("Alternative name"), used for ffmpeg.
    class AvDevice
    {
        public string Id, Name, Path;
        public bool IsDefault;
        public string FfmpegName { get { return Path ?? Name; } }
    }

    class AvDevices
    {
        public readonly List<AvDevice> Mics = new List<AvDevice>(), Cameras = new List<AvDevice>();
    }

    /// Device ids, labels, matching and the inventory report. Pure logic (no OS calls) so the selftest covers it;
    /// Monitor and window matching rules.
    static class DeviceMatch
    {
        public static string StableId(string prefix, string key)
        {
            using (var sha = SHA256.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes((key ?? "").ToLowerInvariant()));
                var sb = new StringBuilder(prefix).Append('_');
                for (int i = 0; i < 5; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        /// Left-to-right rank and a left/center/right label (one monitor = center).
        public static void Label(List<MonitorInfo> ms)
        {
            var order = new List<MonitorInfo>(ms);
            order.Sort((a, b) => a.Bounds.Left != b.Bounds.Left ? a.Bounds.Left.CompareTo(b.Bounds.Left) : a.Bounds.Top.CompareTo(b.Bounds.Top));
            for (int i = 0; i < order.Count; i++)
            {
                order[i].Rank = i;
                order[i].Label = order.Count == 1 ? "center" : i == 0 ? "left" : i == order.Count - 1 ? "right" : "center";
            }
        }

        static readonly string[] PrimaryWords = { "primary", "main", "default" };
        static readonly string[] SecondaryWords = { "secondary", "second", "2nd", "other", "external", "non-primary" };

        /// Resolves "primary", an index, an id, a device name, left/right/center, "second"/"other" (the only non-primary
        /// monitor) or a unique part of the model name. Null when unknown or ambiguous.
        public static MonitorInfo Monitor(List<MonitorInfo> ms, string query)
        {
            string q = (query ?? "").Trim().ToLowerInvariant();
            if (q.Length == 0 || Array.IndexOf(PrimaryWords, q) >= 0) return ms.Find(m => m.Primary) ?? (ms.Count > 0 ? ms[0] : null);
            int n;
            if (int.TryParse(q, out n)) return ms.Find(m => m.Index == n);
            var hit = ms.Find(m => m.Id == q);
            if (hit != null) return hit;
            hit = ms.Find(m => string.Equals(m.DeviceName, query.Trim(), StringComparison.OrdinalIgnoreCase) || m.DeviceName.ToLowerInvariant().TrimStart('\\', '.') == q);
            if (hit != null) return hit;
            if (q == "middle") q = "center";
            if (q == "left" || q == "right" || q == "center") return Unique(ms.FindAll(m => m.Label == q));
            if (Array.IndexOf(SecondaryWords, q) >= 0) return Unique(ms.FindAll(m => !m.Primary));
            return Unique(ms.FindAll(m => !string.IsNullOrEmpty(m.FriendlyName) && m.FriendlyName.ToLowerInvariant().Contains(q)));
        }

        /// Resolves an id, exact name, device path, "default" or a unique part of the name ("HyperX"). Null otherwise.
        public static AvDevice Av(List<AvDevice> ds, string query)
        {
            string q = (query ?? "").Trim().ToLowerInvariant();
            if (q.Length == 0) return null;
            var hit = ds.Find(d => d.Id == q || d.Name.ToLowerInvariant() == q || (d.Path != null && d.Path.ToLowerInvariant() == q));
            if (hit != null) return hit;
            if (q == "default") return ds.Find(d => d.IsDefault);
            return Unique(ds.FindAll(d => d.Name.ToLowerInvariant().Contains(q)));
        }

        static T Unique<T>(List<T> l) where T : class { return l.Count == 1 ? l[0] : null; }

        public const int MaxWindows = 40;

        public static string WindowId(IntPtr hwnd, int pid, string exe)
        {
            return StableId("win", hwnd.ToInt64() + "|" + pid + "|" + (exe ?? ""));
        }

        static readonly string[] WindowFiller = { "the", "my", "a", "an", "this", "that", "window", "app", "application", "tab", "open", "opened", "with", "and", "of", "on", "in" };

        public static List<string> WindowTokens(string query)
        {
            var l = new List<string>();
            foreach (var t in (query ?? "").Trim().ToLowerInvariant().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                if (Array.IndexOf(WindowFiller, t) < 0) l.Add(t);
            return l;
        }

        /// An id, an exact title, or tokens that must all appear in "app exe title" ("chrome youtube"). Null when no
        /// window or more than one matches: the recorder never guesses (the server already asked the user).
        public static WindowInfo Window(List<WindowInfo> ws, string query)
        {
            string q = (query ?? "").Trim().ToLowerInvariant();
            if (q.Length == 0) return null;
            var hit = ws.Find(w => w.Id == q);
            if (hit != null) return hit;
            var exact = ws.FindAll(w => (w.Title ?? "").ToLowerInvariant() == q);
            if (exact.Count == 1) return exact[0];
            var tokens = WindowTokens(q);
            if (tokens.Count == 0) return null;
            return Unique(ws.FindAll(w =>
            {
                string hay = ((w.App ?? "") + " " + (w.Exe ?? "") + " " + (w.Title ?? "")).ToLowerInvariant();
                return tokens.TrueForAll(t => hay.Contains(t));
            }));
        }

        /// Parses `ffmpeg -list_devices true -f dshow -i dummy` output. "(none)" entries are usually virtual cameras
        /// (OBS) and are listed after the real ones. Each device's "Alternative name" line becomes its Path.
        public static AvDevices ParseDshow(string err)
        {
            var d = new AvDevices();
            var other = new List<AvDevice>();
            var current = new List<AvDevice>();
            foreach (var line in err.Split('\n'))
            {
                int a = line.IndexOf('"'), b = line.LastIndexOf('"');
                if (a < 0 || b <= a) continue;
                string val = line.Substring(a + 1, b - a - 1);
                if (line.Contains("Alternative name"))
                {
                    foreach (var c in current) if (c.Path == null) c.Path = val;
                    continue;
                }
                current.Clear();
                string tail = line.Substring(b + 1);
                bool audio = tail.Contains("audio"), video = tail.Contains("video"), none = tail.Contains("(none)");
                if (audio) { var m = new AvDevice { Name = val }; d.Mics.Add(m); current.Add(m); }
                if (video) { var v = new AvDevice { Name = val }; d.Cameras.Add(v); current.Add(v); }
                if (none && !audio && !video) { var o = new AvDevice { Name = val }; other.Add(o); current.Add(o); }
            }
            d.Cameras.AddRange(other);
            foreach (var m in d.Mics) m.Id = StableId("mic", m.FfmpegName);
            foreach (var c in d.Cameras) c.Id = StableId("cam", c.FfmpegName);
            return d;
        }

        /// Marks the dshow microphone matching the Windows default endpoint. dshow can cut names at 31 characters.
        public static void MarkDefaultMic(List<AvDevice> mics, string friendly)
        {
            if (string.IsNullOrEmpty(friendly)) return;
            var hit = mics.Find(m => string.Equals(m.Name, friendly, StringComparison.OrdinalIgnoreCase))
                ?? Unique(mics.FindAll(m => m.Name.Length >= 16 && (friendly.StartsWith(m.Name, StringComparison.OrdinalIgnoreCase) || m.Name.StartsWith(friendly, StringComparison.OrdinalIgnoreCase))));
            if (hit != null) hit.IsDefault = true;
        }

        static string Cut(string s, int max = 128) { s = s ?? ""; return s.Length > max ? s.Substring(0, max) : s; }

        /// The device-inventory report sent over the device WebSocket ({"type":"devices",...}).
        public static string InventoryJson(string requestId, List<MonitorInfo> ms, AvDevices av, List<WindowInfo> windows)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new StringBuilder("{\"type\":\"devices\",\"request_id\":").Append(Json.Esc(requestId ?? "")).Append(",\"monitors\":[");
            for (int i = 0; i < ms.Count && i < 16; i++)
            {
                var m = ms[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Esc(m.Id)).Append(",\"index\":").Append(m.Index).Append(",\"output_idx\":").Append(m.OutputIdx)
                    .Append(",\"name\":").Append(Json.Esc(Cut(m.DeviceName))).Append(",\"friendly_name\":").Append(Json.Esc(Cut(m.FriendlyName)))
                    .Append(",\"primary\":").Append(m.Primary ? "true" : "false")
                    .Append(",\"x\":").Append(m.Bounds.X).Append(",\"y\":").Append(m.Bounds.Y)
                    .Append(",\"width\":").Append(m.Bounds.Width).Append(",\"height\":").Append(m.Bounds.Height)
                    .Append(",\"scale\":").Append((m.Dpi / 96.0).ToString("0.##", inv))
                    .Append(",\"position\":").Append(m.Rank).Append(",\"label\":").Append(Json.Esc(m.Label)).Append('}');
            }
            sb.Append("],\"mics\":[");
            AppendAv(sb, av == null ? null : av.Mics, true);
            sb.Append("],\"cameras\":[");
            AppendAv(sb, av == null ? null : av.Cameras, false);
            sb.Append("],\"windows\":[");
            for (int i = 0; windows != null && i < windows.Count && i < MaxWindows; i++)
            {
                var w = windows[i];
                if (i > 0) sb.Append(',');
                // Titles are cut to keep the report small (40 windows stay well under the server's 32 KB frame limit).
                sb.Append("{\"id\":").Append(Json.Esc(w.Id)).Append(",\"app\":").Append(Json.Esc(Cut(w.App, 64)))
                    .Append(",\"exe\":").Append(Json.Esc(Cut(w.Exe, 64))).Append(",\"title\":").Append(Json.Esc(Cut(w.Title, 120)))
                    .Append(",\"monitor\":").Append(Json.Esc(w.MonitorId ?? "")).Append(",\"minimized\":").Append(w.Minimized ? "true" : "false")
                    .Append(",\"x\":").Append(w.Bounds.X).Append(",\"y\":").Append(w.Bounds.Y)
                    .Append(",\"width\":").Append(Math.Max(0, w.Bounds.Width)).Append(",\"height\":").Append(Math.Max(0, w.Bounds.Height)).Append('}');
            }
            return sb.Append("]}").ToString();
        }

        static void AppendAv(StringBuilder sb, List<AvDevice> l, bool withDefault)
        {
            if (l == null) return;
            for (int i = 0; i < l.Count && i < 32; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Esc(l[i].Id)).Append(",\"name\":").Append(Json.Esc(Cut(l[i].Name)));
                if (withDefault) sb.Append(",\"default\":").Append(l[i].IsDefault ? "true" : "false");
                sb.Append('}');
            }
        }
    }

    /// Enumerates what can be recorded. Monitors are cheap (no child process); audio/video devices may be slow.
    interface IDeviceCatalog
    {
        List<MonitorInfo> Monitors();
        /// Lists the mics and cameras now (about 0.5 s) and caches the result for CachedAudioVideo.
        AvDevices AudioVideo();
        /// The cached list while the capture devices have not changed since it was made (checked in a few ms), else
        /// AudioVideo(). The default mic is marked at each call.
        AvDevices CachedAudioVideo();
        /// Open top-level windows in z-order (topmost first), at most DeviceMatch.MaxWindows.
        List<WindowInfo> Windows(List<MonitorInfo> monitors);
        WindowState Probe(WindowInfo w);
        /// Restores and raises the window; returns what happened (for the log).
        string BringToFront(WindowInfo w);
    }

    class CaptureSpec
    {
        public MonitorInfo Monitor;
        public string Video, Encoder;
        public int MaxSeconds, Fps;
        public long MaxBytes;
        /// Receives ffmpeg's -progress lines (segment timing for the system audio and the mute spans).
        public FfProgress Progress;
        /// Window recordings: the part of Monitor to show (monitor-relative pixels), letterboxed into Output.
        public WindowView? Region;
        public Size Output;
        /// VideoChain path (gpu / gpu-scale / cpu) for this segment.
        public string Path = VideoChain.Cpu;
    }

    /// What a window recording shows: a crop of the recorded monitor (monitor-relative physical pixels), or black.
    struct WindowView
    {
        public Rectangle Crop;
        public bool Blank;
    }

    /// Pure geometry and command logic for window recordings (no OS calls; covered by the selftest).
    static class WindowTrack
    {
        /// Fixed video size for a window: its size scaled to fit 1920x1080 (never up), even, at least 2x2.
        public static Size OutputSize(Size s)
        {
            double k = Math.Min(1.0, Math.Min(1920.0 / Math.Max(1, s.Width), 1080.0 / Math.Max(1, s.Height)));
            return new Size(Math.Max(2, (int)(s.Width * k) / 2 * 2), Math.Max(2, (int)(s.Height * k) / 2 * 2));
        }

        static long Area(Rectangle r) { return r.Width <= 0 || r.Height <= 0 ? 0 : (long)r.Width * r.Height; }

        /// Fraction of r that lies on the monitor.
        public static double Share(Rectangle r, Rectangle monitor)
        {
            long a = Area(r);
            return a == 0 ? 0 : Area(Rectangle.Intersect(r, monitor)) / (double)a;
        }

        /// The monitor holding most of r (null when r is on none).
        public static MonitorInfo MostlyOn(List<MonitorInfo> ms, Rectangle r)
        {
            MonitorInfo best = null;
            long bestA = 0;
            foreach (var m in ms)
            {
                long a = Area(Rectangle.Intersect(r, m.Bounds));
                if (a > bestA) { bestA = a; best = m; }
            }
            return best;
        }

        /// The view for the window's current state on the recorded monitor: the visible part of the window, or black
        /// (keeping the last crop) while it is minimized, closed or off this monitor.
        public static WindowView View(Rectangle window, bool minimized, bool alive, Rectangle monitor, WindowView last)
        {
            var vis = Rectangle.Intersect(window, monitor);
            if (!alive || minimized || vis.Width < 16 || vis.Height < 16) return new WindowView { Crop = last.Crop, Blank = true };
            vis.Offset(-monitor.X, -monitor.Y);
            return new WindowView { Crop = vis, Blank = false };
        }

        /// ffmpeg filter commands that turn view a into b, changed parameters only. Hiding comes first and showing last,
        /// so a half-applied update never shows the wrong region.
        public static List<string> Commands(WindowView a, WindowView b)
        {
            var c = new List<string>();
            if (b.Blank && !a.Blank) c.Add("drawbox@hide -1 x 0");
            if (b.Crop.Width != a.Crop.Width) c.Add("crop@win -1 w " + b.Crop.Width);
            if (b.Crop.Height != a.Crop.Height) c.Add("crop@win -1 h " + b.Crop.Height);
            if (b.Crop.X != a.Crop.X) c.Add("crop@win -1 x " + b.Crop.X);
            if (b.Crop.Y != a.Crop.Y) c.Add("crop@win -1 y " + b.Crop.Y);
            if (!b.Blank && a.Blank) c.Add("drawbox@hide -1 x iw");
            return c;
        }

        /// Filter chain for a window recording: crop (updated live), pad to the output aspect (re-evaluated per frame,
        /// so a resized window is letterboxed, not stretched), scale to the fixed size, and a full-frame black box that
        /// sits off-frame (x=iw) until the window is minimized or closed.
        public static string Filter(WindowView v, Size output)
        {
            var c = v.Crop;
            // ih*W/H and iw*H/W evaluate exactly for integers (iw/(W/H) can round up one pixel too many).
            return "crop@win=w=" + c.Width + ":h=" + c.Height + ":x=" + c.X + ":y=" + c.Y
                + ",pad=w='max(iw\\,ceil(ih*" + output.Width + "/" + output.Height + "))':h='max(ih\\,ceil(iw*" + output.Height + "/" + output.Width + "))'"
                + ":x='(ow-iw)/2':y='(oh-ih)/2':eval=frame"
                + ",scale=" + output.Width + ":" + output.Height + ":flags=fast_bilinear,format=nv12"
                + ",drawbox@hide=x=" + (v.Blank ? "0" : "iw") + ":y=0:w=iw:h=ih:color=black:t=fill";
        }
    }

    /// What the GPU (with the chosen encoder) can do with Desktop Duplication's D3D11 frames, probed once.
    struct GpuCaps
    {
        /// The encoder takes D3D11 frames directly (zero-copy, no download).
        public bool Native;
        /// scale_d3d11 can resize them for that encoder.
        public bool Scale;
    }

    /// How screen frames reach the encoder. Pure (no OS calls; covered by the selftest), chosen per source size, never
    /// per resolution name. Desktop Duplication hands out D3D11 textures:
    ///   gpu        straight into a hardware encoder at the source size: zero-copy, nothing touches the CPU;
    ///   gpu-scale  resized on the GPU (scale_d3d11) to fit 1920x1080 first, then the hardware encoder;
    ///   cpu        downloaded to system memory and cropped/scaled/converted by ffmpeg (any encoder, window crops,
    ///              gdigrab). The last fallback everywhere.
    /// Measured on an RTX 4060 Ti (real time, synthetic D3D11 frames): gpu keeps 30 fps from 720p to 3840x2160 for ~0 CPU;
    /// cpu keeps 30 fps up to 5120x1440 for ~0.4-1 core at 1440p and above.
    /// scale_d3d11 in ffmpeg 9.0.2 fails to create its output texture on NVIDIA, so there 1440p and 4K go out at their
    /// own size (gpu) and only sources wider or taller than the encoder's limit fall back to cpu.
    static class VideoChain
    {
        public const string Gpu = "gpu", GpuScale = "gpu-scale", Cpu = "cpu";
        /// Largest frame side the hardware H.264 encoders accept (NVENC, Quick Sync and AMF all stop at 4096).
        public const int MaxHwSide = 4096;

        public static bool HardwareEncoder(string encoder)
        {
            return encoder == "h264_nvenc" || encoder == "h264_qsv" || encoder == "h264_amf";
        }

        /// "auto" (default), "gpu" or "cpu" (config video_path / --video-path); anything else is auto.
        public static string Normalize(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            return v == Gpu || v == Cpu ? v : "auto";
        }

        /// Paths to try for one segment, best first; cpu is always last. Window recordings follow the window with live
        /// crop commands, which only the cpu chain has (a crop on D3D11 frames is ignored by the encoders).
        public static List<string> Candidates(Size source, bool window, bool desktopDuplication, string encoder, string forced, GpuCaps caps)
        {
            var l = new List<string>();
            if (desktopDuplication && !window && Normalize(forced) != Cpu && HardwareEncoder(encoder) && caps.Native)
            {
                if (WindowTrack.OutputSize(source) != source && caps.Scale) l.Add(GpuScale);
                if (source.Width <= MaxHwSide && source.Height <= MaxHwSide) l.Add(Gpu);
            }
            l.Add(Cpu);
            return l;
        }

        /// Video size a path produces from a whole-monitor source: the source itself for gpu, else fitted into 1920x1080.
        public static Size Output(string path, Size source)
        {
            return path == Gpu ? source : WindowTrack.OutputSize(source);
        }

        /// What hands D3D11 frames to the encoder: NVENC and AMF take them as they are, Quick Sync needs them mapped to
        /// its own surfaces (same GPU memory, no copy). Not tried on an Intel GPU yet; ProbeGpu gates it.
        public static string NativeInput(string encoder)
        {
            return encoder == "h264_qsv" ? "hwmap=derive_device=qsv,format=qsv" : "";
        }

        /// The -vf chain for a whole-monitor capture ("" = none: frames go to the encoder as they are).
        public static string Filter(string path, Size output, bool desktopDuplication, string encoder)
        {
            string native = NativeInput(encoder);
            if (path == Gpu) return native;
            if (path == GpuScale) return "scale_d3d11=width=" + output.Width + ":height=" + output.Height + ":format=nv12" + (native.Length > 0 ? "," + native : "");
            return (desktopDuplication ? "hwdownload,format=bgra," : "")
                + "scale=" + output.Width + ":" + output.Height + ":flags=fast_bilinear,format=nv12";
        }

        /// Encoder options for an output size: above 1920x1080 the bitrate cap rises from 4.5 to 5 Mbps (still under the
        /// 80 MB upload cap for 2 min with audio), so 1440p/4K text stays sharp.
        /// A keyframe about every 100 ms in a segment's first 2 s (the GOP is 2 s): the mix cuts the video's head off at
        /// the first keyframe after the mic starts (at most 500 ms in), as a stream copy (AudioMath.StartTrim). nvenc marks a forced frame as
        /// a keyframe only when it is an IDR.
        public static string EarlyKeys(int fps, string encoder)
        {
            int every = Math.Max(1, (int)Math.Round(fps / 10.0));
            return "-force_key_frames \"expr:lt(t,2)*not(mod(n," + every + "))\"" + (encoder == "h264_nvenc" ? " -forced-idr 1" : "");
        }

        public static string EncoderOptions(string options, Size output)
        {
            if ((long)output.Width * output.Height <= 1920L * 1080) return options;
            return options.Replace("-b:v 3500k", "-b:v 4500k").Replace("-maxrate 4500k", "-maxrate 5000k").Replace("-bufsize 9000k", "-bufsize 10000k");
        }
    }

    /// Screen and camera capture. The returned processes stop gracefully on "q" written to stdin.
    interface ICaptureBackend
    {
        /// The encoder for the next capture: the pinned one (`encoder=`), else the cached probe result (probing now if none).
        string PickEncoder(string preference);
        /// Probes the encoders and caches the first that works. Without force, only when nothing is cached yet or the
        /// display adapters changed since (app start, device reports); force after a capture that failed.
        string ProbeEncoder(bool force);
        /// Whether the encoder takes Desktop Duplication's GPU frames as they are, and whether the GPU can scale them.
        /// Cached per encoder while the display adapters stay the same (probed with the encoder, ahead of any start).
        GpuCaps ProbeGpu(string encoder);
        /// Desktop Duplication can capture this monitor (otherwise only the compatibility path is used).
        bool CanUseFastPath(MonitorInfo m);
        Process StartScreen(CaptureSpec spec, bool fastPath);
        /// The mic, in its own process for the whole recording, to a 48 kHz mono WAV through a named volume filter (muting
        /// sends "volume@mic ... 0"). Its -progress lines go to progress (when sample 0 was on the shared clock).
        Process StartMic(AvDevice mic, string wav, bool muted, int maxSeconds, FfProgress progress);
        /// Live filter commands to a running capture (WindowTrack.Commands, the mic's volume). Each takes about 100 ms to apply.
        void SendCommands(Process capture, List<string> commands);
        /// Muxes the video with its audio: inputs video, then mic and system WAVs (null = absent), through
        /// AudioMath.MixFilter; writes the final MP4 (video copied from `seek` seconds, a keyframe; AAC) and, only with a mic,
        /// the 16 kHz mono WAV for transcription (the mic alone).
        void MixAudio(string video, double seek, string mic, string sys, string filter, string outVideo, string outWav);
        /// Keyframe times in the first `seconds` of a video (seconds from its first packet).
        List<double> Keyframes(string video, double seconds);
        /// ffmpeg -i's listing of a file (duration, streams), for Stills.Probe.
        string MediaInfo(string video);
        /// One still for Stills: the frame at `ms` as a JPEG (quality Stills.Quality), at most Stills.MaxWidth wide.
        void Still(string video, long ms, string jpg);
        /// Joins recordings made with identical settings (window moved to another monitor) without re-encoding.
        void Concat(List<string> parts, string output);
        /// A process writing bgr24 frames (width x height, centre-cropped to that aspect) of the camera to stdout at 30 fps.
        ProcessStartInfo CameraProcess(AvDevice camera, int width, int height, bool sized);
        /// An idle ffmpeg kept resident between recordings (WarmKeeper): no device, no file, blocked on its stdin.
        WarmKeeper.IHandle StartWarm();
    }

    /// Windows: ddagrab (Desktop Duplication) with a gdigrab fallback, DirectShow mic/camera, DXGI + Win32 monitor lists.
    class WindowsFfmpegBackend : ICaptureBackend, IDeviceCatalog
    {
        readonly string ffmpeg;
        /// Dev only (--test-camera, also on the app): the bubble shows a moving test pattern instead of the camera.
        public bool TestCamera;
        /// Dev only (--no-front, also on the app): a recorded window is left where it is, never activated.
        public bool NoFront;
        /// Screen and camera ffmpeg run above normal so a busy desktop cannot starve them into dropped frames. Dev runs
        /// beside someone's game lower it (--record-local --below-normal).
        public static ProcessPriorityClass CapturePriority = ProcessPriorityClass.AboveNormal;

        public WindowsFfmpegBackend(string ffmpeg) { this.ffmpeg = ffmpeg; }

        public List<MonitorInfo> Monitors()
        {
            var displays = Displays.All();
            var names = MonitorNames.Query();
            var list = new List<MonitorInfo>();
            Action<Display, int> add = delegate (Display d, int outputIdx)
            {
                string[] nm;
                names.TryGetValue(d.DeviceName, out nm);
                list.Add(new MonitorInfo
                {
                    DeviceName = d.DeviceName, Primary = d.Primary, Bounds = d.Bounds, WorkArea = d.WorkArea, OutputIdx = outputIdx,
                    FriendlyName = nm != null && !string.IsNullOrEmpty(nm[0]) ? nm[0] : null,
                    Id = DeviceMatch.StableId("mon", nm != null && !string.IsNullOrEmpty(nm[1]) ? nm[1] : d.DeviceName),
                    Dpi = Native.DpiAt(Displays.Center(d.Bounds)),
                });
            };
            foreach (var o in Dxgi.Outputs())
            {
                var d = displays.Find(x => string.Equals(x.DeviceName, o.DeviceName, StringComparison.OrdinalIgnoreCase));
                if (d == null || list.Exists(m => m.DeviceName == d.DeviceName)) continue;
                add(d, o.Adapter == 0 ? o.Index : -1);
            }
            foreach (var d in displays) if (!list.Exists(m => m.DeviceName == d.DeviceName)) add(d, -1);
            for (int i = 0; i < list.Count; i++) list[i].Index = i;
            DeviceMatch.Label(list);
            return list;
        }

        readonly object avGate = new object();
        AvDevices avCache;
        string avKey;

        /// What changes when a mic or camera is added, removed, enabled or disabled; null when it cannot be read.
        static string DeviceSignature()
        {
            string mics = AudioEndpoints.CaptureSignature();
            string ks = Native.DeviceInterfaces(new Guid("65E8773D-8F56-11D0-A3B9-00A0C9223196")); // KSCATEGORY_CAPTURE
            string cams = Native.DeviceInterfaces(new Guid("E5323777-F976-4F5B-9B55-B94699C46E44")); // KSCATEGORY_VIDEO_CAMERA
            return mics == null || ks == null || cams == null ? null : mics + "#" + ks + "#" + cams;
        }

        public AvDevices CachedAudioVideo()
        {
            string key = DeviceSignature();
            AvDevices d;
            lock (avGate) d = key != null && key == avKey ? avCache : null;
            return d != null ? Marked(d) : AudioVideo();
        }

        /// A copy of the list with the Windows default mic marked now (it changes without any device change).
        static AvDevices Marked(AvDevices src)
        {
            var d = new AvDevices();
            foreach (var m in src.Mics) d.Mics.Add(new AvDevice { Id = m.Id, Name = m.Name, Path = m.Path });
            foreach (var c in src.Cameras) d.Cameras.Add(new AvDevice { Id = c.Id, Name = c.Name, Path = c.Path });
            DeviceMatch.MarkDefaultMic(d.Mics, AudioEndpoints.DefaultMicName());
            return d;
        }

        public AvDevices AudioVideo()
        {
            string key = DeviceSignature(); // read first: a change during the listing then misses the cache next time
            var psi = new ProcessStartInfo(ffmpeg, "-hide_banner -list_devices true -f dshow -i dummy")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            string err;
            using (var p = Process.Start(psi))
            {
                Native.AddToKillJob(p);
                err = p.StandardError.ReadToEnd();
                p.WaitForExit(5000);
            }
            var d = DeviceMatch.ParseDshow(err);
            lock (avGate) { avCache = d; avKey = key; }
            return Marked(d);
        }

        public List<WindowInfo> Windows(List<MonitorInfo> monitors) { return WindowsApi.List(monitors, DeviceMatch.MaxWindows); }
        public WindowState Probe(WindowInfo w) { return WindowsApi.Probe(w); }
        public string BringToFront(WindowInfo w) { return NoFront ? "left in place (--no-front)" : WindowsApi.BringToFront(w); }

        // 15 fps read as choppy. Default is now 30 fps with a hardware encoder when present
        // (motion test on RTX 4060 Ti: NVENC 30 fps = 240/240 unique frames, 0 drops). Bitrate is capped at
        // ~4.5 Mbps so a 2-min video stays under the 80 MB upload cap. `encoder=<name>` pins one; `fps=` 15-60.
        static readonly string[][] Encoders =
        {
            new[] { "h264_nvenc", "-preset p4 -tune ll -rc vbr -cq 28 -b:v 3500k -maxrate 4500k -bufsize 9000k" },
            new[] { "h264_qsv", "-preset veryfast -b:v 3500k -maxrate 4500k -bufsize 9000k" },
            new[] { "h264_amf", "-quality speed -rc vbr_peak -b:v 3500k -maxrate 4500k -bufsize 9000k" },
            new[] { "h264_mf", "-b:v 3500k" },
            new[] { "libx264", "-preset veryfast -tune zerolatency -crf 26 -maxrate 4500k -bufsize 9000k -threads 4" },
        };

        readonly object probeGate = new object();
        volatile string encoderCache;
        /// The display adapters present when encoderCache was probed (a GPU or driver change can change what works).
        string probedFor;

        public string PickEncoder(string preference)
        {
            string want = preference ?? "auto";
            if (want != "auto") return want;
            var cached = encoderCache;
            if (cached != null) return cached;
            lock (probeGate) return encoderCache ?? Probe(); // waits for a probe already under way
        }

        public string ProbeEncoder(bool force)
        {
            lock (probeGate)
            {
                if (!force && encoderCache != null && probedFor != null && probedFor == Adapters()) return encoderCache;
                return Probe();
            }
        }

        static string Adapters() { return Native.DeviceInterfaces(new Guid("5B45201D-F2F2-4F3B-85BB-30FF1F953599")); } // GUID_DEVINTERFACE_DISPLAY_ADAPTER

        string Probe()
        {
            probedFor = Adapters();
            var sw = Stopwatch.StartNew();
            string picked = "libx264";
            foreach (var e in Encoders)
            {
                var p = Ffmpeg("-hide_banner -loglevel error -f lavfi -i color=c=black:s=320x240:r=15 -frames:v 5 -vf format=nv12 -c:v "
                    + e[0] + " " + e[1] + " -f null -");
                if (p.WaitForExit(15000) && p.ExitCode == 0)
                {
                    picked = e[0];
                    break;
                }
                try { if (!p.HasExited) p.Kill(); } catch { }
            }
            Log.Write("encoder: " + picked + " (probed in " + sw.ElapsedMilliseconds + " ms)");
            encoderCache = picked;
            return picked;
        }

        public static string Options(string encoder)
        {
            foreach (var e in Encoders) if (e[0] == encoder) return e[1];
            return "";
        }

        readonly object gpuGate = new object();
        GpuCaps gpuCache;
        /// The encoder and display adapters gpuCache was probed for.
        string gpuKey;

        public GpuCaps ProbeGpu(string encoder)
        {
            if (!VideoChain.HardwareEncoder(encoder)) return new GpuCaps();
            string key = encoder + "#" + Adapters();
            lock (gpuGate) // waits for a probe already under way
            {
                if (key != gpuKey)
                {
                    gpuCache = ProbeD3D11(encoder);
                    gpuKey = key;
                }
                return gpuCache;
            }
        }

        /// Synthetic D3D11 frames (uploaded, as Desktop Duplication hands them out: BGRA textures) into the encoder, then
        /// through scale_d3d11 too, both at once (~1.1-1.5 s, mostly device start-up); hardware encoders only.
        GpuCaps ProbeD3D11(string encoder)
        {
            var caps = new GpuCaps();
            var sw = Stopwatch.StartNew();
            Func<string, Process> start = delegate (string path)
            {
                string vf = VideoChain.Filter(path, path == VideoChain.Gpu ? new Size(640, 360) : new Size(320, 180), true, encoder);
                return Ffmpeg("-hide_banner -loglevel error -init_hw_device d3d11va=g -filter_hw_device g -f lavfi -i color=c=black:s=640x360:r=15 -frames:v 3 -vf \"format=bgra,hwupload"
                    + (vf.Length > 0 ? "," + vf : "") + "\" -c:v " + encoder + " " + Options(encoder) + " -f null -");
            };
            Func<Process, bool> ok = delegate (Process p)
            {
                if (p.WaitForExit(15000)) return p.ExitCode == 0;
                try { p.Kill(); } catch { }
                return false;
            };
            Process native = start(VideoChain.Gpu), scale = start(VideoChain.GpuScale);
            caps.Native = ok(native);
            caps.Scale = ok(scale) && caps.Native;
            Log.Write("gpu: " + encoder + " takes D3D11 frames " + (caps.Native ? "yes" : "no") + ", scale_d3d11 " + (caps.Scale ? "yes" : "no") + " (probed in " + sw.ElapsedMilliseconds + " ms)");
            return caps;
        }

        /// Dev bench (--chain-bench): a synthetic source of `size` (a cheap solid colour, so its own cost stays small), uploaded
        /// as D3D11 BGRA textures (what Desktop Duplication hands out), through the path the recorder would pick (falling
        /// through failures as it does), in real time (30 fps, like a recording, not a stress test). speed is ffmpeg's own
        /// (1.00 = keeps up with 30 fps); the source and upload alone are run first and their CPU time subtracted. One JSON
        /// object.
        public string Bench(Size size, string encoder, GpuCaps caps, string forced, int frames)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string src = "-hide_banner -loglevel error -filter_threads 1 -stats_period 0.25 -progress pipe:1 -init_hw_device d3d11va=g -filter_hw_device g -re -f lavfi -i color=c=0x336699:s="
                + size.Width + "x" + size.Height + ":r=30 -frames:v " + frames + " -vf \"format=bgra,hwupload";
            // [cpu seconds, exit code, last speed]
            Func<string, double[]> time = delegate (string a)
            {
                double speed = 0;
                var p = Ffmpeg(a, delegate (string line)
                {
                    double v;
                    if (line.StartsWith("speed=") && double.TryParse(line.Substring(6).Trim().TrimEnd('x'), System.Globalization.NumberStyles.Float, inv, out v)) speed = v;
                });
                try { p.PriorityClass = CapturePriority; } catch { }
                if (!p.WaitForExit(300000)) { try { p.Kill(); } catch { } return null; }
                p.WaitForExit();
                return new[] { p.TotalProcessorTime.TotalSeconds, p.ExitCode, speed };
            };
            var baseline = time(src + "\" -f null -");
            string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "record-skills-bench-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                foreach (var path in VideoChain.Candidates(size, false, true, encoder, forced, caps))
                {
                    var output = VideoChain.Output(path, size);
                    string vf = VideoChain.Filter(path, output, true, encoder);
                    var r = time(src + (vf.Length > 0 ? "," + vf : "") + "\" -c:v " + encoder + " " + VideoChain.EncoderOptions(Options(encoder), output) + " -y \"" + tmp + "\"");
                    if (r == null || r[1] != 0) continue;
                    double net = Math.Max(0, r[0] - (baseline != null ? baseline[0] : 0));
                    return string.Format(inv, "{{\"source\":\"{0}x{1}\",\"path\":\"{2}\",\"output\":\"{3}x{4}\",\"encoder\":\"{5}\",\"frames\":{6},\"speed\":{7:0.00},\"fps\":{8:0.0},\"source_only_speed\":{9:0.00},\"chain_cpu_ms_per_frame\":{10:0.00},\"chain_cpu_pct_of_core_at_30fps\":{11:0.0}}}",
                        size.Width, size.Height, path, output.Width, output.Height, encoder, frames, r[2], Math.Min(30, 30 * r[2]), baseline != null ? baseline[2] : 0, net * 1000 / frames, net / frames * 30 * 100);
                }
                return "{\"source\":\"" + size.Width + "x" + size.Height + "\",\"error\":\"every path failed\"}";
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        public bool CanUseFastPath(MonitorInfo m) { return m.OutputIdx >= 0; }

        public Process StartScreen(CaptureSpec s, bool fast)
        {
            string opts = VideoChain.EncoderOptions(Options(s.Encoder), s.Output);
            var b = s.Monitor.Bounds;
            var a = new StringBuilder("-hide_banner -loglevel error -y -filter_threads 1 ");
            // Live commands (window crop, mic mute) arrive on stdin and ffmpeg polls stdin once per stats period (default
            // 0.5 s); the same period paces -progress, whose timing places the system audio and mute spans.
            if (s.Region.HasValue || s.Progress != null) a.Append("-stats_period 0.05 ");
            if (s.Progress != null) a.Append("-progress pipe:1 ");
            // The screen is this process's only input. With the mic as a second input ffmpeg paces the two against each
            // other and pulls ddagrab in bursts that see the same desktop image several times: 1920x1080 + mic was 11 unique
            // fps (DirectShow's ~500 ms audio packets) or 20 (20 ms packets); alone it is 30. The mic runs in StartMic.
            if (fast) a.Append("-f lavfi -i ddagrab=output_idx=" + s.Monitor.OutputIdx + ":framerate=" + s.Fps + ":draw_mouse=1 ");
            else a.Append("-f gdigrab -framerate " + s.Fps + " -draw_mouse 1 -offset_x " + b.X + " -offset_y " + b.Y + " -video_size " + b.Width + "x" + b.Height + " -i desktop ");
            string vf = s.Region.HasValue
                ? (fast ? "hwdownload,format=bgra," : "") + WindowTrack.Filter(s.Region.Value, s.Output)
                : VideoChain.Filter(s.Path, s.Output, fast, s.Encoder);
            a.Append("-map 0:v -t " + s.MaxSeconds + " " + (vf.Length > 0 ? "-vf \"" + vf + "\" " : ""));
            a.Append("-c:v " + s.Encoder + " " + opts + " -r " + s.Fps + " -g " + (s.Fps * 2) + " " + VideoChain.EarlyKeys(s.Fps, s.Encoder) + " ");
            a.Append("-movflags +faststart -fs " + Math.Max(1000000, s.MaxBytes) + " \"" + s.Video + "\"");
            var progress = s.Progress;
            var cap = Ffmpeg(a.ToString(), progress == null ? null : (Action<string>)delegate (string line) { progress.Line(line, Clock.Now()); });
            try { cap.PriorityClass = CapturePriority; } catch { }
            return cap;
        }

        public Process StartMic(AvDevice mic, string wav, bool muted, int maxSeconds, FfProgress progress)
        {
            // 20 ms packets (DirectShow's default is ~500 ms), so -progress places sample 0 closely on the shared clock.
            var p = Ffmpeg("-hide_banner -loglevel error -y -stats_period 0.05 -progress pipe:1 -audio_buffer_size 20 -f dshow -i "
                + Native.QuoteArg("audio=" + mic.FfmpegName) + " -t " + maxSeconds + " -af volume@mic=volume=" + (muted ? "0" : "1")
                + " -ac 1 -ar 48000 -c:a pcm_s16le \"" + wav + "\"", delegate (string line) { progress.Line(line, Clock.Now()); });
            try { p.PriorityClass = CapturePriority; } catch { }
            return p;
        }

        /// ffmpeg's interactive "C" key: "C<target> <time> <command> <arg>\n" sends a command to the filter graph
        /// (no zmq/sendcmd needed; the pinned essentials build has no zmq). Writes are serialized with "q" (StopProcess).
        public void SendCommands(Process p, List<string> commands)
        {
            if (p == null || commands.Count == 0) return;
            var sb = new StringBuilder();
            foreach (var c in commands) sb.Append('C').Append(c).Append('\n');
            try
            {
                lock (p)
                {
                    if (p.HasExited) return;
                    p.StandardInput.Write(sb.ToString());
                    p.StandardInput.Flush();
                }
            }
            catch (Exception e) { Log.Write("window: command not delivered: " + e.Message); }
        }

        public void Concat(List<string> parts, string output)
        {
            string list = output + ".txt";
            var lines = new List<string>();
            foreach (var part in parts) lines.Add("file '" + part.Replace('\\', '/').Replace("'", "'\\''") + "'");
            File.WriteAllLines(list, lines);
            try
            {
                var p = Ffmpeg("-hide_banner -loglevel error -y -f concat -safe 0 -i \"" + list + "\" -c copy "
                    + (output.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "-movflags +faststart " : "") + "\"" + output + "\"");
                if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } throw new Exception("concat timed out"); }
                if (p.ExitCode != 0) throw new Exception("concat failed (" + p.ExitCode + ")");
            }
            finally { try { File.Delete(list); } catch { } }
        }

        /// Keyframe times (seconds from the first packet) in the first `seconds` of a video, read as a stream copy (no decoding).
        public List<double> Keyframes(string video, double seconds)
        {
            var sb = new StringBuilder();
            var p = Ffmpeg("-hide_banner -loglevel error -t " + seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " -i \"" + video
                + "\" -map 0:v:0 -c copy -f framecrc -", delegate (string line) { lock (sb) sb.Append(line).Append('\n'); });
            if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } throw new Exception("keyframe scan timed out"); }
            p.WaitForExit(); // drains the redirected output
            lock (sb) return AudioMath.KeyframeTimes(sb.ToString());
        }

        /// ffmpeg -i with no output: it prints the listing to stderr and exits 1 ("At least one output file must be specified").
        public string MediaInfo(string video)
        {
            var psi = new ProcessStartInfo(ffmpeg, "-hide_banner -i \"" + video + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using (var p = Process.Start(psi))
            {
                Native.AddToKillJob(p);
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                p.StandardInput.Close();
                var err = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } throw new Exception("probe timed out"); }
                return err.Result;
            }
        }

        /// The frame at `ms` (an accurate input seek), scaled down to Stills.MaxWidth when wider, as a PNG; then JPEG at
        /// Stills.Quality through System.Drawing (the same quality setting as the Mac's ImageIO 0.75).
        public void Still(string video, long ms, string jpg)
        {
            string png = jpg + ".png";
            try
            {
                var p = Ffmpeg(StillArgs(video, ms, png));
                if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } throw new Exception("frame grab timed out"); }
                if (p.ExitCode != 0 || !File.Exists(png)) throw new Exception("frame grab failed (" + p.ExitCode + ")");
                Stills.Encode(png, jpg);
            }
            finally { try { File.Delete(png); } catch { } }
        }

        /// Still's ffmpeg arguments: one frame at `ms`, width min(MaxWidth, source) (never scaled up), aspect kept.
        public static string StillArgs(string video, long ms, string png)
        {
            return "-hide_banner -loglevel error -y -ss " + (ms / 1000.0).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " -i \"" + video
                + "\" -map 0:v:0 -frames:v 1 -vf \"scale='min(" + Stills.MaxWidth + ",iw)':-1\" -f image2 -c:v png \"" + png + "\"";
        }

        /// One pass: the joined video from `seek` (a keyframe, so the stream copy starts exactly there) with the mixed AAC
        /// track, and with a mic the transcription WAV (the mic only; none without one).
        public void MixAudio(string video, double seek, string mic, string sys, string filter, string outVideo, string outWav)
        {
            var p = Ffmpeg(MixArgs(video, seek, mic, sys, filter, outVideo, outWav));
            if (!p.WaitForExit(180000)) { try { p.Kill(); } catch { } throw new Exception("audio mix timed out"); }
            if (p.ExitCode != 0) throw new Exception("audio mix failed (" + p.ExitCode + ")");
        }

        /// MixAudio's ffmpeg arguments. The WAV output ([t]) only with a mic: MixFilter has no [t] without one.
        public static string MixArgs(string video, double seek, string mic, string sys, string filter, string outVideo, string outWav)
        {
            var a = new StringBuilder("-hide_banner -loglevel error -y ");
            // Rounded up to the microsecond: rounding down would seek to the keyframe before.
            if (seek > 0) a.Append("-ss " + (Math.Ceiling(seek * 1e6) / 1e6).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + " ");
            a.Append("-i \"" + video + "\" ");
            if (mic != null) a.Append("-i \"" + mic + "\" ");
            if (sys != null) a.Append("-i \"" + sys + "\" ");
            a.Append("-filter_complex \"" + filter + "\" -map 0:v -map [a] -c:v copy -c:a aac -b:a 128k -shortest -movflags +faststart \"" + outVideo + "\"");
            if (mic != null) a.Append(" -map [t] -ac 1 -c:a pcm_s16le \"" + outWav + "\"");
            return a.ToString();
        }

        public ProcessStartInfo CameraProcess(AvDevice camera, int width, int height, bool sized)
        {
            // Mirroring happens in the bubble (it can change mid-recording without restarting the camera). The crop keeps
            // the centre of the camera image at the bubble's aspect (square, or 16:9 for the rectangle).
            string vf = "crop='min(iw,ih*" + width + "/" + height + ")':'min(ih,iw*" + height + "/" + width + ")',scale=" + width + ":" + height + ":flags=bilinear";
            // Test camera (--record-local --test-camera): a 640x480 30 fps pattern whose colours change in every frame, in
            // real time, through the same crop/scale/pipe and bubble, so the bubble's frame rate in a video is measurable.
            string input = TestCamera
                ? "-re -f lavfi -i \"testsrc2=size=640x480:rate=30,hue=H=2*PI*t/4\""
                : "-f dshow " + (sized ? "-video_size 640x480 -framerate 30 " : "") + "-rtbufsize 16M -i " + Native.QuoteArg("video=" + camera.FfmpegName);
            string args = "-hide_banner -loglevel error " + input + " -an -vf \"" + vf + "\" -r 30 -pix_fmt bgr24 -f rawvideo pipe:1";
            return new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
        }

        /// The warm ffmpeg's command line: raw PCM read from its own stdin (which is never written, so it blocks there with
        /// no CPU) into the null muxer. No capture device (no dshow, ddagrab, gdigrab or WASAPI), no output file, no
        /// encoder: it only keeps ffmpeg's image and DLLs mapped so the next real launch does not load them cold.
        public const string WarmArgs = "-hide_banner -loglevel quiet -f s16le -ar 8000 -ac 1 -i pipe:0 -f null -";

        public WarmKeeper.IHandle StartWarm()
        {
            var p = Ffmpeg(WarmArgs);
            try { p.PriorityClass = ProcessPriorityClass.Idle; } catch { }
            return new WarmFfmpeg(p);
        }

        /// Ends when its stdin closes (end of input: ffmpeg exits by itself), killed if it has not within 3 s. In the
        /// kill-on-close job like every ffmpeg here, so it never outlives the app.
        sealed class WarmFfmpeg : WarmKeeper.IHandle
        {
            readonly Process p;
            public WarmFfmpeg(Process p) { this.p = p; }
            public bool Alive { get { try { return !p.HasExited; } catch { return false; } } }
            public void Dispose()
            {
                try { p.StandardInput.Close(); } catch { }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { if (!p.WaitForExit(3000)) p.Kill(); } catch { }
                    p.Dispose();
                });
            }
        }

        Process Ffmpeg(string args, Action<string> stdout = null)
        {
            var psi = new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = stdout != null,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            var p = Process.Start(psi);
            Native.AddToKillJob(p);
            if (stdout != null)
            {
                p.OutputDataReceived += delegate (object sender, DataReceivedEventArgs e) { if (e.Data != null) stdout(e.Data); };
                p.BeginOutputReadLine();
            }
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            return p;
        }
    }

    // ---------------------------------------------------------------- audio: mute spans, mixing, system audio

    /// A time span in seconds (End may be +Infinity while it is still open).
    struct Span
    {
        public double Start, End;
        public Span(double s, double e) { Start = s; End = e; }
        public override string ToString() { return Start.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "-" + End.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture); }
    }

    /// One recorded segment on the shared clock (Clock.Now seconds): where its video starts and how long it is. Segments
    /// are joined back to back, so segment i starts at the sum of the earlier durations in the uploaded video.
    struct Segment
    {
        public double WallStart, Duration;
        public Segment(double w, double d) { WallStart = w; Duration = d; }
    }

    /// The clock every audio/video timestamp in a recording uses: QPC seconds (Stopwatch), also what WASAPI stamps packets with.
    static class Clock
    {
        public static double Now() { return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency; }
    }

    /// Mute on/off history of one source. Toggling only appends; spans are read at any time (thread-safe).
    class MuteLog
    {
        readonly object gate = new object();
        readonly List<Span> spans = new List<Span>();
        double openSince = double.NaN;

        public bool Muted { get { lock (gate) return !double.IsNaN(openSince); } }

        /// Returns false when nothing changed.
        public bool Set(bool muted, double t)
        {
            lock (gate)
            {
                if (muted == !double.IsNaN(openSince)) return false;
                if (muted) openSince = t;
                else { spans.Add(new Span(openSince, Math.Max(openSince, t))); openSince = double.NaN; }
                return true;
            }
        }

        /// Closed spans, plus the open one (to +Infinity) while muted.
        public List<Span> Spans()
        {
            lock (gate)
            {
                var l = new List<Span>(spans);
                if (!double.IsNaN(openSince)) l.Add(new Span(openSince, double.PositiveInfinity));
                return l;
            }
        }
    }

    /// Pure audio timeline math (covered by the selftest): mute spans, frame ranges to zero, the mixing filter.
    static class AudioMath
    {
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

        /// Sorted, overlaps and touching spans merged, empty spans dropped.
        public static List<Span> Merge(List<Span> spans)
        {
            var l = spans.FindAll(s => s.End > s.Start);
            l.Sort((a, b) => a.Start.CompareTo(b.Start));
            var o = new List<Span>();
            foreach (var s in l)
            {
                if (o.Count > 0 && s.Start <= o[o.Count - 1].End) o[o.Count - 1] = new Span(o[o.Count - 1].Start, Math.Max(o[o.Count - 1].End, s.End));
                else o.Add(s);
            }
            return o;
        }

        /// Frames [from, from+count) at `rate` that fall in a span: (offset into the block, length) pairs. A frame is muted
        /// when its start time is inside [Start, End).
        public static List<int[]> MutedRanges(List<Span> spans, long from, int count, int rate)
        {
            var r = new List<int[]>();
            foreach (var s in Merge(spans))
            {
                long a = (long)Math.Ceiling(s.Start * rate), b = double.IsPositiveInfinity(s.End) ? long.MaxValue : (long)Math.Ceiling(s.End * rate);
                long lo = Math.Max(a, from), hi = Math.Min(b, from + count);
                if (hi > lo) r.Add(new[] { (int)(lo - from), (int)(hi - lo) });
            }
            return r;
        }

        /// Wall-clock spans (Clock.Now seconds) -> spans in the joined video, widened by padBefore/padAfter (clamped to
        /// each segment) and merged. Parts outside every segment (between segments, after the end) are dropped.
        public static List<Span> ToTimeline(List<Span> wall, List<Segment> segs, double padBefore, double padAfter)
        {
            var o = new List<Span>();
            double at = 0;
            foreach (var g in segs)
            {
                foreach (var w in wall)
                {
                    double a = Math.Max(w.Start - padBefore, g.WallStart), b = Math.Min(w.End + padAfter, g.WallStart + g.Duration);
                    if (b > a) o.Add(new Span(at + a - g.WallStart, at + b - g.WallStart));
                }
                at += g.Duration;
            }
            return Merge(o);
        }

        /// ffmpeg timeline expression that is non-zero inside any span ("between(t,a,b)+...").
        public static string Enable(List<Span> spans)
        {
            var parts = new List<string>();
            foreach (var s in Merge(spans)) parts.Add("between(t," + s.Start.ToString("0.###", Inv) + "," + s.End.ToString("0.###", Inv) + ")");
            return string.Join("+", parts);
        }

        /// Slices (seconds in a WAV whose sample 0 was at `wavStart` on the shared clock) for each segment: segment i plays
        /// the WAV from its video start. Mic and system audio are both continuous WAVs cut this way.
        public static List<Span> Slices(List<Segment> segs, double wavStart)
        {
            var l = new List<Span>();
            foreach (var g in segs) l.Add(new Span(g.WallStart - wavStart, g.WallStart - wavStart + g.Duration));
            return l;
        }

        /// The most the video's head is ever cut off at the start (StartTrim).
        public const double MaxTrim = 0.5;

        /// Where the uploaded video starts (seconds into the joined video) so that it does not open before the mic does: 0
        /// when the mic's first sample (`micStart`, shared clock) is at or before the video's (`videoStart`), else the first
        /// keyframe at or after the difference (the cut is a stream copy), at most MaxTrim. A mic later than that is
        /// `capped`: the last keyframe at or below MaxTrim (0 at worst), and the mix delays the mic for the rest. Only the
        /// mic decides (NaN = no mic: 0): system audio (loopback delivers nothing until something plays) never trims, it is
        /// delayed.
        public static double StartTrim(double videoStart, double micStart, List<double> keyframes, out bool capped)
        {
            capped = false;
            double late = micStart - videoStart;
            if (!(late > 0)) return 0;
            double best = -1, floor = 0;
            foreach (var k in keyframes)
            {
                if (k > MaxTrim) continue;
                if (k >= late && (best < 0 || k < best)) best = k;
                if (k > floor) floor = k;
            }
            if (best >= 0) return best;
            capped = true;
            return floor;
        }

        /// The segments with the first `trim` seconds of the joined video cut off (segments wholly inside it dropped).
        public static List<Segment> TrimStart(List<Segment> segs, double trim)
        {
            var o = new List<Segment>();
            foreach (var g in segs)
            {
                double cut = Math.Min(Math.Max(trim, 0), g.Duration);
                trim -= cut;
                if (g.Duration - cut > 0) o.Add(new Segment(g.WallStart + cut, g.Duration - cut));
            }
            return o;
        }

        /// The joined video's length: the stored duration_s, and the length of the mixed track and transcription WAV.
        public static double Length(List<Segment> segs)
        {
            double l = 0;
            foreach (var g in segs) l += g.Duration;
            return l;
        }

        /// Keyframe times (seconds from the first packet) from ffmpeg's framecrc output of a video stream: "#tb 0: num/den",
        /// then "0, dts, pts, duration, size, crc[, F=0x..]" per packet; keyframes have no F= field (or F with bit 1 set).
        public static List<double> KeyframeTimes(string framecrc)
        {
            long num = 0, den = 0;
            var pts = new List<long>();
            var keys = new List<long>();
            foreach (var raw in framecrc.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("#tb 0:"))
                {
                    var r = line.Substring(6).Trim().Split('/');
                    if (r.Length == 2) { long.TryParse(r[0], out num); long.TryParse(r[1], out den); }
                    continue;
                }
                if (line.Length == 0 || line[0] == '#') continue;
                var f = line.Split(',');
                long p;
                if (f.Length < 6 || f[0].Trim() != "0" || !long.TryParse(f[2].Trim(), out p)) continue;
                pts.Add(p);
                bool key = true;
                for (int i = 6; i < f.Length; i++)
                {
                    string x = f[i].Trim();
                    int flags;
                    if (x.StartsWith("F=0x") && int.TryParse(x.Substring(4), System.Globalization.NumberStyles.HexNumber, Inv, out flags)) key = (flags & 1) != 0;
                }
                if (key) keys.Add(p);
            }
            var t = new List<double>();
            if (num <= 0 || den <= 0 || pts.Count == 0) return t;
            long first = long.MaxValue;
            foreach (var p in pts) first = Math.Min(first, p);
            foreach (var k in keys) t.Add((k - first) * (double)num / den);
            t.Sort();
            return t;
        }

        public const double SystemGain = 0.6;

        /// filter_complex for the final audio: mic (input micIn, mono WAV, its slices joined; muted spans silenced) and
        /// system audio (input sysIn, its slices joined, at SystemGain under the mic with light ducking while the mic is
        /// loud), mixed and limited. Outputs [a] (padded: the MP4 track, cut to the video by -shortest) and, with a mic,
        /// [t] (16 kHz, made mono by -ac 1; transcription): the mic alone after its muted spans are silenced, never the
        /// system audio (transcripts are mic-only). No mic = no [t] (no transcription WAV). Indexes < 0 = that source is
        /// absent.
        public static string MixFilter(int micIn, List<Span> micMuted, List<Span> micSlices, int sysIn, List<Span> sysSlices)
        {
            var f = new List<string>();
            string mix;
            if (micIn >= 0)
            {
                // `enable` is evaluated once per frame, and the WAV comes in ~85 ms frames: 10 ms frames first, so a span
                // starts within 10 ms of its time instead of up to a whole frame late.
                string mute = micMuted != null && micMuted.Count > 0 ? ",asetnsamples=n=480:p=0,volume=0:enable='" + Enable(micMuted) + "'" : "";
                Sliced(f, micIn, micSlices, "m", "aresample=48000,pan=stereo|c0=c0|c1=c0" + mute);
            }
            if (sysIn >= 0)
            {
                double gain = micIn >= 0 ? SystemGain : 1.0;
                Sliced(f, sysIn, sysSlices, "s", "aresample=48000,aformat=channel_layouts=stereo,volume=" + gain.ToString("0.##", Inv));
            }
            // The mic's transcription copy [mt] is split off [m] (muted spans already silent) before any mixing.
            if (micIn >= 0 && sysIn >= 0)
            {
                f.Add("[m]asplit=3[mm][mk][mt]");
                f.Add("[s][mk]sidechaincompress=threshold=0.05:ratio=3:attack=10:release=300[sd]");
                f.Add("[mm][sd]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,alimiter=limit=0.97:level=0:latency=1[x]");
                mix = "[x]";
            }
            else if (micIn >= 0)
            {
                f.Add("[m]asplit=2[mm][mt]");
                mix = "[mm]";
            }
            else mix = "[s]";
            f.Add(mix + "apad[a]");
            if (micIn >= 0) f.Add("[mt]aresample=16000[t]");
            return string.Join(";", f);
        }

        /// Input `input` cut to its slices and joined, then `tail`, as [name] (parts [name0].., split copies [namew0]..).
        static void Sliced(List<string> f, int input, List<Span> slices, string name, string tail)
        {
            int k = slices.Count;
            if (k > 1) f.Add("[" + input + ":a]asplit=" + k + string.Concat(Labels(name + "w", k)));
            var parts = new List<string>();
            for (int i = 0; i < k; i++)
            {
                var s = slices[i];
                string src = k > 1 ? "[" + name + "w" + i + "]" : "[" + input + ":a]";
                // A slice that starts before the WAV does (system audio that started late, a mic later than MaxTrim) is
                // delayed with leading silence, so every slice is exactly its segment's length.
                string delay = s.Start < 0 ? "adelay=delays=" + Math.Round(-s.Start * 1000).ToString(Inv) + ":all=1," : "";
                double start = Math.Max(0, s.Start), dur = s.End - s.Start;
                f.Add(src + delay + "atrim=start=" + start.ToString("0.###", Inv) + ":duration=" + dur.ToString("0.###", Inv) + ",asetpts=PTS-STARTPTS[" + name + i + "]");
                parts.Add("[" + name + i + "]");
            }
            f.Add(string.Concat(parts) + (k > 1 ? "concat=n=" + k + ":v=0:a=1," : "") + tail + "[" + name + "]");
        }

        static IEnumerable<string> Labels(string p, int k) { for (int i = 0; i < k; i++) yield return "[" + p + i + "]"; }
    }

    /// Reads ffmpeg's `-progress` lines for one capture segment. T0 = when that segment's timeline 0 was on the shared
    /// clock: the smallest (arrival time - out_time) seen, i.e. the sample with the least pipeline latency. Last = the
    /// segment's length so far.
    class FfProgress
    {
        readonly object gate = new object();
        double t0 = double.PositiveInfinity, last;
        int samples;

        /// Set by the first progress block that counts an encoded frame (ffmpeg prints one with frame=0 on start-up).
        public readonly ManualResetEventSlim FirstFrame = new ManualResetEventSlim(false);
        /// Called once, on the reader thread, when FirstFrame is set.
        public Action OnFirstFrame;

        public void Line(string line, double now)
        {
            if (line != null && line.StartsWith("frame=") && !FirstFrame.IsSet)
            {
                long n;
                if (long.TryParse(line.Substring(6).Trim(), out n) && n > 0)
                {
                    FirstFrame.Set();
                    var f = OnFirstFrame;
                    if (f != null) f();
                }
                return;
            }
            if (line == null || !line.StartsWith("out_time_us=")) return;
            long us;
            if (!long.TryParse(line.Substring(12), out us) || us <= 0) return;
            lock (gate)
            {
                double o = us / 1e6, lag = now - o, m;
                t0 = Math.Min(t0, lag);
                last = Math.Max(last, o);
                samples++;
                int b = (int)(o / 10);
                if (!lags.TryGetValue(b, out m) || lag < m) lags[b] = lag;
            }
        }

        /// Smallest (arrival - out_time) per 10 s of the timeline: how far the timeline and the shared clock moved apart.
        readonly SortedDictionary<int, double> lags = new SortedDictionary<int, double>();

        public bool Valid { get { lock (gate) return samples > 0; } }
        public double T0 { get { lock (gate) return t0; } }
        public double Last { get { lock (gate) return last; } }

        /// (arrival - out_time) in the first and the last 10 s of the timeline, relative to T0 (both 0 when they agree).
        public double[] EdgeLags()
        {
            lock (gate)
            {
                if (lags.Count == 0) return new double[] { 0, 0 };
                double first = double.NaN, end = 0;
                foreach (var kv in lags) { if (double.IsNaN(first)) first = kv.Value; end = kv.Value; }
                return new[] { first - t0, end - t0 };
            }
        }

        /// For the log: "t0 T, lag start/end a/b ms, out_time O s".
        public string Describe()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var e = EdgeLags();
            return "t0 " + T0.ToString("0.000", inv) + ", lag start/end " + (e[0] * 1000).ToString("0", inv) + "/" + (e[1] * 1000).ToString("0", inv)
                + " ms, out_time " + Last.ToString("0.000", inv) + " s";
        }
    }

    /// System audio: WASAPI loopback of the default render device (what plays in the speakers or headset), written to a
    /// 48 kHz stereo 16-bit WAV that covers the whole recording without gaps. Sample 0 is StartTime on the shared clock;
    /// every packet goes where its QPC timestamp says, and silence fills the rest (nothing playing, no device, a device
    /// switch). Muted spans are written as zeros: muted sound never reaches the disk. Runs on its own MTA thread; COM
    /// interop only (no NuGet). Any device problem degrades to silence; it never stops the recording.
    sealed class LoopbackCapture
    {
        public const int Rate = 48000, Channels = 2;
        const int Tolerance = Rate / 50; // 20 ms: smaller timestamp jitter is not corrected
        public readonly string PathName;
        public readonly MuteLog Mutes = new MuteLog();
        readonly ManualResetEvent started = new ManualResetEvent(false);
        volatile bool stop;
        Thread thread;
        FileStream file;
        long written;
        double startTime;
        float prevL, prevR, phase;
        byte[] outBuf = new byte[0];
        public string Device = "", Format = "";
        public int Switches, Losses;
        public double NoDeviceSeconds;

        public LoopbackCapture(string path) { PathName = path; }

        public double StartTime { get { return startTime; } }
        public double Seconds { get { return Interlocked.Read(ref written) / (double)Rate; } }

        public void Start()
        {
            OpenFile();
            thread = new Thread(Loop) { IsBackground = true, Name = "system audio" };
            thread.Start();
            started.WaitOne(3000);
        }

        void OpenFile()
        {
            file = new FileStream(PathName, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
            file.Write(new byte[44], 0, 44);
        }

        // Selftest hooks: the same timeline code without a device or the capture thread.
        public void TestOpen(double start) { OpenFile(); startTime = start; }
        /// One packet whose first frame played at clock time `at` (0 = no timestamp).
        public void TestFeed(float[] stereo, int frames, int rate, double at) { Place(stereo, frames, rate, at <= 0 ? 0 : (ulong)Math.Round(at * 1e7)); }
        public void TestPadTo(double t) { long target = (long)Math.Round((t - startTime) * Rate); if (target > written) WriteGap(target - written); }
        public void TestClose() { Finish(); }

        /// Mute or unmute from now on (frames at or after this instant on the shared clock are written as zeros).
        public void SetMuted(bool muted) { Mutes.Set(muted, Clock.Now() - startTime); }

        /// Stops, pads to now and finalizes the WAV header. Safe to call twice.
        public void Stop()
        {
            stop = true;
            if (thread != null && !thread.Join(5000)) Log.Write("system audio: capture thread did not stop");
        }

        void Loop()
        {
            startTime = Clock.Now();
            started.Set();
            AudioEndpoints.Loopback dev = null;
            double nextOpen = 0, nextCheck = 0, lostAt = Clock.Now();
            try
            {
                while (!stop)
                {
                    double now = Clock.Now();
                    if (dev == null && now >= nextOpen)
                    {
                        string why;
                        dev = AudioEndpoints.Loopback.OpenDefault(out why);
                        if (dev == null)
                        {
                            if (Device != "-") Log.Write("system audio: no output device (" + why + "); recording silence until one appears");
                            Device = "-";
                            nextOpen = now + 1;
                        }
                        else
                        {
                            NoDeviceSeconds += now - lostAt;
                            if (Device.Length > 0 && Device != "-") Switches++;
                            Device = dev.Name;
                            Format = dev.Describe();
                            phase = 0; prevL = prevR = 0;
                            Log.Write("system audio: capturing \"" + dev.Name + "\" (" + Format + ")");
                            nextCheck = now + 0.5;
                        }
                    }
                    if (dev != null)
                    {
                        try
                        {
                            dev.Drain(Place);
                            if (now >= nextCheck)
                            {
                                nextCheck = now + 0.5;
                                string id = AudioEndpoints.Loopback.DefaultId();
                                if (id != null && id != dev.Id)
                                {
                                    Log.Write("system audio: default output changed; switching");
                                    dev.Dispose();
                                    dev = null;
                                    lostAt = now;
                                    nextOpen = now;
                                }
                            }
                        }
                        catch (Exception e)
                        {
                            // Unplugged headset (AUDCLNT_E_DEVICE_INVALIDATED) and friends: silence, then the new default.
                            Log.Write("system audio: device lost (" + e.Message + "); continuing with silence");
                            Losses++;
                            try { dev.Dispose(); } catch { }
                            dev = null;
                            lostAt = now;
                            nextOpen = now + 0.2;
                        }
                    }
                    // Keep the file continuous. While a device is open its packets arrive a little late, so stay 100 ms
                    // behind real time and let them land in place.
                    long target = (long)((Clock.Now() - startTime) * Rate) - (dev != null ? Rate / 10 : 0);
                    if (target > written) WriteFrames(null, 0, (int)Math.Min(target - written, Rate));
                    Thread.Sleep(10);
                }
                if (dev != null) { try { dev.Drain(Place); } catch { } }
                long end = (long)((Clock.Now() - startTime) * Rate);
                while (written < end) WriteFrames(null, 0, (int)Math.Min(end - written, Rate));
            }
            catch (Exception e) { Log.Write("system audio: " + e.Message); }
            finally
            {
                if (dev == null) NoDeviceSeconds += Clock.Now() - lostAt;
                if (dev != null) try { dev.Dispose(); } catch { }
                Finish();
            }
        }

        /// One packet (stereo float at the device rate, null = silence) stamped with its QPC time (100 ns units, 0 = unknown).
        void Place(float[] st, int frames, int srcRate, ulong qpc)
        {
            float[] o = Resample(st, frames, srcRate);
            int n = o.Length / 2;
            int skip = 0;
            if (qpc != 0)
            {
                long idx = (long)Math.Round((qpc / 1e7 - startTime) * Rate);
                if (idx > written + Tolerance) WriteGap(idx - written);
                else if (idx < written - Tolerance) skip = (int)Math.Min(n, written - idx); // already covered by silence
            }
            if (n > skip) WriteFrames(o, skip, n - skip);
        }

        void WriteGap(long frames) { while (frames > 0) { int k = (int)Math.Min(frames, Rate); WriteFrames(null, 0, k); frames -= k; } }

        /// Linear resampling to 48 kHz, continuous across packets (the previous packet's last frame is kept).
        float[] Resample(float[] st, int frames, int srcRate)
        {
            if (st == null) { var z = new float[2 * (int)Math.Round(frames * (double)Rate / srcRate)]; return z; }
            if (srcRate == Rate) { var c = new float[frames * 2]; Array.Copy(st, c, frames * 2); return c; }
            float step = srcRate / (float)Rate;
            var o = new List<float>(frames * 2 * Rate / srcRate + 4);
            while (phase < frames - 1)
            {
                int i = (int)Math.Floor(phase);
                float f = phase - i;
                float l0 = i < 0 ? prevL : st[2 * i], r0 = i < 0 ? prevR : st[2 * i + 1];
                float l1 = st[2 * (i + 1)], r1 = st[2 * (i + 1) + 1];
                o.Add(l0 + (l1 - l0) * f);
                o.Add(r0 + (r1 - r0) * f);
                phase += step;
            }
            phase -= frames;
            if (frames > 0) { prevL = st[2 * (frames - 1)]; prevR = st[2 * (frames - 1) + 1]; }
            return o.ToArray();
        }

        /// Appends frames (null = silence) as 16-bit PCM, zeroing whatever falls in a muted span.
        void WriteFrames(float[] src, int offset, int count)
        {
            if (count <= 0) return;
            int bytes = count * 4;
            if (outBuf.Length < bytes) outBuf = new byte[bytes];
            Array.Clear(outBuf, 0, bytes);
            if (src != null)
            {
                for (int i = 0; i < count; i++)
                {
                    for (int ch = 0; ch < 2; ch++)
                    {
                        float v = src[2 * (offset + i) + ch];
                        int s = (int)Math.Round(Math.Max(-1f, Math.Min(1f, v)) * 32767);
                        outBuf[i * 4 + ch * 2] = (byte)s;
                        outBuf[i * 4 + ch * 2 + 1] = (byte)(s >> 8);
                    }
                }
                foreach (var r in AudioMath.MutedRanges(Mutes.Spans(), written, count, Rate)) Array.Clear(outBuf, r[0] * 4, r[1] * 4);
            }
            file.Write(outBuf, 0, bytes);
            Interlocked.Add(ref written, count);
        }

        void Finish()
        {
            try
            {
                long data = written * 4;
                file.Position = 0;
                var w = new BinaryWriter(file);
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write((int)(36 + data)); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16); w.Write((short)1); w.Write((short)Channels); w.Write(Rate); w.Write(Rate * 4); w.Write((short)4); w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data")); w.Write((int)data);
                w.Flush();
                file.Dispose();
                Log.Write("system audio: " + Seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s written, "
                    + Switches + " device switches, " + Losses + " losses, " + Mutes.Spans().Count + " muted spans");
            }
            catch (Exception e) { Log.Write("system audio: wav not finalized: " + e.Message); }
        }
    }

    class ClickGesture
    {
        public const int Threshold = 4;
        Point down;
        double travel;
        public bool Active { get; private set; }
        public bool Dragging { get; private set; }
        public int Dx { get; private set; }
        public int Dy { get; private set; }

        public void Down(Point screen)
        {
            down = screen;
            travel = 0;
            Dx = Dy = 0;
            Active = true;
            Dragging = false;
        }

        /// True while the gesture is a drag.
        public bool Move(Point screen)
        {
            if (!Active) return false;
            Dx = screen.X - down.X;
            Dy = screen.Y - down.Y;
            travel = Math.Max(travel, Math.Sqrt((double)Dx * Dx + (double)Dy * Dy));
            if (travel >= Threshold) Dragging = true;
            return Dragging;
        }

        /// Ends the gesture. True only for a click.
        public bool Up(Point screen)
        {
            if (!Active) return false;
            Move(screen);
            Active = false;
            return !Dragging;
        }
    }

    /// Geometry and drawing of the recording control pill at one DPI, in physical px (window coordinates). One row in a
    /// capsule: REC dot and timer, mic toggle, PC-sound toggle, Stop (the homepage demo's order). The window is the pill plus a transparent margin that
    /// holds its shadow. Every rectangle is a 96-dpi design rectangle with each edge scaled and rounded on its own (as
    /// ControlLayout), so elements apart at 100 % stay apart at any scale. Pure (no OS calls), covered by the selftest.
    class PillLayout
    {
        public const int W = 222, H = 40, Margin = 12, TopGap = 12;
        public const float TimerPx = 13.5f, StopPx = 12.5f, TipPx = 12f;
        public const double PulseSeconds = 1.6;
        public const string Mic = "mic", Sys = "sys", Stop = "stop";
        // Brand: Ink pill, Paper icons and text, Tally Red only on the REC dot and Stop.
        public static readonly Color Ink = Color.FromArgb(0x11, 0x13, 0x18), Paper = Color.FromArgb(0xF5, 0xF3, 0xEE), Red = Color.FromArgb(0xF2, 0x46, 0x3A);
        static readonly Color Graphite = Color.FromArgb(0x5B, 0x60, 0x6B);
        public readonly int Dpi;
        public readonly float Scale;
        /// The window: the pill plus Margin on every side.
        public readonly Size Size;
        public readonly Rectangle Pill, Dot, Timer, StopButton, MicButton, SysButton;

        public PillLayout(int dpi)
        {
            Dpi = dpi > 0 ? dpi : 96;
            Scale = Dpi / 96f;
            Size = new Size(S(W + 2 * Margin), S(H + 2 * Margin));
            Pill = R(0, 0, W, H);
            Dot = R(16, 15, 10, 10);
            Timer = R(32, 8, 58, 24);
            MicButton = R(94, 6, 28, 28);
            SysButton = R(126, 6, 28, 28);
            StopButton = R(162, 7, 54, 26);
        }

        public int S(float v) { return (int)Math.Round(v * Scale); }
        Rectangle R(int x, int y, int w, int h) { return Rectangle.FromLTRB(S(Margin + x), S(Margin + y), S(Margin + x + w), S(Margin + y + h)); }

        public Rectangle Of(string target) { return target == Mic ? MicButton : target == Sys ? SysButton : target == Stop ? StopButton : Rectangle.Empty; }

        public string HitTest(Point p)
        {
            foreach (var t in new[] { Stop, Mic, Sys }) if (Of(t).Contains(p)) return t;
            return null;
        }

        /// Inside the capsule (the shadow around it is not part of the pill).
        public bool InPill(Point p)
        {
            float r = Pill.Height / 2f, x = p.X + 0.5f, y = p.Y + 0.5f, cy = Pill.Y + r;
            float cx = Math.Max(Pill.X + r, Math.Min(Pill.Right - r, x));
            return (x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r;
        }

        /// The pill's body: the part that drags it (inside the capsule, not on a button).
        public bool IsBody(Point p) { return InPill(p) && HitTest(p) == null; }

        /// The button a finished gesture clicked (client coordinates), or null: it must be a click (under the drag
        /// threshold) that went down and up on the same button.
        public string ClickTarget(bool wasClick, Point downClient, Point upClient)
        {
            if (!wasClick) return null;
            string t = HitTest(downClient);
            return t != null && t == HitTest(upClient) ? t : null;
        }

        /// The timer: mm:ss, h:mm:ss from one hour on.
        public static string Elapsed(TimeSpan t)
        {
            long s = Math.Max(0, (long)Math.Floor(t.TotalSeconds));
            return s < 3600 ? string.Format("{0:00}:{1:00}", s / 60, s % 60) : string.Format("{0}:{1:00}:{2:00}", s / 3600, s / 60 % 60, s % 60);
        }

        public static string Tip(string target, bool available, bool on)
        {
            if (target == Stop) return "Stop recording";
            string what = target == Mic ? "mic" : "PC sound";
            if (!available) return "No " + what + " in this recording";
            return (on ? "Mute " : "Unmute ") + what;
        }

        public static readonly string[] AllTips =
        {
            Tip(Stop, true, true), Tip(Mic, true, true), Tip(Mic, true, false), Tip(Mic, false, false),
            Tip(Sys, true, true), Tip(Sys, true, false), Tip(Sys, false, false),
        };

        /// Where the pill (not its window) goes on a monitor: the spot saved for that monitor (offset from its top-left),
        /// else centred at the top of the work area, TopGap px down; always fully inside the monitor.
        public Point Place(Rectangle bounds, Rectangle workArea, Point? saved)
        {
            var p = saved.HasValue ? new Point(bounds.X + saved.Value.X, bounds.Y + saved.Value.Y)
                : new Point(workArea.X + (workArea.Width - Pill.Width) / 2, workArea.Top + S(TopGap));
            return Displays.KeepInside(new Rectangle(p, Pill.Size), bounds);
        }

        /// The tooltip under the pill, centred on its button; above the pill when there is no room below on the monitor.
        public Point TipAt(Rectangle button, Rectangle pill, Size tip, Rectangle screen)
        {
            int x = button.X + button.Width / 2 - tip.Width / 2, y = pill.Bottom + S(6);
            if (y + tip.Height > screen.Bottom) y = pill.Top - S(6) - tip.Height;
            return Displays.KeepInside(new Rectangle(new Point(x, y), tip), screen);
        }

        public Size TipSize(Graphics g, Font f, string text) { return new Size((int)Math.Ceiling(MeasureTypo(g, f, text)) + S(20), S(26)); }

        static string uiFamily, tipFamily;

        /// Inter (the brand face) when installed, else Segoe UI.
        public static string UiFamily { get { if (uiFamily == null) uiFamily = Installed("Inter SemiBold", "Inter Semi Bold", "Inter Medium", "Inter") ?? "Segoe UI Semibold"; return uiFamily; } }
        public static string TipFamily { get { if (tipFamily == null) tipFamily = Installed("Inter") ?? "Segoe UI"; return tipFamily; } }

        static string Installed(params string[] names)
        {
            try
            {
                using (var c = new System.Drawing.Text.InstalledFontCollection())
                    foreach (var n in names)
                        foreach (var f in c.Families)
                            if (string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)) return f.Name;
            }
            catch { }
            return null;
        }

        public sealed class Fonts : IDisposable
        {
            public readonly Font Timer, Button, Tip;

            public Fonts(float scale)
            {
                Timer = new Font(UiFamily, TimerPx * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                Button = new Font(UiFamily, StopPx * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                Tip = new Font(TipFamily, TipPx * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            }

            public void Dispose() { Timer.Dispose(); Button.Dispose(); Tip.Dispose(); }
        }

        static StringFormat Typo()
        {
            var f = (StringFormat)StringFormat.GenericTypographic.Clone();
            f.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            return f;
        }

        public static float MeasureTypo(Graphics g, Font f, string s) { using (var fmt = Typo()) return g.MeasureString(s, f, PointF.Empty, fmt).Width; }

        /// Tabular figures: every digit gets the widest digit's advance, so the timer never jitters. Segoe UI's figures are
        /// tabular already; Inter's are not by default and GDI+ cannot turn on its tnum feature.
        static void Advances(Graphics g, Font f, out float digit, out float colon)
        {
            digit = 0;
            for (char c = '0'; c <= '9'; c++) digit = Math.Max(digit, MeasureTypo(g, f, c.ToString()));
            colon = MeasureTypo(g, f, ":");
        }

        public static float TabularWidth(Graphics g, Font f, string s)
        {
            float digit, colon, w = 0;
            Advances(g, f, out digit, out colon);
            foreach (char c in s) w += char.IsDigit(c) ? digit : colon;
            return w;
        }

        static void DrawTabular(Graphics g, Font f, Brush b, Rectangle area, string s)
        {
            float digit, colon;
            Advances(g, f, out digit, out colon);
            float h = f.GetHeight(g), x = area.X, y = area.Y + (area.Height - h) / 2f;
            using (var fmt = Typo())
            {
                fmt.Alignment = StringAlignment.Center;
                foreach (char c in s)
                {
                    float w = char.IsDigit(c) ? digit : colon;
                    g.DrawString(c.ToString(), f, b, new RectangleF(x, y, w, h), fmt);
                    x += w;
                }
            }
        }

        static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb((int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        /// Fully rounded ends (a circle when square).
        public static GraphicsPath Capsule(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(r.Width, r.Height);
            p.AddArc(r.X, r.Y, d, d, 90, 180);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 270, 180);
            p.CloseFigure();
            return p;
        }

        public static GraphicsPath RoundRect(Rectangle r, int d)
        {
            var p = new GraphicsPath();
            d = Math.Max(1, Math.Min(d, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static GraphicsPath RoundRectF(RectangleF r, float d)
        {
            var p = new GraphicsPath();
            d = Math.Max(1, Math.Min(d, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static void Quality(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        }

        /// The whole window on a transparent surface: shadow, capsule, dot, timer, Stop, toggles. pulse: 1 = dot fully lit.
        public void Draw(Graphics g, Fonts f, TimeSpan t, double pulse, bool stopping, bool micAvailable, bool micOn, bool sysAvailable, bool sysOn,
            string hover, string pressed)
        {
            Quality(g);
            // Soft shadow: stacked translucent capsules, widest first, 2 px below the pill (~30 % black at its edge).
            int n = S(9);
            int layer = Math.Max(1, (int)Math.Round(255 * (1 - Math.Pow(0.7, 1.0 / n))));
            using (var b = new SolidBrush(Color.FromArgb(layer, 0, 0, 0)))
                for (int i = n; i >= 1; i--)
                    using (var p = Capsule(new RectangleF(Pill.X - i, Pill.Y - i + S(2), Pill.Width + 2 * i, Pill.Height + 2 * i))) g.FillPath(b, p);
            var body = new RectangleF(Pill.X, Pill.Y, Pill.Width, Pill.Height);
            using (var p = Capsule(body))
            using (var b = new SolidBrush(Ink))
                g.FillPath(b, p);
            float bw = Math.Max(1, S(1));
            using (var p = Capsule(RectangleF.Inflate(body, -bw / 2, -bw / 2)))
            using (var pen = new Pen(Color.FromArgb(38, Paper), bw))
                g.DrawPath(pen, p);
            // REC dot: a gentle opacity pulse (100 % -> 45 %), as on the homepage demo.
            using (var b = new SolidBrush(Color.FromArgb((int)Math.Round(255 * (0.45 + 0.55 * pulse)), Red))) g.FillEllipse(b, Dot);
            using (var b = new SolidBrush(Paper)) DrawTabular(g, f.Timer, b, Timer, Elapsed(t));
            Color sc = stopping ? Mix(Red, Ink, 0.45f) : pressed == Stop ? Mix(Red, Ink, 0.15f) : hover == Stop ? Mix(Red, Paper, 0.12f) : Red;
            using (var p = Capsule(StopButton))
            using (var b = new SolidBrush(sc))
                g.FillPath(b, p);
            using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(stopping ? Color.FromArgb(150, Paper) : Paper))
                g.DrawString("Stop", f.Button, b, StopButton, center);
            DrawToggle(g, Mic, micAvailable, micOn, hover == Mic, pressed == Mic);
            DrawToggle(g, Sys, sysAvailable, sysOn, hover == Sys, pressed == Sys);
        }

        /// One toggle: a lucide-style mic or speaker (the homepage demo's icons) in Paper. Muted: a slash and a faint fill;
        /// not in this recording: dimmed with a slash.
        void DrawToggle(Graphics g, string target, bool available, bool on, bool hover, bool down)
        {
            var r = Of(target);
            int fill = !available ? 0 : (on ? 0 : 24) + (hover ? 22 : 0) + (down ? 14 : 0);
            Color bg = Mix(Ink, Paper, fill / 255f), fg = available ? Paper : Graphite;
            if (fill > 0)
                using (var p = Capsule(r))
                using (var b = new SolidBrush(bg))
                    g.FillPath(b, p);
            float size = 16 * Scale, k = size / 24f, ox = r.X + (r.Width - size) / 2f, oy = r.Y + (r.Height - size) / 2f;
            using (var path = new GraphicsPath())
            using (var pen = new Pen(fg, 2.25f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                // 24x24 grid, the demo's SVG paths.
                if (target == Mic)
                {
                    path.AddArc(9, 3, 6, 6, 180, 180);
                    path.AddArc(9, 8, 6, 6, 0, 180);
                    path.CloseFigure();
                    path.StartFigure();
                    path.AddArc(5, 4, 14, 14, 0, 180);
                    path.StartFigure();
                    path.AddLine(12, 18, 12, 21);
                }
                else
                {
                    path.AddPolygon(new[] { new PointF(4, 9), new PointF(4, 15), new PointF(8, 15), new PointF(13, 19), new PointF(13, 5), new PointF(8, 9) });
                    if (on && available)
                    {
                        path.StartFigure();
                        path.AddArc(9.354f, 8, 8, 8, -48.59f, 97.18f);
                        path.StartFigure();
                        path.AddArc(5.709f, 4, 16, 16, -48.59f, 97.18f);
                    }
                }
                using (var m = new Matrix(k, 0, 0, k, ox, oy)) path.Transform(m);
                g.DrawPath(pen, path);
                if (!on || !available)
                {
                    // Slash with a background-coloured edge so it reads on top of the icon.
                    PointF a = new PointF(ox + 3 * k, oy + 3 * k), z = new PointF(ox + 21 * k, oy + 21 * k);
                    using (var edge = new Pen(bg, 5.5f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(edge, a, z);
                    g.DrawLine(pen, a, z);
                }
            }
        }

        /// The tooltip, filling its whole surface: Ink, 1 px border, Paper text.
        public void DrawTip(Graphics g, Font f, Size size, string text)
        {
            Quality(g);
            var r = new RectangleF(0, 0, size.Width, size.Height);
            float bw = Math.Max(1, S(1));
            using (var p = RoundRectF(r, S(12)))
            using (var b = new SolidBrush(Ink))
                g.FillPath(b, p);
            using (var p = RoundRectF(RectangleF.Inflate(r, -bw / 2, -bw / 2), S(12) - bw))
            using (var pen = new Pen(Color.FromArgb(38, Paper), bw))
                g.DrawPath(pen, p);
            using (var center = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(Paper))
                g.DrawString(text, f, b, r, center);
        }

        /// Offscreen render of the window (transparent outside the pill and its shadow), for --controls-shots and the selftest.
        public Bitmap Render(bool micAvailable, bool micOn, bool sysAvailable, bool sysOn, string hover)
        {
            var bmp = new Bitmap(Size.Width, Size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var f = new Fonts(Scale))
            {
                g.Clear(Color.Transparent);
                Draw(g, f, TimeSpan.FromSeconds(83), 1, false, micAvailable, micOn, sysAvailable, sysOn, hover, null);
            }
            return bmp;
        }
    }

    /// A premultiplied 32-bit DIB that GDI+ draws into and UpdateLayeredWindow presents in one atomic update: per-pixel
    /// alpha (antialiased rounded ends, a soft shadow) and never a half-painted frame. Used by the pill and its tooltip.
    sealed class LayeredCanvas : IDisposable
    {
        public readonly Size Size;
        public readonly Bitmap Bitmap;
        readonly IntPtr dc, bmp, old;

        public LayeredCanvas(Size size)
        {
            Size = size;
            var bi = new Native.BITMAPINFOHEADER { Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, BitCount = 32 };
            dc = Native.CreateCompatibleDC(IntPtr.Zero);
            IntPtr bits;
            bmp = Native.CreateDIBSection(dc, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (bmp == IntPtr.Zero) { Native.DeleteDC(dc); throw new Exception("CreateDIBSection failed"); }
            old = Native.SelectObject(dc, bmp);
            Bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits);
        }

        /// A cleared surface to draw on; dispose it before Present.
        public Graphics Begin()
        {
            var g = Graphics.FromImage(Bitmap);
            g.Clear(Color.Transparent);
            return g;
        }

        public bool Present(IntPtr hwnd, Point at)
        {
            var dst = new Native.POINT(at.X, at.Y);
            var src = new Native.POINT(0, 0);
            var size = new Native.SIZE { CX = Size.Width, CY = Size.Height };
            var blend = new Native.BLENDFUNCTION { Op = 0 /* AC_SRC_OVER */, Alpha = 255, Format = 1 /* AC_SRC_ALPHA */ };
            return Native.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, dc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }

        public void Dispose()
        {
            Bitmap.Dispose();
            Native.SelectObject(dc, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(dc);
        }
    }

    /// The recording's only always-visible UI: one capsule centred at the top of the recorded monitor (12 px below its work
    /// area's top) with the REC dot and timer, the mic and PC-sound toggles, and Stop. A layered window drawn at its
    /// monitor's DPI, excluded from capture, never activated (clicks included), no taskbar entry. Dragged by its body (not
    /// the buttons), kept on the monitor it is dropped on, and its spot remembered per monitor (config pill_at_<monitor
    /// id>). A button acts only on a real click: pressed and released on it with < 4 px of movement. The toggles
    /// mute/unmute mid-recording and never stop it.
    class ControlPill : Form
    {
        readonly Config cfg;
        readonly MonitorInfo target;
        readonly List<MonitorInfo> monitors;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = new Stopwatch(), hoverClock = new Stopwatch();
        readonly ClickGesture gesture = new ClickGesture();
        PillLayout layout;
        PillLayout.Fonts fonts;
        LayeredCanvas canvas;
        PillTip tip;
        /// Window position (the pill sits layout.Pill.Location inside it). UpdateLayeredWindow moves the window.
        Point at;
        bool stopping, micAvailable, micOn, sysAvailable, sysOn, dragBody;
        string hover, pressed;
        Point windowStart, downAt;
        public string CaptureMode = "none";
        public event Action StopClicked;
        /// (PillLayout.Mic or .Sys, muted) after a toggle click or Toggle().
        public event Action<string, bool> MuteChanged;

        public ControlPill(Config cfg, MonitorInfo target, List<MonitorInfo> monitors)
        {
            this.cfg = cfg;
            this.target = target;
            this.monitors = monitors ?? new List<MonitorInfo> { target };
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = "Record Skills";
            AccessibleName = "Recording controls: timer, mic, PC sound, Stop";
            var wa = target.WorkArea;
            SetScale(Native.DpiAt(new Point(wa.X + wa.Width / 2, wa.Top + 1)));
            Place();
            tick.Interval = 80;
            tick.Tick += delegate { OnTick(); };
        }

        public PillLayout Geometry { get { return layout; } }
        /// The pill on screen (without the shadow margin).
        public Rectangle PillBounds { get { return new Rectangle(at.X + layout.Pill.X, at.Y + layout.Pill.Y, layout.Pill.Width, layout.Pill.Height); } }
        public Point WindowAt { get { return at; } }
        public PillTip Tip { get { return tip; } }
        public bool MicOn { get { return micOn; } }
        public bool SysOn { get { return sysOn; } }

        void Place()
        {
            Point saved;
            var p = layout.Place(target.Bounds, target.WorkArea, cfg.PillAt.TryGetValue(target.Id ?? "", out saved) ? saved : (Point?)null);
            at = new Point(p.X - layout.Pill.X, p.Y - layout.Pill.Y);
            Bounds = new Rectangle(at, layout.Size);
        }

        void SetScale(int dpi)
        {
            layout = new PillLayout(dpi);
            if (fonts != null) fonts.Dispose();
            fonts = new PillLayout.Fonts(layout.Scale);
            if (canvas != null) canvas.Dispose();
            canvas = new LayeredCanvas(layout.Size);
            Size = layout.Size;
        }

        /// What this recording has: each toggle starts ON when its source is recorded, and is dimmed when it is not.
        public void SetSources(bool mic, bool sys)
        {
            micAvailable = micOn = mic;
            sysAvailable = sysOn = sys;
            Repaint();
            E2eRect();
        }

        /// The toggle action itself (the click handler calls this, and so does the e2e hook). Never stops the recording.
        public void Toggle(string target)
        {
            bool muted;
            if (target == PillLayout.Mic && micAvailable) { micOn = !micOn; muted = !micOn; }
            else if (target == PillLayout.Sys && sysAvailable) { sysOn = !sysOn; muted = !sysOn; }
            else return;
            HideTip();
            hoverClock.Restart(); // the tooltip comes back with the new state
            Repaint();
            Log.Write((target == PillLayout.Mic ? "mic" : "system audio") + (muted ? " muted" : " unmuted") + " from the pill");
            var h = MuteChanged;
            if (h != null) h(target, muted);
            E2eRect();
        }

        /// Dev preview only: shows the hover state and tooltip of one button without moving the mouse.
        public void PreviewHover(string target)
        {
            hover = target;
            hoverClock.Restart();
            Repaint();
            ShowTip();
        }

        public void Repaint()
        {
            if (!IsHandleCreated || canvas == null) return;
            using (var g = canvas.Begin())
                layout.Draw(g, fonts, clock.Elapsed, Pulse(), stopping, micAvailable, micOn, sysAvailable, sysOn,
                    gesture.Active ? null : hover, gesture.Active && !gesture.Dragging ? pressed : null);
            canvas.Present(Handle, at);
        }

        /// The current frame as a bitmap (e2e snapshot), cropped to the pill.
        public Bitmap Snapshot() { return canvas.Bitmap.Clone(layout.Pill, System.Drawing.Imaging.PixelFormat.Format32bppArgb); }

        double Pulse() { return 0.5 + 0.5 * Math.Cos(2 * Math.PI * clock.Elapsed.TotalSeconds / PillLayout.PulseSeconds); }

        void OnTick()
        {
            Repaint();
            if (hover != null && !gesture.Active && hoverClock.ElapsedMilliseconds >= 450 && (tip == null || !tip.Visible)) ShowTip();
        }

        void ShowTip()
        {
            if (hover == null || !IsHandleCreated) return;
            if (tip == null) tip = new PillTip();
            var b = layout.Of(hover);
            var pill = PillBounds;
            var d = Displays.Nearest(Displays.All(), Displays.Center(pill));
            tip.ShowTip(PillLayout.Tip(hover, hover == PillLayout.Mic ? micAvailable : sysAvailable, hover == PillLayout.Mic ? micOn : sysOn),
                new Rectangle(at.X + b.X, at.Y + b.Y, b.Width, b.Height), pill, d != null ? d.Bounds : pill, layout, fonts);
        }

        void HideTip() { if (tip != null && tip.Visible) tip.Hide(); }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 /* TOOLWINDOW */ | 0x8 /* TOPMOST */ | 0x08000000 /* NOACTIVATE */ | 0x80000 /* LAYERED */;
                return cp;
            }
        }

        // Layered window: all pixels come from UpdateLayeredWindow, never from WM_PAINT / WM_ERASEBKGND.
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            CaptureMode = Native.ExcludeFromCapture(Handle);
            int dpi = Native.DpiForWindow(Handle, Displays.Center(PillBounds));
            if (dpi != layout.Dpi) { SetScale(dpi); Place(); }
            Repaint(); // on screen with its pixels from the first frame Show makes it visible
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            clock.Start();
            tick.Start();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)Native.MA_NOACTIVATE;
                return;
            }
            if (m.Msg == Native.WM_DPICHANGED)
            {
                // Dragged onto a monitor with another scale: redraw at its DPI in place (the drag drives the position).
                SetScale((int)((long)m.WParam & 0xFFFF));
                Repaint();
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || stopping) return;
            string h = layout.HitTest(e.Location);
            if (h == null && !layout.InPill(e.Location)) return; // the shadow
            HideTip();
            gesture.Down(Native.MessagePos());
            windowStart = at;
            downAt = e.Location;
            dragBody = h == null;
            pressed = h;
            Capture = true;
            Repaint();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!gesture.Active)
            {
                string h = layout.HitTest(e.Location);
                Cursor = h != null ? Cursors.Hand : layout.InPill(e.Location) ? Cursors.SizeAll : Cursors.Default;
                if (h != hover) { hover = h; hoverClock.Restart(); HideTip(); Repaint(); }
                return;
            }
            bool dragging = gesture.Move(Native.MessagePos());
            if (dragging && dragBody) at = new Point(windowStart.X + gesture.Dx, windowStart.Y + gesture.Dy);
            if (dragging) Repaint();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != null && !gesture.Active) { hover = null; HideTip(); Repaint(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !gesture.Active) return;
            bool click = gesture.Up(Native.MessagePos());
            Capture = false;
            pressed = null;
            if (dragBody && gesture.Dragging) { Drop(); return; }
            string t = layout.ClickTarget(click, downAt, e.Location);
            Repaint();
            if (t == PillLayout.Mic || t == PillLayout.Sys) { Toggle(t); return; }
            if (t != PillLayout.Stop || stopping) return;
            stopping = true;
            Repaint();
            if (StopClicked != null) StopClicked();
        }

        /// End of a drag: the pill goes fully onto the monitor holding its centre, and that monitor remembers the spot.
        void Drop()
        {
            var r = PillBounds;
            var d = Displays.Nearest(Displays.All(), Displays.Center(r));
            var bounds = d != null ? d.Bounds : r;
            var p = Displays.KeepInside(r, bounds);
            at = new Point(p.X - layout.Pill.X, p.Y - layout.Pill.Y);
            Repaint();
            var m = monitors.Find(x => x.Bounds == bounds);
            if (m != null && m.Id != null)
            {
                var off = new Point(p.X - bounds.X, p.Y - bounds.Y);
                cfg.PillAt[m.Id] = off;
                cfg.SetPrefs("pill_at_" + m.Id, off.X + "," + off.Y);
            }
            Log.Write("pill moved to " + p.X + "," + p.Y + (m != null ? " on monitor " + m.Index : ""));
            E2eRect();
        }

        public void E2eRect()
        {
            if (!E2e.On || !IsHandleCreated) return;
            var p = PillBounds;
            Func<Rectangle, Rectangle> s = r => new Rectangle(at.X + r.X, at.Y + r.Y, r.Width, r.Height);
            Rectangle d = s(layout.Dot), st = s(layout.StopButton), mi = s(layout.MicButton), sy = s(layout.SysButton), tm = s(layout.Timer);
            E2e.Write("pill-rect.json", string.Format(
                "{{\"x\":{0},\"y\":{1},\"w\":{2},\"h\":{3},\"window_x\":{4},\"window_y\":{5},\"window_w\":{6},\"window_h\":{7},\"dpi\":{8},"
                + "\"dot_x\":{9},\"dot_y\":{10},\"dot_w\":{11},\"stop_x\":{12},\"stop_y\":{13},\"stop_w\":{14},\"stop_h\":{15},"
                + "\"mic_x\":{16},\"mic_y\":{17},\"sys_x\":{18},\"sys_y\":{19},\"toggle_w\":{20},\"capture_excluded\":{21},\"capture_mode\":\"{22}\","
                + "\"mic_available\":{23},\"mic_on\":{24},\"sys_available\":{25},\"sys_on\":{26},\"body_x\":{27},\"body_y\":{28}}}",
                p.X, p.Y, p.Width, p.Height, at.X, at.Y, layout.Size.Width, layout.Size.Height, layout.Dpi,
                d.X, d.Y, d.Width, st.X, st.Y, st.Width, st.Height,
                mi.X, mi.Y, sy.X, sy.Y, mi.Width, CaptureMode == "exclude" ? "true" : "false", CaptureMode,
                B(micAvailable), B(micOn), B(sysAvailable), B(sysOn), tm.X + tm.Width / 2, tm.Y + tm.Height / 2));
        }

        static string B(bool v) { return v ? "true" : "false"; }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            tick.Stop();
            if (tip != null) { tip.Close(); tip = null; }
            Log.Write("pill closed");
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tick.Dispose();
                if (tip != null) tip.Dispose();
                if (fonts != null) fonts.Dispose();
                if (canvas != null) canvas.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// The pill's tooltip: a small layered window like the pill (excluded from capture, never activated, click-through),
    /// under the hovered button, or above the pill when the pill sits at the bottom of its monitor. A stock ToolTip would
    /// be a separate window that shows up in the video.
    class PillTip : Form
    {
        LayeredCanvas canvas;
        Point at;

        public PillTip()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 /* TOOLWINDOW */ | 0x8 /* TOPMOST */ | 0x08000000 /* NOACTIVATE */ | 0x80000 /* LAYERED */ | 0x20 /* TRANSPARENT */;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.ExcludeFromCapture(Handle);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        public void ShowTip(string text, Rectangle button, Rectangle pill, Rectangle screen, PillLayout l, PillLayout.Fonts f)
        {
            Size size;
            using (var probe = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(probe))
                size = l.TipSize(g, f.Tip, text);
            if (canvas == null || canvas.Size != size)
            {
                if (canvas != null) canvas.Dispose();
                canvas = new LayeredCanvas(size);
            }
            using (var g = canvas.Begin()) l.DrawTip(g, f.Tip, size, text);
            at = l.TipAt(button, pill, size, screen);
            Bounds = new Rectangle(at, size);
            canvas.Present(Handle, at);
            if (!Visible) Show();
        }

        /// Dev preview only: where the tooltip is on screen.
        public Rectangle ScreenRect { get { return canvas == null ? Rectangle.Empty : new Rectangle(at, canvas.Size); } }

        protected override void Dispose(bool disposing)
        {
            if (disposing && canvas != null) canvas.Dispose();
            base.Dispose(disposing);
        }
    }

    /// A separate ffmpeg reading one camera as bgr24 frames (the bubble's size and aspect) on stdout.
    /// One background thread reads into a back buffer and swaps it with the front buffer: no per-frame allocations.
    class CameraFeed
    {
        readonly ICaptureBackend backend;
        readonly AvDevice camera;
        public readonly Size Size;
        readonly int frameBytes;
        byte[] front, back;
        readonly object gate = new object();
        bool fresh;
        volatile bool stopped;
        Process proc;
        string lastError = "";
        /// Frames read from the camera since Start (the bubble's redraw stats).
        public int Frames;
        public event Action Frame;
        public event Action<string> Failed;

        public CameraFeed(ICaptureBackend backend, AvDevice camera, Size size)
        {
            this.backend = backend; this.camera = camera; Size = size;
            frameBytes = size.Width * size.Height * 3;
            front = new byte[frameBytes];
            back = new byte[frameBytes];
        }

        public void Start()
        {
            var t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "camera";
            // Above normal like the screen capture, so a busy desktop (a build on every core) cannot stall the bubble.
            t.Priority = ThreadPriority.AboveNormal;
            t.Start();
        }

        void Run()
        {
            // 640x480 keeps the camera's decode cheap; some cameras refuse it, so retry with the device default.
            foreach (bool sized in new[] { true, false })
            {
                if (stopped) return;
                Process p;
                try { p = Launch(sized); }
                catch (Exception e) { lastError = e.Message; break; }
                lock (gate) proc = p;
                if (stopped) { Kill(p); return; }
                bool got = Pump(p.StandardOutput.BaseStream);
                Kill(p);
                if (stopped) return;
                if (got) { Fail("camera stopped: " + lastError); return; }
                Log.Write("webcam: ffmpeg " + (sized ? "640x480" : "default size") + " failed: " + lastError);
            }
            Fail(lastError);
        }

        void Fail(string why) { var f = Failed; if (f != null && !stopped) f(why); }

        Process Launch(bool sized)
        {
            var p = Process.Start(backend.CameraProcess(camera, Size.Width, Size.Height, sized));
            Native.AddToKillJob(p);
            try { p.PriorityClass = WindowsFfmpegBackend.CapturePriority; } catch { }
            p.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e) { if (!string.IsNullOrEmpty(e.Data)) lastError = e.Data.Trim(); };
            p.BeginErrorReadLine();
            return p;
        }

        bool Pump(Stream s)
        {
            bool any = false;
            try
            {
                while (!stopped)
                {
                    int off = 0;
                    while (off < frameBytes)
                    {
                        int n = s.Read(back, off, frameBytes - off);
                        if (n <= 0) return any;
                        off += n;
                    }
                    lock (gate) { var t = front; front = back; back = t; fresh = true; }
                    Interlocked.Increment(ref Frames);
                    any = true;
                    var f = Frame;
                    if (f != null) f();
                }
            }
            catch (Exception e) { if (!stopped) lastError = e.Message; }
            return any;
        }

        /// Copies the newest frame into dst (resized when needed). Returns false when nothing new arrived.
        public bool CopyLatest(ref byte[] dst, ref Size dstSize)
        {
            lock (gate)
            {
                if (!fresh) return false;
                fresh = false;
                if (dst == null || dst.Length != frameBytes) dst = new byte[frameBytes];
                Buffer.BlockCopy(front, 0, dst, 0, frameBytes);
                dstSize = Size;
                return true;
            }
        }

        static void Kill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }

        public void Stop()
        {
            stopped = true;
            Process p;
            lock (gate) { p = proc; proc = null; }
            if (p != null) Kill(p);
        }
    }

    /// The bubble's pixels: a premultiplied 32bpp DIB holding the camera frame inside an anti-aliased circle (or 16:9
    /// rounded rectangle) with a white ring that follows the shape. Mask and ring coverage are computed once per size and
    /// shape, so the ring's pixels are identical in every frame.
    sealed class BubbleSurface : IDisposable
    {
        public readonly int W, H;
        readonly byte[] mask, ring, pixels;
        int[] xmap;
        Size mapSrc;
        bool mapMirror;
        readonly IntPtr dc, bmp, old, bits;

        public BubbleSurface(Size size, float ringWidth, bool rect)
        {
            W = size.Width;
            H = size.Height;
            mask = new byte[W * H];
            ring = new byte[W * H];
            pixels = new byte[W * H * 4];
            Geometry(W, H, ringWidth, rect, mask, ring);
            var bi = new Native.BITMAPINFOHEADER { Size = 40, Width = W, Height = -H, Planes = 1, BitCount = 32 };
            dc = Native.CreateCompatibleDC(IntPtr.Zero);
            IntPtr b;
            bmp = Native.CreateDIBSection(dc, ref bi, 0, out b, IntPtr.Zero, 0);
            bits = b;
            if (bmp == IntPtr.Zero) throw new Exception("CreateDIBSection failed");
            old = Native.SelectObject(dc, bmp);
        }

        /// Corner radius of the rectangle shape: 12 % of its height (the shorter side).
        public static float CornerRadius(int height) { return 0.12f * height; }

        /// Analytic coverage (no GDI+) for either shape: mask = shape coverage per pixel, ring = share of that coverage that
        /// is ring. Both come from the shape's signed distance d (negative inside): mask = clamp(0.5 - d), inner =
        /// clamp(0.5 - (d + ringWidth)). The circle keeps its original closed form.
        public static void Geometry(int w, int h, float ringWidth, bool rect, byte[] mask, byte[] ring)
        {
            if (!rect && w == h) { Geometry(w, ringWidth, mask, ring); return; }
            float cx = w / 2f, cy = h / 2f, hx = cx - 0.5f, hy = cy - 0.5f, rr = Math.Min(CornerRadius(h), Math.Min(hx, hy));
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float qx = Math.Abs(x + 0.5f - cx) - (hx - rr), qy = Math.Abs(y + 0.5f - cy) - (hy - rr);
                    float ox = Math.Max(qx, 0f), oy = Math.Max(qy, 0f);
                    float d = (float)Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0f) - rr;
                    float m = Math.Max(0f, Math.Min(1f, 0.5f - d));
                    float inner = Math.Max(0f, Math.Min(1f, 0.5f - (d + ringWidth)));
                    int i = y * w + x;
                    mask[i] = (byte)Math.Round(m * 255);
                    ring[i] = m > 0 ? (byte)Math.Round((m - inner) / m * 255) : (byte)0;
                }
            }
        }

        /// Analytic coverage (no GDI+): mask = disc coverage per pixel, ring = share of that coverage that is ring.
        public static void Geometry(int side, float ringWidth, byte[] mask, byte[] ring)
        {
            float c = side / 2f, rOut = c - 0.5f, rIn = rOut - ringWidth;
            for (int y = 0; y < side; y++)
            {
                for (int x = 0; x < side; x++)
                {
                    float dx = x + 0.5f - c, dy = y + 0.5f - c;
                    float d = (float)Math.Sqrt(dx * dx + dy * dy);
                    float m = Math.Max(0f, Math.Min(1f, rOut - d + 0.5f));
                    float inner = Math.Max(0f, Math.Min(1f, rIn - d + 0.5f));
                    int i = y * side + x;
                    mask[i] = (byte)Math.Round(m * 255);
                    ring[i] = m > 0 ? (byte)Math.Round((m - inner) / m * 255) : (byte)0;
                }
            }
        }

        /// Composites one camera frame (bgr24, src size; null = placeholder) and mirrors it if asked. A frame of another
        /// size (camera not yet re-opened after a resize or shape change) is scaled to fit.
        public void Compose(byte[] src, Size srcSize, bool mirror)
        {
            int sw = srcSize.Width, sh = srcSize.Height;
            bool cam = src != null && sw > 0 && sh > 0 && src.Length >= sw * sh * 3;
            if (cam && (xmap == null || mapSrc != srcSize || mapMirror != mirror))
            {
                xmap = new int[W];
                for (int x = 0; x < W; x++)
                {
                    int sx = (int)((long)x * sw / W);
                    xmap[x] = (mirror ? sw - 1 - sx : sx) * 3;
                }
                mapSrc = srcSize;
                mapMirror = mirror;
            }
            for (int y = 0; y < H; y++)
            {
                int row = cam ? (int)((long)y * sh / H) * sw * 3 : 0;
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x, o = i * 4, a = mask[i];
                    if (a == 0) { pixels[o] = pixels[o + 1] = pixels[o + 2] = pixels[o + 3] = 0; continue; }
                    int b, g, r;
                    if (cam) { int s = row + xmap[x]; b = src[s]; g = src[s + 1]; r = src[s + 2]; }
                    else { b = 27; g = 24; r = 24; }
                    int k = ring[i];
                    if (k != 0)
                    {
                        b = (b * (255 - k) + 255 * k + 127) / 255;
                        g = (g * (255 - k) + 255 * k + 127) / 255;
                        r = (r * (255 - k) + 255 * k + 127) / 255;
                    }
                    if (a != 255)
                    {
                        b = (b * a + 127) / 255;
                        g = (g * a + 127) / 255;
                        r = (r * a + 127) / 255;
                    }
                    pixels[o] = (byte)b; pixels[o + 1] = (byte)g; pixels[o + 2] = (byte)r; pixels[o + 3] = (byte)a;
                }
            }
            Marshal.Copy(pixels, 0, bits, pixels.Length);
        }

        /// One atomic update of position, size and pixels.
        public bool Present(IntPtr hwnd, Point at)
        {
            var dst = new Native.POINT(at.X, at.Y);
            var src = new Native.POINT(0, 0);
            var size = new Native.SIZE { CX = W, CY = H };
            var blend = new Native.BLENDFUNCTION { Op = 0 /* AC_SRC_OVER */, Alpha = 255, Format = 1 /* AC_SRC_ALPHA */ };
            return Native.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, dc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }

        public void Dispose()
        {
            Native.SelectObject(dc, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(dc);
        }
    }

    /// Draggable webcam preview, round or a 16:9 rounded rectangle. A normal on-screen window (NOT capture-excluded) so the
    /// screen capture records it, and it never takes focus. Click: size slider, mirror and shape toggles (separate,
    /// capture-excluded window). Drag: move. Right-click: camera, mirror, shape, hide.
    ///
    /// Flicker fix: the bubble is a per-pixel-alpha layered window. Each frame is composited into one premultiplied DIB
    /// (BubbleSurface) and handed to DWM with a single UpdateLayeredWindow call, so the screen and the capture never see a
    /// half-painted frame. The old bubble blitted the camera frame and then drew the ring into an unbuffered window clipped
    /// by a hard-edged Region; DWM regularly composed between the two steps, so ~8 % of recorded frames lost the ring.
    class WebcamBubble : Form
    {
        public const int MinPx = 120, MaxPx = 480, DefaultPx = 240;
        static readonly string[] SizeNames = { "small", "medium", "large" };
        static readonly int[] SizeNamePx = { 160, 240, 360 };

        /// small/medium/large (the MCP webcam_size enum) as a diameter in px at 100 % scale; -1 when unknown.
        public static int PxForName(string name)
        {
            int i = name == null ? -1 : Array.IndexOf(SizeNames, name);
            return i < 0 ? -1 : SizeNamePx[i];
        }

        public static int ClampPx(int px) { return Math.Max(MinPx, Math.Min(MaxPx, px)); }

        /// start_recording webcam_size as a number: the bubble's height (the circle's diameter) as a percent of the
        /// monitor's shorter side, as a size on the slider's scale (px at 100 %), clamped to its range.
        public static int PxForPercent(int pct, Size monitor, int dpi, bool rect)
        {
            double h = Math.Max(1, Math.Min(100, pct)) / 100.0 * Math.Min(monitor.Width, monitor.Height) * 96.0 / Math.Max(1, dpi);
            return ClampPx((int)Math.Round(rect ? h / RectHeight : h));
        }

        /// The rectangle is 16:9 and 3/4 of the size value high (240 -> 320x180 at 100 %): about the circle's visual weight.
        public const double RectHeight = 0.75;

        readonly Config cfg;
        readonly ICaptureBackend backend;
        readonly List<AvDevice> cameras;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ClickGesture gesture = new ClickGesture();
        readonly System.Windows.Forms.Timer refeed = new System.Windows.Forms.Timer();
        readonly Action render;
        public readonly ManualResetEvent ShownEvent = new ManualResetEvent(false), FailedEvent = new ManualResetEvent(false);
        public string LastError = "";
        AvDevice camera;
        CameraFeed feed;
        BubbleSurface surface;
        ControlStrip strip;
        byte[] lastFrame;
        Size lastSize;
        int px, dpi, renderPending;
        bool mirror, rect, everShown, closing;
        Point formStart;
        IntPtr prevForeground;

        /// home = bounds of the recorded monitor: the bubble starts there so it is in the video. inside = the recorded
        /// window's visible rectangle (window recordings): the bubble starts at its saved spot only if that is inside the
        /// window, else at the window's bottom-left.
        public WebcamBubble(Config cfg, ICaptureBackend backend, List<AvDevice> cameras, AvDevice camera, int px, bool rect, Rectangle homeBounds, Rectangle homeWork, Rectangle? inside = null)
        {
            this.cfg = cfg; this.backend = backend; this.cameras = cameras; this.camera = camera;
            this.px = ClampPx(px);
            this.rect = rect;
            mirror = cfg.Mirror;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Record Skills webcam";
            Cursor = Cursors.SizeAll;
            render = Render;
            refeed.Interval = 600;
            refeed.Tick += delegate { refeed.Stop(); if (!closing && (feed == null || feed.Size != Dims)) StartCamera(); };

            dpi = Native.DpiAt(Displays.Center(homeWork));
            var dims = Dims;
            int margin = (int)Math.Round(24 * dpi / 96f);
            var def = new Point(homeWork.Left + margin, homeWork.Bottom - dims.Height - margin);
            Point at = def;
            if (inside.HasValue)
            {
                var w = inside.Value;
                at = new Point(w.Left + margin, w.Bottom - dims.Height - margin);
                if (cfg.BubbleX.HasValue && cfg.BubbleY.HasValue && w.Contains(new Rectangle(new Point(cfg.BubbleX.Value, cfg.BubbleY.Value), dims)))
                    at = new Point(cfg.BubbleX.Value, cfg.BubbleY.Value);
            }
            else if (cfg.BubbleX.HasValue && cfg.BubbleY.HasValue)
            {
                var saved = new Rectangle(new Point(cfg.BubbleX.Value, cfg.BubbleY.Value), dims);
                Display on = Displays.All().Find(d => d.Bounds.Contains(Displays.Center(saved)));
                if (on != null && on.Bounds == homeBounds) at = Displays.KeepInside(saved, homeBounds);
                else if (on != null) at = Displays.Remap(saved.Location, saved.Size, on.Bounds, homeBounds);
            }
            Size = dims;
            Location = at;
            BuildMenu();
            var _ = Handle; // feed callbacks marshal through this handle before the first Show
            int real = Native.DpiForWindow(Handle, Displays.Center(Bounds));
            if (real != dpi) dpi = real;
            Rebuild(Displays.KeepInside(new Rectangle(at, Dims), inside.HasValue ? Rectangle.Intersect(inside.Value, homeBounds) : homeBounds));
        }

        /// Window recordings: when the recorded window moves or resizes, a bubble sitting on it moves along, keeping its
        /// offset from the window's bottom-left corner (where it starts), unless the user is dragging it.
        public void FollowWindow(Rectangle from, Rectangle to)
        {
            if (closing || gesture.Active || !IsHandleCreated) return;
            var b = Bounds;
            if (!from.Contains(Displays.Center(b))) return;
            var p = new Point(to.Left + (b.Left - from.Left), to.Bottom - (from.Bottom - b.Top));
            Location = Displays.KeepInside(new Rectangle(p, b.Size), to);
            E2eRect();
        }

        /// Bubble diameter in physical px for a size at a DPI (even, so the centre stays put when it changes).
        public static int SideFor(int px, int dpi) { return Math.Max(2, (int)Math.Round(px * dpi / 96f / 2) * 2); }

        /// Window size in physical px for a size value at a DPI: the circle's diameter, or a 16:9 rectangle RectHeight of
        /// it high. Even sides keep the centre in place on resize.
        public static Size SizeFor(int px, int dpi, bool rect)
        {
            if (!rect) { int s = SideFor(px, dpi); return new Size(s, s); }
            int h = Math.Max(2, (int)Math.Round(px * RectHeight * dpi / 96f / 2) * 2);
            return new Size(Math.Max(2, (int)Math.Round(h * 16 / 9f / 2) * 2), h);
        }

        Size Dims { get { return SizeFor(px, dpi, rect); } }
        public bool IsRect { get { return rect; } }
        float RingWidth { get { return Math.Max(2f, (float)Math.Round(3 * dpi / 96f)); } }
        public int Px { get { return px; } }
        public bool Mirrored { get { return mirror; } }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 /* TOOLWINDOW */ | 0x8 /* TOPMOST */ | 0x08000000 /* NOACTIVATE */ | 0x80000 /* LAYERED */;
                return cp;
            }
        }

        // Layered window: all pixels come from UpdateLayeredWindow, never from WM_PAINT / WM_ERASEBKGND.
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        /// New surface for the current size, positioned at `at`, presented with the last frame (no blank flash).
        void Rebuild(Point at)
        {
            var old = surface;
            surface = new BubbleSurface(Dims, RingWidth, rect);
            surface.Compose(lastFrame, lastSize, mirror);
            surface.Present(Handle, at);
            if (old != null) old.Dispose();
        }

        void Render()
        {
            Interlocked.Exchange(ref renderPending, 0);
            if (closing || surface == null) return;
            if (feed != null && feed.CopyLatest(ref lastFrame, ref lastSize)) stats.Frame();
            surface.Compose(lastFrame, lastSize, mirror);
            surface.Present(Handle, Location);
        }

        /// Redraw rate of the bubble: camera frames presented, the longest wait between two, and how many waits were
        /// longer than two camera frames (each one is a visible stutter in the bubble).
        sealed class RenderStats
        {
            readonly Stopwatch clock = Stopwatch.StartNew();
            long last = -1;
            public int Presented, Late;
            public double MaxGapMs;

            public void Frame()
            {
                long now = clock.ElapsedTicks;
                if (last >= 0)
                {
                    double ms = (now - last) * 1000.0 / Stopwatch.Frequency;
                    if (ms > MaxGapMs) MaxGapMs = ms;
                    if (ms > 67) Late++;
                }
                last = now;
                Presented++;
            }

            public string Report(int cameraFrames)
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                double s = Math.Max(0.001, clock.Elapsed.TotalSeconds);
                return string.Format(inv, "{{\"seconds\":{0:0.00},\"camera_frames\":{1},\"presented\":{2},\"camera_fps\":{3:0.0},\"present_fps\":{4:0.0},\"max_gap_ms\":{5:0.0},\"late\":{6}}}",
                    s, cameraFrames, Presented, cameraFrames / s, Presented / s, MaxGapMs, Late);
            }
        }

        RenderStats stats = new RenderStats();

        void ReportStats()
        {
            if (feed == null) return;
            string r = stats.Report(feed.Frames);
            Log.Write("webcam: redraw " + r);
            E2e.Write("bubble-stats.json", r);
        }

        public void StartCamera()
        {
            if (feed != null) { ReportStats(); feed.Stop(); }
            stats = new RenderStats();
            var f = new CameraFeed(backend, camera, Dims);
            f.Frame += delegate
            {
                if (f != feed || closing) return;
                if (Interlocked.Exchange(ref renderPending, 1) == 0) Post(render);
                if (!everShown) Post(delegate { if (!everShown && !closing && f == feed) { everShown = true; Show(); } });
            };
            f.Failed += delegate (string why)
            {
                if (f != feed) return;
                LastError = why;
                Log.Write("webcam: " + camera.Name + " failed (" + why + "); continuing without the bubble");
                FailedEvent.Set();
                Post(Shutdown);
            };
            feed = f;
            f.Start();
        }

        void Post(Action a) { try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch { } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ShownEvent.Set();
            E2eRect();
        }

        void E2eRect()
        {
            if (!E2e.On) return;
            var d = Dims;
            E2e.Write("bubble-rect.json", string.Format("{{\"x\":{0},\"y\":{1},\"side\":{2},\"w\":{2},\"h\":{3},\"shape\":\"{4}\",\"radius\":{5},\"ring_width\":{6},\"px\":{7},\"mirror\":{8}}}",
                Left, Top, d.Width, d.Height, rect ? "rect" : "circle", (rect ? BubbleSurface.CornerRadius(d.Height) : d.Width / 2f).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                RingWidth, px, mirror ? "true" : "false"));
        }

        /// Stops the camera and closes. Safe to call more than once, before or after the first Show.
        public void Shutdown()
        {
            if (closing) return;
            closing = true;
            refeed.Stop();
            if (strip != null) strip.Close();
            ReportStats();
            if (feed != null) feed.Stop();
            if (Visible) Close(); else Dispose();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closing = true;
            if (feed != null) feed.Stop();
            base.OnFormClosed(e);
            Dispose();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_DPICHANGED)
            {
                // Moved onto a monitor with another scale: same logical size, re-centred, camera re-opened at the new size.
                var c = Displays.Center(Bounds);
                dpi = (int)((long)m.WParam & 0xFFFF);
                var d = Dims;
                Rebuild(new Point(c.X - d.Width / 2, c.Y - d.Height / 2));
                refeed.Stop(); refeed.Start();
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        /// Live resize from the slider (keeps the centre; the camera is re-opened at the new size once the slider rests).
        public void PreviewPx(int v)
        {
            v = ClampPx(v);
            if (v == px || closing) return;
            px = v;
            Reshape();
        }

        /// New size or shape around the same centre, kept on screen; the camera re-opens at the new size once it rests.
        void Reshape()
        {
            var c = Displays.Center(Bounds);
            var d = Dims;
            Rebuild(Displays.OnScreen(new Rectangle(new Point(c.X - d.Width / 2, c.Y - d.Height / 2), d)));
            refeed.Stop(); refeed.Start();
        }

        /// Circle or 16:9 rounded rectangle; persisted like size and mirror.
        public void SetShape(bool toRect)
        {
            if (toRect == rect || closing) return;
            rect = toRect;
            cfg.Shape = rect ? "rect" : "circle";
            Reshape();
            cfg.BubbleX = Left; cfg.BubbleY = Top;
            cfg.SetPrefs("webcam_shape", cfg.Shape, "bubble_x", Left.ToString(), "bubble_y", Top.ToString());
            Log.Write("webcam: shape " + cfg.Shape);
            if (strip != null && strip.Visible) strip.ShowNear(Bounds);
            E2eRect();
        }

        public void CommitPx()
        {
            cfg.WebcamPx = px;
            cfg.BubbleX = Left; cfg.BubbleY = Top;
            cfg.SetPrefs("webcam_px", px.ToString(), "bubble_x", Left.ToString(), "bubble_y", Top.ToString());
            if (strip != null && strip.Visible) strip.ShowNear(Bounds);
            E2eRect();
        }

        public void SetMirror(bool on)
        {
            if (on == mirror || closing) return;
            mirror = on;
            cfg.Mirror = on;
            cfg.SetPrefs("mirror", on ? "1" : "0");
            Render();
            E2eRect();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            gesture.Down(Native.MessagePos());
            formStart = Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!gesture.Active) return;
            bool was = gesture.Dragging;
            if (!gesture.Move(Native.MessagePos())) return;
            if (!was) HideStrip();
            Location = new Point(formStart.X + gesture.Dx, formStart.Y + gesture.Dy);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right) { ShowMenu(e.Location); return; }
            if (e.Button != MouseButtons.Left || !gesture.Active) return;
            bool click = gesture.Up(Native.MessagePos());
            Capture = false;
            if (gesture.Dragging)
            {
                Location = Displays.OnScreen(new Rectangle(formStart.X + gesture.Dx, formStart.Y + gesture.Dy, Width, Height));
                cfg.BubbleX = Left; cfg.BubbleY = Top;
                cfg.SetPrefs("bubble_x", Left.ToString(), "bubble_y", Top.ToString());
                Log.Write("webcam: bubble moved to " + Left + "," + Top);
                E2eRect();
            }
            else if (click) ToggleStrip();
        }

        void ToggleStrip()
        {
            if (closing) return;
            if (strip != null && strip.Visible) { HideStrip(); return; }
            if (strip == null) strip = new ControlStrip(this);
            strip.ShowNear(Bounds);
            Log.Write("webcam: controls shown");
        }

        void HideStrip()
        {
            if (strip != null && strip.Visible) strip.Hide();
        }

        void SetCamera(AvDevice dev)
        {
            if (dev.Id == camera.Id || closing) return;
            camera = dev;
            cfg.Camera = dev.Name;
            cfg.SetPrefs("camera", dev.Name);
            Log.Write("webcam: switched to " + dev.Name);
            StartCamera();
        }

        void BuildMenu()
        {
            var cams = new ToolStripMenuItem("Camera");
            foreach (var c in cameras)
            {
                var dev = c;
                var it = new ToolStripMenuItem(dev.Name) { Tag = dev.Id };
                it.Click += delegate { SetCamera(dev); };
                cams.DropDownItems.Add(it);
            }
            var mir = new ToolStripMenuItem("Mirror");
            mir.Click += delegate { SetMirror(!mirror); };
            var round = new ToolStripMenuItem("Round");
            round.Click += delegate { SetShape(false); };
            var box = new ToolStripMenuItem("Rectangle");
            box.Click += delegate { SetShape(true); };
            var hide = new ToolStripMenuItem("Hide bubble");
            hide.Click += delegate { Log.Write("webcam: bubble hidden by user"); Shutdown(); };
            menu.Items.AddRange(new ToolStripItem[] { cams, mir, new ToolStripSeparator(), round, box, new ToolStripSeparator(), hide });
            menu.Opening += delegate
            {
                mir.Checked = mirror;
                round.Checked = !rect;
                box.Checked = rect;
                foreach (ToolStripMenuItem it in cams.DropDownItems) it.Checked = (string)it.Tag == camera.Id;
            };
            // The menu is UI chrome, not content: keep it out of the video like the control pill.
            ToolStripDropDown[] drops = { menu, cams.DropDown };
            foreach (var d in drops)
            {
                var dd = d;
                dd.Opened += delegate { Native.ExcludeFromCapture(dd.Handle); };
            }
            // The bubble never activates, so the menu would not see clicks elsewhere. Take the foreground only while
            // the menu is open (the user just right-clicked us) and hand it back when it closes.
            menu.Closed += delegate
            {
                var prev = prevForeground;
                prevForeground = IntPtr.Zero;
                if (prev != IntPtr.Zero) Native.SetForegroundWindow(prev);
            };
        }

        void ShowMenu(Point at)
        {
            if (closing) return;
            HideStrip();
            prevForeground = Native.GetForegroundWindow();
            Native.SetForegroundWindow(Handle);
            menu.Show(this, at);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                closing = true;
                if (feed != null) feed.Stop();
                refeed.Dispose();
                menu.Dispose();
                if (strip != null) strip.Dispose();
                if (surface != null) { surface.Dispose(); surface = null; }
            }
            base.Dispose(disposing);
        }
    }

    /// Geometry of the webcam controls at one DPI, in physical px (client coordinates): row 1 is the size slider and its
    /// value, row 2 the "Mirror" label and toggle, row 3 the "Shape" label and a two-segment circle / rectangle switch.
    /// Every rectangle is a 96-dpi design rectangle with each edge scaled and rounded on its own, so rows and columns
    /// that do not touch at 100 % never touch at any scale. Pure (no OS calls), covered by the selftest, shared by the
    /// window and --controls-shots.
    class ControlLayout
    {
        public const int W = 232, H = 118;
        public const float FontPx = 12f;
        public const string MirrorText = "Mirror", ShapeText = "Shape";
        public readonly int Dpi;
        public readonly float Scale;
        public readonly Size Size;
        public readonly Rectangle Track, TrackHit, Value, MirrorLabel, Toggle, MirrorHit, Divider;
        public readonly Rectangle Divider2, ShapeLabel, ShapeSwitch, CircleSeg, RectSeg, ShapeHit;
        public readonly int ThumbR, Corner, Gap;

        public ControlLayout(int dpi)
        {
            Dpi = dpi > 0 ? dpi : 96;
            Scale = Dpi / 96f;
            Size = new Size(S(W), S(H));
            Track = R(16, 20, 140, 4);       // row 1, centred on y 22
            TrackHit = R(8, 6, 160, 32);
            Value = R(170, 12, 48, 20);
            Divider = R(14, 40, W - 28, 1);
            MirrorLabel = R(16, 48, 150, 20);  // row 2, centred on y 58
            Toggle = R(W - 14 - 34, 49, 34, 18);
            MirrorHit = R(8, 42, W - 16, 34);
            Divider2 = R(14, 78, W - 28, 1);
            ShapeLabel = R(16, 87, 120, 20);   // row 3, centred on y 97
            ShapeSwitch = R(W - 14 - 64, 86, 64, 22);
            CircleSeg = R(W - 14 - 64, 86, 32, 22);
            RectSeg = R(W - 14 - 32, 86, 32, 22);
            ShapeHit = R(8, 80, W - 16, 34);
            ThumbR = S(7);
            Corner = S(14);
            Gap = S(10);
        }

        int S(float v) { return (int)Math.Round(v * Scale); }
        Rectangle R(int x, int y, int w, int h) { return Rectangle.FromLTRB(S(x), S(y), S(x + w), S(y + h)); }

        public float FontSize { get { return FontPx * Scale; } }

        public int ThumbX(int px)
        {
            px = WebcamBubble.ClampPx(px);
            return Track.Left + (int)Math.Round((px - WebcamBubble.MinPx) * (double)Track.Width / (WebcamBubble.MaxPx - WebcamBubble.MinPx));
        }

        public Rectangle Thumb(int px)
        {
            int cy = Track.Top + Track.Height / 2;
            return new Rectangle(ThumbX(px) - ThumbR, cy - ThumbR, 2 * ThumbR, 2 * ThumbR);
        }

        public int ValueAt(int x)
        {
            return WebcamBubble.ClampPx(WebcamBubble.MinPx + (int)Math.Round((x - Track.Left) * (double)(WebcamBubble.MaxPx - WebcamBubble.MinPx) / Track.Width));
        }

        public static string ValueText(int px) { return px + " px"; }

        /// Where the controls go: beside the bubble (right, else left), else below, else above, slid along that side to
        /// stay fully inside the work area of the bubble's monitor and at least `Gap` away from the bubble. When the bubble
        /// leaves no room on any side, the controls still stay fully inside the work area (over the bubble).
        public Point Place(Rectangle bubble, Rectangle work)
        {
            var c = Displays.Center(bubble);
            Point[] tries =
            {
                new Point(bubble.Right + Gap, c.Y - Size.Height / 2),
                new Point(bubble.Left - Gap - Size.Width, c.Y - Size.Height / 2),
                new Point(c.X - Size.Width / 2, bubble.Bottom + Gap),
                new Point(c.X - Size.Width / 2, bubble.Top - Gap - Size.Height),
            };
            var keepOff = Rectangle.Inflate(bubble, Gap, Gap);
            foreach (var p in tries)
            {
                var at = Displays.KeepInside(new Rectangle(p, Size), work);
                if (!new Rectangle(at, Size).IntersectsWith(keepOff)) return at;
            }
            return Displays.KeepInside(new Rectangle(tries[0], Size), work);
        }

        public static readonly Color Bg = Color.FromArgb(24, 24, 27), Accent = Color.FromArgb(59, 130, 246);

        /// Shape for a press in row 3: the segment under it, or the other shape for a press on the label (toggle).
        public bool ShapeFor(Point p, bool current)
        {
            if (CircleSeg.Contains(p)) return false;
            if (RectSeg.Contains(p)) return true;
            return !current;
        }

        /// Paints the controls (background excluded: the window's BackColor / the caller fills it).
        public void Draw(Graphics g, Font font, int value, bool mirror, bool rect)
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            // Pixel-aligned rectangles crisp (anti-aliasing would bleed them half a pixel into the next row), curves smooth.
            g.SmoothingMode = SmoothingMode.None;
            var t = Track;
            int tx = ThumbX(value);
            using (var b = new SolidBrush(Color.FromArgb(63, 63, 70))) g.FillRectangle(b, t);
            using (var b = new SolidBrush(Accent)) g.FillRectangle(b, t.Left, t.Top, tx - t.Left, t.Height);
            using (var b = new SolidBrush(Color.FromArgb(39, 39, 42))) { g.FillRectangle(b, Divider); g.FillRectangle(b, Divider2); }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(Brushes.White, Thumb(value));
            using (var fmt = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.None })
            {
                using (var b = new SolidBrush(Color.FromArgb(161, 161, 170))) g.DrawString(ValueText(value), font, b, Value, fmt);
                using (var b = new SolidBrush(Color.FromArgb(228, 228, 231))) { g.DrawString(MirrorText, font, b, MirrorLabel, fmt); g.DrawString(ShapeText, font, b, ShapeLabel, fmt); }
            }
            // Shape switch: two segments, the chosen one filled; icons = a circle and a 16:9 rounded rectangle.
            int sr = (int)Math.Round(6 * Scale);
            using (var path = PillLayout.RoundRect(ShapeSwitch, sr * 2))
            using (var b = new SolidBrush(Color.FromArgb(63, 63, 70)))
                g.FillPath(b, path);
            using (var path = PillLayout.RoundRect(rect ? RectSeg : CircleSeg, sr * 2))
            using (var b = new SolidBrush(Accent))
                g.FillPath(b, path);
            using (var on = new SolidBrush(Color.White))
            using (var off = new SolidBrush(Color.FromArgb(161, 161, 170)))
            {
                int d = (int)Math.Round(11 * Scale);
                var cc = new Point(CircleSeg.X + CircleSeg.Width / 2, CircleSeg.Y + CircleSeg.Height / 2);
                g.FillEllipse(rect ? off : on, cc.X - d / 2, cc.Y - d / 2, d, d);
                int rw = (int)Math.Round(16 * Scale), rh = (int)Math.Round(9 * Scale);
                var rc = new Point(RectSeg.X + RectSeg.Width / 2, RectSeg.Y + RectSeg.Height / 2);
                using (var path = PillLayout.RoundRect(new Rectangle(rc.X - rw / 2, rc.Y - rh / 2, rw, rh), Math.Max(2, (int)Math.Round(4 * Scale))))
                    g.FillPath(rect ? on : off, path);
            }
            var tg = Toggle;
            using (var path = new GraphicsPath())
            {
                path.AddArc(tg.X, tg.Y, tg.Height, tg.Height, 90, 180);
                path.AddArc(tg.Right - tg.Height, tg.Y, tg.Height, tg.Height, 270, 180);
                path.CloseFigure();
                using (var b = new SolidBrush(mirror ? Accent : Color.FromArgb(82, 82, 91))) g.FillPath(b, path);
            }
            int k = tg.Height - (int)Math.Round(4 * Scale), m = (int)Math.Round(2 * Scale);
            g.FillEllipse(Brushes.White, mirror ? tg.Right - m - k : tg.X + m, tg.Y + m, k, k);
        }

        /// Offscreen render with the window's rounded shape (transparent outside), for review and the selftest.
        public Bitmap Render(int value, bool mirror, bool rect = false)
        {
            var bmp = new Bitmap(Size.Width, Size.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", FontSize, GraphicsUnit.Pixel))
            using (var path = new GraphicsPath())
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int d = Corner;
                path.AddArc(0, 0, d, d, 180, 90);
                path.AddArc(Size.Width - d, 0, d, d, 270, 90);
                path.AddArc(Size.Width - d, Size.Height - d, d, d, 0, 90);
                path.AddArc(0, Size.Height - d, d, d, 90, 90);
                path.CloseFigure();
                using (var b = new SolidBrush(Bg)) g.FillPath(b, path);
                Draw(g, font, value, mirror, rect);
            }
            return bmp;
        }
    }

    /// Size slider, mirror toggle and shape switch shown next to the bubble after a click. Its own small window, excluded from capture,
    /// so the controls never appear in the video. Like the bubble and the pill it never takes focus (the user's app keeps
    /// the keyboard, and Windows' foreground lock cannot get in the way); instead, while open, it polls the mouse buttons
    /// and hides on a press anywhere outside itself and the bubble, or when the foreground window changes.
    class ControlStrip : Form
    {
        readonly WebcamBubble owner;
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer();
        Font font;
        ControlLayout layout;
        int value;
        bool mirror, rect, sliding, buttonWasDown;
        IntPtr foregroundAtOpen;
        public string CaptureMode = "none";

        public ControlStrip(WebcamBubble owner)
        {
            this.owner = owner;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = ControlLayout.Bg;
            Text = "Record Skills webcam controls";
            DoubleBuffered = true;
            SetScale(96);
            watch.Interval = 50;
            watch.Tick += delegate { Watch(); };
        }

        /// Click-away detection without focus: a new press outside the strip and the bubble, or another window coming to
        /// the foreground (Alt+Tab, taskbar), closes the strip.
        void Watch()
        {
            if (!Visible) { watch.Stop(); return; }
            bool down = Native.AnyMouseButtonDown();
            if (down && !buttonWasDown && !sliding)
            {
                var p = Cursor.Position;
                if (!Bounds.Contains(p) && !owner.Bounds.Contains(p)) { Hide(); return; }
            }
            buttonWasDown = down;
            if (Native.GetForegroundWindow() != foregroundAtOpen && !sliding) Hide();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
            {
                watch.Stop();
                if (sliding) { sliding = false; Capture = false; owner.CommitPx(); }
            }
        }

        /// Sizes the window, its rounded shape and the font for a DPI (no-op when already at that DPI).
        void SetScale(int dpi)
        {
            if (layout != null && layout.Dpi == dpi) return;
            layout = new ControlLayout(dpi);
            Size = layout.Size;
            var old = Region;
            Region = Region.FromHrgn(Native.CreateRoundRectRgn(0, 0, Width + 1, Height + 1, layout.Corner, layout.Corner));
            if (old != null) old.Dispose();
            if (font != null) font.Dispose();
            font = new Font("Segoe UI", layout.FontSize, GraphicsUnit.Pixel);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 /* TOOLWINDOW */ | 0x8 /* TOPMOST */ | 0x08000000 /* NOACTIVATE */;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            CaptureMode = Native.ExcludeFromCapture(Handle);
        }

        /// Sizes the strip for the DPI of the bubble's monitor, places it beside the bubble fully inside that monitor's
        /// work area (ControlLayout.Place) and shows it.
        public void ShowNear(Rectangle bubble)
        {
            value = owner.Px;
            mirror = owner.Mirrored;
            rect = owner.IsRect;
            Place(bubble, true);
            Invalidate();
            if (!Visible)
            {
                foregroundAtOpen = Native.GetForegroundWindow();
                buttonWasDown = Native.AnyMouseButtonDown();
                Show();
                watch.Start();
            }
            if (E2e.On)
            {
                E2e.Snapshot(this, "controls.png");
                E2e.Write("controls-rect.json", string.Format("{{\"x\":{0},\"y\":{1},\"w\":{2},\"h\":{3},\"capture_excluded\":{4},\"capture_mode\":\"{5}\"}}",
                    Left, Top, Width, Height, CaptureMode == "exclude" ? "true" : "false", CaptureMode));
            }
        }

        /// Monitor = the one holding the bubble's centre (else the nearest); DPI = that monitor's, so the strip, placed
        /// fully inside it, gets no further WM_DPICHANGED. rescale = false keeps the current size (DPI-change re-place).
        void Place(Rectangle bubble, bool rescale)
        {
            Display mon = Displays.Nearest(Displays.All(), Displays.Center(bubble));
            Rectangle wa = mon != null ? mon.WorkArea : bubble;
            if (rescale || layout == null) SetScale(Native.DpiAt(Displays.Center(mon != null ? mon.Bounds : bubble)));
            Location = layout.Place(bubble, wa);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_DPICHANGED)
            {
                // Scale changed under the open strip (display settings) or it straddled monitors: resize, then re-place
                // so the new size still fits the work area beside the bubble.
                int dpi = (int)((long)m.WParam & 0xFFFF);
                if (layout == null || dpi != layout.Dpi)
                {
                    SetScale(dpi);
                    if (Visible && !sliding) Place(owner.Bounds, false);
                    Invalidate();
                }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            layout.Draw(e.Graphics, font, value, mirror, rect);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (layout.TrackHit.Contains(e.Location)) { sliding = true; Capture = true; SetFromX(e.X); return; }
            if (layout.MirrorHit.Contains(e.Location))
            {
                mirror = !mirror;
                Invalidate();
                owner.SetMirror(mirror);
                return;
            }
            if (layout.ShapeHit.Contains(e.Location))
            {
                bool want = layout.ShapeFor(e.Location, rect);
                if (want == rect) return;
                rect = want;
                Invalidate();
                owner.SetShape(rect); // resizes the bubble and re-places this strip beside it
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (sliding) SetFromX(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!sliding) return;
            sliding = false;
            Capture = false;
            owner.CommitPx();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            value = WebcamBubble.ClampPx(value + (e.Delta > 0 ? 10 : -10));
            Invalidate();
            owner.PreviewPx(value);
            owner.CommitPx();
        }

        void SetFromX(int x)
        {
            int v = layout.ValueAt(x);
            if (v == value) return;
            value = v;
            Invalidate();
            owner.PreviewPx(v);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                watch.Dispose();
                if (font != null) font.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- recording

    /// What the recorder needs from its host: the app (server commands, upload) or the local dev CLI (--record-local).
    interface IRecorderHost
    {
        Config Cfg { get; }
        ICaptureBackend Capture { get; }
        IDeviceCatalog Catalog { get; }
        string WorkDir { get; }
        void SendStatus(string id, string status, string error);
        /// Hands over the finished files: upload to the server, or keep them (dev CLI). hasTranscript: the transcription WAV
        /// `audio` was made (a mic was recorded); without it there is no WAV to send.
        void Deliver(string id, string video, string audio, bool hasTranscript, bool hasSystemAudio, string token, double duration, long partBytes);
    }

    /// Follows a recorded window while ffmpeg runs (polls every 100 ms, only during window recordings): live crop
    /// updates for moves and resizes, black while minimized, a monitor switch once the window has been mostly on another
    /// monitor for 0.6 s, and a stop once it has been closed for 1 s. Commands are paced to ffmpeg's ~100 ms per command,
    /// always sending the latest state, so a long drag never builds a backlog.
    class WindowFollower
    {
        readonly IRecorderHost host;
        readonly WindowInfo win;
        readonly List<MonitorInfo> monitors;
        readonly object gate = new object();
        Process proc;
        MonitorInfo mon;
        WindowView sent;
        DateTime busyUntil, otherSince, goneSince;
        MonitorInfo other;
        Rectangle lastBounds;
        volatile bool stopped;
        public event Action<MonitorInfo> MonitorChanged;
        public event Action Closed;
        public event Action<Rectangle, Rectangle> Moved;

        public WindowFollower(IRecorderHost host, WindowInfo win, List<MonitorInfo> monitors)
        {
            this.host = host; this.win = win; this.monitors = monitors;
            lastBounds = win.Bounds;
        }

        public void Attach(Process p, MonitorInfo m, WindowView view)
        {
            lock (gate) { proc = p; mon = m; sent = view; busyUntil = DateTime.MinValue; other = null; }
        }

        public void Detach() { lock (gate) proc = null; }

        public void Start()
        {
            var t = new Thread(Loop);
            t.IsBackground = true;
            t.Name = "window follower";
            t.Start();
        }

        public void Stop() { stopped = true; Detach(); }

        /// The window's view on monitor m right now (used to start the next segment after a monitor switch).
        public WindowView ViewOn(MonitorInfo m)
        {
            var s = host.Catalog.Probe(win);
            return WindowTrack.View(s.Bounds, s.Minimized, s.Alive, m.Bounds, new WindowView { Crop = new Rectangle(0, 0, m.Bounds.Width, m.Bounds.Height) });
        }

        void Loop()
        {
            while (!stopped)
            {
                Thread.Sleep(100);
                try { Tick(); }
                catch (Exception e) { Log.Write("window follower: " + e.Message); }
            }
        }

        void Tick()
        {
            Process p;
            MonitorInfo m;
            WindowView last;
            lock (gate) { p = proc; m = mon; last = sent; }
            if (p == null) return;
            var now = DateTime.UtcNow;
            var s = host.Catalog.Probe(win);
            if (!s.Alive)
            {
                if (goneSince == DateTime.MinValue) goneSince = now;
                else if ((now - goneSince).TotalMilliseconds > 1000) { Log.Write("window: closed; stopping"); stopped = true; Fire(Closed); return; }
            }
            else goneSince = DateTime.MinValue;
            if (s.Alive && !s.Minimized && s.Bounds != lastBounds)
            {
                var from = lastBounds;
                lastBounds = s.Bounds;
                var moved = Moved;
                if (moved != null) moved(from, s.Bounds);
            }
            if (s.Alive && !s.Minimized)
            {
                var on = WindowTrack.MostlyOn(monitors, s.Bounds);
                if (on != null && on != m && WindowTrack.Share(s.Bounds, m.Bounds) < 0.5)
                {
                    if (other != on) { other = on; otherSince = now; }
                    else if ((now - otherSince).TotalMilliseconds >= 600)
                    {
                        Detach();
                        var h = MonitorChanged;
                        if (h != null) h(on);
                        return;
                    }
                }
                else other = null;
            }
            if (now < busyUntil) return;
            var view = WindowTrack.View(s.Bounds, s.Minimized, s.Alive, m.Bounds, last);
            var cmds = WindowTrack.Commands(last, view);
            if (cmds.Count == 0) return;
            lock (gate) { if (proc != p) return; sent = view; }
            host.Capture.SendCommands(p, cmds);
            busyUntil = now.AddMilliseconds(110 * cmds.Count);
            if (view.Blank != last.Blank) Log.Write("window: " + (view.Blank ? "hidden (minimized, closed or off the monitor): video is black" : "visible again"));
        }

        static void Fire(Action a) { if (a != null) a(); }
    }

    /// One idle ffmpeg kept resident while the app is online and idle (ICaptureBackend.StartWarm), so a start command
    /// launches the screen (and mic) ffmpeg with its image and DLLs already mapped instead of loading them cold. It holds
    /// no device and writes nothing: the mic is never opened while idle (that would show the mic-in-use indicator).
    /// Paused from the start command, released once the capture is up, and back after the recording. Thread-safe.
    sealed class WarmKeeper
    {
        public interface IHandle : IDisposable { bool Alive { get; } }

        readonly Func<IHandle> spawn;
        readonly object gate = new object();
        IHandle held;
        bool wanted, paused, closed;

        public WarmKeeper(Func<IHandle> spawn) { this.spawn = spawn; }

        public bool Holding { get { lock (gate) return held != null; } }

        /// The app is online and idle: keep one from now on (a dead one is replaced).
        public void Want() { lock (gate) wanted = true; Fill(); }

        /// A recording is starting: none is spawned until Resume.
        public void Pause() { lock (gate) paused = true; }

        /// The warm one goes (its stdin closes and it exits).
        public void Release()
        {
            IHandle h;
            lock (gate) { h = held; held = null; }
            if (h != null) try { h.Dispose(); } catch { }
        }

        /// The recording is over (Fill then starts a new one if still wanted).
        public void Resume() { lock (gate) paused = false; }

        /// For good (the app stops working: no longer paired, exiting).
        public void Close()
        {
            lock (gate) { closed = true; wanted = false; }
            Release();
        }

        /// One warm ffmpeg when wanted, not paused and not closed (a dead one is replaced).
        public void Fill()
        {
            IHandle dead = null;
            lock (gate)
            {
                if (!wanted || paused || closed) return;
                if (held != null && held.Alive) return;
                dead = held;
                held = null;
                try { held = spawn(); }
                catch (Exception e) { wanted = false; Log.Write("warm: ffmpeg not kept ready (" + e.Message + ")"); }
            }
            if (dead != null) try { dead.Dispose(); } catch { }
        }
    }

    /// Start path of one recording, in ms after the start command: pill on screen, encoder known, screen ffmpeg launched,
    /// its first encoded frame (ffmpeg's -progress frame count), capture declared started ("recording" sent), webcam
    /// bubble on screen. Logged once as one "start timing" line when the first frame, the start and the bubble (if one was
    /// asked for) are all settled, or when the recording ends; a missing step is "-".
    class StartTimes
    {
        public static readonly string[] Names = { "t_cmd", "t_pill", "t_encoder", "t_ffmpeg_launch", "t_first_frame", "t_started", "t_bubble" };
        readonly object gate = new object();
        readonly double[] at = new double[Names.Length];
        bool bubbleOpen, logged;
        /// Fired once, right after the line is logged.
        public event Action<StartTimes> Logged;

        public StartTimes(double cmd)
        {
            for (int i = 0; i < at.Length; i++) at[i] = double.NaN;
            at[0] = cmd;
        }

        /// A bubble was asked for: the line waits for it (Mark("t_bubble") or BubbleSettled).
        public void ExpectBubble() { lock (gate) bubbleOpen = true; }

        /// First time only; later marks of the same step (a fallback, a new segment) are ignored.
        public void Mark(string name)
        {
            double now = Clock.Now();
            lock (gate)
            {
                int i = Array.IndexOf(Names, name);
                if (double.IsNaN(at[i])) at[i] = now;
                if (name == "t_bubble") bubbleOpen = false;
            }
            TryLog();
        }

        /// The bubble failed or was abandoned: t_bubble stays "-".
        public void BubbleSettled() { lock (gate) bubbleOpen = false; TryLog(); }

        /// ms after the command, NaN when the step was not reached.
        public double Ms(string name) { lock (gate) return (at[Array.IndexOf(Names, name)] - at[0]) * 1000; }

        public string Line()
        {
            var sb = new StringBuilder();
            lock (gate)
                for (int i = 0; i < at.Length; i++)
                    sb.Append(i > 0 ? " " : "").Append(Names[i]).Append('=').Append(double.IsNaN(at[i]) ? "-" : ((long)Math.Round((at[i] - at[0]) * 1000)).ToString());
            return sb.ToString();
        }

        /// Logs whatever was reached (the recording ended or failed first).
        public void Flush() { TryLog(true); }

        void TryLog(bool force = false)
        {
            lock (gate)
            {
                if (logged) return;
                if (!force && (bubbleOpen || double.IsNaN(at[Array.IndexOf(Names, "t_first_frame")]) || double.IsNaN(at[Array.IndexOf(Names, "t_started")]))) return;
                logged = true;
            }
            Log.Write("start timing (ms after the start command): " + Line());
            var h = Logged;
            if (h != null) h(this);
        }
    }

    /// One recording at a time: control pill first, then ffmpeg, then streamed upload. A window recording that moves to another
    /// monitor continues in a new segment there; segments are joined without re-encoding before the upload.
    class Recorder
    {
        readonly IRecorderHost owner;
        readonly object gate = new object();
        Process ff, micProc;
        ControlPill pill;
        WebcamBubble bubble;
        string currentId;
        /// The GPU's abilities for the current recording's encoder (ICaptureBackend.ProbeGpu, cached there).
        GpuCaps gpu;
        /// Video paths that failed to start, per source size and encoder ("gpu 2560x1440 h264_nvenc"): not tried again.
        readonly HashSet<string> failedPaths = new HashSet<string>();
        /// Bumped by CloseBubble: a bubble still opening for an earlier recording closes itself instead of showing.
        int bubbleGen;
        bool stopRequested;
        MonitorInfo switchTo;
        LoopbackCapture sys;
        MuteLog micMutes;
        /// Fired once the first capture segment is running (the dev CLI times its scripted toggles from here).
        public event Action Recording;
        /// Fired once a recording is over: uploaded (or failed), its files gone and Busy false again. The app runs a
        /// deferred update from here (SelfUpdater.RunDeferred).
        public event Action Finished;
        /// Fired when a recording's "start timing" line is logged (the start-latency test reads it).
        public event Action<StartTimes> Timed;

        readonly WarmKeeper keeper;

        public Recorder(IRecorderHost owner)
        {
            this.owner = owner;
            keeper = new WarmKeeper(delegate { return owner.Capture.StartWarm(); });
        }

        /// The one-time probes a start would otherwise wait for (~1 s each): the encoder (unless pinned) and what the GPU
        /// does with that encoder. Both are cached in the backend and probed again only when the display adapters change.
        public static void Warm(ICaptureBackend capture, string pinnedEncoder)
        {
            bool auto = pinnedEncoder == null || pinnedEncoder == "auto";
            capture.ProbeGpu(auto ? capture.ProbeEncoder(false) : pinnedEncoder);
        }

        /// After Warm, while online and idle: an idle ffmpeg stays resident between recordings (WarmKeeper).
        public void KeepWarm() { keeper.Want(); }

        /// No more recordings are coming (no longer paired): the warm ffmpeg goes and is not replaced.
        public void Cool() { keeper.Close(); }

        public bool Busy { get { lock (gate) return currentId != null; } }
        public string CurrentId { get { lock (gate) return currentId; } }

        /// Per-recording webcam choice: null camera / 0 px fall back to the device config.
        public class WebcamOpts
        {
            public bool On;
            public string Camera;
            public int Px;
            /// Percent of the monitor's short side (start_recording webcam_size as a number); 0 = use Px / the config.
            public int Pct;
            /// "circle" / "rect"; null = the shape last chosen on the PC.
            public string Shape;
        }

        /// What to record. Monitor/mic/camera are ids or names from the inventory; anything not in the inventory is
        /// logged and replaced by the default, and only inventory entries ever reach ffmpeg.
        public class StartOpts
        {
            public bool Mic;
            /// Record the default output device (WASAPI loopback). The pill can mute either source mid-recording.
            public bool SystemAudio;
            /// Window: an id (or words) resolved against this PC's live window list only; never a whole monitor instead.
            public string MicDevice, Monitor, Window;
            public WebcamOpts Cam = new WebcamOpts();
            /// The start command's upload_part_bytes: files larger than this go up in parts (Uploader); 0 = one PUT each.
            public long PartBytes;
            /// The files stay on this PC (Record Skills): nothing is uploaded, so the video gets the long-recording cap.
            public bool Local { get; set; }
        }

        /// Longest recording any account may ask for: 4 h, the recorder's own ceiling (Pro "no time limit"). The start
        /// command's max_seconds still governs; the server holds each account to its own limit (Free 300 s).
        public const int MaxSeconds = 14400;

        /// The start command's max_seconds clamped to 1..MaxSeconds: a shorter limit from the server always wins.
        public static int ClampSeconds(int maxSeconds) { return Math.Max(1, Math.Min(MaxSeconds, maxSeconds)); }

        /// The video's ffmpeg -fs cap. One PUT takes 80 MiB (82 MB here, less room for the AAC track). With the chunked
        /// upload, recordings over the free 120 s may be long ones: up to 8 GiB (4 h at MaxSeconds). A free account (120 s at
        /// most) keeps the single-PUT cap even when it uploads in parts, since the server holds it to 80 MiB of video.
        /// A local recording (StartOpts.Local) is never uploaded: it gets the 8 GiB cap at any length.
        public static long VideoCap(long partBytes, int maxSeconds, bool hasAudio, bool local = false)
        {
            long audio = hasAudio ? 17500L * maxSeconds : 0; // AAC 128 kb/s (16 KB/s) plus container overhead
            return (local || partBytes > 0 && maxSeconds > 120 ? 8L * 1024 * 1024 * 1024 : 82000000) - audio;
        }

        /// received = when the start command arrived (Clock.Now), the zero of the start timing; NaN = now.
        public void Start(string id, int maxSeconds, StartOpts o, string uploadToken, double received = double.NaN)
        {
            var times = new StartTimes(double.IsNaN(received) ? Clock.Now() : received);
            lock (gate)
            {
                if (currentId != null) { owner.SendStatus(id, "failed", "BUSY"); return; }
                currentId = id;
                keeper.Pause();
            }
            times.Logged += delegate (StartTimes x) { var h = Timed; if (h != null) h(x); };
            var t = new Thread(delegate () { Run(id, ClampSeconds(maxSeconds), o, uploadToken, times); });
            t.IsBackground = true;
            t.Start();
        }

        public void Stop(string id)
        {
            Process p;
            lock (gate) { if (id != currentId) return; stopRequested = true; p = ff; }
            StopProcess(p);
        }

        /// Ends the current segment so Run continues on another monitor (unless a stop is already under way).
        void SwitchMonitor(MonitorInfo m)
        {
            Process p;
            lock (gate) { if (stopRequested || currentId == null) return; switchTo = m; p = ff; }
            ThreadPool.QueueUserWorkItem(delegate { StopProcess(p); });
        }

        /// A toggle on the pill (or Toggle below): mute/unmute one source without stopping. System audio is zeroed by the
        /// capture itself from this instant; the mic is silenced live in ffmpeg (volume@mic) and its spans again exactly
        /// when the audio is mixed.
        void SetMute(string source, bool muted)
        {
            double now = Clock.Now();
            LoopbackCapture s;
            MuteLog m;
            Process p;
            lock (gate) { s = sys; m = micMutes; p = micProc; }
            if (source == PillLayout.Sys) { if (s != null) s.SetMuted(muted); return; }
            if (m == null || !m.Set(muted, now)) return;
            var cmd = new List<string> { "volume@mic -1 volume " + (muted ? "0" : "1") };
            ThreadPool.QueueUserWorkItem(delegate { owner.Capture.SendCommands(p, cmd); });
        }

        /// Presses a pill toggle through the pill itself (same code path as a click). Used by --record-local --toggle.
        public void Toggle(string source)
        {
            ControlPill f;
            lock (gate) f = pill;
            if (f != null) try { f.BeginInvoke(new Action(delegate { f.Toggle(source); })); } catch { }
        }

        void SetPillSources(bool mic, bool system)
        {
            ControlPill f;
            lock (gate) f = pill;
            if (f != null) try { f.Invoke(new Action(delegate { f.SetSources(mic, system); })); } catch { }
        }

        static LoopbackCapture StartSystemAudio(string path)
        {
            try
            {
                var c = new LoopbackCapture(path);
                c.Start();
                return c;
            }
            catch (Exception e) { Log.Write("system audio: not recorded (" + e.Message + ")"); return null; }
        }

        static void StopProcess(Process p)
        {
            if (p == null) return;
            try
            {
                lock (p)
                {
                    if (p.HasExited) return;
                    p.StandardInput.Write("q");
                    p.StandardInput.Flush();
                }
                if (!p.WaitForExit(8000)) p.Kill();
            }
            catch (Exception e) { Log.Write("stop: " + e.Message); }
        }

        void Run(string id, int maxSeconds, StartOpts o, string uploadToken, StartTimes times)
        {
            string dir = owner.WorkDir;
            Directory.CreateDirectory(dir);
            string video = Path.Combine(dir, id + ".mp4"), audio = Path.Combine(dir, id + ".wav");
            var temps = new List<string>();
            WindowFollower follower = null;
            LoopbackCapture system = null;
            Process micP = null;
            System.Threading.Tasks.Task audioUp = null;
            try
            {
                var monitors = owner.Catalog.Monitors();
                WindowInfo win = null;
                MonitorInfo mon;
                if (o.Window != null)
                {
                    // Only a window from this PC's own live list is recorded (found again by its handle). If it is gone,
                    // fail instead of recording a whole monitor the user did not ask for.
                    win = DeviceMatch.Window(owner.Catalog.Windows(monitors), o.Window);
                    if (win == null) throw new Exception("WINDOW_NOT_FOUND");
                    Log.Write("window " + win.Id + " (" + win.App + "): " + owner.Catalog.BringToFront(win));
                    var st = owner.Catalog.Probe(win);
                    if (!st.Alive) throw new Exception("WINDOW_NOT_FOUND");
                    win.Bounds = st.Bounds;
                    mon = WindowTrack.MostlyOn(monitors, win.Bounds);
                    if (mon == null) throw new Exception("WINDOW_OFF_SCREEN");
                }
                else
                {
                    mon = DeviceMatch.Monitor(monitors, o.Monitor);
                    if (mon == null)
                    {
                        mon = DeviceMatch.Monitor(monitors, "primary");
                        Log.Write("monitor \"" + o.Monitor + "\" is not in the inventory; recording the primary");
                    }
                    if (mon == null) throw new Exception("NO_MONITOR");
                }
                ShowPill(mon, monitors);
                Log.Write("pill shown");
                times.Mark("t_pill");
                string encoder = owner.Capture.PickEncoder(owner.Cfg.Encoder);
                times.Mark("t_encoder");
                // Nothing else runs on this thread between the encoder and the screen's launch: the GPU probe (cached since
                // app start, Warm), the device list, the bubble, system audio and the mic all start beside it.
                var gpuProbe = System.Threading.Tasks.Task.Factory.StartNew(() => owner.Capture.ProbeGpu(encoder));
                var avLookup = o.Mic || o.Cam.On ? System.Threading.Tasks.Task.Factory.StartNew(() => owner.Catalog.CachedAudioVideo()) : null;
                // The camera takes 1-2 s to open, so it opens on its own thread and the screen capture does not wait: the
                // bubble is in the video from the moment it appears. It is optional: any camera problem is logged and the
                // recording goes on without it.
                if (o.Cam.On)
                {
                    times.ExpectBubble();
                    StartBubble(delegate { return avLookup.Result.Cameras; }, o.Cam, mon, win == null ? (Rectangle?)null : Rectangle.Intersect(win.Bounds, mon.Bounds), times);
                }
                string sysWav = Path.Combine(dir, id + ".sys.wav"), micWav = Path.Combine(dir, id + ".mic.wav");
                if (o.SystemAudio) temps.Add(sysWav);
                if (o.Mic) temps.Add(micWav);
                var mutes = new MuteLog();
                var micProgress = new FfProgress();
                double micLaunched = Clock.Now();
                AvDevice mic = null;
                // System audio and the mic start on their own thread, launched together with the screen capture. Loopback
                // is up within ~0.1 s, well before the screen's first frame (~0.35 s after its launch); when it is not, the
                // mix delays it (loopback may deliver nothing until something plays anyway). The mic runs in its own
                // ffmpeg (see StartScreen) for the whole recording; a mic can take ~1 s to deliver its first packet, and the
                // mix cuts the video's head off up to the mic's first sample (AudioMath.StartTrim). Checked once the screen
                // is up. Run waits for this before it uses system, mic or micP.
                if (o.SystemAudio || o.Mic) audioUp = System.Threading.Tasks.Task.Factory.StartNew(() =>
                {
                    if (o.SystemAudio) system = StartSystemAudio(sysWav);
                    if (o.Mic)
                    {
                        try
                        {
                            var av = avLookup.Result;
                            if (o.MicDevice != null)
                            {
                                mic = DeviceMatch.Av(av.Mics, o.MicDevice);
                                if (mic == null) Log.Write("mic \"" + o.MicDevice + "\" is not in the inventory; using the default");
                            }
                            if (mic == null) mic = av.Mics.Find(m => m.IsDefault) ?? (av.Mics.Count > 0 ? av.Mics[0] : null);
                            if (mic == null) Log.Write("mic requested but no dshow audio device found");
                            micLaunched = Clock.Now();
                            if (mic != null) micP = owner.Capture.StartMic(mic, micWav, false, maxSeconds + 30, micProgress);
                        }
                        catch (Exception e) { mic = null; micP = null; Log.Write("mic: not recorded (" + e.GetBaseException().Message + ")"); }
                    }
                    lock (gate) { sys = system; micMutes = micP != null ? mutes : null; micProc = micP; }
                    SetPillSources(micP != null, system != null);
                }, System.Threading.Tasks.TaskCreationOptions.LongRunning);
                Action audioJoin = delegate { JoinAudio(audioUp); };
                try { gpu = gpuProbe.Result; }
                catch (Exception e) { gpu = new GpuCaps(); Log.Write("gpu probe failed (" + e.GetBaseException().Message + "); cpu video path"); }
                var spec = new CaptureSpec { Fps = owner.Cfg.Fps, Encoder = encoder };
                if (win != null)
                {
                    var view = WindowTrack.View(win.Bounds, false, true, mon.Bounds, new WindowView());
                    // Even size: a window that fits 1920x1080 is then recorded 1:1 (no pad, no resampling).
                    view.Crop.Width &= ~1;
                    view.Crop.Height &= ~1;
                    spec.Region = view;
                    spec.Output = WindowTrack.OutputSize(view.Crop.Size);
                    follower = new WindowFollower(owner, win, monitors);
                    follower.MonitorChanged += SwitchMonitor;
                    follower.Closed += delegate { string cur = CurrentId; if (cur != null) Stop(cur); };
                    follower.Moved += delegate (Rectangle from, Rectangle to)
                    {
                        WebcamBubble bb;
                        lock (gate) bb = bubble;
                        if (bb != null) try { bb.BeginInvoke(new Action(delegate { bb.FollowWindow(from, to); })); } catch { }
                    };
                    follower.Start();
                    var c = view.Crop;
                    E2e.Write("window-capture.json", string.Format("{{\"monitor_x\":{0},\"monitor_y\":{1},\"crop_x\":{2},\"crop_y\":{3},\"crop_w\":{4},\"crop_h\":{5},\"out_w\":{6},\"out_h\":{7}}}",
                        mon.Bounds.X, mon.Bounds.Y, c.X, c.Y, c.Width, c.Height, spec.Output.Width, spec.Output.Height));
                }
                var clock = Stopwatch.StartNew();
                double recorded = 0;
                // Room for the audio track as soon as audio was asked for (the sources may still be starting).
                long cap = VideoCap(o.PartBytes, maxSeconds, o.Mic || o.SystemAudio, o.Local), bytes = 0;
                var videos = new List<string>();
                var segs = new List<Segment>();
                for (int seg = 0; ; seg++)
                {
                    int left = maxSeconds - (int)Math.Floor(clock.Elapsed.TotalSeconds);
                    if (left < 1) break;
                    spec.Monitor = mon;
                    spec.MaxSeconds = left;
                    spec.MaxBytes = cap - bytes;
                    spec.Video = Path.Combine(dir, id + ".s" + seg + ".mp4");
                    spec.Progress = new FfProgress();
                    spec.Progress.OnFirstFrame = delegate { times.Mark("t_first_frame"); };
                    temps.Add(spec.Video);
                    var segClock = Stopwatch.StartNew();
                    double launched = Clock.Now();
                    times.Mark("t_ffmpeg_launch");
                    bool fast;
                    Process p = StartSegment(spec, follower, segClock, out fast);
                    if (seg == 0)
                    {
                        times.Mark("t_started");
                        owner.SendStatus(id, "recording", null);
                        var r = Recording;
                        if (r != null) ThreadPool.QueueUserWorkItem(delegate { r(); });
                        keeper.Release(); // the capture is up: the warm ffmpeg is no longer needed until the next recording
                        audioJoin();
                        if (micP != null && !MicRunning(mic, micP, micProgress, micLaunched))
                        {
                            micP = null;
                            lock (gate) { micProc = null; micMutes = null; }
                            SetPillSources(false, system != null);
                        }
                    }
                    // Record Skills only: Desktop Duplication that stays up but delivers no frame (a display that is off
                    // or asleep) is restarted with gdigrab once FirstFrameFallbackMs have passed since its launch.
                    if (FirstFrameFallback(o.Local, fast, spec.Progress.FirstFrame.IsSet, p.HasExited) && !FirstFrameWithin(p, spec.Progress))
                    {
                        bool stopped;
                        lock (gate) stopped = stopRequested;
                        if (!stopped)
                        {
                            Log.Write("ddagrab gave no frame in " + FirstFrameFallbackMs + " ms, falling back to gdigrab");
                            try { p.Kill(); p.WaitForExit(3000); } catch (Exception e) { Log.Write("ddagrab kill: " + e.Message); }
                            if (follower != null) follower.Detach();
                            fast = false;
                            segClock.Restart();
                            launched = Clock.Now();
                            spec.Progress = Fresh(spec.Progress);
                            p = LaunchGdi(spec, follower);
                        }
                    }
                    p.WaitForExit(); // the parameterless wait also drains the redirected -progress output
                    // Desktop Duplication that fails within 2 s of its launch after its first frame: the next video path
                    // (StartSegment skips the failed one), or gdigrab when the cpu path was the one that failed.
                    if (fast && p.ExitCode != 0 && (p.ExitTime - p.StartTime).TotalSeconds < 2)
                    {
                        Log.Write("video path " + spec.Path + " failed after its first frame (" + p.ExitCode + ")");
                        segClock.Restart();
                        spec.Progress = Fresh(spec.Progress);
                        if (spec.Path != VideoChain.Cpu)
                        {
                            failedPaths.Add(PathKey(spec.Path, spec.Monitor.Bounds.Size, spec.Encoder));
                            p = StartSegment(spec, follower, segClock, out fast);
                        }
                        else
                        {
                            Log.Write("ddagrab failed, falling back to gdigrab");
                            p = LaunchGdi(spec, follower);
                        }
                        p.WaitForExit();
                    }
                    recorded += segClock.Elapsed.TotalSeconds;
                    lock (gate) ff = null;
                    if (follower != null) follower.Detach();
                    if (File.Exists(spec.Video) && new FileInfo(spec.Video).Length >= 1024)
                    {
                        videos.Add(spec.Video);
                        bytes += new FileInfo(spec.Video).Length;
                        var pr = spec.Progress;
                        segs.Add(pr.Valid ? new Segment(pr.T0, pr.Last) : new Segment(launched, segClock.Elapsed.TotalSeconds));
                        if (!pr.Valid) Log.Write("no ffmpeg progress for segment " + seg + "; audio timing estimated from the launch");
                        else Log.Write("timing: segment " + seg + " " + pr.Describe() + ", " + new FileInfo(spec.Video).Length + " bytes");
                    }
                    MonitorInfo next;
                    lock (gate) { next = stopRequested ? null : switchTo; switchTo = null; }
                    if (next == null || follower == null) break;
                    mon = next;
                    spec.Region = follower.ViewOn(mon);
                    Log.Write("window: moved to monitor " + mon.Index + " (" + mon.Label + "); recording continues there");
                }
                if (follower != null) follower.Stop();
                audioJoin();
                if (system != null) system.Stop();
                lock (gate) micProc = null;
                StopProcess(micP);
                var micSpans = mutes.Spans();
                ClosePill();
                if (videos.Count == 0) throw new Exception("CAPTURE_FAILED");
                bool hasMic = micP != null && File.Exists(micWav) && new FileInfo(micWav).Length > 1024, hasSys = system != null && system.Seconds > 0;
                if (!hasMic && !hasSys) Join(videos, video);
                else
                {
                    string silentVideo = Path.Combine(dir, id + ".v.mp4");
                    temps.Add(silentVideo);
                    Join(videos, silentVideo);
                    if (hasMic && !micProgress.Valid) Log.Write("no ffmpeg progress for the mic; its timing estimated from the launch");
                    // The WAV's own length (its samples at 48 kHz mono s16) against the mic's out_time: a mic whose clock
                    // runs off 48 kHz shows here as a difference that grows with the recording's length.
                    if (hasMic && micProgress.Valid) Log.Write("timing: mic " + micProgress.Describe() + ", samples " + ((new FileInfo(micWav).Length - 44) / 96000.0).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " s");
                    double micStart = micProgress.Valid ? micProgress.T0 : micLaunched;
                    // The video does not open before the mic: when the mic's first sample came after the first frame (its
                    // ffmpeg is launched first but takes longer to deliver), the video's head is cut off at the first
                    // keyframe after it (StartScreen forces one every ~100 ms early on), at most AudioMath.MaxTrim. System
                    // audio never trims (loopback can start seconds late when nothing plays): the mix delays it instead.
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    double micAt = hasMic ? micStart : double.NaN, late = micAt - segs[0].WallStart, trim = 0;
                    if (late > 0)
                    {
                        bool capped;
                        trim = AudioMath.StartTrim(segs[0].WallStart, micAt, owner.Capture.Keyframes(silentVideo, AudioMath.MaxTrim + 0.5), out capped);
                        if (trim >= AudioMath.Length(segs)) trim = 0; // a recording shorter than the trim keeps its frames
                        Log.Write(capped
                            ? "timing: mic late " + (late * 1000).ToString("0", inv) + " ms, capped; video starts at its keyframe at " + (trim * 1000).ToString("0", inv)
                                + " ms, mic delayed " + ((late - trim) * 1000).ToString("0", inv) + " ms"
                            : "timing: mic starts " + (late * 1000).ToString("0", inv) + " ms after the first frame; video starts at its keyframe at " + (trim * 1000).ToString("0", inv) + " ms");
                    }
                    segs = AudioMath.TrimStart(segs, trim);
                    if (hasSys && system.StartTime > segs[0].WallStart)
                        Log.Write("timing: system audio starts " + ((system.StartTime - segs[0].WallStart) * 1000).ToString("0", inv) + " ms after the video; delayed");
                    MixAudio(silentVideo, trim, hasMic ? micWav : null, micStart, hasSys ? system : null, micSpans, segs, video, audio);
                    // The transcription WAV (16 kHz mono s16) is on the trimmed timeline: as long as the stored duration.
                    if (File.Exists(audio))
                        Log.Write("timing: trimmed length " + AudioMath.Length(segs).ToString("0.000", inv) + " s, transcription WAV " + ((new FileInfo(audio).Length - 44) / 32000.0).ToString("0.000", inv) + " s");
                }
                if (videos.Count > 1) Log.Write("joined " + videos.Count + " segments");
                owner.SendStatus(id, "uploading", null);
                // Video length from ffmpeg's own progress (the stopwatch also counts ffmpeg's start-up).
                double length = AudioMath.Length(segs);
                // The transcription WAV exists only with a mic (transcripts are mic-only); system audio alone is in the video.
                owner.Deliver(id, video, audio, hasMic, hasSys, uploadToken, Math.Min(length > 0 ? length : recorded, maxSeconds), o.PartBytes);
            }
            catch (Exception e)
            {
                Log.Write("recording failed: " + e.Message);
                owner.SendStatus(id, "failed", e.Message.Length > 100 ? e.Message.Substring(0, 100) : e.Message);
            }
            finally
            {
                if (follower != null) follower.Stop();
                JoinAudio(audioUp); // a failure before the capture was up: the sources may still be starting
                if (system != null) system.Stop();
                StopProcess(micP);
                ClosePill();
                // Raw mic/system WAVs (temps) and the mixed files never outlive the recording.
                TryDelete(video);
                TryDelete(audio);
                foreach (var f in temps) TryDelete(f);
                keeper.Release();
                lock (gate) { currentId = null; ff = null; micProc = null; stopRequested = false; switchTo = null; sys = null; micMutes = null; keeper.Resume(); }
                times.Flush();
                Native.TrimWorkingSet();
                keeper.Fill(); // none when a new recording has paused it meanwhile
                var done = Finished;
                if (done != null) try { done(); } catch (Exception e) { Log.Write("after recording: " + e.Message); }
            }
        }

        /// Waits for the system audio / mic start (Run); its own failures are logged there, so this only logs the unexpected.
        static void JoinAudio(System.Threading.Tasks.Task audioUp)
        {
            if (audioUp == null) return;
            try { audioUp.Wait(); }
            catch (Exception e) { Log.Write("audio start: " + e.GetBaseException().Message); }
        }

        /// Mixes mic and system audio into the video's single AAC track (and, with a mic, the mic-only transcription WAV).
        /// The mic's muted spans are silenced exactly (100 ms early, 50 ms late, on top of the live mute); the system WAV is already zero there.
        void MixAudio(string silentVideo, double trim, string micWav, double micStart, LoopbackCapture system, List<Span> micMuted, List<Segment> segs, string video, string audio)
        {
            var spans = AudioMath.ToTimeline(micMuted, segs, 0.1, 0.05);
            var micSlices = micWav != null ? AudioMath.Slices(segs, micStart) : null;
            var slices = system != null ? AudioMath.Slices(segs, system.StartTime) : null;
            int micIn = micWav != null ? 1 : -1, sysIn = system != null ? (micWav != null ? 2 : 1) : -1;
            string filter = AudioMath.MixFilter(micIn, spans, micSlices, sysIn, slices);
            var sw = Stopwatch.StartNew();
            owner.Capture.MixAudio(silentVideo, trim, micWav, system != null ? system.PathName : null, filter, video, audio);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Log.Write("audio mixed in " + sw.ElapsedMilliseconds + " ms (" + (micWav != null ? "mic, offset " + micSlices[0].Start.ToString("0.000", inv) + " s" : "")
                + (micWav != null && system != null ? " + " : "")
                + (system != null ? "system audio, offset " + (slices[0].Start).ToString("0.000", inv) + " s" : "") + ", mic muted spans " + spans.Count + ")");
            if (E2e.On)
            {
                // Where the mutes landed in the video (seconds), for the e2e level checks.
                var sysWall = system != null ? system.Mutes.Spans().ConvertAll(x => new Span(x.Start + system.StartTime, x.End + system.StartTime)) : new List<Span>();
                var sysSpans = AudioMath.ToTimeline(sysWall, segs, 0, 0);
                var micExact = AudioMath.ToTimeline(micMuted, segs, 0, 0);
                E2e.Write("audio-mix.json", "{\"filter\":" + Json.Esc(filter) + ",\"mic_muted\":" + Json.Esc(string.Join(",", micExact.ConvertAll(x => x.ToString())))
                    + ",\"sys_muted\":" + Json.Esc(string.Join(",", sysSpans.ConvertAll(x => x.ToString())))
                    + ",\"sys_device\":" + Json.Esc(system != null ? system.Device : "") + ",\"sys_format\":" + Json.Esc(system != null ? system.Format : "")
                    + ",\"sys_switches\":" + (system != null ? system.Switches : 0) + ",\"sys_losses\":" + (system != null ? system.Losses : 0) + "}");
            }
        }

        public const int FirstFrameFallbackMs = 3000;

        /// Whether a segment qualifies for the first-frame fallback to gdigrab: a local recording (Record Skills),
        /// captured with Desktop Duplication, that has neither encoded a frame nor exited.
        public static bool FirstFrameFallback(bool local, bool fast, bool firstFrame, bool exited)
        {
            return local && fast && !firstFrame && !exited;
        }

        /// Waits for the segment's first encoded frame until FirstFrameFallbackMs after its launch. False when none came.
        static bool FirstFrameWithin(Process p, FfProgress progress)
        {
            while (!progress.FirstFrame.Wait(50))
            {
                if (p.HasExited) return progress.FirstFrame.IsSet;
                if ((DateTime.Now - p.StartTime).TotalMilliseconds >= FirstFrameFallbackMs) return false;
            }
            return true;
        }

        /// Starts ffmpeg for one segment and returns once it has encoded its first frame (or exited, or run 2 s without
        /// one). Desktop Duplication through each VideoChain path in turn (GPU first), gdigrab when all of them exit with an
        /// error before that (Run also falls back when one fails later within 2 s). A path that failed is not tried again
        /// for that source size and encoder. When gdigrab fails too and the encoder came from the probe, the encoders are
        /// probed again and the segment starts over once with the new pick.
        Process StartSegment(CaptureSpec spec, WindowFollower follower, Stopwatch segClock, out bool fast)
        {
            var mon = spec.Monitor;
            var src = mon.Bounds.Size;
            Process p = null;
            for (int attempt = 0; ; attempt++)
            {
                fast = owner.Capture.CanUseFastPath(mon);
                bool failed = true;
                if (fast)
                {
                    foreach (var path in VideoChain.Candidates(src, spec.Region.HasValue, true, spec.Encoder, owner.Cfg.VideoPath, gpu))
                    {
                        string key = PathKey(path, src, spec.Encoder);
                        if (path != VideoChain.Cpu && failedPaths.Contains(key)) continue;
                        spec.Path = path;
                        if (!spec.Region.HasValue) spec.Output = VideoChain.Output(path, src);
                        p = Launch(spec, true, follower);
                        failed = FailedEarly(p, spec.Progress);
                        if (!failed) break;
                        Log.Write("video path " + path + " failed (" + p.ExitCode + ")");
                        if (path != VideoChain.Cpu) failedPaths.Add(key);
                        segClock.Restart();
                        spec.Progress = Fresh(spec.Progress);
                    }
                    if (failed)
                    {
                        Log.Write("ddagrab failed, falling back to gdigrab");
                        fast = false;
                    }
                }
                if (!fast)
                {
                    p = LaunchGdi(spec, follower);
                    failed = FailedEarly(p, spec.Progress);
                }
                string pinned = owner.Cfg.Encoder;
                if (!failed || attempt > 0 || (pinned != null && pinned != "auto")) break;
                string next = owner.Capture.ProbeEncoder(true);
                if (next == spec.Encoder) break;
                Log.Write("capture failed (" + p.ExitCode + ") with " + spec.Encoder + "; starting over with " + next);
                spec.Encoder = next;
                gpu = owner.Capture.ProbeGpu(next);
                segClock.Restart();
                spec.Progress = Fresh(spec.Progress);
            }
            Log.Write("video path: " + spec.Path + " (" + src.Width + "x" + src.Height + " -> " + spec.Output.Width + "x" + spec.Output.Height + ")");
            var b = mon.Bounds;
            string region = "";
            if (spec.Region.HasValue)
            {
                var c = spec.Region.Value.Crop;
                region = ", window crop " + c.Width + "x" + c.Height + "+" + c.X + "+" + c.Y + " -> " + spec.Output.Width + "x" + spec.Output.Height;
            }
            Log.Write("capture started (" + (fast ? "ddagrab output_idx=" + mon.OutputIdx : "gdigrab " + b.Width + "x" + b.Height + "+" + b.X + "+" + b.Y)
                + ", " + spec.Encoder + ", monitor " + mon.Index + " " + mon.Label + region + ")");
            var cr = spec.Region.HasValue ? spec.Region.Value.Crop : new Rectangle(Point.Empty, b.Size);
            E2e.Write("capture.json", string.Format("{{\"monitor_x\":{0},\"monitor_y\":{1},\"monitor_w\":{2},\"monitor_h\":{3},\"crop_x\":{4},\"crop_y\":{5},\"crop_w\":{6},\"crop_h\":{7},\"fast\":{8},\"encoder\":{9},\"path\":{10}}}",
                b.X, b.Y, b.Width, b.Height, cr.X, cr.Y, cr.Width, cr.Height, fast ? "true" : "false", Json.Esc(spec.Encoder), Json.Esc(spec.Path)));
            return p;
        }

        /// Waits for the capture's first encoded frame, at most 2 s. True when ffmpeg exited with an error before it.
        /// Desktop Duplication delivers its first frame only once the screen is presented again, so the pill repaints
        /// meanwhile (no visible change); on a still screen the wait would otherwise last until its next 80 ms frame.
        bool FailedEarly(Process p, FfProgress progress)
        {
            var sw = Stopwatch.StartNew();
            while (!progress.FirstFrame.Wait(30))
            {
                if (p.HasExited) return p.ExitCode != 0 && !progress.FirstFrame.IsSet;
                if (sw.ElapsedMilliseconds >= 2000) return false;
                ControlPill f;
                lock (gate) f = pill;
                if (f != null) try { f.BeginInvoke(new Action(f.Repaint)); } catch { }
            }
            return false;
        }

        Process Launch(CaptureSpec spec, bool fast, WindowFollower follower)
        {
            var p = owner.Capture.StartScreen(spec, fast);
            bool stop;
            lock (gate) { ff = p; stop = stopRequested; }
            if (follower != null) follower.Attach(p, spec.Monitor, spec.Region.Value);
            if (stop) StopProcess(p); // Stop arrived while ffmpeg was starting
            return p;
        }

        /// Waits until the mic's ffmpeg is running (its first progress line), at most 2 s after its launch. False when it
        /// exited instead (the recording goes on without it).
        static bool MicRunning(AvDevice mic, Process p, FfProgress progress, double launched)
        {
            while (!progress.Valid && !p.HasExited && Clock.Now() - launched < 2) Thread.Sleep(50);
            if (p.HasExited)
            {
                Log.Write("mic " + mic.Name + " failed to start (" + p.ExitCode + "); recording without it");
                return false;
            }
            Log.Write("mic " + mic.Name + " started (own process, " + (progress.Valid ? "first audio " + Math.Round((progress.T0 - launched) * 1000) + " ms after its launch" : "no audio yet") + ")");
            return true;
        }

        /// gdigrab, the compatibility path (always the cpu chain).
        Process LaunchGdi(CaptureSpec spec, WindowFollower follower)
        {
            spec.Path = VideoChain.Cpu;
            if (!spec.Region.HasValue) spec.Output = VideoChain.Output(VideoChain.Cpu, spec.Monitor.Bounds.Size);
            return Launch(spec, false, follower);
        }

        static string PathKey(string path, Size source, string encoder) { return path + " " + source.Width + "x" + source.Height + " " + encoder; }

        /// A new progress reader for a relaunch, still reporting the recording's first frame.
        static FfProgress Fresh(FfProgress old) { return new FfProgress { OnFirstFrame = old.OnFirstFrame }; }

        void Join(List<string> parts, string output)
        {
            if (parts.Count == 1) File.Move(parts[0], output);
            else owner.Capture.Concat(parts, output);
        }

        static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

        // One long-lived STA thread hosts every pill and bubble. WinForms binds SystemEvents to the first UI thread;
        // letting that thread exit makes the next window hang, so it is created once (on first recording) and kept.
        static Control ui;

        static Control UiThread()
        {
            if (ui != null) return ui;
            var ready = new ManualResetEvent(false);
            var t = new Thread(delegate ()
            {
                ui = new Control();
                ui.CreateControl();
                ready.Set();
                Application.Run();
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            ready.WaitOne();
            return ui;
        }

        /// The pill goes on the recorded monitor (for a window, the monitor holding most of it).
        void ShowPill(MonitorInfo mon, List<MonitorInfo> monitors)
        {
            var shown = new ManualResetEvent(false);
            UiThread().BeginInvoke(new Action(delegate
            {
                var f = new ControlPill(owner.Cfg, mon, monitors);
                f.StopClicked += delegate { string id = CurrentId; if (id != null) ThreadPool.QueueUserWorkItem(delegate { Stop(id); }); };
                f.MuteChanged += SetMute;
                f.Shown += delegate
                {
                    lock (gate) pill = f;
                    f.Repaint();
                    if (E2e.On) using (var b = f.Snapshot()) E2e.Save(b, "pill.png");
                    f.E2eRect();
                    shown.Set();
                };
                f.FormClosed += delegate { f.Dispose(); };
                f.Show();
            }));
            // The indicator must be visible before capture starts. It is shown and painted now, and ffmpeg (launched next)
            // takes several hundred ms to create its process and open its inputs before it grabs a frame, so capture
            // still starts after it is on screen without the 150 ms pause this used to add.
            if (!shown.WaitOne(10000)) throw new Exception("PILL_FAILED");
        }

        /// Closes the pill (and the bubble) however the recording ended: Stop on the pill, stop_recording, max length,
        /// a closed window or a failure. Run calls it on every path.
        void ClosePill()
        {
            CloseBubble();
            ControlPill f;
            lock (gate) { f = pill; pill = null; }
            if (f == null) return;
            try { f.BeginInvoke(new Action(f.Close)); } catch { }
        }

        /// Opens the camera and shows the bubble on a thread of its own, right away: the camera's ffmpeg starts together
        /// with the screen capture, no longer after its first frame (it used to wait for that, or 3 s), so the bubble is
        /// up about one camera-open after the start command instead of first frame + camera-open. The tradeoff: the two
        /// ffmpeg processes opening DirectShow and Desktop Duplication at once slow each other's start by ~0.3 s. The
        /// screen path still never waits for the camera. Marks t_bubble (or settles it) when done.
        void StartBubble(Func<List<AvDevice>> cameras, WebcamOpts cam, MonitorInfo mon, Rectangle? inside, StartTimes times)
        {
            int gen;
            lock (gate) gen = bubbleGen;
            BubbleThread(delegate { return ShowBubble(cameras, cam, mon, inside, gen); }, times);
        }

        /// The bubble's own thread: show() at once (nothing awaited first), then t_bubble when it showed, else settled.
        internal static Thread BubbleThread(Func<bool> show, StartTimes times)
        {
            var t = new Thread(delegate ()
            {
                bool shown = false;
                try { shown = show(); }
                catch (Exception e) { Log.Write("webcam: " + e.GetBaseException().Message + "; recording without the bubble"); }
                if (shown) times.Mark("t_bubble");
                else times.BubbleSettled();
            });
            t.IsBackground = true;
            t.Name = "bubble";
            t.Start();
            return t;
        }

        /// Shows the webcam bubble on the recorded monitor and waits until it is on screen. Returns false when it was not
        /// shown; a bubble whose recording ended meanwhile (bubbleGen moved on) is closed instead.
        bool ShowBubble(Func<List<AvDevice>> camerasOf, WebcamOpts cam, MonitorInfo mon, Rectangle? inside, int gen)
        {
            WebcamBubble b = null;
            try
            {
                var cameras = camerasOf(); // the device list (Run looks it up beside the screen's launch)
                if (cameras.Count == 0) { Log.Write("webcam: no dshow video device; recording without the bubble"); return false; }
                AvDevice want = cam.Camera != null ? DeviceMatch.Av(cameras, cam.Camera) : null;
                AvDevice dev = want ?? DeviceMatch.Av(cameras, owner.Cfg.Camera) ?? cameras[0];
                if (cam.Camera != null && want == null) Log.Write("webcam: camera \"" + cam.Camera + "\" is not in the inventory, using " + dev.Name);
                // Per-recording shape/size from start_recording, else what was last chosen on the PC.
                bool rect = (cam.Shape ?? owner.Cfg.Shape) == "rect";
                int px = cam.Pct > 0 ? WebcamBubble.PxForPercent(cam.Pct, mon.Bounds.Size, mon.Dpi, rect) : cam.Px > 0 ? cam.Px : owner.Cfg.WebcamPx;
                lock (gate) if (gen != bubbleGen) return false;
                UiThread().Invoke(new Action(delegate
                {
                    b = new WebcamBubble(owner.Cfg, owner.Capture, cameras, dev, px, rect, mon.Bounds, mon.WorkArea, inside);
                    b.StartCamera();
                }));
                bool current;
                lock (gate) { current = gen == bubbleGen; if (current) bubble = b; }
                if (!current) { CloseOwnBubble(b); return false; }
                int got = WaitHandle.WaitTimeout;
                for (int waited = 0; waited < 8000 && got == WaitHandle.WaitTimeout; waited += 100)
                {
                    lock (gate) if (gen != bubbleGen) return false; // the recording ended; CloseBubble closed it
                    got = WaitHandle.WaitAny(new WaitHandle[] { b.ShownEvent, b.FailedEvent }, 100);
                }
                if (got != 0)
                {
                    Log.Write("webcam: bubble not shown (" + (b.LastError.Length > 0 ? b.LastError : "camera timeout") + "); recording without it");
                    CloseOwnBubble(b);
                    return false;
                }
                Log.Write("webcam bubble shown (" + dev.Name + ", " + px + " px, " + (rect ? "rect" : "circle") + ", mirror " + (owner.Cfg.Mirror ? "on" : "off") + ")");
                return true;
            }
            catch (Exception e)
            {
                Log.Write("webcam: " + e.Message + "; recording without the bubble");
                if (b != null) CloseOwnBubble(b);
                return false;
            }
        }

        void CloseBubble()
        {
            WebcamBubble b;
            lock (gate) { b = bubble; bubble = null; bubbleGen++; }
            if (b == null) return;
            try { ui.BeginInvoke(new Action(b.Shutdown)); } catch { }
        }

        /// Closes this bubble only (a later recording may already have its own).
        void CloseOwnBubble(WebcamBubble b)
        {
            lock (gate) if (bubble == b) bubble = null;
            try { ui.BeginInvoke(new Action(b.Shutdown)); } catch { }
        }

        public static void Upload(string server, string id, string video, string audio, bool hasTranscript, bool hasSystemAudio, string token, double duration, long partBytes)
        {
            string baseUrl = server.TrimEnd('/') + "/upload/" + id + "/";
            var up = new Uploader(delegate (string method, string path, string file, long offset, long count, string json)
            {
                return Http(baseUrl + path, method, token, file, offset, count, json);
            }, partBytes);
            Send(up, video, audio, hasTranscript, hasSystemAudio, duration);
            Log.Write("uploaded " + id);
        }

        /// The requests of one upload: the video, the transcription WAV (the mic only) when there is one, then complete. No
        /// mic = no WAV: no audio request at all, and complete as always (the server stores it without a transcript).
        public static void Send(Uploader up, string video, string audio, bool hasTranscript, bool hasSystemAudio, double duration)
        {
            up.File("video", video, new FileInfo(video).Length);
            if (hasTranscript && audio != null && File.Exists(audio) && new FileInfo(audio).Length > 44) up.File("audio", audio, new FileInfo(audio).Length);
            else Log.Write("upload: no transcription audio (" + (hasTranscript ? "the WAV is empty or missing" : "no mic") + "); video only");
            up.Complete("{\"duration_s\":" + duration.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + ",\"has_system_audio\":" + (hasSystemAudio ? "true" : "false") + "}");
        }

        /// One keyframe JPEG (Stills) to /upload/<id>/{path}, with the recording's upload token. 30 s at most, no retries.
        public static int PutStill(string server, string id, string token, string path, string jpg)
        {
            return Http(server.TrimEnd('/') + "/upload/" + id + "/" + path, "PUT", token, jpg, 0, new FileInfo(jpg).Length, null, 30000);
        }

        /// The request's Content-Type: JSON bodies application/json; files image/jpeg under /keyframes/, video/mp4 when the
        /// URL has "/video", else audio/wav.
        public static string ContentType(string url, bool hasFile)
        {
            if (!hasFile) return "application/json";
            if (url.Contains("/keyframes/")) return "image/jpeg";
            return url.Contains("/video") ? "video/mp4" : "audio/wav";
        }

        /// One request: bytes [offset, offset + count) of file streamed from disk (never buffered), else the json body.
        /// Returns the HTTP status, 0 when there was no response (logged).
        static int Http(string url, string method, string token, string file, long offset, long count, string json, int timeoutMs = 600000)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.ContentType = ContentType(url, file != null);
                req.AllowWriteStreamBuffering = false;
                req.SendChunked = false;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Headers["Authorization"] = "Bearer " + token;
                byte[] body = file == null ? Encoding.UTF8.GetBytes(json ?? "") : null;
                req.ContentLength = file == null ? body.Length : count;
                using (var s = req.GetRequestStream())
                {
                    if (file == null) s.Write(body, 0, body.Length);
                    else
                        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
                        {
                            fs.Seek(offset, SeekOrigin.Begin);
                            var buf = new byte[65536];
                            for (long left = count; left > 0; )
                            {
                                int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                                if (n <= 0) throw new IOException("file shorter than expected");
                                s.Write(buf, 0, n);
                                left -= n;
                            }
                        }
                }
                using (var res = (HttpWebResponse)req.GetResponse()) return (int)res.StatusCode;
            }
            catch (WebException e)
            {
                var res = e.Response as HttpWebResponse;
                if (res != null) using (res) return (int)res.StatusCode;
                Log.Write("upload " + method + " " + url.Substring(url.IndexOf("/upload/")) + ": " + e.Message);
                return 0;
            }
        }
    }

    /// The upload policy of one recording's files (pure: HTTP goes through Send, waits through Sleep; the selftest drives it
    /// with failures). A file up to the part size (or any file when the server sent none) is one PUT. A larger one goes
    /// up in parts through a multipart upload: create, PUT parts 1..N in order (a failed part is sent again
    /// with the same number), complete {parts: N}. A 502 means the server aborted the multipart upload: start over from
    /// create.
    /// One install, several Record Skills accounts (hello "multi_account", 0.6.0): which account each recording belongs to, and
    /// the one-recording-per-machine rule across accounts.
    class Uploader
    {
        /// One request to /upload/:id/{path}. Body: bytes [offset, offset + count) of file, else json. Returns the HTTP
        /// status, 0 when there was no response.
        public delegate int SendFn(string method, string path, string file, long offset, long count, string json);

        /// Tries of one request (after no response or a 5xx), and multipart uploads started per file.
        public const int Attempts = 3, Restarts = 3;
        readonly SendFn send;
        readonly long partBytes;
        public Action<int> Sleep = Thread.Sleep;

        public Uploader(SendFn send, long partBytes) { this.send = send; this.partBytes = partBytes; }

        /// [offset, count] of each part: every part but the last is partBytes, the last holds the rest (1..partBytes).
        public static List<long[]> Parts(long length, long partBytes)
        {
            var l = new List<long[]>();
            for (long o = 0; o < length; o += partBytes) l.Add(new[] { o, Math.Min(partBytes, length - o) });
            return l;
        }

        /// kind = "video" | "audio".
        public void File(string kind, string file, long length)
        {
            if (partBytes <= 0 || length <= partBytes) { Call("PUT", kind, file, 0, length, null, false); return; }
            var parts = Parts(length, partBytes);
            for (int r = 0; r < Restarts; r++)
            {
                if (r > 0) Log.Write(kind + ": the server aborted the multipart upload; starting it again");
                if (Call("POST", kind + "/mp", null, 0, 0, "{\"total_bytes\":" + length + "}", true) == 502) continue;
                bool aborted = false;
                for (int i = 0; i < parts.Count && !aborted; i++)
                    aborted = Call("PUT", kind + "/mp/" + (i + 1), file, parts[i][0], parts[i][1], null, true) == 502;
                if (aborted || Call("POST", kind + "/mp/complete", null, 0, 0, "{\"parts\":" + parts.Count + "}", true) == 502) continue;
                Log.Write(kind + ": " + length + " bytes in " + parts.Count + " parts of up to " + partBytes);
                return;
            }
            throw new Exception("UPLOAD_FAILED: " + kind + " multipart upload aborted " + Restarts + " times");
        }

        public void Complete(string json) { Call("POST", "complete", null, 0, 0, json, false); }

        /// Sends one request, again (the same request) after no response or a 5xx. A 4xx is final (thrown); a 502 is
        /// returned when abortable (the multipart upload is gone).
        int Call(string method, string path, string file, long offset, long count, string json, bool abortable)
        {
            int st = 0;
            for (int a = 0; a < Attempts; a++)
            {
                if (a > 0) Sleep(2000 * a);
                st = send(method, path, file, offset, count, json);
                if (st >= 200 && st < 300) return st;
                if (abortable && st == 502) return st;
                if (st >= 400 && st < 500) throw new Exception("UPLOAD_REJECTED_" + st);
            }
            throw new Exception("UPLOAD_FAILED: " + method + " " + path + " (" + (st == 0 ? "no response" : st.ToString()) + ")");
        }
    }

    /// End-of-recording keyframes (hello "keyframes", docs/keyframes.md): once the MP4 upload has succeeded, up to Count
    /// evenly spaced JPEG stills of the final MP4 go up one PUT each, /upload/<id>/keyframes/<n>?t=<ms>. Best effort: a
    /// skipped, bad or refused still is logged and never fails the recording (Run never throws). The policy is pure; the
    /// ffmpeg probe, the frame grab and the PUT come in as delegates.
    static class Stills
    {
        public const int Count = 6, MaxWidth = 1280, Quality = 75;
        public const long MaxBytes = 1024 * 1024;
        public const double MinSeconds = 2.0;

        /// Frame times in ms from the start of the video: the centres of Count equal buckets, duration * (2i - 1) / (2 * Count)
        /// for i = 1..Count, floored to the ms. Never 0 (often a blank first frame) and never the exact end (a seek there
        /// returns no frame). None for a video shorter than MinSeconds (or of unknown length).
        public static List<long> Times(double seconds)
        {
            var l = new List<long>();
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < MinSeconds) return l;
            for (int i = 1; i <= Count; i++) l.Add((long)Math.Floor(seconds * 1000 * (2 * i - 1) / (2 * Count)));
            return l;
        }

        /// Why no stills are taken, or null to take them: no video track (audio only) or shorter than MinSeconds.
        public static string Skip(double seconds, bool hasVideo)
        {
            if (!hasVideo) return "audio only";
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < MinSeconds) return "shorter than 2 s";
            return null;
        }

        /// Reads ffmpeg -i's listing: the container duration ("Duration: 00:01:02.50", NaN when N/A or missing) and
        /// whether there is a video stream (a cover picture, "(attached pic)", is not one).
        public static void Probe(string info, out double seconds, out bool hasVideo)
        {
            seconds = double.NaN;
            hasVideo = false;
            foreach (var raw in (info ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("Duration: "))
                {
                    string v = line.Substring(10);
                    int comma = v.IndexOf(',');
                    if (comma >= 0) v = v.Substring(0, comma);
                    var p = v.Split(':');
                    double h, m, s;
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (p.Length == 3 && double.TryParse(p[0], System.Globalization.NumberStyles.Float, inv, out h)
                        && double.TryParse(p[1], System.Globalization.NumberStyles.Float, inv, out m)
                        && double.TryParse(p[2], System.Globalization.NumberStyles.Float, inv, out s))
                        seconds = h * 3600 + m * 60 + s;
                }
                else if (line.StartsWith("Stream #") && line.Contains(": Video: ") && !line.Contains("(attached pic)")) hasVideo = true;
            }
        }

        public enum Result { Stored, Unsupported, Failed }

        /// 2xx stored; 404 / 501 = this server has no keyframes route (yet): the rest are skipped without an error;
        /// anything else (no response = 0, other 4xx, 5xx) is a failure: logged, the rest skipped.
        public static Result Outcome(int status)
        {
            if (status >= 200 && status < 300) return Result.Stored;
            if (status == 404 || status == 501) return Result.Unsupported;
            return Result.Failed;
        }

        /// One still: its slot n (1..Count, kept when another slot's frame was bad), time and JPEG file.
        public class Frame
        {
            public int N;
            public long Ms;
            public string File;
        }

        /// One PUT of a JPEG to /upload/<id>/{path}. Returns the HTTP status, 0 when there was no response.
        public delegate int PutFn(string path, string file);

        /// The PUT's path under /upload/<id>/.
        public static string Route(Frame f) { return "keyframes/" + f.N + "?t=" + f.Ms; }

        /// The PUTs, in order, once each (no retries: the stills are a nice-to-have). Stops at the first one that is not
        /// stored. Returns the log line.
        public static string Send(PutFn put, List<Frame> frames)
        {
            int sent = 0;
            foreach (var f in frames)
            {
                int st;
                try { st = put(Route(f), f.File); }
                catch (Exception e) { Log.Write("keyframes: " + e.GetType().Name + " " + e.Message); st = 0; }
                var r = Outcome(st);
                if (r == Result.Stored) { sent++; continue; }
                if (r == Result.Unsupported) return "keyframes: not supported by this server (" + st + "); skipped";
                return "keyframes: " + sent + " of " + frames.Count + " sent; stopped at " + f.N + " (" + (st == 0 ? "no response" : "HTTP " + st) + ")";
            }
            return "keyframes: " + sent + " of " + frames.Count + " sent";
        }

        /// A file the PUT may carry: a JPEG (FF D8 FF) of 1 byte .. MaxBytes.
        public static bool Usable(string file)
        {
            try
            {
                var fi = new FileInfo(file);
                if (!fi.Exists || fi.Length < 3 || fi.Length > MaxBytes) return false;
                using (var s = fi.OpenRead()) return s.ReadByte() == 0xFF && s.ReadByte() == 0xD8 && s.ReadByte() == 0xFF;
            }
            catch { return false; }
        }

        /// The whole step for one uploaded recording: probe (info: ffmpeg -i's listing of video), skip or grab the stills
        /// (grab: video, ms, jpg; a frame that throws or is not Usable is logged and left out), PUT them, delete them.
        /// fallbackSeconds: the recording's own length when the probe shows none. Never throws; returns the log line.
        public static string Run(Func<string, string> info, Action<string, long, string> grab, PutFn put, string video, double fallbackSeconds, string dir, string id)
        {
            var frames = new List<Frame>();
            try
            {
                double seconds;
                bool hasVideo;
                Probe(info(video), out seconds, out hasVideo);
                if (double.IsNaN(seconds)) seconds = fallbackSeconds;
                string why = Skip(seconds, hasVideo);
                if (why != null) return "keyframes: skipped (" + why + ")";
                var times = Times(seconds);
                for (int i = 0; i < times.Count; i++)
                {
                    var f = new Frame { N = i + 1, Ms = times[i], File = Path.Combine(dir, id + ".k" + (i + 1) + ".jpg") };
                    try
                    {
                        grab(video, f.Ms, f.File);
                        if (Usable(f.File)) frames.Add(f);
                        else { Log.Write("keyframes: frame " + f.N + " at " + f.Ms + " ms is not a usable JPEG; left out"); TryDelete(f.File); }
                    }
                    catch (Exception e) { Log.Write("keyframes: frame " + f.N + " at " + f.Ms + " ms: " + e.Message + "; left out"); TryDelete(f.File); }
                }
                if (frames.Count == 0) return "keyframes: no usable frame; nothing sent";
                return Send(put, frames);
            }
            catch (Exception e) { return "keyframes: skipped (" + e.GetType().Name + " " + e.Message + ")"; }
            finally { foreach (var f in frames) TryDelete(f.File); }
        }

        /// An image file to a baseline JPEG at Quality.
        public static void Encode(string image, string jpg)
        {
            System.Drawing.Imaging.ImageCodecInfo codec = null;
            foreach (var c in System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()) if (c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid) codec = c;
            if (codec == null) throw new Exception("no JPEG encoder");
            using (var bmp = new Bitmap(image))
            using (var ps = new System.Drawing.Imaging.EncoderParameters(1))
            {
                ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Quality);
                bmp.Save(jpg, codec, ps);
            }
        }

        static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch { } }
    }
}
