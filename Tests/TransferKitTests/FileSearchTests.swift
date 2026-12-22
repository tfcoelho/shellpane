import Foundation
import SFTPKit
import Testing
@testable import TransferKit

final class HitCollector: @unchecked Sendable {
    private let lock = NSLock()
    private var _hits: [SearchHit] = []
    var hits: [SearchHit] { lock.withLock { _hits } }
    /// "relative/folder/name", or just "name" at the top.
    var names: [String] { hits.map { $0.relativeFolder.isEmpty ? $0.entry.name : $0.relativeFolder + "/" + $0.entry.name } }
    func add(_ h: [SearchHit]) { lock.withLock { _hits += h } }
}

@Suite struct FileSearchTests {
    @Test func matchesPartsOfNamesAndPatterns() {
        #expect(FileSearch.matches("Annual Report.pdf", "report"))
        #expect(FileSearch.matches("access.log", "*.log"))
        #expect(FileSearch.matches("ACCESS.LOG", "*.log"))
        #expect(FileSearch.matches("IMG_0042.jpg", "img_????.jpg"))
        #expect(!FileSearch.matches("IMG_42.jpg", "img_????.jpg"))
        #expect(!FileSearch.matches("access.log.1", "*.log"))
        #expect(!FileSearch.matches("anything", "   "))
    }

    @Test func findsNamesInEveryFolderBelowNearestFirst() async throws {
        let f = try await TransferFixture()
        f.write("local/top/config.yml", "")
        f.write("local/top/app/config.yml", "")
        f.write("local/top/app/deep/er/config.yml", "")
        f.write("local/top/app/readme.md", "")
        f.write("local/top/.git/config", "")
        f.write("local/top/app/config.yml.shellpane-part", "")
        let got = HitCollector()
        let summary = try await FileSearch.run(ops: f.local, root: f.path("local/top"), options: SearchOptions(query: "config"),
                                               found: { got.add($0) })
        #expect(got.names == ["config.yml", "app/config.yml", "app/deep/er/config.yml"])
        #expect(summary.found == 3 && !summary.truncated)
        #expect(summary.foldersSearched == 4)   // top, app, app/deep, app/deep/er (.git is hidden)
    }

    @Test func hiddenOnlyWhenAsked() async throws {
        let f = try await TransferFixture()
        f.write("local/top/.git/config", "")
        f.write("local/top/.env", "")
        let got = HitCollector()
        _ = try await FileSearch.run(ops: f.local, root: f.path("local/top"),
                                     options: SearchOptions(query: "*", includeHidden: true), found: { got.add($0) })
        #expect(Set(got.names) == [".env", ".git", ".git/config"])
    }

    @Test func stopsAtTheLimitAndDepth() async throws {
        let f = try await TransferFixture()
        for i in 0..<10 { f.write("local/top/log\(i).txt", "") }
        f.write("local/top/a/b/c/log-deep.txt", "")
        let got = HitCollector()
        let summary = try await FileSearch.run(ops: f.local, root: f.path("local/top"),
                                               options: SearchOptions(query: "log", maxResults: 4), found: { got.add($0) })
        #expect(summary.truncated && summary.found == 4 && got.hits.count == 4)

        let shallow = HitCollector()
        _ = try await FileSearch.run(ops: f.local, root: f.path("local/top"),
                                     options: SearchOptions(query: "log-deep", maxDepth: 2), found: { shallow.add($0) })
        #expect(shallow.hits.isEmpty)
    }

    @Test func searchesAServer() async throws {
        let f = try await TransferFixture()
        f.write("server/www/site/index.html", "")
        f.write("server/www/old/index.html.bak", "")
        let got = HitCollector()
        let summary = try await FileSearch.run(ops: f.remote, root: f.path("server/www"), options: SearchOptions(query: "index"),
                                               found: { got.add($0) })
        #expect(Set(got.names) == ["site/index.html", "old/index.html.bak"])
        #expect(summary.unreadable.isEmpty)
    }
}
