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
