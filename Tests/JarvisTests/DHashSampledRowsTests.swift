import CoreGraphics
import CoreVideo
import Foundation
import VideoToolbox
import XCTest
@testable import JarvisCore

/// `ScreenVisionEngine.computeDHash(_ image:)` renders only the rows its kernel samples. These tests pin
/// that it returns exactly what the previous version (draw the whole image into a full-size buffer) did.
final class DHashSampledRowsTests: XCTestCase {

    // MARK: - Reference: the previous full-render implementation, kept verbatim in behaviour.

    private static func referenceKernel(_ bytes: UnsafePointer<UInt8>, width: Int, height: Int, bytesPerRow: Int) -> UInt64 {
        guard width >= 9, height >= 8, bytesPerRow >= width * 4 else { return 0 }
        var hash: UInt64 = 0
        var bit: UInt64 = 1
        for gy in 0..<8 {
            let y0 = ((gy * 4 + 1) * height) / 32
            let y1 = min(height - 1, ((gy * 4 + 3) * height) / 32)
            let row0 = y0 * bytesPerRow
            let row1 = y1 * bytesPerRow
            var prevLuma: UInt32 = 0
            for gx in 0..<9 {
                let x0 = ((gx * 4 + 1) * width) / 36
                let x1 = min(width - 1, ((gx * 4 + 3) * width) / 36)
                func luma(_ o: Int) -> UInt32 {
                    (29 &* UInt32(bytes[o]) &+ 150 &* UInt32(bytes[o &+ 1]) &+ 77 &* UInt32(bytes[o &+ 2])) >> 8
                }
                let curr = (luma(row0 + x0 * 4) &+ luma(row0 + x1 * 4) &+ luma(row1 + x0 * 4) &+ luma(row1 + x1 * 4)) >> 2
                if gx > 0 {
                    if prevLuma > curr { hash |= bit }
                    bit &<<= 1
                }
                prevLuma = curr
            }
        }
        return hash
    }

    private static func referenceFullRenderDHash(_ image: CGImage) -> UInt64 {
        let srcW = image.width
        let srcH = image.height
        guard srcW >= 9, srcH >= 8 else { return 0 }
        let maxPixels = 4_194_304
        let targetW: Int
        let targetH: Int
        if srcW * srcH <= maxPixels {
            targetW = srcW
            targetH = srcH
        } else {
            let scale = sqrt(Double(maxPixels) / Double(srcW * srcH))
            targetW = max(9, Int((Double(srcW) * scale).rounded()))
            targetH = max(8, Int((Double(srcH) * scale).rounded()))
        }
        let bytesPerRow = targetW * 4
        var bgra = [UInt8](repeating: 0, count: bytesPerRow * targetH)
        let fallbackCS = CGColorSpaceCreateDeviceRGB()
        let preferredCS: CGColorSpace = {
            if let cs = image.colorSpace, cs.model == .rgb { return cs }
            return fallbackCS
        }()
        let bitmapInfo = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue
        return bgra.withUnsafeMutableBufferPointer { buf -> UInt64 in
            guard let base = buf.baseAddress else { return 0 }
            let ctx = CGContext(data: base, width: targetW, height: targetH, bitsPerComponent: 8, bytesPerRow: bytesPerRow, space: preferredCS, bitmapInfo: bitmapInfo)
                ?? CGContext(data: base, width: targetW, height: targetH, bitsPerComponent: 8, bytesPerRow: bytesPerRow, space: fallbackCS, bitmapInfo: bitmapInfo)
            guard let ctx else { return 0 }
            ctx.interpolationQuality = (targetW == srcW && targetH == srcH) ? .none : .low
            ctx.draw(image, in: CGRect(x: 0, y: 0, width: targetW, height: targetH))
            return referenceKernel(UnsafePointer(base), width: targetW, height: targetH, bytesPerRow: bytesPerRow)
        }
    }

    // MARK: - Test images

    private func noiseImage(width: Int, height: Int, space: CGColorSpace, alpha: Bool, sixteenBit: Bool) throws -> CGImage {
        let bytesPerComponent = sixteenBit ? 2 : 1
        let bytesPerRow = width * 4 * bytesPerComponent
        var data = [UInt8](repeating: 0, count: bytesPerRow * height)
        data.withUnsafeMutableBytes { arc4random_buf($0.baseAddress!, $0.count) }
        var info = (alpha ? CGImageAlphaInfo.last : CGImageAlphaInfo.noneSkipLast).rawValue
        if sixteenBit { info |= CGBitmapInfo.byteOrder16Little.rawValue }
        let provider = try XCTUnwrap(CGDataProvider(data: Data(data) as CFData))
        return try XCTUnwrap(CGImage(
            width: width, height: height, bitsPerComponent: 8 * bytesPerComponent, bitsPerPixel: 32 * bytesPerComponent,
            bytesPerRow: bytesPerRow, space: space, bitmapInfo: CGBitmapInfo(rawValue: info), provider: provider,
            decode: nil, shouldInterpolate: false, intent: .defaultIntent
        ))
    }

    /// Screen-like content: a gradient with thin dark bars like lines of text.
    private func screenLikeImage(width: Int, height: Int, space: CGColorSpace, alpha: Bool) throws -> CGImage {
        let info = (alpha ? CGImageAlphaInfo.premultipliedLast : CGImageAlphaInfo.noneSkipLast).rawValue
        let ctx = try XCTUnwrap(CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0, space: space, bitmapInfo: info))
        let colors = [
            CGColor(red: 0.92, green: 0.25, blue: 0.12, alpha: alpha ? 0.6 : 1),
            CGColor(red: 0.10, green: 0.50, blue: 0.95, alpha: 1)
        ] as CFArray
        let gradient = try XCTUnwrap(CGGradient(colorsSpace: space, colors: colors, locations: [0, 1]))
        ctx.drawLinearGradient(gradient, start: .zero, end: CGPoint(x: width, y: height), options: [])
        ctx.setFillColor(CGColor(gray: 0.05, alpha: 1))
        var y = 3
        while y < height {
            ctx.fill(CGRect(x: 2, y: y, width: max(1, width / 3 + (y % 7) * 5), height: 2))
            y += 9
        }
        return try XCTUnwrap(ctx.makeImage())
    }

    /// A BGRA `CVPixelBuffer` turned into a `CGImage`, the way the live capture path builds frames.
    private func pixelBufferImage(width: Int, height: Int) throws -> (CVPixelBuffer, CGImage) {
        var pb: CVPixelBuffer?
        let attrs = [kCVPixelBufferIOSurfacePropertiesKey as String: [:]] as CFDictionary
        XCTAssertEqual(CVPixelBufferCreate(kCFAllocatorDefault, width, height, kCVPixelFormatType_32BGRA, attrs, &pb), kCVReturnSuccess)
        let buffer = try XCTUnwrap(pb)
        CVPixelBufferLockBaseAddress(buffer, [])
        if let base = CVPixelBufferGetBaseAddress(buffer) {
            arc4random_buf(base, CVPixelBufferGetBytesPerRow(buffer) * height)
        }
        CVPixelBufferUnlockBaseAddress(buffer, [])
        var cgOut: CGImage?
        XCTAssertEqual(VTCreateCGImageFromCVPixelBuffer(buffer, options: nil, imageOut: &cgOut), noErr)
        return (buffer, try XCTUnwrap(cgOut))
    }

    private func assertMatchesReference(_ image: CGImage, _ label: String, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertEqual(
            ScreenVisionEngine.computeDHash(image),
            Self.referenceFullRenderDHash(image),
            label,
            file: file,
            line: line
        )
        if image.width >= 40, image.height >= 30,
           let crop = image.cropping(to: CGRect(x: 7, y: 5, width: image.width - 20, height: image.height - 13)) {
            XCTAssertEqual(ScreenVisionEngine.computeDHash(crop), Self.referenceFullRenderDHash(crop), "\(label) cropped", file: file, line: line)
        }
    }

    // MARK: - Tests

    func testSampledRowsMatchFullRenderAcrossFormats() throws {
        let spaces: [(String, CGColorSpace)] = [
            ("sRGB", try XCTUnwrap(CGColorSpace(name: CGColorSpace.sRGB))),
            ("Display P3", try XCTUnwrap(CGColorSpace(name: CGColorSpace.displayP3))),
            ("device RGB", CGColorSpaceCreateDeviceRGB()),
            ("linear RGB", try XCTUnwrap(CGColorSpace(name: CGColorSpace.genericRGBLinear)))
        ]
        let sizes = [(9, 8), (10, 9), (37, 23), (333, 211), (1280, 800), (1279, 799)]
        for (w, h) in sizes {
            for (name, space) in spaces {
                for alpha in [false, true] {
                    for sixteenBit in [false, true] {
                        let noise = try noiseImage(width: w, height: h, space: space, alpha: alpha, sixteenBit: sixteenBit)
                        assertMatchesReference(noise, "noise \(w)x\(h) \(name) alpha=\(alpha) 16bit=\(sixteenBit)")
                    }
                    let screen = try screenLikeImage(width: w, height: h, space: space, alpha: alpha)
                    assertMatchesReference(screen, "screen-like \(w)x\(h) \(name) alpha=\(alpha)")
                }
            }
        }
    }

    func testSampledRowsMatchForCaptureShapedImages() throws {
        // Largest size that still takes the 1:1 path, and a tall window crop.
        let srgb = try XCTUnwrap(CGColorSpace(name: CGColorSpace.sRGB))
        assertMatchesReference(try screenLikeImage(width: 2560, height: 1600, space: srgb, alpha: false), "2560x1600")
        assertMatchesReference(try noiseImage(width: 1280, height: 1280, space: srgb, alpha: false, sixteenBit: false), "1280x1280")

        // Live-path frames: BGRA pixel buffers wrapped as CGImages, which must still hash like the buffer itself.
        for (w, h) in [(1280, 800), (173, 119)] {
            let (buffer, image) = try pixelBufferImage(width: w, height: h)
            assertMatchesReference(image, "pixel buffer \(w)x\(h)")
            XCTAssertEqual(ScreenVisionEngine.computeDHash(image), ScreenVisionEngine.computeDHash(pixelBuffer: buffer))
        }

        // A non-RGB image falls back to device RGB in both versions.
        let gray = CGColorSpaceCreateDeviceGray()
        let grayCtx = try XCTUnwrap(CGContext(data: nil, width: 300, height: 200, bitsPerComponent: 8, bytesPerRow: 0, space: gray, bitmapInfo: CGImageAlphaInfo.none.rawValue))
        let grayGradient = try XCTUnwrap(CGGradient(colorsSpace: gray, colors: [CGColor(gray: 1, alpha: 1), CGColor(gray: 0, alpha: 1)] as CFArray, locations: [0, 1]))
        grayCtx.drawLinearGradient(grayGradient, start: .zero, end: CGPoint(x: 300, y: 40), options: [])
        assertMatchesReference(try XCTUnwrap(grayCtx.makeImage()), "gray")
    }

    func testLargerImagesKeepTheDownscalePath() throws {
        // Above 4,194,304 pixels the hash is still taken from the downscaled render, unchanged.
        let srgb = try XCTUnwrap(CGColorSpace(name: CGColorSpace.sRGB))
        let big = try screenLikeImage(width: 2560, height: 1664, space: srgb, alpha: false)
        XCTAssertEqual(ScreenVisionEngine.computeDHash(big), Self.referenceFullRenderDHash(big))
    }
}
