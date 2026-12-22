import AppKit
import SwiftUI

/// Hosts a SwiftUI bar (the path bar, the tab strip) and takes files dropped on the places in it. The bar
/// reports where those are (DropTargetFramesKey); the owner says what a drop there would do and does it.
final class DropHostingView: NSHostingView<AnyView> {
    /// Where each place is, by id, in the bar's coordinates (top-left origin).
    var targets: [String: CGRect] = [:]
    var validate: (NSDraggingInfo, String) -> NSDragOperation = { _, _ in [] }
    var accept: (NSDraggingInfo, String) -> Bool = { _, _ in false }
    /// The place being dragged over (nil: none), to light it up.
    var onTarget: (String?) -> Void = { _ in }
    private var current: String? { didSet { if current != oldValue { onTarget(current) } } }

    private func target(of info: NSDraggingInfo) -> String? {
        var p = convert(info.draggingLocation, from: nil)
        if !isFlipped { p.y = bounds.height - p.y }
        return targets.first { $0.value.contains(p) }?.key
    }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation { draggingUpdated(sender) }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        guard let id = target(of: sender) else { current = nil; return [] }
        let operation = validate(sender, id)
        current = operation.isEmpty ? nil : id
        return operation
    }

    override func draggingExited(_ sender: NSDraggingInfo?) { current = nil }

    override func prepareForDragOperation(_ sender: NSDraggingInfo) -> Bool { current != nil }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        defer { current = nil }
        guard let id = target(of: sender) else { return false }
        return accept(sender, id)
    }

    override func draggingEnded(_ sender: NSDraggingInfo) { current = nil }
}
