using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace RecordSkills
{
    class SkillsJob
    {
        public string Video;
        public string Wav;
        public string OutRoot;
        public string Title;
        public DateTime Started;
        public string Ffmpeg, WhisperCli, Model;
        public long CapBytes;
        public Action<string> Log;
    }

    class SkillsCue
    {
        public double Start;
        public double End;
        public string Text;

        public SkillsCue(double start, double end, string text)
        {
            Start = start;
            End = end;
            Text = text;
        }
    }

    static class SkillsOutput
    {
        public const long DefaultCapBytes = 50000000;

        const string DefaultTitle = "Recording";
        const int MinVideoKbps = 120;
        const int MaxVideoKbps = 2500;
        const int AudioKbps = 96;
        const int MaxWidth = 1280;
        const int MaxHeight = 720;

        // ---------------------------------------------------------------- naming

        const string FolderPrefix = "Skill Recorded";
        const string PartialSuffix = ".partial";
        const string VideoFile = "video.mp4";

        static readonly string[] Months =
        {
            "January", "February", "March", "April", "May", "June",
            "July", "August", "September", "October", "November", "December",
        };

        static readonly object NameLock = new object();

        /// Whitespace and control characters become single spaces; none at either end.
        static string OneLine(string text)
        {
            StringBuilder sb = new StringBuilder(text.Length);
            bool pendingSpace = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c))
                {
                    pendingSpace = true;
                    continue;
                }
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                pendingSpace = false;
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// The transcript's heading: the title on one line, "Recording" when there is none.
        internal static string HeaderTitle(string raw)
        {
            string s = raw == null ? "" : OneLine(raw);
            return s.Length == 0 ? DefaultTitle : s;
        }

        /// "Skill Recorded (5, January)": the day without a leading zero and the English month, whatever the system language.
        internal static string FolderName(DateTime started)
        {
            return FolderPrefix + " (" + started.Day.ToString(CultureInfo.InvariantCulture) + ", " + Months[started.Month - 1] + ")";
        }

        internal static string UniqueName(string name, Func<string, bool> taken)
        {
            if (!taken(name)) return name;
            for (int n = 2; ; n++)
            {
                string candidate = name + " " + n.ToString(CultureInfo.InvariantCulture);
                if (!taken(candidate)) return candidate;
            }
        }

        static bool Exists(string path)
        {
            return Directory.Exists(path) || File.Exists(path);
        }

        /// A name in `root` that no folder, file or unfinished ".partial" folder has. Call under NameLock.
        static string FreeName(string root, DateTime started)
        {
            return UniqueName(FolderName(started), delegate(string n)
            {
                string p = Path.Combine(root, n);
                return Exists(p) || Exists(p + PartialSuffix);
            });
        }

        /// Builds one recording's folder in `root`: `fill` writes the files into "<name>.partial", which is renamed to
        /// "<name>" when it returns and deleted when it throws. Never writes into or replaces something that exists.
        internal static string SaveFolder(string root, DateTime started, Action<string> fill)
        {
            Directory.CreateDirectory(root);
            string name, partialDir;
            lock (NameLock)
            {
                name = FreeName(root, started);
                partialDir = Path.Combine(root, name) + PartialSuffix;
                Directory.CreateDirectory(partialDir);
            }
            try
            {
                fill(partialDir);
                lock (NameLock)
                {
                    // Something else may have taken the name while the folder was being built.
                    if (Exists(Path.Combine(root, name))) name = FreeName(root, started);
                    string finalDir = Path.Combine(root, name);
                    Directory.Move(partialDir, finalDir);
                    return finalDir;
                }
            }
            catch
            {
                try
                {
                    DeleteDirectory(partialDir);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        /// The finished recording folder in `root` with the newest video.mp4, or null when there is none.
        internal static string LatestFolder(string root)
        {
            string latest = null;
            DateTime latestTime = DateTime.MinValue;
            try
            {
                foreach (string dir in Directory.GetDirectories(root, FolderPrefix + "*"))
                {
                    if (dir.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    string video = Path.Combine(dir, VideoFile);
                    if (!File.Exists(video)) continue;
                    DateTime t = File.GetLastWriteTimeUtc(video);
                    if (latest != null && t <= latestTime) continue;
                    latest = dir;
                    latestTime = t;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return latest;
        }

        // ---------------------------------------------------------------- bitrate

        internal static int VideoKbps(long capBytes, double durationSeconds, int audioKbps)
        {
            if (durationSeconds <= 0) return MaxVideoKbps;
            double kbps = capBytes * 8.0 * 0.92 / durationSeconds / 1000.0 - audioKbps;
            if (kbps < MinVideoKbps) return MinVideoKbps;
            if (kbps > MaxVideoKbps) return MaxVideoKbps;
            return (int)Math.Floor(kbps);
        }

        internal static int NextLowerKbps(int kbps)
        {
            return Math.Max(MinVideoKbps, (int)Math.Floor(kbps * 0.75));
        }

        // ---------------------------------------------------------------- time

        internal static bool TryParseClock(string text, out double seconds)
        {
            seconds = 0;
            if (text == null) return false;
            string[] parts = text.Trim().Split(':');
            if (parts.Length < 2 || parts.Length > 3) return false;
            double total = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                double v;
                if (!double.TryParse(parts[i], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out v)) return false;
                total = total * 60 + v;
            }
            seconds = total;
            return true;
        }

        static long WholeMilliseconds(double seconds)
        {
            return seconds <= 0 ? 0 : (long)Math.Round(seconds * 1000.0);
        }

        static string D2(long v)
        {
            return v.ToString("00", CultureInfo.InvariantCulture);
        }

        internal static string ReadableTime(double seconds)
        {
            long total = WholeMilliseconds(seconds) / 1000;
            long h = total / 3600, m = total / 60 % 60, s = total % 60;
            if (h > 0) return h.ToString(CultureInfo.InvariantCulture) + ":" + D2(m) + ":" + D2(s);
            return D2(m) + ":" + D2(s);
        }

        internal static string VttTime(double seconds)
        {
            long ms = WholeMilliseconds(seconds);
            long total = ms / 1000;
            return D2(total / 3600) + ":" + D2(total / 60 % 60) + ":" + D2(total % 60) + "."
                + (ms % 1000).ToString("000", CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------------- ffmpeg -i parsing

        internal static double ParseDuration(string ffmpegInfo)
        {
            const string key = "Duration:";
            int at = ffmpegInfo == null ? -1 : ffmpegInfo.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) return -1;
            int from = at + key.Length;
            int end = ffmpegInfo.IndexOfAny(new char[] { ',', '\r', '\n' }, from);
            if (end < 0) end = ffmpegInfo.Length;
            double seconds;
            return TryParseClock(ffmpegInfo.Substring(from, end - from), out seconds) ? seconds : -1;
        }

        internal static bool HasAudioStream(string ffmpegInfo)
        {
            if (ffmpegInfo == null) return false;
            foreach (string line in ffmpegInfo.Split('\n'))
            {
                if (line.IndexOf("Stream #", StringComparison.Ordinal) >= 0 && line.IndexOf("Audio:", StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        /// "WxH" of the first video stream, or false when ffmpeg did not report one.
        internal static bool ParseVideoSize(string ffmpegInfo, out int width, out int height)
        {
            width = height = 0;
            if (ffmpegInfo == null) return false;
            foreach (string line in ffmpegInfo.Split('\n'))
            {
                if (line.IndexOf("Stream #", StringComparison.Ordinal) < 0 || line.IndexOf("Video:", StringComparison.Ordinal) < 0) continue;
                foreach (string part in line.Split(','))
                {
                    string t = part.Trim();
                    int sp = t.IndexOf(' ');
                    if (sp > 0) t = t.Substring(0, sp);
                    string[] wh = t.Split('x');
                    if (wh.Length == 2 && int.TryParse(wh[0], NumberStyles.None, CultureInfo.InvariantCulture, out width)
                        && int.TryParse(wh[1], NumberStyles.None, CultureInfo.InvariantCulture, out height) && width > 0 && height > 0)
                        return true;
                }
                width = height = 0;
                return false;
            }
            return false;
        }

        /// The ffmpeg scale filter that fits the source inside 1280x720 with even sides, never upscaling. No commas or quotes,
        /// so the argument survives both Windows and mono argument parsing.
        internal static string ScaleFilter(int width, int height)
        {
            if (width <= 0 || height <= 0) return "scale=w=" + MaxWidth + ":h=" + MaxHeight + ":force_original_aspect_ratio=decrease:force_divisible_by=2";
            double f = Math.Min(1.0, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));
            int w = Math.Max(2, (int)(width * f) / 2 * 2), h = Math.Max(2, (int)(height * f) / 2 * 2);
            return "scale=" + w.ToString(CultureInfo.InvariantCulture) + ":" + h.ToString(CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------------- VTT + markdown

        internal static string CleanCueText(string text)
        {
            string s = text.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
            for (;;)
            {
                int open = s.IndexOf('[');
                int close = open < 0 ? -1 : s.IndexOf(']', open);
                if (close < 0) break;
                s = s.Substring(0, open) + " " + s.Substring(close + 1);
            }
            s = OneLine(s);
            if (s.Length >= 2 && s[0] == '(' && s.IndexOf(')') == s.Length - 1) return "";
            return s;
        }

        internal static List<SkillsCue> ParseVtt(string vtt)
        {
            List<SkillsCue> cues = new List<SkillsCue>();
            if (vtt == null) return cues;
            string[] lines = vtt.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF').Split('\n');
            int i = 0;
            while (i < lines.Length)
            {
                string line = lines[i++];
                int arrow = line.IndexOf("-->", StringComparison.Ordinal);
                if (arrow < 0) continue;
                string[] right = line.Substring(arrow + 3).Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                double start = 0, end = 0;
                bool timed = right.Length > 0 && TryParseClock(line.Substring(0, arrow), out start) && TryParseClock(right[0], out end);
                StringBuilder text = new StringBuilder();
                while (i < lines.Length && lines[i].Trim().Length > 0 && lines[i].IndexOf("-->", StringComparison.Ordinal) < 0)
                {
                    text.Append(lines[i++]).Append(' ');
                }
                if (!timed) continue;
                string cleaned = CleanCueText(text.ToString());
                if (cleaned.Length > 0) cues.Add(new SkillsCue(start, end, cleaned));
            }
            return cues;
        }

        internal static string BuildVtt(List<SkillsCue> cues)
        {
            StringBuilder sb = new StringBuilder("WEBVTT\n");
            foreach (SkillsCue cue in cues)
            {
                sb.Append('\n').Append(VttTime(cue.Start)).Append(" --> ").Append(VttTime(cue.End)).Append('\n');
                sb.Append(cue.Text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")).Append('\n');
            }
            return sb.ToString();
        }

        internal static string BuildMarkdown(string title, DateTime started, double durationSeconds, List<SkillsCue> cues, bool hadAudio)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# ").Append(title).Append("\n\n");
            sb.Append("- Date: ").Append(started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("- Duration: ").Append(durationSeconds < 0 ? "unknown" : ReadableTime(durationSeconds)).Append("\n\n");
            if (cues.Count == 0)
            {
                sb.Append(hadAudio ? "No speech was detected in this recording.\n" : "This recording has no audio, so there is no transcript.\n");
                return sb.ToString();
            }
            foreach (SkillsCue cue in cues)
            {
                sb.Append('[').Append(ReadableTime(cue.Start)).Append("] ").Append(cue.Text).Append('\n');
            }
            return sb.ToString();
        }

        /// transcript.md always; transcript.vtt only when something was said.
        internal static void WriteTranscript(string dir, string title, DateTime started, double durationSeconds, List<SkillsCue> cues, bool hadAudio)
        {
            UTF8Encoding utf8 = new UTF8Encoding(false);
            File.WriteAllText(Path.Combine(dir, "transcript.md"), BuildMarkdown(HeaderTitle(title), started, durationSeconds, cues, hadAudio), utf8);
            if (cues.Count > 0) File.WriteAllText(Path.Combine(dir, "transcript.vtt"), BuildVtt(cues), utf8);
        }

        // ---------------------------------------------------------------- processes

        internal static string QuoteArg(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return arg;
            StringBuilder sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"') sb.Append('\\', backslashes * 2 + 1);
                else sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        static string JoinArgs(params string[] args)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(QuoteArg(a));
            }
            return sb.ToString();
        }

        static int Run(string exe, string arguments, out string output)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            StringBuilder captured = new StringBuilder();
            DataReceivedEventHandler onLine = delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (captured) captured.Append(e.Data).Append('\n');
            };

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += onLine;
                p.ErrorDataReceived += onLine;
                try
                {
                    p.Start();
                }
                catch (Win32Exception ex)
                {
                    throw new InvalidOperationException("Could not start " + exe + ": " + ex.Message, ex);
                }
                try
                {
                    p.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                p.StandardInput.Close();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                output = captured.ToString();
                return p.ExitCode;
            }
        }

        static void RunChecked(string what, string exe, string arguments)
        {
            string output;
            int code = Run(exe, arguments, out output);
            if (code == 0) return;
            string tail = output.Length > 800 ? output.Substring(output.Length - 800) : output;
            throw new InvalidOperationException(what + " failed (exit " + code.ToString(CultureInfo.InvariantCulture) + "): " + tail.Trim());
        }

        // ---------------------------------------------------------------- pipeline

        static void Encode(SkillsJob job, bool hasAudio, string scale, int videoKbps, string target)
        {
            string k = videoKbps.ToString(CultureInfo.InvariantCulture) + "k";
            string buf = (videoKbps * 2).ToString(CultureInfo.InvariantCulture) + "k";
            List<string> a = new List<string>(new string[] { "-hide_banner", "-nostdin", "-y", "-i", job.Video, "-map", "0:v:0" });
            if (hasAudio) a.AddRange(new string[] { "-map", "0:a:0" });
            a.AddRange(new string[] { "-vf", scale, "-c:v", "libx264", "-b:v", k, "-maxrate", k, "-bufsize", buf, "-pix_fmt", "yuv420p" });
            if (hasAudio) a.AddRange(new string[] { "-c:a", "aac", "-b:a", AudioKbps.ToString(CultureInfo.InvariantCulture) + "k" });
            a.AddRange(new string[] { "-movflags", "+faststart", "-f", "mp4", target });
            RunChecked("ffmpeg encode", job.Ffmpeg, JoinArgs(a.ToArray()));
        }

        static void EncodeWithinCap(SkillsJob job, bool hasAudio, string scale, double duration, long cap, string target, Action<string> log)
        {
            int kbps = VideoKbps(cap, duration, hasAudio ? AudioKbps : 0);
            for (;;)
            {
                log("Encoding video at " + kbps.ToString(CultureInfo.InvariantCulture) + " kbps");
                Encode(job, hasAudio, scale, kbps, target);
                long size = new FileInfo(target).Length;
                string sizeText = size.ToString(CultureInfo.InvariantCulture) + " bytes (cap " + cap.ToString(CultureInfo.InvariantCulture) + ")";
                if (size <= cap)
                {
                    log("video.mp4 is " + sizeText);
                    return;
                }
                if (kbps <= MinVideoKbps)
                {
                    log("video.mp4 is over the cap at the minimum bitrate, keeping it: " + sizeText);
                    return;
                }
                log("video.mp4 is over the cap, re-encoding lower: " + sizeText);
                kbps = NextLowerKbps(kbps);
            }
        }

        static List<SkillsCue> Transcribe(SkillsJob job, string wav, string workDir, Action<string> log)
        {
            if (string.IsNullOrEmpty(job.Model) || !File.Exists(job.Model))
                throw new FileNotFoundException("Whisper model not found: " + job.Model);
            string outBase = Path.Combine(workDir, "whisper");
            int threads = Math.Min(4, Environment.ProcessorCount);
            log("Transcribing " + wav);
            RunChecked("whisper-cli", job.WhisperCli, JoinArgs("-m", job.Model, "-f", wav, "-l", "en",
                "-t", threads.ToString(CultureInfo.InvariantCulture), "-np", "-ovtt", "-of", outBase));
            string vttPath = outBase + ".vtt";
            if (!File.Exists(vttPath)) throw new InvalidOperationException("whisper-cli did not write " + vttPath);
            return ParseVtt(File.ReadAllText(vttPath, Encoding.UTF8));
        }

        static void DeleteDirectory(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }

        public static string Process(SkillsJob job)
        {
            if (job == null) throw new ArgumentNullException("job");
            if (string.IsNullOrEmpty(job.Video) || !File.Exists(job.Video)) throw new FileNotFoundException("Source video not found: " + job.Video);
            if (string.IsNullOrEmpty(job.OutRoot)) throw new ArgumentException("OutRoot is required");
            if (string.IsNullOrEmpty(job.Ffmpeg)) throw new ArgumentException("Ffmpeg is required");

            Action<string> log = job.Log ?? delegate(string s) { };
            long cap = job.CapBytes > 0 ? job.CapBytes : DefaultCapBytes;
            string root = Path.GetFullPath(job.OutRoot);

            string info;
            Run(job.Ffmpeg, JoinArgs("-hide_banner", "-nostdin", "-i", job.Video), out info);
            double duration = ParseDuration(info);
            bool hasAudio = HasAudioStream(info);
            int srcW, srcH;
            ParseVideoSize(info, out srcW, out srcH);
            string scale = ScaleFilter(srcW, srcH);
            log("Source duration " + (duration < 0 ? "unknown" : ReadableTime(duration)) + ", audio stream: " + (hasAudio ? "yes" : "no"));

            string workDir = Path.Combine(Path.GetTempPath(), "record-skills-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(workDir);
                return SaveFolder(root, job.Started, delegate(string dir)
                {
                    EncodeWithinCap(job, hasAudio, scale, duration, cap, Path.Combine(dir, VideoFile), log);

                    string wav = null;
                    if (!string.IsNullOrEmpty(job.Wav) && File.Exists(job.Wav))
                    {
                        wav = job.Wav;
                    }
                    else if (hasAudio)
                    {
                        wav = Path.Combine(workDir, "audio.wav");
                        RunChecked("ffmpeg audio extract", job.Ffmpeg, JoinArgs("-hide_banner", "-nostdin", "-y", "-i", job.Video,
                            "-vn", "-map", "0:a:0", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav));
                    }

                    List<SkillsCue> cues = wav == null ? new List<SkillsCue>() : Transcribe(job, wav, workDir, log);
                    log("Transcript cues: " + cues.Count.ToString(CultureInfo.InvariantCulture));
                    WriteTranscript(dir, job.Title, job.Started, duration, cues, wav != null);
                });
            }
            finally
            {
                try
                {
                    DeleteDirectory(workDir);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // ---------------------------------------------------------------- CLI

        const string Usage =
            "usage: --process --video IN.mp4 [--wav IN.wav] --out ROOT [--title T] [--started \"yyyy-MM-dd HH:mm\"] [--cap-mb N]\n" +
            "                 [--ffmpeg P] [--whisper P] [--model P]\n" +
            "       --selftest";

        public static int Cli(string[] args)
        {
            if (args.Length == 1 && args[0] == "--selftest") return SelfTest();

            SkillsJob job = new SkillsJob();
            job.Started = DateTime.Now;
            job.Ffmpeg = "ffmpeg";
            job.WhisperCli = "whisper-cli";
            job.Log = delegate(string s) { Console.Error.WriteLine(s); };
            bool process = false;

            for (int i = 0; i < args.Length; i++)
            {
                string flag = args[i];
                if (flag == "--process")
                {
                    process = true;
                    continue;
                }
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("Missing value for " + flag + "\n" + Usage);
                    return 2;
                }
                string value = args[++i];
                if (flag == "--video") job.Video = value;
                else if (flag == "--wav") job.Wav = value;
                else if (flag == "--out") job.OutRoot = value;
                else if (flag == "--title") job.Title = value;
                else if (flag == "--ffmpeg") job.Ffmpeg = value;
                else if (flag == "--whisper") job.WhisperCli = value;
                else if (flag == "--model") job.Model = value;
                else if (flag == "--started")
                {
                    if (!DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out job.Started))
                    {
                        Console.Error.WriteLine("--started must look like \"2026-01-31 14:05\"");
                        return 2;
                    }
                }
                else if (flag == "--cap-mb")
                {
                    double mb;
                    if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out mb) || mb <= 0)
                    {
                        Console.Error.WriteLine("--cap-mb must be a positive number");
                        return 2;
                    }
                    job.CapBytes = (long)(mb * 1000000.0);
                }
                else
                {
                    Console.Error.WriteLine("Unknown option " + flag + "\n" + Usage);
                    return 2;
                }
            }

            if (!process || job.Video == null || job.OutRoot == null)
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }

            try
            {
                Console.Out.WriteLine(Process(job));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                return 1;
            }
        }

        // ---------------------------------------------------------------- selftest

        static int _passed, _failed;

        static void Check(string name, string got, string want)
        {
            if (got == want)
            {
                _passed++;
                Console.Out.WriteLine("ok   " + name);
                return;
            }
            _failed++;
            Console.Out.WriteLine("FAIL " + name + "\n     got:  " + Show(got) + "\n     want: " + Show(want));
        }

        static string Show(string s)
        {
            return s == null ? "<null>" : "\"" + s.Replace("\r", "\\r").Replace("\n", "\\n") + "\"";
        }

        static string Num(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        static string CuesText(List<SkillsCue> cues)
        {
            StringBuilder sb = new StringBuilder();
            foreach (SkillsCue c in cues) sb.Append(Num(c.Start)).Append('-').Append(Num(c.End)).Append('|').Append(c.Text).Append('\n');
            return sb.ToString();
        }

        static string Listing(string dir)
        {
            List<string> names = new List<string>();
            foreach (string p in Directory.GetFileSystemEntries(dir)) names.Add(Path.GetFileName(p));
            names.Sort(StringComparer.Ordinal);
            return string.Join("|", names.ToArray());
        }

        /// SaveFolder, WriteTranscript and LatestFolder against a real folder under the temp folder.
        static void FolderSelfTest()
        {
            const string Base = "Skill Recorded (11, December)";
            DateTime started = new DateTime(2026, 12, 11, 23, 50, 0);
            string title = "My: Task / v2";
            List<SkillsCue> speech = new List<SkillsCue>();
            speech.Add(new SkillsCue(0, 4, "Open the settings page."));
            List<SkillsCue> silence = new List<SkillsCue>();
            string root = Path.Combine(Path.GetTempPath(), "record-skills-selftest-" + Guid.NewGuid().ToString("N"));
            int videos = 0;
            Func<List<SkillsCue>, Action<string>> fill = delegate(List<SkillsCue> cues)
            {
                return delegate(string dir)
                {
                    string video = Path.Combine(dir, VideoFile);
                    File.WriteAllText(video, "video");
                    File.SetLastWriteTimeUtc(video, new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++videos));
                    WriteTranscript(dir, title, started, 4, cues, true);
                };
            };
            try
            {
                Check("latest: no root folder", LatestFolder(root), null);
                Directory.CreateDirectory(root);
                Check("latest: nothing recorded", LatestFolder(root), null);

                string first = SaveFolder(root, started, fill(speech));
                Check("save: folder is named by the date only", Path.GetFileName(first), Base);
                Check("save: saved straight into the root", Path.GetDirectoryName(first), root);
                Check("save: with speech, only the three files", Listing(first), "transcript.md|transcript.vtt|video.mp4");
                Check("save: the title is the transcript heading",
                    File.ReadAllText(Path.Combine(first, "transcript.md")).Split('\n')[0], "# My: Task / v2");

                string second = SaveFolder(root, started, fill(silence));
                Check("save: second that day", Path.GetFileName(second), Base + " 2");
                Check("save: without speech there is no .vtt", Listing(second), "transcript.md|video.mp4");
                Check("save: third that day", Path.GetFileName(SaveFolder(root, started, fill(speech))), Base + " 3");
                Check("save: the first folder was not touched", Listing(first), "transcript.md|transcript.vtt|video.mp4");

                Directory.CreateDirectory(Path.Combine(root, Base + " 4" + PartialSuffix));
                File.WriteAllText(Path.Combine(root, Base + " 5"), "a file, not a folder");
                string sixth = SaveFolder(root, started, fill(speech));
                Check("save: skips a stale .partial and a file of that name", Path.GetFileName(sixth), Base + " 6");
                Check("save: the stale .partial is left alone", Listing(Path.Combine(root, Base + " 4" + PartialSuffix)), "");

                string failure = null;
                try
                {
                    SaveFolder(root, started, delegate(string dir)
                    {
                        File.WriteAllText(Path.Combine(dir, VideoFile), "half");
                        throw new InvalidOperationException("encode failed");
                    });
                }
                catch (InvalidOperationException ex)
                {
                    failure = ex.Message;
                }
                Check("save: a failure is passed on", failure, "encode failed");
                Check("save: a failure leaves no .partial and no folder", Listing(root),
                    Base + "|" + Base + " 2|" + Base + " 3|" + Base + " 4" + PartialSuffix + "|" + Base + " 5|" + Base + " 6");

                string raced = SaveFolder(root, started, delegate(string dir)
                {
                    fill(silence)(dir);
                    Directory.CreateDirectory(Path.Combine(root, Base + " 7"));
                    File.WriteAllText(Path.Combine(root, Base + " 7", "theirs.txt"), "theirs");
                });
                Check("save: a name taken while building is not overwritten", Path.GetFileName(raced) + " / " + Listing(Path.Combine(root, Base + " 7")),
                    Base + " 8 / theirs.txt");
                Check("save: only the stale .partial remains", Directory.GetDirectories(root, "*" + PartialSuffix).Length.ToString(), "1");

                string other = SaveFolder(root, new DateTime(2026, 2, 3, 0, 0, 1), fill(speech));
                Check("save: another day starts unnumbered", Path.GetFileName(other), "Skill Recorded (3, February)");

                Check("latest: the newest video wins, not the highest number", Path.GetFileName(LatestFolder(root)), "Skill Recorded (3, February)");
                File.SetLastWriteTimeUtc(Path.Combine(second, VideoFile), new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc));
                Check("latest: by the video's time", Path.GetFileName(LatestFolder(root)), Base + " 2");
                string unfinished = Path.Combine(root, Base + " 9" + PartialSuffix);
                Directory.CreateDirectory(unfinished);
                File.WriteAllText(Path.Combine(unfinished, VideoFile), "being written");
                File.SetLastWriteTimeUtc(Path.Combine(unfinished, VideoFile), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                Directory.CreateDirectory(Path.Combine(root, "Skill Recorded (1, January)"));
                Directory.CreateDirectory(Path.Combine(root, "Holiday video"));
                File.WriteAllText(Path.Combine(root, "Holiday video", VideoFile), "not ours");
                File.SetLastWriteTimeUtc(Path.Combine(root, "Holiday video", VideoFile), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                Check("latest: ignores .partial, folders without a video and other folders", Path.GetFileName(LatestFolder(root)), Base + " 2");
            }
            finally
            {
                try
                {
                    DeleteDirectory(root);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        static int SelfTest()
        {
            _passed = 0;
            _failed = 0;

            Check("title: kept as typed", HeaderTitle("C:\\Example\\me\\a.txt - Notepad: <draft>?"), "C:\\Example\\me\\a.txt - Notepad: <draft>?");
            Check("title: whitespace and line breaks collapsed", HeaderTitle("  a\t b\r\n  c\u0001d  "), "a b c d");
            Check("title: null", HeaderTitle(null), "Recording");
            Check("title: blank", HeaderTitle(" \r\n "), "Recording");

            Check("folder name", FolderName(new DateTime(2026, 12, 11, 9, 5, 59)), "Skill Recorded (11, December)");
            Check("folder name: day without leading zero", FolderName(new DateTime(2026, 1, 5, 23, 59, 0)), "Skill Recorded (5, January)");
            Check("folder name: last day of a month", FolderName(new DateTime(2026, 3, 31)), "Skill Recorded (31, March)");
            CultureInfo savedCulture = Thread.CurrentThread.CurrentCulture, savedUiCulture = Thread.CurrentThread.CurrentUICulture;
            try
            {
                foreach (string culture in new string[] { "de-DE", "fr-FR", "ar-SA", "th-TH" })
                {
                    Thread.CurrentThread.CurrentCulture = new CultureInfo(culture);
                    Thread.CurrentThread.CurrentUICulture = new CultureInfo(culture);
                    StringBuilder names = new StringBuilder();
                    for (int month = 1; month <= 12; month++) names.Append(FolderName(new DateTime(2026, month, 9))).Append('\n');
                    Check("folder name: English months under " + culture, names.ToString(),
                        "Skill Recorded (9, January)\nSkill Recorded (9, February)\nSkill Recorded (9, March)\nSkill Recorded (9, April)\n" +
                        "Skill Recorded (9, May)\nSkill Recorded (9, June)\nSkill Recorded (9, July)\nSkill Recorded (9, August)\n" +
                        "Skill Recorded (9, September)\nSkill Recorded (9, October)\nSkill Recorded (9, November)\nSkill Recorded (9, December)\n");
                }
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = savedCulture;
                Thread.CurrentThread.CurrentUICulture = savedUiCulture;
            }

            const string Base = "Skill Recorded (11, December)";
            List<string> existing = new List<string>();
            Func<string, bool> taken = delegate(string n) { return existing.Contains(n); };
            Check("unique: free", UniqueName(Base, taken), Base);
            existing.Add(Base + " 2");
            Check("unique: 2 exists but the base does not", UniqueName(Base, taken), Base);
            existing.Add(Base);
            Check("unique: base and 2 exist", UniqueName(Base, taken), Base + " 3");
            existing.Remove(Base + " 2");
            Check("unique: first collision", UniqueName(Base, taken), Base + " 2");
            existing.Add(Base + " 2");
            existing.Add(Base + " 3");
            Check("unique: third collision", UniqueName(Base, taken), Base + " 4");

            FolderSelfTest();

            Check("bitrate: 20 s clamps to max", VideoKbps(DefaultCapBytes, 20, 96).ToString(), "2500");
            Check("bitrate: 5 min with audio", VideoKbps(DefaultCapBytes, 300, 96).ToString(), "1130");
            Check("bitrate: 10 min with audio", VideoKbps(DefaultCapBytes, 600, 96).ToString(), "517");
            Check("bitrate: 10 min without audio", VideoKbps(DefaultCapBytes, 600, 0).ToString(), "613");
            Check("bitrate: 2 h clamps to floor", VideoKbps(DefaultCapBytes, 7200, 96).ToString(), "120");
            Check("bitrate: unknown duration", VideoKbps(DefaultCapBytes, -1, 96).ToString(), "2500");
            Check("bitrate: 10 MB cap, 2 min", VideoKbps(10000000, 120, 96).ToString(), "517");
            Check("bitrate: retry step", NextLowerKbps(517).ToString(), "387");
            Check("bitrate: retry step stops at floor", NextLowerKbps(150).ToString(), "120");

            Check("readable time: zero", ReadableTime(0), "00:00");
            Check("readable time: 65.4 s", ReadableTime(65.4), "01:05");
            Check("readable time: just under an hour", ReadableTime(3599.4), "59:59");
            Check("readable time: one hour", ReadableTime(3600), "1:00:00");
            Check("readable time: 1 h 2 min 5 s", ReadableTime(3725), "1:02:05");
            Check("readable time: 10 h", ReadableTime(36061), "10:01:01");
            Check("readable time: negative", ReadableTime(-3), "00:00");
            Check("vtt time: zero", VttTime(0), "00:00:00.000");
            Check("vtt time: milliseconds", VttTime(5.25), "00:00:05.250");
            Check("vtt time: past one hour", VttTime(3725.5), "01:02:05.500");
            Check("vtt time: rounds up into the next minute", VttTime(59.9996), "00:01:00.000");
            Check("vtt time: 100 h", VttTime(360000.001), "100:00:00.001");

            double clock;
            Check("clock: hh:mm:ss.mmm", TryParseClock("01:02:05.500", out clock) ? Num(clock) : "no", "3725.5");
            Check("clock: mm:ss.mmm", TryParseClock("02:05.500", out clock) ? Num(clock) : "no", "125.5");
            Check("clock: N/A", TryParseClock("N/A", out clock) ? Num(clock) : "no", "no");
            Check("clock: garbage", TryParseClock("1:xx:03", out clock) ? Num(clock) : "no", "no");

            string ffmpegInfo =
                "Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'C:\\Temp\\in put.mp4':\r\n" +
                "  Metadata:\r\n" +
                "    encoder         : Lavf61.7.100\r\n" +
                "  Duration: 01:02:03.45, start: 0.000000, bitrate: 312 kb/s\r\n" +
                "  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p(progressive), 1920x1080, 240 kb/s, 30 fps (default)\r\n" +
                "  Stream #0:1[0x2](und): Audio: aac (LC) (mp4a / 0x6134706D), 44100 Hz, mono, fltp, 69 kb/s (default)\r\n" +
                "At least one output file must be specified\r\n";
            string ffmpegInfoSilent =
                "Input #0, matroska,webm, from 'x.mkv':\n" +
                "  Duration: N/A, start: 0.000000, bitrate: N/A\n" +
                "  Stream #0:0: Video: h264 (High), yuv420p(progressive), 1280x720, 30 fps\n";
            Check("duration: ffmpeg -i output", Num(ParseDuration(ffmpegInfo)), "3723.45");
            Check("duration: N/A", Num(ParseDuration(ffmpegInfoSilent)), "-1");
            Check("duration: missing", Num(ParseDuration("x.mp4: No such file or directory")), "-1");
            Check("duration: null", Num(ParseDuration(null)), "-1");
            Check("audio stream: present", HasAudioStream(ffmpegInfo) ? "yes" : "no", "yes");
            int vw, vh;
            Check("video size: 1920x1080", ParseVideoSize(ffmpegInfo, out vw, out vh) ? vw + "x" + vh : "no", "1920x1080");
            Check("video size: 1280x720", ParseVideoSize(ffmpegInfoSilent, out vw, out vh) ? vw + "x" + vh : "no", "1280x720");
            Check("video size: none", ParseVideoSize("Duration: N/A", out vw, out vh) ? vw + "x" + vh : "no", "no");
            Check("scale: 1080p fits 720p", ScaleFilter(1920, 1080), "scale=1280:720");
            Check("scale: ultrawide", ScaleFilter(3440, 1440), "scale=1280:534");
            Check("scale: portrait window", ScaleFilter(901, 1601), "scale=404:720");
            Check("scale: small never upscales", ScaleFilter(800, 451), "scale=800:450");
            Check("scale: unknown size", ScaleFilter(0, 0), "scale=w=1280:h=720:force_original_aspect_ratio=decrease:force_divisible_by=2");
            Check("audio stream: absent", HasAudioStream(ffmpegInfoSilent) ? "yes" : "no", "no");

            string whisperVtt =
                "\uFEFFWEBVTT\r\n" +
                "\r\n" +
                "00:00:00.000 --> 00:00:04.000\r\n" +
                " Open the settings page and click Billing.\r\n" +
                "\r\n" +
                "00:00:04.000 --> 00:00:07.500\r\n" +
                "\r\n" +
                "00:00:07.500 --> 00:00:10.000\r\n" +
                " [BLANK_AUDIO]\r\n" +
                "\r\n" +
                "00:00:10.000 --> 00:00:12.000\r\n" +
                "   \r\n" +
                "\r\n" +
                "00:00:12.000 --> 00:00:15.000\r\n" +
                " (keyboard clicking)\r\n" +
                "\r\n" +
                "00:00:15.000 --> 00:00:19.250\r\n" +
                " Then pick the plan\r\n" +
                " [MUSIC] and press Save (the blue one).\r\n" +
                "\r\n" +
                "01:02:05.500 --> 01:02:09.000 align:start position:0%\r\n" +
                " Tom &amp; Ann use a &lt;b&gt; tag.\r\n" +
                "\r\n" +
                "62:10.000 --> 62:12.000\r\n" +
                " Done.\r\n";
            List<SkillsCue> parsed = ParseVtt(whisperVtt);
            Check("vtt parse: whisper output with blank cues", CuesText(parsed),
                "0-4|Open the settings page and click Billing.\n" +
                "15-19.25|Then pick the plan and press Save (the blue one).\n" +
                "3725.5-3729|Tom & Ann use a <b> tag.\n" +
                "3730-3732|Done.\n");
            Check("vtt parse: header only", CuesText(ParseVtt("WEBVTT\n\n")), "");
            Check("vtt parse: empty", CuesText(ParseVtt("")), "");
            Check("vtt parse: cue directly after an empty cue", CuesText(ParseVtt("WEBVTT\n\n00:00:00.000 --> 00:00:01.000\n00:00:01.000 --> 00:00:02.000\n Hi\n")), "1-2|Hi\n");
            Check("cue text: unclosed bracket kept", CleanCueText(" press [Ctrl and C "), "press [Ctrl and C");

            string wantVtt =
                "WEBVTT\n" +
                "\n" +
                "00:00:00.000 --> 00:00:04.000\n" +
                "Open the settings page and click Billing.\n" +
                "\n" +
                "00:00:15.000 --> 00:00:19.250\n" +
                "Then pick the plan and press Save (the blue one).\n" +
                "\n" +
                "01:02:05.500 --> 01:02:09.000\n" +
                "Tom &amp; Ann use a &lt;b&gt; tag.\n" +
                "\n" +
                "01:02:10.000 --> 01:02:12.000\n" +
                "Done.\n";
            Check("vtt write", BuildVtt(parsed), wantVtt);
            Check("vtt write: round trip", CuesText(ParseVtt(BuildVtt(parsed))), CuesText(parsed));

            DateTime started = new DateTime(2026, 1, 5, 9, 5, 0);
            Check("markdown write", BuildMarkdown("My Task", started, 3732.2, parsed, true),
                "# My Task\n" +
                "\n" +
                "- Date: 2026-01-05 09:05\n" +
                "- Duration: 1:02:12\n" +
                "\n" +
                "[00:00] Open the settings page and click Billing.\n" +
                "[00:15] Then pick the plan and press Save (the blue one).\n" +
                "[1:02:05] Tom & Ann use a <b> tag.\n" +
                "[1:02:10] Done.\n");
            Check("markdown write: no speech", BuildMarkdown("Recording", started, 20.02, new List<SkillsCue>(), true),
                "# Recording\n\n- Date: 2026-01-05 09:05\n- Duration: 00:20\n\nNo speech was detected in this recording.\n");
            Check("markdown write: no audio, unknown duration", BuildMarkdown("Recording", started, -1, new List<SkillsCue>(), false),
                "# Recording\n\n- Date: 2026-01-05 09:05\n- Duration: unknown\n\nThis recording has no audio, so there is no transcript.\n");

            Check("quote: plain", QuoteArg("-hide_banner"), "-hide_banner");
            Check("quote: spaces", QuoteArg("C:\\My Files\\in.mp4"), "\"C:\\My Files\\in.mp4\"");
            Check("quote: trailing backslash", QuoteArg("C:\\My Files\\"), "\"C:\\My Files\\\\\"");
            Check("quote: embedded quote", QuoteArg("say \"hi\""), "\"say \\\"hi\\\"\"");
            Check("quote: empty", QuoteArg(""), "\"\"");

            Console.Out.WriteLine(_passed.ToString(CultureInfo.InvariantCulture) + " passed, " + _failed.ToString(CultureInfo.InvariantCulture) + " failed");
            return _failed == 0 ? 0 : 1;
        }
    }
}
