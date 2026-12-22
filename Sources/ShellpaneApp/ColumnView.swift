import AppKit
import ShellpaneUI
import SFTPKit

/// Two things NSBrowser does that Finder doesn't. With scroll bars set to always show, every column gets a
/// scroller track; and past the last folder it draws empty placeholder columns, whose tracks stop short of
/// the bottom. Here columns use overlay scrollers (a thin divider, the bar while scrolling), and a blank
/// cover hides the placeholders, so the area after the last column is empty, as in Finder.
final class ColumnBrowser: NSBrowser {
    private final class Cover: NSView {
        var colour: NSColor = .clear
        override func draw(_ dirtyRect: NSRect) { colour.setFill(); bounds.intersection(dirtyRect).fill() }   // views don't clip to their bounds since macOS 14
        /// A click in the blank area makes the pane active, as a click in a column does (nothing under it would).
        var onClick: () -> Void = {}
        override func mouseDown(with event: NSEvent) { onClick() }
        override func rightMouseDown(with event: NSEvent) {
            onClick()
            super.rightMouseDown(with: event)   // the pane's context menu (set on the cover too)
        }
    }
    private let cover = Cover()

    /// A press anywhere in the columns (left or right button, so a context menu acts here too) makes this the
    /// active pane, as a click in the list does. Without it the other pane stayed active, and the sidebar,
    /// F5 and ⌘1–3 went there.
    var onActivate: () -> Void = {}

    override init(frame: NSRect) {
        super.init(frame: frame)
        let press = NSPressGestureRecognizer(target: self, action: #selector(pressed(_:)))
        press.minimumPressDuration = 0
        press.buttonMask = 0x1 | 0x2
        press.delaysPrimaryMouseButtonEvents = false
        press.delaysSecondaryMouseButtonEvents = false
        addGestureRecognizer(press)
    }

    @available(*, unavailable) required init?(coder: NSCoder) { fatalError() }

    @objc private func pressed(_ press: NSPressGestureRecognizer) {
        if press.state == .began { onActivate() }
    }

    /// Edit menu commands reach here from the column the keyboard is in, as in the list and icons.
    weak var pane: PaneViewController?
    @objc func cut(_ sender: Any?) { pane?.copyToClipboard(cut: true) }
    @objc func copy(_ sender: Any?) { pane?.copyToClipboard() }
    @objc func paste(_ sender: Any?) { pane?.pasteFromClipboard() }
    @objc func pasteMovingItems(_ sender: Any?) { pane?.pasteFromClipboard(move: true) }

    /// Clicking a column (or tabbing into one) makes one of the browser's own tables first responder:
    /// that also makes this the active pane, at once, before the click is handled.
    private var focusObservation: NSKeyValueObservation?
    /// The keyboard is in one of the browser's own column views, which don't pass most keys on: the file keys
    /// the list has (Return renames, ⌘⌫ deletes, F3–F8…) are caught here first. Arrows and typing a name
    /// stay the browser's.
    private var keyMonitor: Any?
    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        keyMonitor = nil
        if window != nil {
            keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                let code = event.keyCode, flags = event.modifierFlags
                let windowID = event.window.map(ObjectIdentifier.init)
                let handled = MainActor.assumeIsolated { () -> Bool in
                    guard let self, !self.isHidden, let window = self.window, windowID == ObjectIdentifier(window),
                          let view = window.firstResponder as? NSView, view.isDescendant(of: self) else { return false }
                    return self.pane?.handleFileKey(code, flags) == true
                }
                return handled ? nil : event
            }
        }
        focusObservation = window?.observe(\.firstResponder, options: [.new]) { [weak self] window, _ in
            MainActor.assumeIsolated {
                guard let self, !self.isHidden, let view = window.firstResponder as? NSView,
                      view.isDescendant(of: self) else { return }
                self.onActivate()
            }
        }
    }
    /// The pane's folder has nothing in it: the pane says so in the middle, and the cover hides the empty
    /// first column too, so its divider doesn't run through that message.
    var isEmptyFolder = false {
        didSet { if isEmptyFolder != oldValue { coverPlaceholders() } }
    }

    override func tile() {
        super.tile()
        func walk(_ v: NSView) {
            if let scroll = v as? NSScrollView, scroll.scrollerStyle != .overlay { scroll.scrollerStyle = .overlay }
            v.subviews.forEach(walk)
        }
        walk(self)
        coverPlaceholders()
    }

    private func coverPlaceholders() {
        // The browser's own scroll view, and in it the container whose subviews are the column views. The cover
        // sits on top of the browser, over the visible part past the last column, and follows horizontal scrolling.
        guard let scroll = subviews.first(where: { $0 !== cover }) as? NSScrollView,
              let container = scroll.documentView else { return }
        if cover.superview !== self || subviews.last !== cover { addSubview(cover, positioned: .above, relativeTo: nil) }
        if observedClip !== scroll.contentView {
            observedClip = scroll.contentView
            scroll.contentView.postsBoundsChangedNotifications = true
            NotificationCenter.default.addObserver(self, selector: #selector(clipScrolled), name: NSView.boundsDidChangeNotification,
                                                   object: scroll.contentView)
        }
        let columns = container.subviews.map(\.frame.maxX).max() ?? 0
        let end = isEmptyFolder ? 0 : convert(NSPoint(x: columns, y: 0), from: container).x
        let visible = convert(scroll.contentView.bounds, from: scroll.contentView)
        let start = max(end, visible.minX)
        cover.colour = backgroundColor
        cover.menu = menu
        cover.onClick = { [weak self] in self?.onActivate() }
        cover.frame = NSRect(x: start, y: visible.minY, width: max(0, visible.maxX - start), height: visible.height)
        cover.needsDisplay = true
    }
    private weak var observedClip: NSClipView?
    @objc private func clipScrolled() { coverPlaceholders() }
}

/// Column view (⌘3): Finder-style columns from the pane's folder. Lists load in the background,
/// local or remote alike, and each column fills in when its listing arrives.
@MainActor
final class ColumnController: NSObject, NSBrowserDelegate {
    let browser = ColumnBrowser()
    private(set) var root: String = "/"
    private var location: Location?
    private var showHidden = false
    private var children: [String: [FileEntry]] = [:]
    private var entries: [String: FileEntry] = [:]
    private var loading: Set<String> = []
    private var failed: [String: String] = [:]

    /// The deepest folder the person has opened, and what's selected in it.
    var onSelectionChange: (_ folder: String, _ selected: [FileEntry]) -> Void = { _, _ in }
    var onOpenFile: (FileEntry) -> Void = { _ in }
    /// The pane's ⌘+ / ⌘- size: rows, names, icons and new columns grow together.
    var zoom: CGFloat = 1 {
        didSet {
            guard zoom != oldValue else { return }
            applyZoom()
            let path = browser.path()
            browser.loadColumnZero()
            browser.setPath(path)
        }
    }
    private lazy var baseRowHeight = browser.rowHeight

    private func applyZoom() {
        browser.rowHeight = (baseRowHeight * zoom).rounded()
        browser.minColumnWidth = (180 * zoom).rounded()
        browser.setDefaultColumnWidth((220 * zoom).rounded())
    }

    override init() {
        super.init()
        browser.delegate = self
        browser.target = self
        browser.action = #selector(selectionChanged)
        browser.doubleAction = #selector(doubleClicked)
        browser.allowsMultipleSelection = true
        browser.hasHorizontalScroller = true
        browser.separatesColumns = true
        browser.isTitled = false
        applyZoom()
        browser.columnResizingType = .userColumnResizing
        browser.setAccessibilityLabel("Folders and files in columns")
        // Drag and drop as in the list: out to another pane (and Finder, for files on this Mac), in onto a
        // folder or into a column's folder.
        browser.registerForDraggedTypes([.shellpaneEntries, .fileURL])
        browser.setDraggingSourceOperationMask([.copy, .move], forLocal: true)
        browser.setDraggingSourceOperationMask(.copy, forLocal: false)
    }

    func show(_ location: Location, showHidden: Bool) {
        let rootChanged = self.location.map { !PaneViewController.same($0, location) } ?? true
        self.location = location
        self.showHidden = showHidden
        if rootChanged {
            root = location.path
            browser.isEmptyFolder = false
            children.removeAll()
            entries.removeAll()
            failed.removeAll()
        }
        browser.loadColumnZero()
    }

    /// Forget cached listings (after a change on disk) and reload what's on screen.
    func refresh() {
        children.removeAll()
        failed.removeAll()
        let path = browser.path()
        browser.loadColumnZero()
        browser.setPath(path)
    }

    var selectedEntries: [FileEntry] {
        (browser.selectionIndexPaths).compactMap { browser.item(at: $0) as? String }.compactMap { entries[$0] }
    }

    // MARK: Loading

    private func list(_ path: String) -> [FileEntry]? {
        if let cached = children[path] { return cached }
        guard let location, !loading.contains(path), failed[path] == nil else { return nil }
        loading.insert(path)
        let target = location.with(path: path)
        Task { @MainActor in
            defer { loading.remove(path) }
            do {
                let list = try await target.list()
                let visible = (showHidden ? list : list.filter { !$0.isHidden })
                    .filter { !$0.name.hasSuffix(partialSuffix) }
                    .sorted { a, b in
                        if a.isDirectory != b.isDirectory { return a.isDirectory }
                        return a.name.localizedStandardCompare(b.name) == .orderedAscending
                    }
                children[path] = visible
                for e in visible { entries[e.path] = e }
                if path == root { browser.isEmptyFolder = visible.isEmpty }
            } catch {
                failed[path] = error.localizedDescription
                children[path] = []
            }
            // Reload just the column that shows this folder.
            for col in 0...max(0, browser.lastColumn) where columnFolder(col) == path {
                browser.reloadColumn(col)
            }
        }
        return nil
    }

    private func columnFolder(_ col: Int) -> String? {
        col == 0 ? root : (browser.selectedRow(inColumn: col - 1) >= 0 ? browser.item(atRow: browser.selectedRow(inColumn: col - 1), inColumn: col - 1) as? String : nil)
    }

    // MARK: NSBrowserDelegate (item-based)

    func rootItem(for browser: NSBrowser) -> Any? { root as NSString }

    func browser(_ browser: NSBrowser, numberOfChildrenOfItem item: Any?) -> Int {
        guard let path = (item as? String) ?? (item as? NSString).map({ $0 as String }) else { return 0 }
        return list(path)?.count ?? 0
    }

    func browser(_ browser: NSBrowser, child index: Int, ofItem item: Any?) -> Any {
        let path = (item as? String) ?? root
        return (children[path]?[index].path ?? "") as NSString
    }

    func browser(_ browser: NSBrowser, isLeafItem item: Any?) -> Bool {
        guard let path = item as? String, let e = entries[path] else { return false }
        return !e.isDirectory
    }

    /// Item-based browsers use plain text cells whatever cell class is set, so the icon can't be a cell
    /// image (BUG-007). It goes into the text instead, as an inline attachment before the name.
    func browser(_ browser: NSBrowser, objectValueForItem item: Any?) -> Any? {
        guard let path = item as? String else { return nil }
        guard let e = entries[path] else { return (path as NSString).lastPathComponent }
        let iconSide = (Tokens.Size.iconRow * zoom).rounded()
        let line = NSMutableAttributedString()
        do {
            let symbol = PaneViewController.fileIcon(for: e, size: iconSide)
            // A fixed-width box, so names line up whatever the icon's width.
            let box = NSSize(width: iconSide + 4, height: max(symbol.size.height, iconSide - 2))
            let image = NSImage(size: box, flipped: false) { rect in
                symbol.draw(in: NSRect(x: (rect.width - symbol.size.width) / 2, y: (rect.height - symbol.size.height) / 2,
                                       width: symbol.size.width, height: symbol.size.height))
                return true
            }
            let attachment = NSTextAttachment()
            attachment.image = image
            let font = NSFont.systemFont(ofSize: (NSFont.systemFontSize * zoom).rounded())
            attachment.bounds = NSRect(x: 0, y: (font.capHeight - box.height) / 2, width: box.width, height: box.height)
            line.append(NSAttributedString(attachment: attachment))
            line.append(NSAttributedString(string: "  "))
        }
        line.append(NSAttributedString(string: e.name, attributes: [.font: NSFont.systemFont(ofSize: (NSFont.systemFontSize * zoom).rounded())]))
        // One line, shortened in the middle like Finder: left to wrap, a long name moves to a second line
        // the row clips, and only the icon shows.
        let style = NSMutableParagraphStyle()
        style.lineBreakMode = .byTruncatingMiddle
        line.addAttribute(.paragraphStyle, value: style, range: NSRange(location: 0, length: line.length))
        return line
    }

    /// Typing a name jumps to it. The cell's text starts with the icon, so the name has to come from here.
    func browser(_ browser: NSBrowser, typeSelectStringForRow row: Int, inColumn column: Int) -> String? {
        (browser.item(atRow: row, inColumn: column) as? String).flatMap { entries[$0]?.name }
    }

    // MARK: Drag and drop

    private func entries(atRows rows: IndexSet, inColumn column: Int) -> [FileEntry] {
        rows.compactMap { browser.item(atRow: $0, inColumn: column) as? String }.compactMap { entries[$0] }
    }

    func browser(_ browser: NSBrowser, canDragRowsWith rowIndexes: IndexSet, inColumn column: Int, with event: NSEvent) -> Bool {
        !entries(atRows: rowIndexes, inColumn: column).isEmpty
    }

    func browser(_ browser: NSBrowser, writeRowsWith rowIndexes: IndexSet, inColumn column: Int, to pasteboard: NSPasteboard) -> Bool {
        self.browser.pane?.writeDrag(entries(atRows: rowIndexes, inColumn: column), to: pasteboard) ?? false
    }

    /// Onto a folder: into it. Between rows or below them: into the folder that column shows.
    private func dropFolder(row: Int, column: Int, operation: NSBrowser.DropOperation) -> String {
        if operation == .on, row >= 0, let path = browser.item(atRow: row, inColumn: column) as? String,
           entries[path]?.isDirectory == true { return path }
        return columnFolder(min(column, max(0, browser.lastColumn))) ?? root
    }

    func browser(_ browser: NSBrowser, validateDrop info: NSDraggingInfo, proposedRow row: UnsafeMutablePointer<Int>,
                 column: UnsafeMutablePointer<Int>, dropOperation: UnsafeMutablePointer<NSBrowser.DropOperation>) -> NSDragOperation {
        guard let pane = self.browser.pane else { return [] }
        let target = dropFolder(row: row.pointee, column: column.pointee, operation: dropOperation.pointee)
        if dropOperation.pointee == .on, target != browser.item(atRow: row.pointee, inColumn: column.pointee) as? String {
            row.pointee = -1   // a file under the pointer: the column's folder takes it
        }
        return pane.dropOperation(info, into: target)
    }

    func browser(_ browser: NSBrowser, acceptDrop info: NSDraggingInfo, atRow row: Int, column: Int,
                 dropOperation: NSBrowser.DropOperation) -> Bool {
        guard let pane = self.browser.pane else { return false }
        let target = dropFolder(row: row, column: column, operation: dropOperation)
        let ok = pane.performDrop(info, into: target)
        if ok { failed[target] = nil }
        return ok
    }

    // MARK: Actions

    @objc private func selectionChanged() {
        let selected = selectedEntries
        var folder = root
        if let last = selected.last {
            folder = last.isDirectory && selected.count == 1 ? last.path : RemotePath.parent(last.path)
        } else if let path = columnFolder(browser.selectedColumn + 1) {
            folder = path
        }
        onSelectionChange(folder, selected)
    }

    @objc private func doubleClicked() {
        guard let e = selectedEntries.first, !e.isDirectory else { return }
        onOpenFile(e)
    }
}
