import Foundation
import SFTPKit
import Testing
@testable import TransferKit

@Suite struct NewFileAndDuplicateTests {
    @Test func duplicateNamesAsFinderDoes() async {
        let taken: Set<String> = ["report copy.pdf", "report copy 2.pdf"]
        #expect(await FileNames.duplicateName("notes.txt", isDirectory: false) { _ in false } == "notes copy.txt")
        #expect(await FileNames.duplicateName("report.pdf", isDirectory: false) { taken.contains($0) } == "report copy 3.pdf")
        #expect(await FileNames.duplicateName("site.v2", isDirectory: true) { _ in false } == "site.v2 copy")
        #expect(await FileNames.duplicateName(".env", isDirectory: false) { _ in false } == ".env copy")
    }

    @Test func createsEmptyFilesButNeverOverOne() async throws {
        let f = try await TransferFixture()
        f.write("local/keep.txt", "keep")
        f.write("server/keep.txt", "keep")
        for (ops, side) in [(f.local as FileSystemOps, "local"), (f.remote as FileSystemOps, "server")] {
            try await ops.createFile(f.path("\(side)/new.txt"))
            #expect(f.read("\(side)/new.txt") == "", "\(side)")
            await #expect(throws: (any Error).self) { try await ops.createFile(f.path("\(side)/keep.txt")) }
            #expect(f.read("\(side)/keep.txt") == "keep", "\(side)")
        }
    }

    @Test func duplicatesAFolderOnAServer() async throws {
        let f = try await TransferFixture()
        f.write("server/site/index.html", "<h1>hi</h1>")
        f.write("server/site/css/app.css", "body{}", mtime: 1_600_000_000)
        try await duplicateItem(try await f.remoteEntry("server/site"), on: f.remote, to: f.path("server/site copy"))
        #expect(f.read("server/site copy/index.html") == "<h1>hi</h1>")
        #expect(f.read("server/site copy/css/app.css") == "body{}")
        let date = try FileManager.default.attributesOfItem(atPath: f.path("server/site copy/css/app.css"))[.modificationDate] as? Date
        #expect(date == Date(timeIntervalSince1970: 1_600_000_000))
        #expect(f.read("server/site/index.html") == "<h1>hi</h1>")
    }
}
