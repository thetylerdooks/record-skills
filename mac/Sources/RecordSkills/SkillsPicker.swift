import AppKit
import RecordSkillsCore
import ScreenCaptureKit

// Record Skills' picker window: what to record, a title, the microphone switch, Start. The design is
// docs/record-skills-ui.md (Windows implements the same spec in recorder/SkillsPicker.cs). Every size below is in points
// and every colour is fixed: the window is light whatever the system appearance, and everything in it is drawn here.

/// The picker's colours, fonts and drawing helpers. Light theme in Record Skills's palette.
@MainActor
enum PickerStyle {
    static let cardHex = 0xFFFFFF, tealHex = 0x1FA89A, tealTintHex = 0xE9F6F5, hoverHex = 0xFBFAF7
    static let paper = rgb(0xF5F3EE), card = rgb(cardHex), line = rgb(0xE2DED5), lineStrong = rgb(0xC4BFB3)
    static let ink = rgb(0x111318), graphite = rgb(0x5B606B), faded = rgb(0xA3A8B3), teal = rgb(tealHex)
    static let red = rgb(0xF2463A), redHover = rgb(0xDC4137), redDown = rgb(0xC03B32)
    static let cancelHover = rgb(0xEAE6DF), mainText = rgb(0x196560)

    static let title = NSFont.systemFont(ofSize: 20, weight: .semibold), button = NSFont.systemFont(ofSize: 15, weight: .semibold)
    static let strong = NSFont.systemFont(ofSize: 13, weight: .semibold), base = NSFont.systemFont(ofSize: 13)
    static let smallStrong = NSFont.systemFont(ofSize: 12, weight: .semibold), small = NSFont.systemFont(ofSize: 12)

    static let aqua = NSAppearance(named: .aqua)

    static func rgb(_ hex: Int) -> NSColor {
        return NSColor(srgbRed: CGFloat((hex >> 16) & 0xFF) / 255, green: CGFloat((hex >> 8) & 0xFF) / 255, blue: CGFloat(hex & 0xFF) / 255, alpha: 1)
    }

    /// `a` with the share `t` of `b`.
    static func mix(_ a: Int, _ b: Int, _ t: Double) -> NSColor {
        func channel(_ shift: Int) -> Int {
            let x = Double((a >> shift) & 0xFF), y = Double((b >> shift) & 0xFF)
            return Int((x + (y - x) * t).rounded())
        }
        return rgb(channel(16) << 16 | channel(8) << 8 | channel(0))
    }

    static func fill(_ r: NSRect, _ radius: CGFloat, _ c: NSColor) {
        c.setFill()
        NSBezierPath(roundedRect: r, xRadius: radius, yRadius: radius).fill()
    }

    /// An outline of `width` drawn wholly inside r.
    static func stroke(_ r: NSRect, _ radius: CGFloat, _ c: NSColor, _ width: CGFloat) {
        let inner = max(0, radius - width / 2)
        let p = NSBezierPath(roundedRect: r.insetBy(dx: width / 2, dy: width / 2), xRadius: inner, yRadius: inner)
        p.lineWidth = width
        c.setStroke()
        p.stroke()
    }

    static func attributed(_ s: String, _ font: NSFont, _ color: NSColor, _ align: NSTextAlignment, _ mode: NSLineBreakMode) -> NSAttributedString {
        let p = NSMutableParagraphStyle()
        p.lineBreakMode = mode
        p.alignment = align
        return NSAttributedString(string: s, attributes: [.font: font, .foregroundColor: color, .paragraphStyle: p])
    }

    static func width(_ s: String, _ font: NSFont) -> CGFloat {
        return ceil(NSAttributedString(string: s, attributes: [.font: font]).size().width)
    }

    /// One line, centred vertically in r, ending in an ellipsis when it does not fit. For flipped views.
    static func text(_ s: String, _ font: NSFont, _ color: NSColor, _ r: NSRect, _ align: NSTextAlignment = .left) {
        if s.isEmpty || r.width <= 0 { return }
        let a = attributed(s, font, color, align, .byTruncatingTail)
        let h = ceil(a.size().height)
        // A little taller than the line, so a line with taller glyphs (emoji, CJK) is still drawn.
        a.draw(in: NSRect(x: r.minX, y: r.minY + ((r.height - h) / 2).rounded(), width: r.width, height: h + 6))
    }

    static func image(_ image: NSImage, _ r: NSRect) {
        NSGraphicsContext.current?.imageInterpolation = .high
        image.draw(in: r, from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
    }
}

/// What the picker lists: the screens, then the open windows.
struct PickerChoices {
    var screens: [SkillsTarget] = [], windows: [SkillsTarget] = []
}

/// A control of the picker that takes the keyboard. Return starts (on Cancel it cancels), Esc cancels, Tab and Shift+Tab
/// move on; `key` gets the other keys and `pressed` the mouse button.
class PickerControl: NSView {
    /// Focus outlines show only after the keyboard was used.
    static var keyboard = false
    weak var picker: SkillsPickerView?

    override var isFlipped: Bool { return true }
    override var acceptsFirstResponder: Bool { return true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { return true }

    override func becomeFirstResponder() -> Bool {
        needsDisplay = true
        return true
    }

    override func resignFirstResponder() -> Bool {
        needsDisplay = true
        return true
    }

    /// Has the keyboard focus and shows it.
    var ring: Bool { return PickerControl.keyboard && window?.firstResponder === self }

    /// Key codes: 36 Return, 76 Enter, 53 Esc, 48 Tab, 49 Space.
    func key(_ code: UInt16) -> Bool { return false }

    func pressed(_ event: NSEvent) {}

    override func keyDown(with event: NSEvent) {
        PickerControl.keyboard = true
        needsDisplay = true
        switch event.keyCode {
        case 36, 76: picker?.enter(from: self)
        case 53: picker?.cancel()
        case 48:
            if event.modifierFlags.contains(.shift) { window?.selectPreviousKeyView(self) } else { window?.selectNextKeyView(self) }
        default:
            if !key(event.keyCode) { super.keyDown(with: event) }
        }
    }

    override func mouseDown(with event: NSEvent) {
        PickerControl.keyboard = false
        window?.makeFirstResponder(self)
        pressed(event)
    }
}

/// The scrolling list of choices: a "Screens" section of cards with a thumbnail, then a "Windows" section of rows with
/// the app's icon. One choice is selected at a time. It only scrolls vertically; a long text ends in an ellipsis.
///
final class PickerList: PickerControl {
    /// Free strip on the right of the rows, where the scrollbar thumb appears when the list scrolls.
    static let gutter: CGFloat = 16
    static let mainTag = "Main"

    /// Where the pieces of one row are. `tag` is empty when the row has no "Main" pill, `detail` when it has one line.
    struct Parts {
        var bounds = NSRect.zero, image = NSRect.zero, name = NSRect.zero, detail = NSRect.zero, tag = NSRect.zero, radio = NSRect.zero
    }

    /// A section label (entry -1) or a choice.
    private struct Row {
        var header: String?
        var entry = -1
        var top: CGFloat = 0, height: CGFloat = 0
    }

    private var entries: [SkillsTarget]
    private let rows: [Row]
    private let ownIcon: NSImage? = NSApplication.shared.applicationIconImage
    private var selected = -1, hover = -1
    private var scroll: CGFloat = 0, dragAt: CGFloat = -1
    private var tracking: NSTrackingArea?
    let contentHeight: CGFloat
    var onSelect: (() -> Void)?, onPick: (() -> Void)?

    init(_ choices: PickerChoices) {
        let entries = choices.screens + choices.windows
        var rows: [Row] = []
        if !choices.screens.isEmpty { rows.append(Row(header: "Screens")) }
        for i in choices.screens.indices { rows.append(Row(entry: i)) }
        if !choices.windows.isEmpty { rows.append(Row(header: "Windows")) }
        for i in choices.windows.indices { rows.append(Row(entry: choices.screens.count + i)) }
        if rows.isEmpty { rows.append(Row(header: "No screens or windows were found.")) }
        var y: CGFloat = 0
        for i in rows.indices {
            if i > 0 { y += rows[i].header != nil ? 14 : rows[i - 1].header != nil ? 0 : 6 }
            rows[i].top = y
            rows[i].height = rows[i].header != nil ? 26 : entries[rows[i].entry].windowId == nil ? 72 : 48
            y += rows[i].height
        }
        self.entries = entries
        self.rows = rows
        contentHeight = y
        super.init(frame: .zero)
        setAccessibilityElement(true)
        setAccessibilityRole(.list)
        setAccessibilityLabel("What to record")
    }

    required init?(coder: NSCoder) { return nil }

    var chosen: SkillsTarget? { return selected < 0 ? nil : entries[rows[selected].entry] }
    private var rowWidth: CGFloat { return bounds.width - PickerList.gutter }
    private var maxScroll: CGFloat { return max(0, contentHeight - bounds.height) }

    /// Selects the first choice that matches; false when none does. The list must have its frame by then.
    func choose(_ match: (SkillsTarget) -> Bool) -> Bool {
        guard let i = rows.firstIndex(where: { $0.entry >= 0 && match(entries[$0.entry]) }) else { return false }
        select(i)
        return true
    }

    /// A screen's thumbnail, which arrives after the window opened.
    func setImage(_ displayID: UInt32, _ image: NSImage) {
        for i in entries.indices where entries[i].windowId == nil && entries[i].displayID == displayID { entries[i].image = image }
        needsDisplay = true
    }

    private func select(_ i: Int) {
        let changed = i != selected
        selected = i
        // The first choice of a section brings its label into view with it. (A choice is never row 0.)
        let top = rows[i - 1].header != nil ? rows[i - 1].top : rows[i].top, bottom = rows[i].top + rows[i].height
        let margin = min(20, max(0, (bounds.height - (bottom - top)) / 2))
        if top < scroll + margin { setScroll(top - margin) }
        else if bottom > scroll + bounds.height - margin { setScroll(bottom + margin - bounds.height) }
        guard changed else { return }
        let label = entries[rows[i].entry].label
        setAccessibilityValue(label)
        setAccessibilityValueDescription(label)
        needsDisplay = true
        onSelect?()
    }

    /// Moves the selection `by` choices (section labels are skipped), stopping at the ends.
    private func step(_ by: Int) {
        var at = selected, i = selected, left = abs(by)
        while left > 0 {
            i += by.signum()
            if i < 0 || i >= rows.count { break }
            if rows[i].entry < 0 { continue }
            at = i
            left -= 1
        }
        if at >= 0 { select(at) }
    }

    private func setScroll(_ to: CGFloat) {
        let clamped = max(0, min(maxScroll, to.rounded()))
        if clamped == scroll { return }
        scroll = clamped
        needsDisplay = true
    }

    func parts(_ row: Int) -> Parts {
        let r = rows[row]
        var p = Parts()
        p.bounds = NSRect(x: 0, y: r.top - scroll, width: rowWidth, height: r.height)
        if r.entry < 0 { return p }
        let e = entries[r.entry], b = p.bounds
        p.radio = NSRect(x: b.maxX - 16 - 18, y: b.minY + (b.height - 18) / 2, width: 18, height: 18)
        let right = p.radio.minX - 12
        let x: CGFloat
        if e.windowId == nil {
            p.image = NSRect(x: b.minX + 10, y: b.minY + 9, width: 96, height: 54)
            x = p.image.maxX + 14
        } else {
            p.image = NSRect(x: b.minX + 12, y: b.minY + (b.height - 32) / 2, width: 32, height: 32)
            x = p.image.maxX + 12
        }
        if e.detail.isEmpty {
            p.name = NSRect(x: x, y: b.minY, width: right - x, height: b.height)
        } else {
            let top = b.minY + (b.height - 20 - 18) / 2
            p.name = NSRect(x: x, y: top, width: right - x, height: 20)
            p.detail = NSRect(x: x, y: top + 20, width: right - x, height: 18)
        }
        if e.main {
            // A long name is cut so the pill always fits.
            let tag = PickerStyle.width(PickerList.mainTag, PickerStyle.smallStrong) + 16
            p.name.size.width = max(0, min(PickerStyle.width(e.name, PickerStyle.strong), p.name.width - 8 - tag))
            p.tag = NSRect(x: p.name.maxX + 8, y: p.name.minY + (p.name.height - 20) / 2, width: tag, height: 20)
        }
        return p
    }

    /// Scrollbar thumb; empty when everything fits.
    private func thumb() -> NSRect {
        let h = bounds.height
        if maxScroll <= 0 || h <= 0 { return .zero }
        let t = max(28, (h * h / contentHeight).rounded())
        return NSRect(x: rowWidth + 7, y: (scroll * (h - t) / maxScroll).rounded(), width: 4, height: t)
    }

    private func rowAt(_ p: NSPoint) -> Int {
        if p.x < 0 || p.x >= rowWidth || p.y < 0 || p.y >= bounds.height { return -1 }
        return rows.firstIndex { $0.entry >= 0 && p.y >= $0.top - scroll && p.y < $0.top - scroll + $0.height } ?? -1
    }

    private func point(_ event: NSEvent) -> NSPoint { return convert(event.locationInWindow, from: nil) }

    // MARK: drawing

    override func draw(_ dirtyRect: NSRect) {
        NSGraphicsContext.saveGraphicsState()
        defer { NSGraphicsContext.restoreGraphicsState() }
        NSBezierPath(rect: bounds).addClip()
        PickerStyle.paper.setFill()
        bounds.fill()
        for i in rows.indices {
            let p = parts(i)
            if p.bounds.maxY <= 0 || p.bounds.minY >= bounds.height { continue }
            if let header = rows[i].header {
                PickerStyle.text(header, PickerStyle.smallStrong, PickerStyle.graphite,
                                 NSRect(x: 2, y: p.bounds.minY, width: p.bounds.width - 2, height: 22))
            } else {
                paint(entries[rows[i].entry], p, i == selected, i == hover)
            }
        }
        // Rows that continue past an edge fade into the window instead of being cut.
        if scroll > 0 { fade(NSRect(x: 0, y: 0, width: rowWidth, height: 20), solidAtTop: true) }
        if scroll < maxScroll { fade(NSRect(x: 0, y: bounds.height - 20, width: rowWidth, height: 20), solidAtTop: false) }
        let t = thumb()
        if !t.isEmpty { PickerStyle.fill(t, t.width / 2, dragAt >= 0 ? PickerStyle.graphite : PickerStyle.lineStrong) }
    }

    private func fade(_ r: NSRect, solidAtTop: Bool) {
        guard let g = NSGradient(starting: PickerStyle.paper, ending: PickerStyle.paper.withAlphaComponent(0)) else { return }
        NSGraphicsContext.saveGraphicsState()
        NSBezierPath(rect: r).addClip()
        g.draw(from: NSPoint(x: r.minX, y: solidAtTop ? r.minY : r.maxY), to: NSPoint(x: r.minX, y: solidAtTop ? r.maxY : r.minY), options: [])
        NSGraphicsContext.restoreGraphicsState()
    }

    private func paint(_ e: SkillsTarget, _ p: Parts, _ on: Bool, _ hot: Bool) {
        let back = on ? PickerStyle.tealTintHex : hot ? PickerStyle.hoverHex : PickerStyle.cardHex
        PickerStyle.fill(p.bounds, 12, PickerStyle.rgb(back))
        if on {
            PickerStyle.stroke(p.bounds, 12, PickerStyle.teal, 2)
        } else {
            PickerStyle.stroke(p.bounds, 12, hot ? PickerStyle.lineStrong : PickerStyle.line, 1)
        }

        if e.windowId == nil {
            paintThumbnail(e.image, p.image)
        } else if let icon = e.image ?? ownIcon {
            PickerStyle.image(icon, p.image)
        }

        PickerStyle.text(e.name, PickerStyle.strong, PickerStyle.ink, p.name)
        PickerStyle.text(e.detail, PickerStyle.small, PickerStyle.graphite, p.detail)
        if !p.tag.isEmpty {
            PickerStyle.fill(p.tag, p.tag.height / 2, PickerStyle.mix(back, PickerStyle.tealHex, 0.16))
            PickerStyle.text(PickerList.mainTag, PickerStyle.smallStrong, PickerStyle.mainText, p.tag, .center)
        }

        if on {
            PickerStyle.fill(p.radio, 9, PickerStyle.teal)
            PickerStyle.fill(p.radio.insetBy(dx: 5.5, dy: 5.5), 3.5, .white)
        } else {
            PickerStyle.fill(p.radio, 9, PickerStyle.card)
            PickerStyle.stroke(p.radio, 9, PickerStyle.lineStrong, 1.5)
        }
    }

    /// The screen's thumbnail, fitted into the box with rounded corners, or a monitor glyph when there is none.
    private func paintThumbnail(_ image: NSImage?, _ box: NSRect) {
        if let image = image, image.size.width > 0, image.size.height > 0 {
            let k = min(box.width / image.size.width, box.height / image.size.height)
            let w = max(1, (image.size.width * k).rounded()), h = max(1, (image.size.height * k).rounded())
            let r = NSRect(x: box.minX + ((box.width - w) / 2).rounded(), y: box.minY + ((box.height - h) / 2).rounded(), width: w, height: h)
            NSGraphicsContext.saveGraphicsState()
            NSBezierPath(roundedRect: r, xRadius: 6, yRadius: 6).addClip()
            PickerStyle.image(image, r)
            NSGraphicsContext.restoreGraphicsState()
            PickerStyle.stroke(r, 6, PickerStyle.lineStrong, 1)
            return
        }
        PickerStyle.fill(box, 6, PickerStyle.paper)
        PickerStyle.stroke(box, 6, PickerStyle.line, 1)
        let screen = NSRect(x: box.minX + (box.width - 34) / 2, y: box.minY + ((box.height - 22 - 5) / 2).rounded(.down), width: 34, height: 22)
        PickerStyle.stroke(screen, 3, PickerStyle.graphite, 2)
        PickerStyle.graphite.setFill()
        NSRect(x: screen.midX - 1, y: screen.maxY, width: 2, height: 3).fill()
        NSRect(x: screen.midX - 7, y: screen.maxY + 3, width: 14, height: 2).fill()
    }

    // MARK: mouse and keys

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let t = tracking { removeTrackingArea(t) }
        let t = NSTrackingArea(rect: bounds, options: [.mouseMoved, .mouseEnteredAndExited, .activeAlways, .inVisibleRect], owner: self, userInfo: nil)
        addTrackingArea(t)
        tracking = t
    }

    private func setHover(_ i: Int) {
        if i == hover { return }
        hover = i
        needsDisplay = true
    }

    override func mouseMoved(with event: NSEvent) { setHover(rowAt(point(event))) }

    override func mouseEntered(with event: NSEvent) { setHover(rowAt(point(event))) }

    override func mouseExited(with event: NSEvent) { setHover(-1) }

    override func pressed(_ event: NSEvent) {
        let p = point(event), t = thumb()
        if !t.isEmpty && p.x >= rowWidth {
            // Outside the thumb the click brings the thumb's middle under the pointer, and the drag goes on from there.
            dragAt = t.contains(p) ? p.y - t.minY : t.height / 2
            drag(p.y)
            return
        }
        let i = rowAt(p)
        if i < 0 { return }
        select(i)
        if event.clickCount == 2 { onPick?() }
    }

    private func drag(_ y: CGFloat) {
        let travel = bounds.height - thumb().height
        if travel > 0 { setScroll((y - dragAt) * maxScroll / travel) }
        needsDisplay = true
    }

    override func mouseDragged(with event: NSEvent) {
        if dragAt >= 0 { drag(point(event).y) }
    }

    override func mouseUp(with event: NSEvent) {
        if dragAt < 0 { return }
        dragAt = -1
        needsDisplay = true
    }

    /// A trackpad scrolls by its own distance, a wheel by 54 a notch.
    override func scrollWheel(with event: NSEvent) {
        var d = event.scrollingDeltaY
        if d == 0 { return }
        if !event.hasPreciseScrollingDeltas { d = (d < 0 ? -1 : 1) * max(1, abs(d)) * 54 }
        setScroll(scroll - d)
        setHover(rowAt(point(event)))
    }

    private func page(_ direction: Int) {
        guard selected >= 0 else { return }
        let target = rows[selected].top + CGFloat(direction) * bounds.height
        let choices = rows.indices.filter { rows[$0].entry >= 0 }
        if let i = choices.min(by: { abs(rows[$0].top - target) < abs(rows[$1].top - target) }) { select(i) }
    }

    /// 126 Up, 125 Down, 116 Page Up, 121 Page Down, 115 Home, 119 End.
    override func key(_ code: UInt16) -> Bool {
        switch code {
        case 126: step(-1)
        case 125: step(1)
        case 116: page(-1)
        case 121: page(1)
        case 115: step(-rows.count)
        case 119: step(rows.count)
        default: return false
        }
        return true
    }
}

/// The title's text box. Tells the field around it when the typing starts and ends, for its border.
final class PickerTitleBox: NSTextField {
    override func becomeFirstResponder() -> Bool {
        let ok = super.becomeFirstResponder()
        superview?.needsDisplay = true
        return ok
    }

    override func textDidEndEditing(_ notification: Notification) {
        super.textDidEndEditing(notification)
        superview?.needsDisplay = true
    }
}

/// The title field: a text box without a border inside a rounded white field, with a cue while it is empty.
///
final class PickerTitleField: NSView {
    static let maxLength = 120

    let box = PickerTitleBox(string: "")

    override init(frame: NSRect) {
        super.init(frame: frame)
        box.isBordered = false
        box.isBezeled = false
        box.drawsBackground = false
        box.focusRingType = .none
        box.font = PickerStyle.base
        box.textColor = PickerStyle.ink
        box.cell?.wraps = false
        box.cell?.isScrollable = false
        box.lineBreakMode = .byTruncatingTail
        box.cell?.usesSingleLineMode = true
        box.placeholderAttributedString = NSAttributedString(string: "Goes in the transcript heading", attributes: [
            .font: PickerStyle.base, .foregroundColor: NSColor.placeholderTextColor,
        ])
        box.setAccessibilityLabel(SkillsPickerView.titleLabel)
        addSubview(box)
    }

    required init?(coder: NSCoder) { return nil }

    override var isFlipped: Bool { return true }

    /// The box is one line high, inset 14, centred vertically.
    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        box.sizeToFit()
        let h = max(16, ceil(box.frame.height))
        box.frame = NSRect(x: 14, y: ((newSize.height - h) / 2).rounded(), width: max(0, newSize.width - 28), height: h)
    }

    override func mouseDown(with event: NSEvent) {
        PickerControl.keyboard = false
        window?.makeFirstResponder(box)
    }

    override func draw(_ dirtyRect: NSRect) {
        PickerStyle.fill(bounds, 10, PickerStyle.card)
        if box.currentEditor() != nil {
            PickerStyle.stroke(bounds, 10, PickerStyle.teal, 2)
        } else {
            PickerStyle.stroke(bounds, 10, PickerStyle.lineStrong, 1)
        }
    }
}

/// A labelled on/off switch across its whole width: the label on the left, the track and knob on the right. What it
/// shows is `on`, which the picker sets from the saved setting.
///
final class PickerSwitch: PickerControl {
    private let label: String
    var on: Bool {
        didSet {
            describe()
            needsDisplay = true
        }
    }
    /// The user flipped the switch (not: `on` was assigned).
    var onToggle: ((Bool) -> Void)?

    init(_ label: String, on: Bool) {
        self.label = label
        self.on = on
        super.init(frame: .zero)
        setAccessibilityElement(true)
        setAccessibilityRole(.checkBox)
        setAccessibilityLabel(label)
        describe()
    }

    required init?(coder: NSCoder) { return nil }

    private func describe() {
        setAccessibilityValue(NSNumber(value: on))
        setAccessibilityValueDescription(on ? "On" : "Off")
    }

    /// Right-aligned (2 in, which leaves room for the focus ring) and centred vertically.
    private var track: NSRect { return NSRect(x: bounds.width - 40 - 2, y: ((bounds.height - 22) / 2).rounded(), width: 40, height: 22) }

    private func flip() {
        on = !on
        onToggle?(on)
    }

    override func pressed(_ event: NSEvent) { flip() }

    override func key(_ code: UInt16) -> Bool {
        if code != 49 { return false }
        flip()
        return true
    }

    override func accessibilityPerformPress() -> Bool {
        flip()
        return true
    }

    override func draw(_ dirtyRect: NSRect) {
        let t = track
        PickerStyle.text(label, PickerStyle.strong, PickerStyle.ink, NSRect(x: 0, y: 0, width: t.minX - 12, height: bounds.height))
        PickerStyle.fill(t, 11, on ? PickerStyle.teal : PickerStyle.lineStrong)
        PickerStyle.fill(NSRect(x: on ? t.maxX - 3 - 16 : t.minX + 3, y: t.minY + 3, width: 16, height: 16), 8, PickerStyle.card)
        if ring { PickerStyle.stroke(t.insetBy(dx: -2, dy: -2), 13, PickerStyle.ink, 1) }
    }
}

/// A button drawn here: the big primary one (Start recording) or a quiet text one (Cancel).
///
final class PickerButton: PickerControl {
    private let title: String, primary: Bool
    private var hot = false, down = false
    private var tracking: NSTrackingArea?
    var enabled = true {
        didSet {
            setAccessibilityEnabled(enabled)
            needsDisplay = true
        }
    }
    var action: (() -> Void)?

    init(_ title: String, primary: Bool) {
        self.title = title
        self.primary = primary
        super.init(frame: .zero)
        setAccessibilityElement(true)
        setAccessibilityRole(.button)
        setAccessibilityLabel(title)
    }

    required init?(coder: NSCoder) { return nil }

    /// A disabled button is left out of the Tab order.
    override var acceptsFirstResponder: Bool { return enabled }

    /// The quiet button's width: its label plus 8 on each side.
    var textWidth: CGFloat { return PickerStyle.width(title, PickerStyle.base) + 16 }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let t = tracking { removeTrackingArea(t) }
        let t = NSTrackingArea(rect: bounds, options: [.mouseEnteredAndExited, .activeAlways, .inVisibleRect], owner: self, userInfo: nil)
        addTrackingArea(t)
        tracking = t
    }

    override func mouseEntered(with event: NSEvent) {
        hot = true
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        hot = false
        needsDisplay = true
    }

    override func pressed(_ event: NSEvent) {
        down = enabled
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        let inside = down && bounds.contains(convert(event.locationInWindow, from: nil))
        down = false
        needsDisplay = true
        if inside { press() }
    }

    private func press() {
        if enabled { action?() }
    }

    override func key(_ code: UInt16) -> Bool {
        if code != 49 { return false }
        press()
        return true
    }

    override func accessibilityPerformPress() -> Bool {
        press()
        return enabled
    }

    override func draw(_ dirtyRect: NSRect) {
        if primary {
            let fill = !enabled ? PickerStyle.line : down ? PickerStyle.redDown : hot ? PickerStyle.redHover : PickerStyle.red
            PickerStyle.fill(bounds, 12, fill)
            if ring {
                PickerStyle.stroke(bounds, 12, PickerStyle.ink, 2)
                PickerStyle.stroke(bounds.insetBy(dx: 2, dy: 2), 10, .white, 1)
            }
            PickerStyle.text(title, PickerStyle.button, enabled ? .white : PickerStyle.faded, bounds, .center)
            return
        }
        if hot || down { PickerStyle.fill(bounds, 8, down ? PickerStyle.line : PickerStyle.cancelHover) }
        if ring { PickerStyle.stroke(bounds, 8, PickerStyle.ink, 1) }
        PickerStyle.text(title, PickerStyle.base, hot || down || ring ? PickerStyle.ink : PickerStyle.graphite, bounds, .center)
    }
}

/// The picker's content, 520 wide and as high as its rows need (PickerLayout in the C#): logo, wordmark and hint, the
/// list, the title field, the microphone switch, Start recording, the stop shortcut and Cancel. With choices nil (Screen
/// Recording is off, which only macOS has) it says what to do about it and its button opens System Settings.
final class SkillsPickerView: NSView, NSTextFieldDelegate {
    static let width: CGFloat = 520, maxHeight: CGFloat = 660, pad: CGFloat = 24, minList: CGFloat = 120
    /// Above the list, and everything under it: 16 + label 20 + 6 + title 40 + 12 + microphone 32 + 14 + Start 48 + 10 +
    /// footer 28 + 16.
    static let listTop: CGFloat = 90, belowList: CGFloat = 242
    static let titleLabel = "Title (optional)"

    private let list: PickerList?
    private let field = PickerTitleField(frame: .zero)
    private let mic: PickerSwitch
    private let start: PickerButton
    private let cancelButton = PickerButton("Cancel", primary: false)
    private var labelRect = NSRect.zero, footRect = NSRect.zero, offRect = NSRect.zero
    /// The user typed a title: choices no longer change it.
    private var titleTyped = false
    var onStart: (() -> Void)?, onCancel: (() -> Void)?, onSettings: (() -> Void)?
    var onMic: ((Bool) -> Void)?

    override var isFlipped: Bool { return true }

    /// maxHeight: the most the content may take on this screen (80 % of its visible height less the title bar).
    init(choices: PickerChoices?, mic micOn: Bool, maxHeight: CGFloat) {
        list = choices.map { PickerList($0) }
        mic = PickerSwitch("Microphone", on: micOn)
        start = PickerButton(choices == nil ? "Open System Settings" : "Start recording", primary: true)
        super.init(frame: .zero)
        PickerControl.keyboard = false
        let w = SkillsPickerView.width, pad = SkillsPickerView.pad, inner = w - 2 * pad
        var y = SkillsPickerView.listTop
        if let list = list {
            let room = min(SkillsPickerView.maxHeight, maxHeight) - SkillsPickerView.listTop - SkillsPickerView.belowList
            let height = min(max(SkillsPickerView.minList, list.contentHeight), max(0, room))
            list.frame = NSRect(x: pad, y: y, width: inner + PickerList.gutter, height: height)
            y = list.frame.maxY + 16
            labelRect = NSRect(x: pad, y: y, width: inner, height: 20)
            y += 20 + 6
            field.frame = NSRect(x: pad, y: y, width: inner, height: 40)
            y += 40 + 12
            mic.frame = NSRect(x: pad, y: y, width: inner, height: 32)
            y += 32 + 14
        } else {
            let h = ceil(offText.boundingRect(with: NSSize(width: inner, height: 1000), options: [.usesLineFragmentOrigin]).height)
            offRect = NSRect(x: pad, y: y, width: inner, height: h)
            y += h + 14
        }
        start.frame = NSRect(x: pad, y: y, width: inner, height: 48)
        y += 48 + 10
        // Placed so the text ends at the content's right edge.
        let cancelWidth = cancelButton.textWidth
        cancelButton.frame = NSRect(x: w - pad + 8 - cancelWidth, y: y, width: cancelWidth, height: 28)
        footRect = NSRect(x: pad, y: y, width: cancelButton.frame.minX - 8 - pad, height: 28)
        frame = NSRect(x: 0, y: 0, width: w, height: y + 28 + 16)

        start.action = { [weak self] in self?.go() }
        cancelButton.action = { [weak self] in self?.onCancel?() }
        if let list = list {
            field.box.delegate = self
            mic.onToggle = { [weak self] on in self?.onMic?(on) }
            list.onSelect = { [weak self] in self?.selectionChanged() }
            list.onPick = { [weak self] in self?.go() }
            for v in [list, field, mic] as [NSView] { addSubview(v) }
            // Tab order: list, title, microphone, Start, Cancel.
            list.nextKeyView = field.box
            field.box.nextKeyView = mic
            mic.nextKeyView = start
            cancelButton.nextKeyView = list
            // The first selection: the main screen, else the first screen, else the first window.
            start.enabled = false
            if !list.choose({ $0.main }) { _ = list.choose({ _ in true }) }
        } else {
            cancelButton.nextKeyView = start
        }
        start.nextKeyView = cancelButton
        addSubview(start)
        addSubview(cancelButton)
        appearance = PickerStyle.aqua
        for v in subviews {
            v.appearance = PickerStyle.aqua
            (v as? PickerControl)?.picker = self
        }
        field.box.appearance = PickerStyle.aqua
    }

    required init?(coder: NSCoder) { return nil }

    private var offText: NSAttributedString {
        return PickerStyle.attributed("Turn " + SkillsApp.name + " on in System Settings > Privacy & Security > Screen & System Audio Recording, "
            + "then quit " + SkillsApp.name + " and open it again.", PickerStyle.base, PickerStyle.ink, .left, .byWordWrapping)
    }

    override func draw(_ dirtyRect: NSRect) {
        PickerStyle.paper.setFill()
        bounds.fill()
        // The logo: an Ink disc with the Tally Red dot, 11 across, in its centre.
        let logo = NSRect(x: 24, y: 22, width: 26, height: 26)
        PickerStyle.ink.setFill()
        NSBezierPath(ovalIn: logo).fill()
        PickerStyle.red.setFill()
        NSBezierPath(ovalIn: logo.insetBy(dx: 7.5, dy: 7.5)).fill()
        PickerStyle.text(SkillsApp.name, PickerStyle.title, PickerStyle.ink, NSRect(x: 60, y: 20, width: 436, height: 30))
        let hint = NSRect(x: 24, y: 56, width: 472, height: 20)
        if list == nil {
            PickerStyle.text("Screen Recording is off.", PickerStyle.base, PickerStyle.graphite, hint)
            offText.draw(in: offRect)
            return
        }
        PickerStyle.text("Pick what to record, then press Start.", PickerStyle.base, PickerStyle.graphite, hint)
        PickerStyle.text(SkillsPickerView.titleLabel, PickerStyle.strong, PickerStyle.ink, labelRect)
        PickerStyle.text("Control+Shift+R stops the recording", PickerStyle.small, PickerStyle.graphite, footRect)
    }

    /// What takes the keys when the window opens: the list.
    var firstControl: NSView {
        if let list { return list }
        return start
    }

    var chosen: SkillsTarget? { return list?.chosen }

    /// The title field's text; nil when it is empty.
    var title: String? {
        let t = NetParse.trim(field.box.currentEditor()?.string ?? field.box.stringValue)
        return t.isEmpty ? nil : t
    }

    func setMic(_ on: Bool) { mic.on = on }

    func setThumbnail(_ displayID: UInt32, _ image: NSImage) { list?.setImage(displayID, image) }

    func chooseWindowForShot(_ name: String) {
        _ = list?.choose { $0.windowId != nil && $0.name == name }
    }

    /// Return or Enter on a control.
    func enter(from control: PickerControl) {
        if control === cancelButton { onCancel?() } else { go() }
    }

    func cancel() { onCancel?() }

    private func go() {
        if list == nil { onSettings?() } else if chosen != nil { onStart?() }
    }

    /// Choosing a window fills the title with that window's title, choosing a screen empties it, until the user typed.
    private func selectionChanged() {
        start.enabled = true
        if !titleTyped { field.box.stringValue = String((chosen?.windowTitle ?? "").prefix(PickerTitleField.maxLength)) }
    }

    // MARK: the title box

    /// Clearing the field by hand turns automatic titles back on.
    func controlTextDidChange(_ obj: Notification) {
        guard let editor = field.box.currentEditor() else { return }
        let text = editor.string
        if text.count > PickerTitleField.maxLength { editor.string = String(text.prefix(PickerTitleField.maxLength)) }
        titleTyped = !editor.string.isEmpty
    }

    /// Return starts and Esc cancels from the title box too.
    func control(_ control: NSControl, textView: NSTextView, doCommandBy commandSelector: Selector) -> Bool {
        if commandSelector == #selector(NSResponder.insertNewline(_:)) {
            go()
            return true
        }
        if commandSelector == #selector(NSResponder.cancelOperation(_:)) {
            onCancel?()
            return true
        }
        if commandSelector == #selector(NSResponder.insertTab(_:)) || commandSelector == #selector(NSResponder.insertBacktab(_:)) {
            PickerControl.keyboard = true
        }
        return false
    }
}

/// Esc closes the picker wherever the focus is; closing is Cancel.
final class PickerPanel: NSPanel {
    override func cancelOperation(_ sender: Any?) { close() }
}

/// The picker's window: a standard title bar ("Record Skills", close button only), not resizable, always on top, on the
/// screen the pointer is on, centred in its visible frame. Without Screen Recording it only says so and offers System
/// Settings; it never asks for the permission itself.
///
@MainActor
final class SkillsPicker: NSObject, NSWindowDelegate {
    /// Large enough for the 96 x 54 box on a 2x display.
    static let thumbWidth = 192.0, thumbHeight = 108.0
    static let sampleTitle = "How to export the quarterly report, step by step, with every filter and column explained"

    let panel: NSPanel
    let view: SkillsPickerView
    private let screens: [SkillsTarget]
    private var chosen: SkillsTarget?
    /// Called once when the window closes: the chosen target (nil = cancelled) and the title (nil = the field is empty).
    var done: ((SkillsTarget?, String?) -> Void)?
    /// The Microphone switch was flipped.
    var micChanged: ((Bool) -> Void)?

    // MARK: what to list

    /// The icon as its own full-colour image (never a template, which a control may tint); nil when it has no picture.
    static func fullColour(_ icon: NSImage?) -> NSImage? {
        guard let copy = icon?.copy() as? NSImage, copy.isValid, copy.size.width > 0, copy.size.height > 0 else { return nil }
        copy.isTemplate = false
        return copy
    }

    /// The running app's icon, else its bundle's; nil (the list then draws Record Skills' own icon) when neither is there.
    static func appIcon(_ pid: Int32) -> NSImage? {
        guard let app = NSRunningApplication(processIdentifier: pid) else { return nil }
        return fullColour(app.icon) ?? fullColour(app.bundleURL.map { NSWorkspace.shared.icon(forFile: $0.path) })
    }

    /// The screens by their model name (NSScreen.localizedName), else "Screen N", with their size in pixels.
    static func screens(_ monitors: [MonitorInfo]) -> [SkillsTarget] {
        return monitors.map { m in
            let model = NetParse.trim(m.friendlyName ?? "")
            return SkillsTarget(monitorId: m.id, name: model.isEmpty ? "Screen " + String(m.index + 1) : model,
                                detail: String(m.pixelSize.width) + " x " + String(m.pixelSize.height), main: m.primary, displayID: m.displayID)
        }
    }

    /// The screens, then the open windows of other apps with their app's icon (a browser tab is recorded as its browser
    /// window). Windows are only listed with Screen Recording on.
    static func choices(_ mac: MacCatalog) -> PickerChoices {
        let monitors = mac.monitors()
        var icons: [Int32: NSImage] = [:]
        let windows = mac.windows(monitors).map { w -> SkillsTarget in
            if icons[w.pid] == nil { icons[w.pid] = appIcon(w.pid) }
            return SkillsTarget(windowId: w.id, name: w.app, detail: NetParse.trim(w.title), image: icons[w.pid])
        }
        return PickerChoices(screens: screens(monitors), windows: windows)
    }

    /// --picker-shot without --fake: the real screens and one row for each running app (its name and icon, no window
    /// title), found without ScreenCaptureKit. Nothing here can be recorded.
    static func runningApps(_ mac: MacCatalog) -> PickerChoices {
        let me = getpid()
        let apps = NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular && $0.processIdentifier != me }
        return PickerChoices(screens: screens(mac.monitors()), windows: apps.map {
            SkillsTarget(windowId: "shot", name: $0.localizedName ?? "", image: appIcon($0.processIdentifier))
        })
    }

    /// A made-up screen picture: a window on a gradient above a dark bar.
    static func sampleThumbnail(_ width: CGFloat, _ height: CGFloat) -> NSImage {
        let scale = min(CGFloat(thumbWidth) / width, CGFloat(thumbHeight) / height)
        let size = NSSize(width: (width * scale).rounded(), height: (height * scale).rounded())
        let blue = PickerStyle.rgb(0x2B4C7E), teal = PickerStyle.teal, paper = PickerStyle.paper, ink = PickerStyle.ink
        return NSImage(size: size, flipped: true) { r in
            NSGradient(starting: blue, ending: teal)?.draw(in: r, angle: 35)
            let window = NSRect(x: r.width / 8, y: r.height / 6, width: r.width / 2, height: r.height / 2)
            paper.setFill()
            window.fill()
            ink.setFill()
            NSRect(x: window.minX, y: window.minY, width: window.width, height: r.height / 14).fill()
            NSRect(x: 0, y: r.height - r.height / 12, width: r.width, height: r.height / 12).fill()
            return true
        }
    }

    /// --picker-shot --fake: three screens (two with a made-up picture, one without) and four windows of apps every Mac
    /// has, with their real icons. Nothing here can be recorded.
    static func sample() -> PickerChoices {
        func window(_ app: String, _ title: String, _ paths: [String]) -> SkillsTarget {
            let path = paths.first(where: { FileManager.default.fileExists(atPath: $0) })
            return SkillsTarget(windowId: "sample", name: app, detail: title, image: fullColour(path.map { NSWorkspace.shared.icon(forFile: $0) }))
        }
        return PickerChoices(screens: [
            SkillsTarget(monitorId: "sample", name: "LG ULTRAGEAR+", detail: "5120 x 2160", main: true, image: sampleThumbnail(5120, 2160)),
            SkillsTarget(monitorId: "sample", name: "DELL U2723QE", detail: "2160 x 3840", image: sampleThumbnail(2160, 3840)),
            SkillsTarget(monitorId: "sample", name: "Screen 3", detail: "1920 x 1080"),
        ], windows: [
            window("Safari", sampleTitle,
                   ["/Applications/Safari.app", "/System/Cryptexes/App/System/Applications/Safari.app", "/System/Applications/Safari.app"]),
            window("Finder", "Downloads", ["/System/Library/CoreServices/Finder.app"]),
            window("Notes", "Recording checklist", ["/System/Applications/Notes.app", "/Applications/Notes.app"]),
            window("Terminal", "zsh", ["/System/Applications/Utilities/Terminal.app", "/Applications/Utilities/Terminal.app"]),
        ])
    }

    // MARK: the window

    /// choices nil = Screen Recording is off.
    init(choices: PickerChoices?, mic: Bool) {
        let style: NSWindow.StyleMask = [.titled, .closable]
        let pointer = NSEvent.mouseLocation
        let area = (NSScreen.screens.first { NSMouseInRect(pointer, $0.frame, false) } ?? NSScreen.main)?.visibleFrame
        let titleBar = NSWindow.frameRect(forContentRect: NSRect(x: 0, y: 0, width: 100, height: 100), styleMask: style).height - 100
        screens = choices?.screens ?? []
        view = SkillsPickerView(choices: choices, mic: mic,
                                maxHeight: area.map { ($0.height * 0.8).rounded(.down) - titleBar } ?? SkillsPickerView.maxHeight)
        panel = PickerPanel(contentRect: view.frame, styleMask: style, backing: .buffered, defer: false)
        super.init()
        panel.title = SkillsApp.name
        let icon = NSTitlebarAccessoryViewController()
        let image = NSImageView(frame: NSRect(x: 0, y: 0, width: 20, height: 20))
        image.image = NSApp.applicationIconImage
        image.imageScaling = .scaleProportionallyDown
        icon.view = image
        icon.layoutAttribute = .left
        panel.addTitlebarAccessoryViewController(icon)
        panel.acceptsMouseMovedEvents = true
        panel.autorecalculatesKeyViewLoop = false
        panel.appearance = PickerStyle.aqua
        panel.backgroundColor = PickerStyle.paper
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.delegate = self
        panel.contentView = view
        panel.initialFirstResponder = view.firstControl
        view.onStart = { [weak self] in
            guard let self = self else { return }
            self.chosen = self.view.chosen
            self.panel.close()
        }
        view.onCancel = { [weak self] in self?.panel.close() }
        view.onSettings = { [weak self] in
            if let url = URL(string: ScreenOnboarding.paneUrl) { NSWorkspace.shared.open(url) }
            self?.panel.close()
        }
        view.onMic = { [weak self] on in self?.micChanged?(on) }
        if let a = area {
            panel.setFrameOrigin(NSPoint(x: (a.midX - panel.frame.width / 2).rounded(), y: (a.midY - panel.frame.height / 2).rounded()))
        } else {
            panel.center()
        }
    }

    /// In front and key, so the list and the title field take typing (the app itself is an accessory and never active
    /// otherwise).
    func show() {
        NSApp.activate()
        panel.makeKeyAndOrderFront(nil)
    }

    /// A picture of what each screen shows, taken once (192 x 108 at most, without this app's own windows) and put into
    /// the list as it arrives; until then, and when a screen cannot be read, the list draws its monitor glyph. Only with
    /// Screen Recording already on: this never asks for it.
    func loadThumbnails() {
        if !CGPreflightScreenCaptureAccess() || screens.isEmpty { return }
        let wanted = screens.map { $0.displayID }
        let width = Self.thumbWidth, height = Self.thumbHeight
        SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { [weak view] content, error in
            guard let content = content else {
                Log.write("picker: no thumbnails: " + (error.map { Errors.message($0) } ?? "no shareable content"))
                return
            }
            for display in content.displays where wanted.contains(display.displayID) && display.width > 0 && display.height > 0 {
                let k = min(width / Double(display.width), height / Double(display.height))
                let config = SCStreamConfiguration()
                config.width = max(1, Int((Double(display.width) * k).rounded()))
                config.height = max(1, Int((Double(display.height) * k).rounded()))
                config.showsCursor = false
                let id = display.displayID
                SCScreenshotManager.captureImage(contentFilter: CaptureFilter.make(display, content, keep: []), configuration: config) { [weak view] image, error in
                    guard let image = image else {
                        Log.write("picker: no thumbnail of display " + String(id) + ": " + (error.map { Errors.message($0) } ?? "no image"))
                        return
                    }
                    let size = NSSize(width: image.width, height: image.height)
                    onMainAsync { [weak view] in view?.setThumbnail(id, NSImage(cgImage: image, size: size)) }
                }
            }
        }
    }

    func windowWillClose(_ notification: Notification) {
        let d = done
        done = nil
        d?(chosen, view.title)
    }
}
