import AppKit
import RecordSkillsCore

// Record Skills: the same recorder, local only. A menu-bar app that records a screen or a window and saves each
// recording as its own folder (video.mp4 + transcript) in ~/Downloads. No server, no pairing, no upload, no update:
// nothing here opens a network connection. One binary with Record Skills (main.swift dispatches here).
//

/// mic / webcam choices in settings.txt (key=0|1 lines). Defaults: mic on, webcam off.
///
struct SkillsSettings {
    let path: String
    var mic = true, webcam = false

    init(path: String) {
        self.path = path
        guard let lines = try? SecureFile.readLines(path) else { return }
        for line in lines {
            let kv = line.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
            if kv.count != 2 { continue }
            let k = NetParse.trim(String(kv[0])), v = NetParse.trim(String(kv[1]))
            if k == "mic" { mic = v == "1" } else if k == "webcam" { webcam = v == "1" }
        }
    }

    func save() {
        do { try SecureFile.write(path, "mic=" + (mic ? "1" : "0") + "\nwebcam=" + (webcam ? "1" : "0") + "\n") } catch {
            Log.write("settings: " + Config.message(error))
        }
    }
}

/// What the picker offers: a monitor or a window. Main thread only (the icon).
struct SkillsTarget {
    var monitorId: String?
    var windowId: String?
    var name: String
    var detail = ""
    var main = false
    var displayID: UInt32 = 0
    var image: NSImage?

    var windowTitle: String? { windowId == nil || detail.isEmpty ? nil : detail }
    var label: String { detail.isEmpty ? name : name + " — " + detail }
}

/// The recorder's host: status goes to the menu-bar app, the finished files go to SkillsSave.
///
final class SkillsHost: RecorderHost, @unchecked Sendable {
    let dataDir: String, outRoot: String
    let cfg = Config() // dir stays nil: UI preference writes are skipped
    let mac = MacCatalog(skillsWindows: true)
    var workDir: String { return (dataDir as NSString).appendingPathComponent("tmp") }
    weak var app: SkillsController?
    private let gate = NSLock()
    /// The recording under way (set before Recorder.start, read by deliver). The title is transcript.md's header.
    private var title: String?
    private var started = Date()

    init(dataDir: String, outRoot: String) {
        self.dataDir = dataDir
        self.outRoot = outRoot
    }

    func begin(title: String?, started: Date) {
        gate.lock()
        self.title = title
        self.started = started
        gate.unlock()
    }

    func sendStatus(_ id: String?, _ status: String, _ error: String?) {
        Log.write((id ?? "") + ": " + status + (error.map { " (" + $0 + ")" } ?? ""))
        let app = self.app
        onMainAsync { app?.status(status, error) }
    }

    /// The recorder deletes `video` and `audio` when this returns, so they move to pending/ first; SkillsSave then builds
    /// the folder on its own thread.
    func deliver(id: String, video: String, audio: String, hasTranscript: Bool, hasSystemAudio: Bool, token: String?, duration: Double, partBytes: Int64) throws {
        let fm = FileManager.default
        let pending = (dataDir as NSString).appendingPathComponent("pending")
        try fm.createDirectory(atPath: pending, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let v = (pending as NSString).appendingPathComponent(id + ".mp4")
        try? fm.removeItem(atPath: v)
        try fm.moveItem(atPath: video, toPath: v)
        var w: String?
        if hasTranscript && fm.fileExists(atPath: audio) {
            let to = (pending as NSString).appendingPathComponent(id + ".wav")
            try? fm.removeItem(atPath: to)
            try fm.moveItem(atPath: audio, toPath: to)
            w = to
        }
        gate.lock()
        let title = self.title, started = self.started
        gate.unlock()
        let whisper = SkillsSave.whisper()
        let job = SkillsJob(video: v, wav: w, outRoot: outRoot, title: title, started: started, whisperCli: whisper.cli, model: whisper.model,
                            log: { Log.write($0) })
        Log.write(id + ": recorded " + NetFormat.fixed(duration, 1) + " s, " + String(Recorder.fileSize(v)) + " bytes; saving")
        let app = self.app
        onMainAsync { app?.savingStarted() }
        let t = Thread { self.save(id, job) }
        t.name = "saving"
        t.qualityOfService = .background
        t.start()
    }

    private func save(_ id: String, _ job: SkillsJob) {
        var folder: String?, failure: String?
        do {
            let f = try SkillsSave.process(job)
            Log.write(id + ": saved " + f)
            try? FileManager.default.removeItem(atPath: job.video)
            if let w = job.wav { try? FileManager.default.removeItem(atPath: w) }
            folder = f
        } catch {
            let why = Errors.message(error)
            Log.write(id + ": save failed: " + why + "; the raw recording is kept at " + job.video)
            failure = why
        }
        let app = self.app, f = folder, e = failure
        onMainAsync { app?.saved(f, e) }
    }
}

/// Skills mode's entry point and its headless modes.
enum SkillsApp {
    static let name = "Record Skills", bundleId = "com.recordskills.app"
    static let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.1.0"
    static let usage = "usage: --process VIDEO [--audio WAV] [--title T] [--out DIR] [--date \"yyyy-MM-dd HH:mm\"] [--cap-mb N] [--whisper P] [--model P]\n"
        + "       --selftest-skills | --check-screen | --smoke SECONDS [--out DIR]\n"
        + "       --picker-shot OUT.png [--fake] [--state idle|mic-off|window-title] [--appearance light|dark]"

    static func complain(_ text: String) { FileHandle.standardError.write(Data((text + "\n").utf8)) }

    /// ~/Library/Application Support/Record Skills: settings.txt, record-skills.log, tmp/, pending/. Never Record Skills's.
    static var dataPath: String {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return base.appendingPathComponent(name).path
    }

    /// Where each recording's folder is made: --out DIR, else ~/Downloads itself.
    static func outRoot(_ args: [String]) -> String {
        if let o = Program.arg(args, "--out") { return DataDir.fullPath(o) }
        let downloads = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Downloads")
        return downloads.path
    }

    static func main(_ args: [String]) -> Never {
        if args.contains("--selftest-skills") { exit(selfTest()) }
        if args.contains("--check-screen") {
            print(ScreenOnboarding.checkLine(CGPreflightScreenCaptureAccess()))
            exit(Program.exitOk)
        }
        if args.contains("--process") { exit(process(args)) }
        if args.contains("--picker-shot") { exit(pickerShot(args)) }
        var smoke = 0
        if args.contains("--smoke") {
            guard let n = NetParse.int32(Program.arg(args, "--smoke")), n >= 1, n <= 600 else {
                complain("--smoke SECONDS (1-600)")
                exit(2)
            }
            if !CGPreflightScreenCaptureAccess() {
                print(ScreenOnboarding.checkLine(false))
                exit(3)
            }
            smoke = n
            let limit = Double(n + 120)
            Thread {
                Thread.sleep(forTimeInterval: limit)
                Log.write("smoke: not done after " + String(n + 120) + " s; giving up")
                complain("smoke: not done after " + String(n + 120) + " s")
                exit(4)
            }.start()
        }
        let dataDir = dataPath
        do { try DataDir.create(dataDir) } catch {
            complain("data folder not usable: " + Config.message(error))
            exit(Program.exitFailed)
        }
        Log.pathName = (dataDir as NSString).appendingPathComponent("record-skills.log")
        Log.write(name + " " + version + " started")
        let root = outRoot(args), seconds = smoke
        MainActor.assumeIsolated {
            let app = NSApplication.shared
            app.setActivationPolicy(.accessory)
            let controller = SkillsController(dataDir: dataDir, outRoot: root, smokeSeconds: seconds)
            withExtendedLifetime(controller) { app.run() }
        }
        exit(Program.exitOk)
    }

    /// --selftest-skills: SkillsOutput's tests alone.
    static func selfTest() -> Int32 {
        let t = SelfTest()
        SelfTestSkills.skills(t)
        print("selftest: \(t.passed) passed, \(t.failed) failed")
        return t.failed == 0 ? 0 : 1
    }

    /// --process: builds a folder from existing files and prints its path. Also takes the C#'s spellings (--video,
    /// --wav, --started).
    static func process(_ args: [String]) -> Int32 {
        let first = Program.arg(args, "--process").flatMap { $0.hasPrefix("--") ? nil : $0 }
        guard let video = Program.arg(args, "--video") ?? first else {
            complain(usage)
            return 2
        }
        var started = Date()
        if let d = Program.arg(args, "--date") ?? Program.arg(args, "--started") {
            guard let parsed = SkillsOutput.parseStarted(d) else {
                complain("--date must look like \"2026-01-31 14:05\"")
                return 2
            }
            started = parsed
        }
        var cap = SkillsOutput.defaultCapBytes
        if let c = Program.arg(args, "--cap-mb") {
            guard let mb = Double(c), mb.isFinite, mb > 0, mb < 1_000_000 else {
                complain("--cap-mb must be a positive number")
                return 2
            }
            cap = Int64(mb * 1_000_000)
        }
        let whisper = SkillsSave.whisper()
        let wav = (Program.arg(args, "--audio") ?? Program.arg(args, "--wav")).map { DataDir.fullPath($0) }
        let job = SkillsJob(video: DataDir.fullPath(video), wav: wav, outRoot: outRoot(args), title: Program.arg(args, "--title"), started: started,
                            capBytes: cap, whisperCli: Program.arg(args, "--whisper") ?? whisper.cli,
                            model: Program.arg(args, "--model") ?? whisper.model, log: { SkillsApp.complain($0) })
        do {
            print(try SkillsSave.process(job))
            return 0
        } catch {
            complain("error: " + Errors.message(error))
            return 1
        }
    }

    /// Use the real panel without showing it, requesting permission or starting thumbnail capture.
    static func pickerShot(_ args: [String]) -> Int32 {
        guard let out = Program.arg(args, "--picker-shot"), !out.hasPrefix("--") else {
            complain(usage)
            return 2
        }
        let look = Program.arg(args, "--appearance")
        let state = Program.arg(args, "--state") ?? (args.contains("--state") ? "" : "idle")
        guard ["idle", "mic-off", "window-title"].contains(state),
              !args.contains("--appearance") || look == "dark" || look == "light" else {
            complain(usage)
            return 2
        }
        let fake = args.contains("--fake"), file = DataDir.fullPath(out)
        return MainActor.assumeIsolated { () -> Int32 in
            let app = NSApplication.shared
            if let l = look { app.appearance = NSAppearance(named: l == "dark" ? .darkAqua : .aqua) }
            var choices = fake ? SkillsPicker.sample() : SkillsPicker.runningApps(MacCatalog())
            var preview: String?
            if state == "window-title", !choices.windows.isEmpty {
                let i = choices.windows.firstIndex { $0.name == "Safari" } ?? 0
                preview = choices.windows[i].name
                if choices.windows[i].detail.isEmpty { choices.windows[i].detail = SkillsPicker.sampleTitle }
            }
            let picker = SkillsPicker(choices: choices, mic: state != "mic-off")
            if let preview { picker.view.chooseWindowForShot(preview) }
            guard let frame = picker.panel.contentView?.superview else { return 1 }
            return withExtendedLifetime(picker) {
                frame.layoutSubtreeIfNeeded()
                return DevCLI.savePng(frame, 192, file) ? 0 : 1
            }
        }
    }

    /// The recorder with Record Skills' pill title. Its callbacks run on the recorder's threads.
    static func recorder(_ host: SkillsHost) -> Recorder {
        let rec = Recorder(host: host)
        rec.makePill = { PillHost(title: name + " recording") }
        rec.onFinished = { onMainAsync { SkillsController.shared?.finished() } }
        return rec
    }
}

/// The menu-bar item, the hotkey's target and the picker's owner.
///
@MainActor
final class SkillsController: NSObject {
    static weak var shared: SkillsController?
    let outRoot: String
    /// > 0 (--smoke SECONDS): a test run with no input. Records the main display without mic or webcam for that many
    /// seconds, saves like a normal recording, prints the folder and exits.
    let smokeSeconds: Int
    let host: SkillsHost
    let rec: Recorder
    private var settings: SkillsSettings
    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
    private var startItem = NSMenuItem(), stopItem = NSMenuItem(), micItem = NSMenuItem(), camItem = NSMenuItem()
    private var picker: SkillsPicker?
    private var finishing = false, quitting = false, failed = false
    private var saving = 0

    init(dataDir: String, outRoot: String, smokeSeconds: Int) {
        self.outRoot = outRoot
        self.smokeSeconds = smokeSeconds
        settings = SkillsSettings(path: (dataDir as NSString).appendingPathComponent("settings.txt"))
        let h = SkillsHost(dataDir: dataDir, outRoot: outRoot)
        host = h
        rec = SkillsApp.recorder(h)
        super.init()
        SkillsController.shared = self
        host.app = self
        if !SkillsHotKey.register() { Log.write("hotkey Control+Shift+R not registered (in use by another app)") }

        let menu = NSMenu()
        menu.autoenablesItems = false
        startItem = add(menu, "Start recording\u{2026}", #selector(startClicked))
        startItem.keyEquivalent = "r"
        startItem.keyEquivalentModifierMask = [.control, .shift]
        stopItem = add(menu, "Stop recording", #selector(stopClicked))
        menu.addItem(.separator())
        micItem = add(menu, "Microphone", #selector(micClicked))
        camItem = add(menu, "Webcam", #selector(camClicked))
        menu.addItem(.separator())
        _ = add(menu, "Open last recording", #selector(lastClicked))
        menu.addItem(.separator())
        _ = add(menu, "About Record Skills", #selector(aboutClicked))
        _ = add(menu, "Quit Record Skills", #selector(quitClicked))
        item.menu = menu
        item.button?.toolTip = SkillsApp.name
        item.button?.setAccessibilityLabel(SkillsApp.name)
        refresh()
        if smokeSeconds > 0 { start(SkillsTarget(monitorId: "primary", name: "Main"), "Smoke test", mic: false, webcam: false) }
    }

    private func add(_ menu: NSMenu, _ title: String, _ action: Selector) -> NSMenuItem {
        let i = NSMenuItem(title: title, action: action, keyEquivalent: "")
        i.target = self
        menu.addItem(i)
        return i
    }

    /// Menu for the current state; leaves once Quit was chosen (or the smoke run is over) and nothing is
    /// recording or being saved.
    private func refresh() {
        let busy = rec.busy
        item.button?.image = NSImage(systemSymbolName: busy ? "record.circle.fill" : "record.circle", accessibilityDescription: SkillsApp.name)
        startItem.isHidden = busy
        stopItem.isHidden = !busy
        startItem.isEnabled = !busy && !quitting
        stopItem.isEnabled = busy && !finishing
        micItem.state = settings.mic ? .on : .off
        camItem.state = settings.webcam ? .on : .off
        if quitting && !busy && saving == 0 {
            Log.write("quit")
            exit(failed ? 1 : 0)
        }
    }

    // MARK: from the recorder and the save thread

    func status(_ status: String, _ error: String?) {
        if status == "uploading" { finishing = true }
        if status == "failed" { fail(error ?? "unknown error") }
        refresh()
    }

    func finished() {
        finishing = false
        refresh()
    }

    func savingStarted() {
        saving += 1
        refresh()
    }

    func saved(_ folder: String?, _ failure: String?) {
        saving -= 1
        if let f = folder {
            if smokeSeconds > 0 {
                print(f)
                fflush(stdout)
                quitting = true
            } else {
                NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: f, isDirectory: true)])
            }
        } else {
            fail(failure ?? "unknown error")
        }
        refresh()
    }

    private func fail(_ why: String) {
        failed = true
        if smokeSeconds > 0 {
            SkillsApp.complain("failed: " + why)
            quitting = true
        } else {
            let alert = NSAlert()
            alert.messageText = "Recording failed"
            alert.informativeText = why == ScreenOnboarding.deniedError ? "Screen Recording is off for Record Skills." : why
            NSApp.activate()
            alert.runModal()
        }
    }

    // MARK: start and stop

    func hotkey() {
        if rec.busy { stopRecording() } else { openPicker() }
    }

    /// The only place Screen Recording is asked for (the system prompt, once); the picker then says what to do.
    @objc private func startClicked() {
        if !CGPreflightScreenCaptureAccess() { _ = CGRequestScreenCaptureAccess() }
        openPicker()
    }

    @objc private func stopClicked() { stopRecording() }

    private func stopRecording() {
        let r = rec
        guard let id = r.current else { return }
        DispatchQueue.global().async { r.stop(id: id) }
    }

    private func openPicker() {
        if rec.busy || quitting { return }
        if let p = picker {
            p.show()
            return
        }
        let p = SkillsPicker(choices: CGPreflightScreenCaptureAccess() ? SkillsPicker.choices(host.mac) : nil, mic: settings.mic)
        p.micChanged = { [weak self] on in self?.setMic(on) }
        p.done = { [weak self] target, title in
            guard let self = self else { return }
            self.picker = nil
            if let t = target { self.start(t, title, mic: self.settings.mic, webcam: self.settings.webcam) }
        }
        picker = p
        p.show()
        p.loadThumbnails()
    }

    private func sources(_ mic: Bool, _ webcam: Bool) -> String {
        let m = mic ? "on" : "off", w = webcam ? "on" : "off"
        return "microphone " + m + ", webcam " + w
    }

    private func start(_ what: SkillsTarget, _ title: String?, mic: Bool, webcam: Bool) {
        if rec.busy { return }
        let id = "rs-" + DevCLI.stamp("yyyyMMddHHmmss")
        host.begin(title: title ?? what.windowTitle, started: Date())
        var o = StartOpts()
        o.monitor = what.monitorId
        o.window = what.windowId
        o.mic = mic
        o.cam.on = webcam
        // Never uploaded: a part size gives the long-recording capture cap (8 GiB) instead of the single upload's.
        o.partBytes = VideoCap.chunked
        let target = what.windowId.map { "window " + $0 } ?? "monitor " + (what.monitorId ?? "")
        Log.write("start " + id + ": " + target + ", " + sources(mic, webcam))
        rec.start(id: id, maxSeconds: smokeSeconds > 0 ? smokeSeconds : RecordingLength.maxSeconds, opts: o, uploadToken: "", received: .nan)
        refresh()
    }

    // MARK: menu

    @objc private func micClicked() { setMic(!settings.mic) }

    /// From the menu or the picker's switch; both show the same setting.
    private func setMic(_ on: Bool) {
        settings.mic = on
        settings.save()
        picker?.view.setMic(on)
        refresh()
    }

    @objc private func camClicked() {
        settings.webcam = !settings.webcam
        settings.save()
        refresh()
    }

    /// The newest recording's folder, else the folder recordings go to.
    @objc private func lastClicked() {
        NSWorkspace.shared.open(URL(fileURLWithPath: SkillsOutput.latestFolder(outRoot) ?? outRoot, isDirectory: true))
    }

    @objc private func aboutClicked() {
        let credits = "MIT licence. Copyright (c) 2026 Tyler Dooks. Uses whisper.cpp and OpenAI Whisper (MIT); see THIRD_PARTY_NOTICES.md in the app."
        NSApp.activate()
        NSApp.orderFrontStandardAboutPanel(options: [
            .applicationIcon: NSApp.applicationIconImage as Any,
            .applicationName: SkillsApp.name,
            .applicationVersion: SkillsApp.version,
            .version: "",
            .credits: NSAttributedString(string: credits),
        ])
    }

    /// Stops a running recording and leaves once it has been saved.
    @objc private func quitClicked() {
        quitting = true
        picker?.panel.close()
        stopRecording()
        refresh()
    }
}
