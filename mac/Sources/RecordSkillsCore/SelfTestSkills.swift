import Foundation

/// Record Skills' output rules, with the case names and vectors of the C# selftest (SkillsOutput.cs SelfTest). Also run
/// alone by `--skills --selftest-skills`.
/// Not ported, their logic is ffmpeg's and has no macOS counterpart: "duration: ffmpeg -i output", "duration: N/A",
/// "duration: missing", "duration: null", "audio stream: present", "audio stream: absent", "video size: 1920x1080",
/// "video size: 1280x720", "video size: none", "scale: unknown size", "quote: plain", "quote: spaces",
/// "quote: trailing backslash", "quote: embedded quote", "quote: empty".
public enum SelfTestSkills {
    static func num(_ v: Double) -> String { return NetFormat.upTo(v, 3) }

    static func cuesText(_ cues: [SkillsCue]) -> String {
        return cues.map { num($0.start) + "-" + num($0.end) + "|" + $0.text + "\n" }.joined()
    }

    static func clock(_ text: String) -> String { return SkillsOutput.parseClock(text).map(num) ?? "no" }

    static func scale(_ width: Int, _ height: Int) -> String {
        let s = SkillsOutput.fitSize(width, height)
        return "scale=" + String(s.width) + ":" + String(s.height)
    }

    /// A local wall-clock time (the C#'s new DateTime(...)).
    static func local(_ text: String, seconds: Double = 0) -> Date {
        return (SkillsOutput.parseStarted(text) ?? Date(timeIntervalSince1970: 0)).addingTimeInterval(seconds)
    }

    static func listing(_ dir: String) -> String {
        return ((try? FileManager.default.contentsOfDirectory(atPath: dir)) ?? []).sorted { $0.utf8.lexicographicallyPrecedes($1.utf8) }
            .joined(separator: "|")
    }

    static func name(_ path: String?) -> String { return path.map { ($0 as NSString).lastPathComponent } ?? "none" }

    struct Failed: Error {}

    /// saveFolder, writeTranscript and latestFolder against a real folder under the temp folder.
    ///
    static func folders(_ t: SelfTest) {
        let fm = FileManager.default
        let base = "Skill Recorded (11, December)", partial = SkillsOutput.partialName
        let started = local("2026-12-11 23:50")
        let speech = [SkillsCue(0, 4, "Open the settings page.")], silence: [SkillsCue] = []
        let root = (NSTemporaryDirectory() as NSString).appendingPathComponent("record-skills-selftest-" + UUID().uuidString)
        defer { try? fm.removeItem(atPath: root) }
        func at(_ parts: String...) -> String { return parts.reduce(root) { ($0 as NSString).appendingPathComponent($1) } }
        func write(_ path: String, _ text: String) { try? text.write(toFile: path, atomically: false, encoding: .utf8) }
        func setCreated(_ path: String, _ t: Double) {
            try? fm.setAttributes([.creationDate: Date(timeIntervalSince1970: t)], ofItemAtPath: path)
        }
        func fill(_ cues: [SkillsCue]) -> (String) throws -> Void {
            return { dir in
                let video = (dir as NSString).appendingPathComponent("video.mp4")
                write(video, "video")
                try SkillsOutput.writeTranscript(dir, "My: Task / v2", started, 4, cues, true)
            }
        }
        func save(_ cues: [SkillsCue]) -> String { return (try? SkillsOutput.saveFolder(root, started, fill(cues))) ?? "" }

        t.equal("latest: no root folder", name(SkillsOutput.latestFolder(root)), "none")
        try? fm.createDirectory(atPath: root, withIntermediateDirectories: true)
        t.equal("latest: nothing recorded", name(SkillsOutput.latestFolder(root)), "none")

        let first = save(speech)
        t.equal("save: folder is named by the date only", name(first), base)
        t.equal("save: saved straight into the root", (first as NSString).deletingLastPathComponent, root)
        t.equal("save: with speech, only the three files", listing(first), "transcript.md|transcript.vtt|video.mp4")
        let md = (try? String(contentsOfFile: (first as NSString).appendingPathComponent("transcript.md"), encoding: .utf8)) ?? ""
        t.equal("save: the title is the transcript heading", md.components(separatedBy: "\n")[0], "# My: Task / v2")

        let second = save(silence)
        t.equal("save: second that day", name(second), base + " 2")
        t.equal("save: without speech there is no .vtt", listing(second), "transcript.md|video.mp4")
        t.equal("save: third that day", name(save(speech)), base + " 3")
        t.equal("save: the first folder was not touched", listing(first), "transcript.md|transcript.vtt|video.mp4")

        try? fm.createDirectory(atPath: at(partial(base + " 4")), withIntermediateDirectories: false)
        write(at(base + " 5"), "a file, not a folder")
        t.equal("save: skips a stale .partial and a file of that name", name(save(speech)), base + " 6")
        t.equal("save: the stale .partial is left alone", listing(at(partial(base + " 4"))), "")

        var failure = "none"
        do {
            _ = try SkillsOutput.saveFolder(root, started) { dir in
                write((dir as NSString).appendingPathComponent("video.mp4"), "half")
                throw Failed()
            }
        } catch { failure = error is Failed ? "passed on" : "another error" }
        t.equal("save: a failure is passed on", failure, "passed on")
        t.equal("save: a failure leaves no .partial and no folder", listing(root),
                [base, base + " 2", base + " 3", partial(base + " 4"), base + " 5", base + " 6"].joined(separator: "|"))

        let raced = try? SkillsOutput.saveFolder(root, started) { dir in
            try fill(silence)(dir)
            try fm.createDirectory(atPath: at(base + " 7"), withIntermediateDirectories: false)
            write(at(base + " 7", "theirs.txt"), "theirs")
        }
        t.equal("save: a name taken while building is not overwritten", name(raced) + " / " + listing(at(base + " 7")), base + " 8 / theirs.txt")
        t.equal("save: only the stale .partial remains", listing(root).components(separatedBy: "|").filter { $0.hasSuffix(".partial") }.joined(),
                partial(base + " 4"))

        let other = (try? SkillsOutput.saveFolder(root, local("2026-02-03 00:00", seconds: 1), fill(speech))) ?? ""
        t.equal("save: another day starts unnumbered", name(other), "Skill Recorded (3, February)")

        for dir in [first, second, at(base + " 3"), at(base + " 6"), at(base + " 8")] { setCreated(dir, 1_600_000_000) }
        setCreated(other, 1_600_000_100)
        t.equal("latest: newest folder across dates", name(SkillsOutput.latestFolder(root)), "Skill Recorded (3, February)")
        setCreated(second, 1_600_000_200)
        try? fm.setAttributes([.modificationDate: Date(timeIntervalSince1970: 1_900_000_000)], ofItemAtPath: at(base, "video.mp4"))
        t.equal("latest: folder creation wins over video modification and suffix", name(SkillsOutput.latestFolder(root)), base + " 2")
        try? fm.createDirectory(atPath: at(partial(base + " 9")), withIntermediateDirectories: false)
        write(at(partial(base + " 9"), "video.mp4"), "being written")
        try? fm.createDirectory(atPath: at("Skill Recorded (1, January)"), withIntermediateDirectories: false)
        try? fm.createDirectory(atPath: at(base + " 10", "video.mp4"), withIntermediateDirectories: true)
        try? fm.createDirectory(atPath: at("Holiday video"), withIntermediateDirectories: false)
        write(at("Holiday video", "video.mp4"), "not ours")
        t.equal("latest: ignores .partial, folders without a video and other folders", name(SkillsOutput.latestFolder(root)), base + " 2")
    }

    public static func skills(_ t: SelfTest) {
        t.equal("title: kept as typed", SkillsOutput.headerTitle("C:\\Example\\me\\a.txt - Notepad: <draft>?"), "C:\\Example\\me\\a.txt - Notepad: <draft>?")
        t.equal("title: whitespace and line breaks collapsed", SkillsOutput.headerTitle("  a\t b\r\n  c\u{1}d  "), "a b c d")
        t.equal("title: null", SkillsOutput.headerTitle(nil), "Recording")
        t.equal("title: blank", SkillsOutput.headerTitle(" \r\n "), "Recording")
        t.equal("title: 120 characters kept", SkillsOutput.headerTitle(String(repeating: "x", count: 120)), String(repeating: "x", count: 120))

        t.equal("folder name", SkillsOutput.folderName(local("2026-12-11 09:05", seconds: 59)), "Skill Recorded (11, December)")
        t.equal("folder name: day without leading zero", SkillsOutput.folderName(local("2026-01-05 23:59")), "Skill Recorded (5, January)")
        t.equal("folder name: last day of a month", SkillsOutput.folderName(local("2026-03-31 00:00")), "Skill Recorded (31, March)")
        let months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"]
        for (i, month) in months.enumerated() {
            let date = "2026-" + (i < 9 ? "0" : "") + String(i + 1) + "-09 12:00"
            t.equal("folder name: " + month, SkillsOutput.folderName(local(date)), "Skill Recorded (9, " + month + ")")
        }

        let folder = "Skill Recorded (11, December)"
        var existing: [String] = []
        func unique() -> String { return SkillsOutput.uniqueName(folder) { existing.contains($0) } }
        t.equal("unique: free", unique(), folder)
        existing.append(folder + " 2")
        t.equal("unique: 2 exists but the base does not", unique(), folder)
        existing.append(folder)
        t.equal("unique: base and 2 exist", unique(), folder + " 3")
        existing.removeAll { $0 == folder + " 2" }
        t.equal("unique: first collision", unique(), folder + " 2")
        existing += [folder + " 2", folder + " 3"]
        t.equal("unique: third collision", unique(), folder + " 4")
        t.equal("partial: name", SkillsOutput.partialName(folder), "Skill Recorded (11, December).partial")
        t.equal("partial: numbered name", SkillsOutput.partialName(folder + " 2"), "Skill Recorded (11, December) 2.partial")
        t.check("recording folder: finished", SkillsOutput.isRecordingFolder(folder) && SkillsOutput.isRecordingFolder(folder + " 2"))
        t.check("recording folder: not a partial", !SkillsOutput.isRecordingFolder(SkillsOutput.partialName(folder)))
        t.check("recording folder: double digits", SkillsOutput.isRecordingFolder(folder + " 10"))
        t.check("recording folder: rejects copies and incomplete names",
                !SkillsOutput.isRecordingFolder(folder + " copy") && !SkillsOutput.isRecordingFolder("Skill Recorded (11, December"))
        t.check("recording folder: not another folder", !SkillsOutput.isRecordingFolder("Skills") && !SkillsOutput.isRecordingFolder("My Skill Recorded (1, May)"))

        folders(t)

        let cap = SkillsOutput.defaultCapBytes
        t.equal("bitrate: 20 s clamps to max", String(SkillsOutput.videoKbps(cap, 20, 96)), "2500")
        t.equal("bitrate: 5 min with audio", String(SkillsOutput.videoKbps(cap, 300, 96)), "1130")
        t.equal("bitrate: 10 min with audio", String(SkillsOutput.videoKbps(cap, 600, 96)), "517")
        t.equal("bitrate: 10 min without audio", String(SkillsOutput.videoKbps(cap, 600, 0)), "613")
        t.equal("bitrate: 2 h clamps to floor", String(SkillsOutput.videoKbps(cap, 7200, 96)), "120")
        t.equal("bitrate: unknown duration", String(SkillsOutput.videoKbps(cap, -1, 96)), "2500")
        t.equal("bitrate: 10 MB cap, 2 min", String(SkillsOutput.videoKbps(10_000_000, 120, 96)), "517")
        t.equal("bitrate: retry step", String(SkillsOutput.nextLowerKbps(517)), "387")
        t.equal("bitrate: retry step stops at floor", String(SkillsOutput.nextLowerKbps(150)), "120")

        t.equal("readable time: zero", SkillsOutput.readableTime(0), "00:00")
        t.equal("readable time: 65.4 s", SkillsOutput.readableTime(65.4), "01:05")
        t.equal("readable time: just under an hour", SkillsOutput.readableTime(3599.4), "59:59")
        t.equal("readable time: one hour", SkillsOutput.readableTime(3600), "1:00:00")
        t.equal("readable time: 1 h 2 min 5 s", SkillsOutput.readableTime(3725), "1:02:05")
        t.equal("readable time: 10 h", SkillsOutput.readableTime(36061), "10:01:01")
        t.equal("readable time: negative", SkillsOutput.readableTime(-3), "00:00")
        t.equal("vtt time: zero", SkillsOutput.vttTime(0), "00:00:00.000")
        t.equal("vtt time: milliseconds", SkillsOutput.vttTime(5.25), "00:00:05.250")
        t.equal("vtt time: past one hour", SkillsOutput.vttTime(3725.5), "01:02:05.500")
        t.equal("vtt time: rounds up into the next minute", SkillsOutput.vttTime(59.9996), "00:01:00.000")
        t.equal("vtt time: 100 h", SkillsOutput.vttTime(360000.001), "100:00:00.001")

        t.equal("clock: hh:mm:ss.mmm", clock("01:02:05.500"), "3725.5")
        t.equal("clock: mm:ss.mmm", clock("02:05.500"), "125.5")
        t.equal("clock: N/A", clock("N/A"), "no")
        t.equal("clock: garbage", clock("1:xx:03"), "no")

        t.equal("scale: 1080p fits 720p", scale(1920, 1080), "scale=1280:720")
        t.equal("scale: ultrawide", scale(3440, 1440), "scale=1280:534")
        t.equal("scale: portrait window", scale(901, 1601), "scale=404:720")
        t.equal("scale: small never upscales", scale(800, 451), "scale=800:450")

        let whisperVtt =
            "\u{FEFF}WEBVTT\r\n" +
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
            " Done.\r\n"
        let parsed = SkillsOutput.parseVtt(whisperVtt)
        t.equal("vtt parse: whisper output with blank cues", cuesText(parsed),
                "0-4|Open the settings page and click Billing.\n" +
                "15-19.25|Then pick the plan and press Save (the blue one).\n" +
                "3725.5-3729|Tom & Ann use a <b> tag.\n" +
                "3730-3732|Done.\n")
        t.equal("vtt parse: header only", cuesText(SkillsOutput.parseVtt("WEBVTT\n\n")), "")
        t.equal("vtt parse: empty", cuesText(SkillsOutput.parseVtt("")), "")
        t.equal("vtt parse: cue directly after an empty cue",
                cuesText(SkillsOutput.parseVtt("WEBVTT\n\n00:00:00.000 --> 00:00:01.000\n00:00:01.000 --> 00:00:02.000\n Hi\n")), "1-2|Hi\n")
        t.equal("cue text: unclosed bracket kept", SkillsOutput.cleanCueText(" press [Ctrl and C "), "press [Ctrl and C")

        let wantVtt =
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
            "Done.\n"
        t.equal("vtt write", SkillsOutput.buildVtt(parsed), wantVtt)
        t.equal("vtt write: round trip", cuesText(SkillsOutput.parseVtt(SkillsOutput.buildVtt(parsed))), cuesText(parsed))

        let started = local("2026-01-05 09:05")
        t.equal("markdown write", SkillsOutput.buildMarkdown("My Task", started, 3732.2, parsed, true),
                "# My Task\n" +
                "\n" +
                "- Date: 2026-01-05 09:05\n" +
                "- Duration: 1:02:12\n" +
                "\n" +
                "[00:00] Open the settings page and click Billing.\n" +
                "[00:15] Then pick the plan and press Save (the blue one).\n" +
                "[1:02:05] Tom & Ann use a <b> tag.\n" +
                "[1:02:10] Done.\n")
        t.equal("markdown write: no speech", SkillsOutput.buildMarkdown("Recording", started, 20.02, [], true),
                "# Recording\n\n- Date: 2026-01-05 09:05\n- Duration: 00:20\n\nNo speech was detected in this recording.\n")
        t.equal("markdown write: no audio, unknown duration", SkillsOutput.buildMarkdown("Recording", started, -1, [], false),
                "# Recording\n\n- Date: 2026-01-05 09:05\n- Duration: unknown\n\nThis recording has no audio, so there is no transcript.\n")
    }
}
