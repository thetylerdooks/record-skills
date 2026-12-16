import Foundation

enum Errors {
    static func message(_ e: Error) -> String {
        if let p = e as? PendingError { return p.description }
        if let c = e as? CaptureError { return c.description }
        return Config.message(e)
    }
}
