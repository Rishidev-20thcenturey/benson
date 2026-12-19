import AppKit
import SwiftUI
import XCTest
@testable import JarvisCore

final class BensonGlassTests: XCTestCase {

    /// WCAG relative luminance of an sRGB component triple in 0...1.
    private func relativeLuminance(_ r: Double, _ g: Double, _ b: Double) -> Double {
        func linear(_ c: Double) -> Double {
            c <= 0.03928 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4)
        }
        return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b)
    }

    private func contrastRatio(_ lumA: Double, _ lumB: Double) -> Double {
        let hi = max(lumA, lumB)
        let lo = min(lumA, lumB)
        return (hi + 0.05) / (lo + 0.05)
    }

    /// The Light Mode bug: tinted Liquid Glass resolved to pale gray over white content and the
    /// white pill text vanished. The scrim must keep white text readable even in the worst case,
    /// where the glass contributes nothing and the content behind is pure white.
    func testGlassScrimKeepsWhiteTextReadableOverPureWhite() throws {
        let tint = try XCTUnwrap(NSColor(BensonGlass.darkTint).usingColorSpace(.sRGB))
        let alpha = BensonGlass.glassScrimOpacity
        XCTAssertGreaterThanOrEqual(alpha, 0.70)
        XCTAssertLessThan(alpha, 1.0, "A fully opaque scrim would hide the glass entirely")

        // Scrim composited over a pure white backdrop.
        let r = Double(tint.redComponent) * alpha + 1.0 * (1.0 - alpha)
        let g = Double(tint.greenComponent) * alpha + 1.0 * (1.0 - alpha)
        let b = Double(tint.blueComponent) * alpha + 1.0 * (1.0 - alpha)
        let background = relativeLuminance(r, g, b)

        // Primary label (pure white) clears WCAG AAA for normal text.
        XCTAssertGreaterThanOrEqual(contrastRatio(1.0, background), 7.0)

        // Secondary labels in the chrome use white at roughly 0.68 to 0.78 opacity; the dimmest
        // of those still has to clear WCAG AA (4.5:1).
        let dim = 0.68
        let dr = 1.0 * dim + r * (1.0 - dim)
        let dg = 1.0 * dim + g * (1.0 - dim)
        let db = 1.0 * dim + b * (1.0 - dim)
        XCTAssertGreaterThanOrEqual(contrastRatio(relativeLuminance(dr, dg, db), background), 4.5)
    }

    /// The macOS 14 to 25 fallback is untouched by the Light Mode fix.
    func testLegacyScrimOpacityIsUnchanged() {
        XCTAssertEqual(BensonGlass.legacyScrimOpacity, 0.84, accuracy: 0.0001)
    }
}

final class NotchBarLayoutTests: XCTestCase {

    /// Padding the panel for the SwiftUI shadow must not move or resize the visible bar.
    func testBarKeepsItsOriginalOnScreenFrame() {
        let screen = NSRect(x: 0, y: 0, width: 1512, height: 982)
        for notchTop in [CGFloat(0), 32, 38] {
            let bar = NotchBarLayout.barFrame(screenFrame: screen, notchTop: notchTop)
            let expectedHeight: CGFloat = notchTop > 0 ? notchTop + 56 : 58
            XCTAssertEqual(bar.width, 456)
            XCTAssertEqual(bar.height, expectedHeight)
            XCTAssertEqual(bar.midX, screen.midX)
            XCTAssertEqual(bar.maxY, screen.maxY, "The bar must sit flush with the top of the screen")
        }
    }

    func testPanelFrameWrapsBarWithShadowMarginsAndTopBleed() {
        // An external display placed to the right, with a non-zero origin.
        let screen = NSRect(x: 1512, y: -200, width: 2560, height: 1440)
        let notchTop: CGFloat = 0
        let bleed = NotchBarLayout.topBleed
        let bar = NotchBarLayout.barFrame(screenFrame: screen, notchTop: notchTop)
        let panel = NotchBarLayout.panelFrame(screenFrame: screen, notchTop: notchTop, topBleed: bleed)

        XCTAssertEqual(panel.minX, bar.minX - NotchBarLayout.sidePadding)
        XCTAssertEqual(panel.maxX, bar.maxX + NotchBarLayout.sidePadding)
        XCTAssertEqual(panel.minY, bar.minY - NotchBarLayout.bottomPadding)
        XCTAssertEqual(panel.maxY, screen.maxY + bleed, "The panel rises past the top edge by the bleed only")
        XCTAssertEqual(panel.midX, screen.midX)

        // The bar's rect inside the panel (top-left origin) maps back onto the bar's screen frame,
        // so hit-testing inside the panel lines up with what is drawn.
        let inPanel = NotchBarLayout.barRectInPanel(notchTop: notchTop, topBleed: bleed)
        let mappedMinX = panel.minX + inPanel.minX
        let mappedMaxY = panel.maxY - inPanel.minY
        let mappedMinY = panel.maxY - inPanel.maxY
        XCTAssertEqual(mappedMinX, bar.minX)
        XCTAssertEqual(inPanel.width, bar.width)
        XCTAssertEqual(mappedMaxY, bar.maxY + bleed)
        XCTAssertEqual(mappedMinY, bar.minY)
    }

    func testTopBleedIsDroppedWhenAnotherDisplaySitsAbove() {
        let laptop = NSRect(x: 0, y: 0, width: 1512, height: 982)
        let beside = NSRect(x: 1512, y: 0, width: 2560, height: 1440)
        let above = NSRect(x: -200, y: 982, width: 2560, height: 1440)

        XCTAssertEqual(
            NotchBarLayout.resolvedTopBleed(screenFrame: laptop, otherScreenFrames: [laptop]),
            NotchBarLayout.topBleed
        )
        XCTAssertEqual(
            NotchBarLayout.resolvedTopBleed(screenFrame: laptop, otherScreenFrames: [laptop, beside]),
            NotchBarLayout.topBleed
        )
        XCTAssertEqual(
            NotchBarLayout.resolvedTopBleed(screenFrame: laptop, otherScreenFrames: [laptop, above]),
            0,
            "A 1 pt black line would otherwise show along the bottom of the display above"
        )
    }

    func testShadowMarginsCoverTheBlurAndOffset() {
        // SwiftUI shadow: radius 14, y offset 6. The blur reaches roughly two radii.
        XCTAssertGreaterThanOrEqual(NotchBarLayout.sidePadding, 28)
        XCTAssertGreaterThanOrEqual(NotchBarLayout.bottomPadding, 28 + 6)
        XCTAssertGreaterThan(NotchBarLayout.openTopInset, 0.75, "The open top must hide the whole hairline width")
    }
}
