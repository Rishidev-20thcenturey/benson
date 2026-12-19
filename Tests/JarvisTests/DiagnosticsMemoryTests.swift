import Foundation
import XCTest
@testable import JarvisCore

final class DiagnosticsMemoryTests: XCTestCase {

    func testCurrentMemorySnapshotReadsThisProcess() throws {
        let snap = try XCTUnwrap(ProcessMemorySnapshot.current())
        XCTAssertGreaterThan(snap.footprintBytes, 1_048_576, "A running test process uses more than 1 MB")
        XCTAssertGreaterThan(snap.residentBytes, 0)
        if snap.footprintPeakBytes > 0 {
            XCTAssertGreaterThanOrEqual(snap.footprintPeakBytes, snap.footprintBytes / 2)
        }
    }

    func testMemoryRowsAreInMegabytesAndRendered() {
        let snap = ProcessMemorySnapshot(
            footprintBytes: 412 * 1_048_576 + 314_573,
            footprintPeakBytes: 600 * 1_048_576,
            residentBytes: 300 * 1_048_576,
            compressedBytes: 0,
            graphicsBytes: 12 * 1_048_576,
            neuralBytes: 0
        )
        let rows = snap.diagnosticsRows
        XCTAssertEqual(rows.first?.0, "footprint")
        XCTAssertEqual(rows.first?.1, "412.3 MB")
        XCTAssertTrue(rows.contains { $0.0 == "footprint peak since launch" && $0.1 == "600.0 MB" })

        let report = DiagnosticsReport.render(DiagnosticsReport.Snapshot(
            appVersion: "0.5.9",
            build: "1",
            osVersion: "26.0.0",
            settings: [],
            models: [("parakeet", "v2 installed")],
            permissions: [],
            timings: [],
            lastError: nil,
            recentLog: [],
            memory: rows + [("phase", "sleeping")]
        ))
        XCTAssertTrue(report.contains("Memory:\n  footprint: 412.3 MB"))
        XCTAssertTrue(report.contains("  graphics (in footprint): 12.0 MB"))
        XCTAssertTrue(report.contains("  phase: sleeping"))
    }

    func testUnknownPeakIsLeftOutRatherThanShownAsZero() {
        let snap = ProcessMemorySnapshot(
            footprintBytes: 1_048_576,
            footprintPeakBytes: 0,
            residentBytes: 1_048_576,
            compressedBytes: 0,
            graphicsBytes: 0,
            neuralBytes: 0
        )
        XCTAssertFalse(snap.diagnosticsRows.contains { $0.0 == "footprint peak since launch" })
    }

    @MainActor
    func testCopiedDiagnosticsIncludeTheMemorySection() {
        let text = DiagnosticsReport.render(DiagnosticsReport.snapshot(from: AppState.shared))
        XCTAssertTrue(text.contains("Memory:\n  footprint: "))
        XCTAssertTrue(text.contains("  phase: "))
    }
}
