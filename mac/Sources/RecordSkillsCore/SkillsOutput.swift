import Foundation

/// One transcript line.
public struct SkillsCue: Equatable, Sendable {
    public var start: Double, end: Double
    public var text: String

    public init(_ start: Double, _ end: Double, _ text: String) {
        self.start = start
        self.end = end
        self.text = text
    }
}

/// Record Skills' output contract: the folder's name and how it is built, the newest recording, the size-cap bitrate
/// and the transcript files. Covered by the selftest with the C# vectors. The encode and whisper run are SkillsSave's
/// (AVFoundation; no ffmpeg on macOS).
///
public enum SkillsOutput {
    public static let defaultCapBytes: Int64 = 50_000_000
    public static let audioKbps = 96
    public static let minVideoKbps = 120

    static let defaultTitle = "Recording"
    static let videoFile = "video.mp4"
    static let maxVideoKbps = 2500
    static let maxWidth = 1280, maxHeight = 720

    // MARK: naming

    /// Runs of white space and control characters become one space; none at either end.
    static func collapse(_ s: String) -> String {
        var out = String.UnicodeScalarView()
        var pendingSpace = false
        for c in s.unicodeScalars {
            if c.properties.isWhitespace || c.properties.generalCategory == .control {
                pendingSpace = true
                continue
            }
            if pendingSpace && !out.isEmpty { out.append(" ") }
            pendingSpace = false
            out.append(c)
        }
        return String(out)
    }

    /// transcript.md's heading: the title on one line, "Recording" when there is none. The title names no file or
    /// folder, so nothing else is taken out of it.
    public static func headerTitle(_ raw: String?) -> String {
        let s = collapse(raw ?? "")
        return s.isEmpty ? defaultTitle : s
    }

    static func formatter(_ format: String) -> DateFormatter {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = format
        return f
    }

    /// "yyyy-MM-dd HH:mm" in local time (--started).
    public static func parseStarted(_ text: String) -> Date? {
        return formatter("yyyy-MM-dd HH:mm").date(from: text)
    }

    /// "Skill Recorded (11, December)": the day without a leading zero and the English month of the recording's start,
    /// local time, whatever the system language.
    public static func folderName(_ started: Date) -> String {
        return "Skill Recorded (" + formatter("d, MMMM").string(from: started) + ")"
    }

    /// The folder while it is being built; renamed to `name` when complete.
    public static func partialName(_ name: String) -> String { return name + ".partial" }

    /// A finished recording's folder (not one still being built).
    public static func isRecordingFolder(_ name: String) -> Bool {
        guard name.hasPrefix("Skill Recorded (") else { return false }
        return name.range(of: #"^Skill Recorded \([^)]+\)(?: (?:[2-9]|[1-9][0-9]+))?$"#, options: .regularExpression) != nil
    }

    /// `name`, else `name 2`, `name 3`, ...: the first that is not taken.
    public static func uniqueName(_ name: String, _ taken: (String) -> Bool) -> String {
        if !taken(name) { return name }
        var n = 2
        while taken(name + " " + String(n)) { n += 1 }
        return name + " " + String(n)
    }

    // MARK: folders

    private static let nameLock = NSLock()

    static func join(_ dir: String, _ name: String) -> String { return (dir as NSString).appendingPathComponent(name) }

    /// A folder, a file or a link (also one that points nowhere).
    static func exists(_ path: String) -> Bool {
        return (try? FileManager.default.attributesOfItem(atPath: path)) != nil
    }

    /// A name in `root` that no folder, file or unfinished ".partial" folder has. Call under nameLock.
    static func freeName(_ root: String, _ started: Date) -> String {
        return uniqueName(folderName(started)) { n in exists(join(root, n)) || exists(join(root, partialName(n))) }
    }

    /// Builds one recording's folder in `root`: `fill` writes the files into "<name>.partial", which is renamed to
    /// "<name>" when it returns and removed when it throws. Never writes into or replaces something that exists.
    ///
    public static func saveFolder(_ root: String, _ started: Date, _ fill: (String) throws -> Void) throws -> String {
        let fm = FileManager.default
        try fm.createDirectory(atPath: root, withIntermediateDirectories: true)
        nameLock.lock()
        var name = freeName(root, started)
        let partialDir = join(root, partialName(name))
        do { try fm.createDirectory(atPath: partialDir, withIntermediateDirectories: false) } catch {
            nameLock.unlock()
            throw error
        }
        nameLock.unlock()
        do {
            try fill(partialDir)
            nameLock.lock()
            defer { nameLock.unlock() }
            // Something else may have taken the name while the folder was being built.
            if exists(join(root, name)) { name = freeName(root, started) }
            let finalDir = join(root, name)
            try fm.moveItem(atPath: partialDir, toPath: finalDir)
            return finalDir
        } catch {
            try? fm.removeItem(atPath: partialDir)
            throw error
        }
    }

    /// Folder creation time determines which recording opens, even after a video has been edited.
    public static func latestFolder(_ root: String) -> String? {
        let fm = FileManager.default
        var latest: String?, latestTime = Date.distantPast
        for n in ((try? fm.contentsOfDirectory(atPath: root)) ?? []).sorted() where isRecordingFolder(n) {
            let dir = join(root, n)
            guard let folder = try? fm.attributesOfItem(atPath: dir), (folder[.type] as? FileAttributeType) == .typeDirectory,
                  let t = folder[.creationDate] as? Date,
                  let video = try? fm.attributesOfItem(atPath: join(dir, videoFile)), (video[.type] as? FileAttributeType) == .typeRegular else { continue }
            if latest != nil && t <= latestTime { continue }
            latest = dir
            latestTime = t
        }
        return latest
    }

    /// transcript.md and, when there is speech, transcript.vtt.
    public static func writeTranscript(_ dir: String, _ title: String?, _ started: Date, _ durationSeconds: Double, _ cues: [SkillsCue],
                                       _ hadAudio: Bool) throws {
        try buildMarkdown(headerTitle(title), started, durationSeconds, cues, hadAudio)
            .write(toFile: join(dir, "transcript.md"), atomically: false, encoding: .utf8)
        if !cues.isEmpty { try buildVtt(cues).write(toFile: join(dir, "transcript.vtt"), atomically: false, encoding: .utf8) }
    }

    // MARK: bitrate

    public static func videoKbps(_ capBytes: Int64, _ durationSeconds: Double, _ audioKbps: Int) -> Int {
        if durationSeconds <= 0 { return maxVideoKbps }
        let kbps = Double(capBytes) * 8.0 * 0.92 / durationSeconds / 1000.0 - Double(audioKbps)
        if kbps < Double(minVideoKbps) { return minVideoKbps }
        if kbps > Double(maxVideoKbps) { return maxVideoKbps }
        return Int(kbps.rounded(.down))
    }

    public static func nextLowerKbps(_ kbps: Int) -> Int {
        return max(minVideoKbps, Int((Double(kbps) * 0.75).rounded(.down)))
    }

    /// The largest size inside 1280x720 with the source's aspect and even sides, never larger than the source.
    ///
    public static func fitSize(_ width: Int, _ height: Int) -> ISize {
        if width <= 0 || height <= 0 { return ISize(maxWidth, maxHeight) }
        let f = min(1.0, min(Double(maxWidth) / Double(width), Double(maxHeight) / Double(height)))
        return ISize(max(2, Int(Double(width) * f) / 2 * 2), max(2, Int(Double(height) * f) / 2 * 2))
    }

    // MARK: time

    /// double.TryParse(AllowDecimalPoint, invariant): ASCII digits with at most one '.', at least one digit.
    static func number(_ s: String) -> Double? {
        let u = Array(s.utf8)
        let dots = u.filter { $0 == 0x2E }.count
        if dots > 1 || u.count == dots || !u.allSatisfy({ $0 == 0x2E || ($0 >= 0x30 && $0 <= 0x39) }) { return nil }
        return Double(dots == 0 ? s : "0" + s + "0")
    }

    /// "hh:mm:ss.mmm" or "mm:ss.mmm" in seconds.
    public static func parseClock(_ text: String?) -> Double? {
        guard let text = text else { return nil }
        let parts = NetParse.trim(text).components(separatedBy: ":")
        if parts.count < 2 || parts.count > 3 { return nil }
        var total = 0.0
        for p in parts {
            guard let v = number(p) else { return nil }
            total = total * 60 + v
        }
        return total
    }

    static func wholeMilliseconds(_ seconds: Double) -> Int64 {
        return seconds <= 0 ? 0 : Int64(NetFormat.round(seconds * 1000.0))
    }

    static func pad(_ v: Int64, _ width: Int) -> String {
        let s = String(v)
        return String(repeating: "0", count: max(0, width - s.count)) + s
    }

    public static func readableTime(_ seconds: Double) -> String {
        let total = wholeMilliseconds(seconds) / 1000
        let h = total / 3600, m = total / 60 % 60, s = total % 60
        return (h > 0 ? String(h) + ":" : "") + pad(m, 2) + ":" + pad(s, 2)
    }

    public static func vttTime(_ seconds: Double) -> String {
        let ms = wholeMilliseconds(seconds)
        let total = ms / 1000
        return pad(total / 3600, 2) + ":" + pad(total / 60 % 60, 2) + ":" + pad(total % 60, 2) + "." + pad(ms % 1000, 3)
    }

    // MARK: VTT + markdown

    public static func cleanCueText(_ text: String) -> String {
        var s = Array(text.replacingOccurrences(of: "&lt;", with: "<").replacingOccurrences(of: "&gt;", with: ">")
            .replacingOccurrences(of: "&amp;", with: "&").unicodeScalars)
        while let open = s.firstIndex(of: "["), let close = s[open...].firstIndex(of: "]") {
            s.replaceSubrange(open...close, with: [" "])
        }
        let c = Array(collapse(String(String.UnicodeScalarView(s))).unicodeScalars)
        if c.count >= 2 && c[0] == "(" && c.firstIndex(of: ")") == c.count - 1 { return "" }
        return String(String.UnicodeScalarView(c))
    }

    /// Lines split on "\r\n", "\r" or "\n", after any leading byte order mark.
    static func lines(_ text: String) -> [String] {
        var out: [String] = []
        var current = String.UnicodeScalarView()
        var afterCR = false
        for u in text.unicodeScalars.drop(while: { $0 == "\u{FEFF}" }) {
            if u == "\n" && afterCR {
                afterCR = false
                continue
            }
            afterCR = u == "\r"
            if u == "\r" || u == "\n" {
                out.append(String(current))
                current = String.UnicodeScalarView()
            } else {
                current.append(u)
            }
        }
        out.append(String(current))
        return out
    }

    public static func parseVtt(_ vtt: String?) -> [SkillsCue] {
        var cues: [SkillsCue] = []
        guard let vtt = vtt else { return cues }
        let all = lines(vtt)
        var i = 0
        while i < all.count {
            let line = all[i]
            i += 1
            guard let arrow = line.range(of: "-->") else { continue }
            let right = NetParse.trim(String(line[arrow.upperBound...])).split(whereSeparator: { $0 == " " || $0 == "\t" })
            let start = parseClock(String(line[..<arrow.lowerBound]))
            let end = right.first.flatMap { parseClock(String($0)) }
            var text = ""
            while i < all.count && !NetParse.trim(all[i]).isEmpty && all[i].range(of: "-->") == nil {
                text += all[i] + " "
                i += 1
            }
            guard let s = start, let e = end else { continue }
            let cleaned = cleanCueText(text)
            if !cleaned.isEmpty { cues.append(SkillsCue(s, e, cleaned)) }
        }
        return cues
    }

    public static func buildVtt(_ cues: [SkillsCue]) -> String {
        var s = "WEBVTT\n"
        for cue in cues {
            s += "\n" + vttTime(cue.start) + " --> " + vttTime(cue.end) + "\n"
            s += cue.text.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;")
                .replacingOccurrences(of: ">", with: "&gt;") + "\n"
        }
        return s
    }

    public static func buildMarkdown(_ title: String, _ started: Date, _ durationSeconds: Double, _ cues: [SkillsCue], _ hadAudio: Bool) -> String {
        var s = "# " + title + "\n\n"
        s += "- Date: " + formatter("yyyy-MM-dd HH:mm").string(from: started) + "\n"
        s += "- Duration: " + (durationSeconds < 0 ? "unknown" : readableTime(durationSeconds)) + "\n\n"
        if cues.isEmpty {
            return s + (hadAudio ? "No speech was detected in this recording.\n" : "This recording has no audio, so there is no transcript.\n")
        }
        for cue in cues { s += "[" + readableTime(cue.start) + "] " + cue.text + "\n" }
        return s
    }
}
