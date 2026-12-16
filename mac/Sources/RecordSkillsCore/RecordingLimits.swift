/// Recording length and video size limits.

public enum VideoCap {
    public static let chunked: Int64 = Int64(8) * 1024 * 1024 * 1024
    public static func bytes(_ partBytes: Int64, _ maxSeconds: Int, _ hasAudio: Bool) -> Int64 {
        let audio: Int64 = hasAudio ? 17500 * Int64(maxSeconds) : 0 // AAC 128 kb/s (16 KB/s) plus container overhead
        return (partBytes > 0 && maxSeconds > 300 ? chunked : Int64(250 * 1024 * 1024)) - audio
    }
}

/// Longest recording: 4 h, the recorder's own ceiling.
public enum RecordingLength {
    public static let maxSeconds = 14400
    public static func clamp(_ maxSeconds: Int) -> Int { return max(1, min(RecordingLength.maxSeconds, maxSeconds)) }
}
