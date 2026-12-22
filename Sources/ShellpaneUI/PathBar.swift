import SwiftUI

/// A drag of a pane by its path bar or a tab: the window works out where it's going from the pointer.
public enum PaneDragPhase: Sendable { case changed, ended }

/// Where each place that takes dropped files is in a bar (a folder in the path bar, a tab), by id, in the bar's
/// own coordinates (top-left origin). The AppKit view hosting the bar uses them to take drops.
public struct DropTargetFramesKey: PreferenceKey {
    public static let defaultValue: [String: CGRect] = [:]
    public static func reduce(value: inout [String: CGRect], nextValue: () -> [String: CGRect]) {
        value.merge(nextValue()) { $1 }
    }
}

/// Where a pane is: an Up button, the host chip on a server, then breadcrumb segments. Click a segment to go there.
/// Click the empty part (or ⌘L / ⇧⌘G) to type a path: the pane puts its own text field over the bar,
/// after the host chip.
/// At the end: ☆ adds the folder to Favorite Folders, the copy button copies its path, × closes the pane.
/// Drag the host chip or the empty part to move the pane.
public struct PathBar: View {
    public struct Remote: Sendable {
        public var user: String
        public var host: String
        public var colour: ConnectionColour
        /// The saved server's icon (nil for one that isn't saved).
        public var icon: String?
        public init(user: String, host: String, colour: ConnectionColour, icon: String? = nil) {
            self.user = user
            self.host = host
            self.colour = colour
            self.icon = icon
        }
    }

    let remote: Remote?
    let path: String
    let isBookmarked: Bool
    /// While the pane's path field is over the bar, the breadcrumbs aren't drawn (they'd show through).
    let isEditing: Bool
    /// Showing a Finder tag's files instead of a folder: the tag's name and colour (nil = no colour).
    let tag: (name: String, colour: Color?)?
    let onNavigate: (String) -> Void
    let onEdit: () -> Void
    /// true: as "host:/path" (or "user@host:/path"), ready for scp or rsync.
    let onCopy: (_ remoteForm: Bool) -> Void
    let onToggleBookmark: () -> Void
    /// Where the Up button and host chip end, in the bar's coordinates: the pane starts its path field after them.
    let onChipEnd: (CGFloat) -> Void
    /// The Up button at the bar's start: this pane's enclosing folder (nil: no button).
    let onUp: (() -> Void)?
    /// The folder files are being dragged over, lit up to show where they'd land.
    let dropTarget: String?
    /// Where each folder in the bar is, keyed by its path, so files can be dropped on it.
    let onDropTargets: ([String: CGRect]) -> Void
    let onClose: (() -> Void)?
    /// New pane beside this one: to the right, or below when `down`.
    let onSplit: ((_ down: Bool) -> Void)?
    let onPaneDrag: ((PaneDragPhase) -> Void)?

    private static let space = "PathBar"

    public init(remote: Remote?, path: String, isBookmarked: Bool = false, isEditing: Bool = false,
                tag: (name: String, colour: Color?)? = nil,
                onNavigate: @escaping (String) -> Void = { _ in }, onEdit: @escaping () -> Void = {},
                onCopy: @escaping (_ remoteForm: Bool) -> Void = { _ in }, onToggleBookmark: @escaping () -> Void = {},
                onChipEnd: @escaping (CGFloat) -> Void = { _ in }, onClose: (() -> Void)? = nil,
                onSplit: ((_ down: Bool) -> Void)? = nil, onPaneDrag: ((PaneDragPhase) -> Void)? = nil,
                onUp: (() -> Void)? = nil, dropTarget: String? = nil,
                onDropTargets: @escaping ([String: CGRect]) -> Void = { _ in }) {
        self.remote = remote
        self.path = path
        self.isBookmarked = isBookmarked
        self.isEditing = isEditing
        self.tag = tag
        self.onNavigate = onNavigate
        self.onEdit = onEdit
        self.onCopy = onCopy
        self.onToggleBookmark = onToggleBookmark
        self.onChipEnd = onChipEnd
        self.onClose = onClose
        self.onSplit = onSplit
        self.onPaneDrag = onPaneDrag
        self.onUp = onUp
        self.dropTarget = dropTarget
        self.onDropTargets = onDropTargets
    }

    /// "/var/www/site" -> [("/", "/"), ("var", "/var"), ("www", "/var/www"), ("site", "/var/www/site")]
    static func segments(of path: String) -> [(name: String, path: String)] {
        var result: [(String, String)] = [("/", "/")]
        var current = ""
        for part in path.split(separator: "/") {
            current += "/" + part
            result.append((String(part), current))
        }
        return result
    }

    public var body: some View {
        VStack(spacing: 0) {
            if let remote { ConnectionBar(colour: remote.colour) }
            HStack(spacing: Tokens.Space.s4) {
                HStack(spacing: Tokens.Space.s4) {
                if tag == nil, let onUp {
                    Button(action: onUp) {
                        Image(systemName: "arrow.up")
                            .font(.system(size: 11, weight: .semibold))
                            .frame(width: 20, height: 20)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .foregroundStyle(path == "/" ? Tokens.Colors.textMuted.opacity(0.4) : Tokens.Colors.textMuted)
                    .disabled(path == "/")
                    .help("Enclosing folder (⌘↑)")
                    .accessibilityLabel("Go to the enclosing folder")
                }
                if let remote {
                    HStack(spacing: Tokens.Space.s4) {
                        ServerBadge(icon: remote.icon ?? "terminal", colour: remote.colour, size: 15)
                        Text(verbatim: "\(remote.user)@\(remote.host)")
                    }
                        .font(.callout.weight(.medium))
                        .padding(.leading, 3)
                        .padding(.trailing, Tokens.Space.s6)
                        .padding(.vertical, 2)
                        .background(Tokens.Colors.surfaceRaised, in: Capsule())
                        .overlay(Capsule().strokeBorder(Tokens.Colors.border))
                        .accessibilityLabel("Connected to \(remote.host) as \(remote.user)")
                        .fixedSize()          // the server never shortens; long paths do
                        .gesture(paneDrag)
                }
                }
                .fixedSize()
                .background(GeometryReader { g in
                    let end = g.frame(in: .named(Self.space)).maxX
                    Color.clear
                        .onAppear { onChipEnd(end) }
                        .onChange(of: end) { _, x in onChipEnd(x) }
                })
                Group {
                    if let tag {
                        HStack(spacing: Tokens.Space.s4) {
                            Circle()
                                .fill(tag.colour ?? .clear)
                                .overlay(Circle().strokeBorder(tag.colour == nil ? Tokens.Colors.textMuted : .clear))
                                .frame(width: 10, height: 10)
                            Text(verbatim: "Tagged “\(tag.name)”").font(.callout)
                        }
                        .accessibilityElement(children: .combine)
                    } else {
                        breadcrumbs
                    }
                }
                .layoutPriority(1)   // names get their room first, and shorten only when the pane is narrow
                .opacity(isEditing ? 0 : 1)
                Spacer(minLength: 24)   // always room to grab the pane by
                    .frame(maxHeight: .infinity)
                    .contentShape(Rectangle())
                    .onTapGesture { onEdit() }
                    .gesture(paneDrag)
                    .help("Click to type a path (⌘L). Drag to move this pane.")
                if tag == nil {
                Button(action: onToggleBookmark) {
                    Image(systemName: isBookmarked ? "star.fill" : "star")
                        .foregroundStyle(isBookmarked ? Tokens.Colors.accentText : Tokens.Colors.textMuted)
                }
                .buttonStyle(.plain)
                .help(isBookmarked ? "Remove from Favorite Folders" : "Add to Favorite Folders (⌃⌘T)")
                .accessibilityLabel(isBookmarked ? "Remove this folder from Favorite Folders" : "Add this folder to Favorite Folders")
                Button { onCopy(false) } label: {
                    Image(systemName: "doc.on.doc").foregroundStyle(Tokens.Colors.textMuted)
                }
                .buttonStyle(.plain)
                .help(remote == nil ? "Copy the path" : "Copy the path (right-click for host:path)")
                .accessibilityLabel("Copy this folder's path")
                }
                if let onClose {
                    Button(action: onClose) {
                        Image(systemName: "xmark").font(.system(size: 10, weight: .semibold)).foregroundStyle(Tokens.Colors.textMuted)
                    }
                    .buttonStyle(.plain)
                    .help("Close this pane (⌘W)")
                    .accessibilityLabel("Close this pane")
                }
            }
            .contextMenu {
                if tag == nil {
                    enclosingFoldersMenu
                    Divider()
                }
                Button("Edit Path…") { onEdit() }
                Button("Copy Path") { onCopy(false) }
                if remote != nil { Button("Copy as host:path (for scp and rsync)") { onCopy(true) } }
                Divider()
                Button(isBookmarked ? "Remove from Favorite Folders" : "Add to Favorite Folders") { onToggleBookmark() }
                if let onSplit {
                    Divider()
                    Button("New Pane on the Right") { onSplit(false) }
                    Button("New Pane Below") { onSplit(true) }
                }
                if let onClose { Button("Close Pane") { onClose() } }
            }
            .padding(.horizontal, Tokens.Space.s8)
            .frame(height: Tokens.Size.pathBar - (remote == nil ? 0 : Tokens.Size.connectionBar))
            .background(Tokens.Colors.surface)
        }
        .coordinateSpace(name: Self.space)
        .onPreferenceChange(DropTargetFramesKey.self) { frames in onDropTargets(frames) }
    }

    private var paneDrag: some Gesture {
        DragGesture(minimumDistance: 8)
            .onChanged { _ in onPaneDrag?(.changed) }
            .onEnded { _ in onPaneDrag?(.ended) }
    }

    /// The whole path if it fits; otherwise "…" and as many of the last folders as do, so a narrow pane
    /// still says where it is instead of shortening every name.
    private var breadcrumbs: some View {
        let segs = Self.segments(of: path)
        return ViewThatFits(in: .horizontal) {
            crumbs(segs, firstShown: 0).fixedSize()
            ForEach(Array(stride(from: 1, to: max(segs.count - 1, 1), by: 1)), id: \.self) { first in
                crumbs(segs, firstShown: first).fixedSize()
            }
            crumbs(segs, firstShown: max(segs.count - 1, 0))
        }
        .help(path)
    }

    private func crumbs(_ segs: [(name: String, path: String)], firstShown: Int) -> some View {
        HStack(spacing: Tokens.Space.s0) {
            if firstShown > 0 {
                hiddenFolders(Array(segs.prefix(firstShown)))
                chevron
            }
            ForEach(Array(segs.enumerated().dropFirst(firstShown)), id: \.offset) { index, seg in
                if index > firstShown { chevron }
                Crumb(title: title(of: seg), isCurrent: index == segs.count - 1, isDropTarget: dropTarget == seg.path) {
                    onNavigate(seg.path)
                }
                .background(GeometryReader { g in
                    Color.clear.preference(key: DropTargetFramesKey.self, value: [seg.path: g.frame(in: .named(Self.space))])
                })
                .accessibilityLabel("Go to \(title(of: seg))")
            }
        }
    }

    private func title(of seg: (name: String, path: String)) -> String {
        seg.name == "/" ? (remote == nil ? "Macintosh HD" : "/") : seg.name
    }

    /// The "…" of a path too long for the pane: a menu of the folders it stands for, nearest first,
    /// so every enclosing folder stays one click away however narrow the pane is.
    private func hiddenFolders(_ segs: [(name: String, path: String)]) -> some View {
        Menu {
            ForEach(Array(segs.reversed().enumerated()), id: \.offset) { _, seg in
                Button { onNavigate(seg.path) } label: {
                    Label(title(of: seg), systemImage: seg.path == "/" ? (remote == nil ? "internaldrive" : "server.rack") : "folder")
                }
            }
        } label: {
            Text(verbatim: "…").font(.callout).foregroundStyle(Tokens.Colors.textMuted)
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .padding(.horizontal, 3)
        .help("Enclosing folders")
        .accessibilityLabel("Enclosing folders")
    }

    /// Every folder above this one, nearest first: the path bar's right-click menu, like ⌘-clicking a
    /// Finder window's title.
    @ViewBuilder private var enclosingFoldersMenu: some View {
        let above = Self.segments(of: path).dropLast().reversed()
        if !above.isEmpty {
            Menu("Enclosing Folders") {
                ForEach(Array(above.enumerated()), id: \.offset) { _, seg in
                    Button(title(of: seg)) { onNavigate(seg.path) }
                }
            }
        }
    }

    private var chevron: some View {
        Image(systemName: "chevron.right")
            .font(.system(size: 9, weight: .semibold))
            .foregroundStyle(Tokens.Colors.textMuted)
            .accessibilityHidden(true)
    }
}

/// One folder in the path bar: the whole padded box is clickable, not just the letters, and it lights up
/// under the pointer so it's clear what a click will do in a narrow pane, or where dropped files would go.
private struct Crumb: View {
    let title: String
    let isCurrent: Bool
    var isDropTarget = false
    let action: () -> Void
    // Explicit State instead of the @State macro: the Command Line Tools ship no SwiftUI macro plugins.
    private let hovered = State(initialValue: false)

    var body: some View {
        Button(action: action) {
            Text(verbatim: title)
                .font(.callout)
                .foregroundStyle(isCurrent ? Tokens.Colors.text : Tokens.Colors.textMuted)
                .lineLimit(1)
                .padding(.horizontal, 4)
                .padding(.vertical, 3)
                .background(isDropTarget ? Tokens.Colors.accent.opacity(0.3)
                                : hovered.wrappedValue ? Tokens.Colors.selectionInactive.opacity(0.7) : .clear,
                            in: RoundedRectangle(cornerRadius: Tokens.Radius.sm))
                .overlay(RoundedRectangle(cornerRadius: Tokens.Radius.sm).strokeBorder(isDropTarget ? Tokens.Colors.accent : .clear))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovered.wrappedValue = $0 }
    }
}
