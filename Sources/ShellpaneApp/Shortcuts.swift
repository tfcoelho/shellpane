import AppKit
import ShellpaneUI
import SwiftUI

/// Help ▸ Keyboard Shortcuts (⌘/): every key the app answers, in one window, including the pane keys that
/// aren't in any menu (Return renames, Space marks, → opens a folder in place…).
@MainActor
enum Shortcuts {
    struct Section: Identifiable {
        let title: String
        let rows: [(keys: String, what: String)]
        var id: String { title }
    }

    static var sections: [Section] {
        let commander = PaneTableView.commanderKeys
        return [
            Section(title: "Files", rows: [
                ("⌘↓  or double-click", "Open"),
                ("Return", "Rename"),
                (commander ? "F3" : "Space  or F3", "Quick Look"),
                ("F4", "Edit a file on a server"),
                ("⇧⌘N  or F7", "New folder"),
                ("⌥⌘N", "New empty file"),
                ("⌘D", "Duplicate"),
                ("⌘⌫  or F8", "Delete (to the Trash on this Mac)"),
                ("⌘C  ⌘X  ⌘V", "Copy, cut, paste"),
                ("⌥⌘V", "Move what you copied here"),
                ("⌥⌘C", "Copy the path"),
                ("⌘A", "Select all"),
            ]),
            Section(title: "Going places", rows: [
                ("⌘↑", "Enclosing folder"),
                ("⌘[  ⌘]", "Back, forward (also the mouse's side buttons, a swipe)"),
                ("⌫", commander ? "Enclosing folder (Back with Commander keys off)" : "Back (enclosing folder with Commander keys on)"),
                ("→  ←", "Show or hide a folder's contents in place"),
                ("⌘L  or ⇧⌘G", "Type a path"),
                ("⌘F", "Find in this folder and every folder below"),
                (commander ? "/  or ⌥⌘F" : "⌥⌘F", "Filter this folder by name"),
                ("⇧⌘.", "Show hidden files"),
                ("⌘R", "Reload"),
            ]),
            Section(title: "Panes and tabs", rows: [
                ("F5  F6", "Copy, move to the other pane"),
                ("Tab", "Next pane"),
                ("⌥⌘←  ⌥⌘→  ⌥⌘↑  ⌥⌘↓", "The pane in that direction"),
                ("⌥⌘1 … ⌥⌘6", "Pane 1 to 6, in reading order"),
                ("⌘\\  ⇧⌘\\", "New pane on the right, below"),
                ("⌘T  ⌘W", "New tab, close tab or pane"),
                ("⌃Tab  ⌃⇧Tab", "Next tab, previous tab"),
                ("⌘1  ⌘2  ⌘3", "As list, icons, columns"),
                ("⌘+  ⌘-  ⌘0", "Bigger, smaller, actual size"),
            ]),
            Section(title: commander ? "Commander keys (on in Settings)" : "Commander keys (off in Settings)", rows: [
                ("Space  or Insert", "Mark the file and move down"),
                ("↑  ↓", "Move without losing the marks"),
                ("Esc", "Clear the marks"),
                ("/", "Filter"),
            ]),
            Section(title: "Window", rows: [
                ("⌘K", "Connect to a server"),
                ("⌥⌘Y", "Sync folders"),
                ("⌥⌘T", "Open in Terminal"),
                ("⌥⌘A", "Transfers"),
                ("⌥⌘I", "Info and the log"),
                ("⌃⌘S", "Sidebar"),
                ("⌃⌘T", "Add the folder to Favorite Folders"),
                ("⌘,", "Settings"),
            ]),
        ]
    }

    private static var window: NSWindow?

    static func show() {
        // Rebuilt each time: what Space does depends on the Commander keys setting.
        let controller = NSHostingController(rootView: ShortcutsView(sections: sections))
        if let window {
            window.contentViewController = controller
        } else {
            let w = NSWindow(contentViewController: controller)
            w.title = "Keyboard Shortcuts"
            w.styleMask = [.titled, .closable, .resizable]
            w.setContentSize(NSSize(width: 520, height: 640))
            w.isReleasedWhenClosed = false
            w.center()
            window = w
        }
        window?.makeKeyAndOrderFront(nil)
    }
}

private struct ShortcutsView: View {
    let sections: [Shortcuts.Section]

    var body: some View {
        ScrollView {
            // One grid for every section, so the keys line up all the way down.
            Grid(alignment: .leadingFirstTextBaseline, horizontalSpacing: Tokens.Space.s16, verticalSpacing: Tokens.Space.s4) {
                ForEach(Array(sections.enumerated()), id: \.offset) { index, section in
                    GridRow {
                        Text(section.title)
                            .font(.headline)
                            .padding(.top, index == 0 ? 0 : Tokens.Space.s16)
                            .padding(.bottom, Tokens.Space.s2)
                            .gridCellColumns(2)
                    }
                    ForEach(Array(section.rows.enumerated()), id: \.offset) { _, row in
                        GridRow {
                            Text(verbatim: row.keys)
                                .font(.body.monospaced())
                                .foregroundStyle(Tokens.Colors.accentText)
                                .gridColumnAlignment(.trailing)
                            Text(row.what)
                        }
                    }
                }
            }
            .padding(Tokens.Space.s24)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .frame(minWidth: 460, minHeight: 360)
    }
}
