import AVFoundation
import CoreMedia
import RecordSkillsCore

/// One finished recording to turn into its folder.
struct SkillsJob: Sendable {
    var video: String
    /// The microphone's transcription WAV; nil = transcribe the video's own audio track, when it has one.
    var wav: String?
    /// Where the recording's folder is made (Downloads, or --out).
    var outRoot: String
    /// transcript.md's heading only (nil or blank = "Recording"); the folder is named by the date.
    var title: String?
    var started: Date
    var capBytes = SkillsOutput.defaultCapBytes
    var whisperCli: String, model: String
    var log: @Sendable (String) -> Void
}

/// Builds a recording's folder: video.mp4 re-encoded to the size cap (AVAssetReader -> AVAssetWriter: H.264 inside
/// 1280x720, AAC 96 kb/s, moov first), transcript.md and, when there is speech, transcript.vtt from whisper-cli, inside
/// SkillsOutput.saveFolder. Blocking; the callers run it on a background thread (or the CLI's main).
///
enum SkillsSave {
    struct Source: @unchecked Sendable {
        let asset: AVURLAsset
        let video: AVAssetTrack
        let audio: AVAssetTrack?
        /// -1 = unknown.
        let seconds: Double
        let size: ISize
        /// Of the encoded audio track: 1 or 2.
        let channels: Int
    }

    /// whisper-cli and its model: Resources/whisper in the app bundle, or RECORD_SKILLS_WHISPER_CLI / RECORD_SKILLS_WHISPER_MODEL (dev).
    static func whisper() -> (cli: String, model: String) {
        let env = ProcessInfo.processInfo.environment
        let dir = ((Bundle.main.resourcePath ?? "") as NSString).appendingPathComponent("whisper")
        return (env["RECORD_SKILLS_WHISPER_CLI"] ?? (dir as NSString).appendingPathComponent("whisper-cli"),
                env["RECORD_SKILLS_WHISPER_MODEL"] ?? (dir as NSString).appendingPathComponent("ggml-base.en-q5_1.bin"))
    }

    /// The finished folder's path.
    static func process(_ job: SkillsJob) throws -> String {
        let fm = FileManager.default
        guard fm.fileExists(atPath: job.video) else { throw CaptureError("Source video not found: " + job.video) }
        let src = try open(job.video)
        job.log("Source duration " + (src.seconds < 0 ? "unknown" : SkillsOutput.readableTime(src.seconds)) + ", audio stream: "
                + (src.audio != nil ? "yes" : "no"))

        let workDir = (NSTemporaryDirectory() as NSString).appendingPathComponent("record-skills-" + UUID().uuidString)
        defer { try? fm.removeItem(atPath: workDir) }
        try fm.createDirectory(atPath: workDir, withIntermediateDirectories: true)
        return try SkillsOutput.saveFolder(DataDir.fullPath(job.outRoot), job.started) { dir in
            // Encoded in the work folder: the writer's faststart pass leaves a temp file beside its output.
            let encoded = (workDir as NSString).appendingPathComponent("video.mp4")
            try encodeWithinCap(src, job.capBytes, encoded, job.log)
            try fm.moveItem(atPath: encoded, toPath: (dir as NSString).appendingPathComponent("video.mp4"))

            let extracted = (workDir as NSString).appendingPathComponent("audio.wav")
            var wav: String?
            if let w = job.wav, fm.fileExists(atPath: w) {
                let ready = (try? WavFile.Reader(path: w)).map { $0.rate == 16000 && $0.channels == 1 } ?? false
                if ready { wav = w } else { wav = try pcm16k(w, extracted) }
            } else if src.audio != nil {
                wav = try pcm16k(job.video, extracted)
            }
            var cues: [SkillsCue] = []
            if let w = wav { cues = try transcribe(job, w, workDir) }
            job.log("Transcript cues: " + String(cues.count))
            try SkillsOutput.writeTranscript(dir, job.title, job.started, src.seconds, cues, wav != nil)
        }
    }

    // MARK: source

    /// Runs an async load and waits for it (at most 60 s): the callers are plain threads.
    static func blocking<T>(_ what: String, _ load: @escaping @Sendable () async throws -> T) throws -> T {
        let done = Event(), value = Box<T>(), failure = Box<String>()
        Task.detached {
            do { value.value = try await load() } catch { failure.value = Errors.message(error) }
            done.set()
        }
        if !done.wait(60) { throw CaptureError(what + " timed out") }
        guard let v = value.value else { throw CaptureError(what + " failed (" + (failure.value ?? "unknown") + ")") }
        return v
    }

    static func open(_ file: String) throws -> Source {
        let asset = AVURLAsset(url: URL(fileURLWithPath: file))
        return try blocking("reading " + file) {
            guard let v = try await asset.loadTracks(withMediaType: .video).first else { throw CaptureError("no video track") }
            let a = try await asset.loadTracks(withMediaType: .audio).first
            let d = CMTimeGetSeconds(try await asset.load(.duration))
            let size = try await v.load(.naturalSize)
            var channels = 2
            if let a = a, let fd = try await a.load(.formatDescriptions).first, let asbd = CMAudioFormatDescriptionGetStreamBasicDescription(fd) {
                channels = asbd.pointee.mChannelsPerFrame == 1 ? 1 : 2
            }
            return Source(asset: asset, video: v, audio: a, seconds: d.isFinite && d > 0 ? d : -1,
                          size: ISize(Int(size.width.rounded()), Int(size.height.rounded())), channels: channels)
        }
    }

    // MARK: video

    ///
    static func encodeWithinCap(_ src: Source, _ cap: Int64, _ target: String, _ log: (String) -> Void) throws {
        let size = SkillsOutput.fitSize(src.size.width, src.size.height)
        var kbps = SkillsOutput.videoKbps(cap, src.seconds, src.audio != nil ? SkillsOutput.audioKbps : 0)
        while true {
            log("Encoding video at " + String(kbps) + " kbps")
            try encode(src, size, kbps, target)
            let bytes = Recorder.fileSize(target)
            let sizeText = String(bytes) + " bytes (cap " + String(cap) + ")"
            if bytes <= cap {
                log("video.mp4 is " + sizeText)
                return
            }
            if kbps <= SkillsOutput.minVideoKbps {
                log("video.mp4 is over the cap at the minimum bitrate, keeping it: " + sizeText)
                return
            }
            log("video.mp4 is over the cap, re-encoding lower: " + sizeText)
            kbps = SkillsOutput.nextLowerKbps(kbps)
        }
    }

    static func pcmSettings(_ rate: Int, _ channels: Int) -> [String: Any] {
        return [AVFormatIDKey: kAudioFormatLinearPCM, AVSampleRateKey: rate, AVNumberOfChannelsKey: channels, AVLinearPCMBitDepthKey: 16,
                AVLinearPCMIsFloatKey: false, AVLinearPCMIsBigEndianKey: false, AVLinearPCMIsNonInterleaved: false]
    }

    /// AAC 96 kb/s at 48 kHz, mono or stereo as the source.
    static func aacSettings(_ channels: Int) -> [String: Any] {
        var layout = AudioChannelLayout()
        layout.mChannelLayoutTag = channels == 1 ? kAudioChannelLayoutTag_Mono : kAudioChannelLayoutTag_Stereo
        return [AVFormatIDKey: kAudioFormatMPEG4AAC, AVSampleRateKey: 48000, AVNumberOfChannelsKey: channels,
                AVEncoderBitRateKey: SkillsOutput.audioKbps * 1000,
                AVChannelLayoutKey: Data(bytes: &layout, count: MemoryLayout<AudioChannelLayout>.size)]
    }

    static func encode(_ src: Source, _ size: ISize, _ kbps: Int, _ target: String) throws {
        func failed(_ why: String) -> CaptureError { return CaptureError("video encode failed (" + why + ")") }
        try? FileManager.default.removeItem(atPath: target)
        let reader: AVAssetReader, writer: AVAssetWriter
        do {
            reader = try AVAssetReader(asset: src.asset)
            writer = try AVAssetWriter(outputURL: URL(fileURLWithPath: target), fileType: .mp4)
        } catch { throw failed(Errors.message(error)) }
        writer.shouldOptimizeForNetworkUse = true
        let group = DispatchGroup()
        var pumps: [Pump] = []

        let vout = AVAssetReaderTrackOutput(track: src.video, outputSettings: [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
        ])
        vout.alwaysCopiesSampleData = false
        let compression: [String: Any] = [AVVideoAverageBitRateKey: kbps * 1000, AVVideoProfileLevelKey: AVVideoProfileLevelH264HighAutoLevel]
        let vin = AVAssetWriterInput(mediaType: .video, outputSettings: [
            AVVideoCodecKey: AVVideoCodecType.h264, AVVideoWidthKey: size.width, AVVideoHeightKey: size.height,
            AVVideoScalingModeKey: AVVideoScalingModeResize, AVVideoCompressionPropertiesKey: compression,
        ])
        vin.expectsMediaDataInRealTime = false
        guard reader.canAdd(vout), writer.canAdd(vin) else { throw failed("H.264 " + String(size.width) + "x" + String(size.height) + " not accepted") }
        reader.add(vout)
        writer.add(vin)
        pumps.append(Pump(vout, vin, group, "com.recordskills.encode.video"))

        if let track = src.audio {
            let aout = AVAssetReaderTrackOutput(track: track, outputSettings: pcmSettings(48000, src.channels))
            aout.alwaysCopiesSampleData = false
            let ain = AVAssetWriterInput(mediaType: .audio, outputSettings: aacSettings(src.channels))
            ain.expectsMediaDataInRealTime = false
            guard reader.canAdd(aout), writer.canAdd(ain) else { throw failed("AAC " + String(src.channels) + " ch not accepted") }
            reader.add(aout)
            writer.add(ain)
            pumps.append(Pump(aout, ain, group, "com.recordskills.encode.audio"))
        }

        guard reader.startReading() else { throw failed(reader.error.map { Errors.message($0) } ?? "source not readable") }
        guard writer.startWriting() else {
            reader.cancelReading()
            throw failed(writer.error.map { Errors.message($0) } ?? "writer")
        }
        writer.startSession(atSourceTime: .zero)
        for p in pumps { p.start() }
        group.wait()
        if writer.status == .writing && reader.status == .completed {
            let done = Event()
            writer.finishWriting { done.set() }
            done.wait()
        }
        if writer.status != .completed {
            let why = (reader.error ?? writer.error).map { Errors.message($0) } ?? "not completed"
            reader.cancelReading()
            writer.cancelWriting()
            throw failed(why)
        }
    }

    /// One track's pull loop, on its own background queue: decoded samples from the reader into the writer's encoder
    /// until the track ends or either side fails.
    final class Pump: @unchecked Sendable {
        let out: AVAssetReaderTrackOutput, input: AVAssetWriterInput, group: DispatchGroup, queue: DispatchQueue
        private var open = true

        init(_ out: AVAssetReaderTrackOutput, _ input: AVAssetWriterInput, _ group: DispatchGroup, _ label: String) {
            self.out = out; self.input = input; self.group = group
            queue = DispatchQueue(label: label, qos: .background)
        }

        func start() {
            group.enter()
            input.requestMediaDataWhenReady(on: queue) { self.step() }
        }

        /// On queue. Empty marker buffers (AudioMux.isFrame) carry nothing to encode.
        private func step() {
            while open && input.isReadyForMoreMediaData {
                guard let sb = out.copyNextSampleBuffer(), !AudioMux.isFrame(sb) || input.append(sb) else {
                    open = false
                    input.markAsFinished()
                    group.leave()
                    return
                }
            }
        }
    }

    // MARK: transcript

    /// The first audio track of `file` (a WAV, or the video) as the WAV whisper-cli reads: 16 kHz mono 16-bit.
    static func pcm16k(_ file: String, _ out: String) throws -> String {
        func failed(_ why: String) -> CaptureError { return CaptureError("audio extract failed (" + why + ")") }
        let asset = AVURLAsset(url: URL(fileURLWithPath: file))
        let found: AVAssetTrack? = try blocking("reading " + file) { try await asset.loadTracks(withMediaType: .audio).first }
        guard let track = found else { throw failed("no audio track in " + file) }
        let reader: AVAssetReader
        do { reader = try AVAssetReader(asset: asset) } catch { throw failed(Errors.message(error)) }
        let output = AVAssetReaderTrackOutput(track: track, outputSettings: pcmSettings(16000, 1))
        guard reader.canAdd(output) else { throw failed("16 kHz mono not accepted") }
        reader.add(output)
        guard reader.startReading() else { throw failed(reader.error.map { Errors.message($0) } ?? "not readable") }
        let w = try WavWriter(path: out, rate: 16000, channels: 1)
        while let sb = output.copyNextSampleBuffer() {
            guard let pcm = AudioBuffers.floats(sb, channels: 1) else { continue }
            try w.write(pcm.samples.map { Int16(max(-32768, min(32767, ($0 * 32768).rounded()))) })
        }
        try w.finish()
        if reader.status != .completed { throw failed(reader.error.map { Errors.message($0) } ?? "not completed") }
        return out
    }

    ///
    static func transcribe(_ job: SkillsJob, _ wav: String, _ workDir: String) throws -> [SkillsCue] {
        guard FileManager.default.fileExists(atPath: job.model) else { throw CaptureError("Whisper model not found: " + job.model) }
        let outBase = (workDir as NSString).appendingPathComponent("whisper")
        job.log("Transcribing " + wav)
        let p = Process()
        p.executableURL = URL(fileURLWithPath: job.whisperCli)
        p.arguments = ["-m", job.model, "-f", wav, "-l", "en", "-t", String(min(4, ProcessInfo.processInfo.processorCount)), "-np", "-ovtt",
                       "-of", outBase]
        let pipe = Pipe()
        p.standardInput = FileHandle.nullDevice
        p.standardOutput = pipe
        p.standardError = pipe
        p.qualityOfService = .background
        do { try p.run() } catch { throw CaptureError("Could not start " + job.whisperCli + ": " + Config.message(error)) }
        let output = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        p.waitUntilExit()
        if p.terminationStatus != 0 {
            throw CaptureError("whisper-cli failed (exit " + String(p.terminationStatus) + "): " + NetParse.trim(String(output.suffix(800))))
        }
        guard let vtt = try? SecureFile.readText(outBase + ".vtt") else { throw CaptureError("whisper-cli did not write " + outBase + ".vtt") }
        return SkillsOutput.parseVtt(vtt)
    }
}
