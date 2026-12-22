import Foundation
import SFTPKit

/// What to look for, and how far.
public struct SearchOptions: Sendable {
    /// Part of a name ("report"), or a pattern with * and ? ("*.log", "IMG_????.jpg"). Case doesn't matter.
    public var query: String
    public var includeHidden: Bool
    /// How deep below the starting folder to look. 0 = only that folder.
    public var maxDepth: Int
    /// Stops after this many matches, so a search of a whole disk stays usable.
    public var maxResults: Int

    public init(query: String, includeHidden: Bool = false, maxDepth: Int = 32, maxResults: Int = 5000) {
        self.query = query
        self.includeHidden = includeHidden
        self.maxDepth = maxDepth
        self.maxResults = maxResults
    }
}

/// A match, with where it was found relative to the starting folder ("src/app", "" for the folder itself).
public struct SearchHit: Sendable {
    public var entry: FileEntry
    public var relativeFolder: String
}

public struct SearchSummary: Sendable, Equatable {
    public var found: Int
    public var foldersSearched: Int
    public var truncated: Bool
    /// Folders that couldn't be read (at most 100), so the person knows the search wasn't complete.
    public var unreadable: [String]
}

/// ⌘F: finds files and folders by name below a folder, on this Mac or a server. Walks breadth first, so nearby
/// matches come first; doesn't follow links to folders (they can loop); keeps going past folders it can't read.
/// Several folders are read at once, and looked at in the same order as if they weren't.
public enum FileSearch {
    public static func matches(_ name: String, _ query: String) -> Bool {
        let q = query.trimmingCharacters(in: .whitespaces)
        guard !q.isEmpty else { return false }
        if q.contains(where: { $0 == "*" || $0 == "?" || $0 == "[" }) {
            return fnmatch(q, name, FNM_CASEFOLD) == 0
        }
        return name.localizedCaseInsensitiveContains(q)
    }

    /// `found` gets each folder's matches as that folder is read; `progress` the folder being looked at.
    /// Throws when cancelled or when the connection is lost; a folder that can't be read is skipped.
    public static func run(ops: FileSystemOps, root: String, options: SearchOptions,
                           found: @Sendable ([SearchHit]) async -> Void,
                           progress: (@Sendable (String) async -> Void)? = nil) async throws -> SearchSummary {
        typealias Listing = Task<Result<[FileEntry], Error>, Never>
        var queue: [(path: String, relative: String, depth: Int)] = [(root, "", 0)]
        var reading: [(path: String, relative: String, depth: Int, listing: Listing)] = []
        var count = 0, folders = 0
        var unreadable: [String] = []
        defer { reading.forEach { $0.listing.cancel() } }
        while !queue.isEmpty || !reading.isEmpty {
            try Task.checkCancellation()
            while reading.count < atOnce, !queue.isEmpty {
                let next = queue.removeFirst()
                let path = next.path
                reading.append((next.path, next.relative, next.depth, Task { await Result { try await ops.list(path) } }))
            }
            let (path, relative, depth, listing) = reading.removeFirst()
            let entries: [FileEntry]
            switch await listing.value {
            case let .success(list):
                entries = list
            case let .failure(error):
                if case SFTPError.connectionClosed = error { throw error }
                if unreadable.count < 100 { unreadable.append(path) }
                continue
            }
            try Task.checkCancellation()
            folders += 1
            await progress?(relative)
            var hits: [SearchHit] = []
            for e in entries.sorted(by: { $0.name.localizedStandardCompare($1.name) == .orderedAscending }) {
                if !options.includeHidden && e.isHidden { continue }
                if e.name.hasSuffix(partialSuffix) { continue }
                if matches(e.name, options.query) {
                    hits.append(SearchHit(entry: e, relativeFolder: relative))
                    count += 1
                    if count >= options.maxResults { break }
                }
                // Real folders only: a link to a folder can point back up the tree.
                if e.attributes.fileType == .directory && depth < options.maxDepth {
                    queue.append((e.path, relative.isEmpty ? e.name : relative + "/" + e.name, depth + 1))
                }
            }
            if !hits.isEmpty { await found(hits) }
            if count >= options.maxResults {
                return SearchSummary(found: count, foldersSearched: folders, truncated: true, unreadable: unreadable)
            }
        }
        return SearchSummary(found: count, foldersSearched: folders, truncated: false, unreadable: unreadable)
    }

    private static let atOnce = min(max(ProcessInfo.processInfo.activeProcessorCount, 2), 8)
}

private extension Result where Failure == Error {
    init(catching body: () async throws -> Success) async {
        do { self = .success(try await body()) } catch { self = .failure(error) }
    }
}
