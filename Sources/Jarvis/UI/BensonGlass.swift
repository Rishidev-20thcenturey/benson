import SwiftUI

/// Central Liquid Glass adoption layer for Benson's floating chrome (status pill, undo chip,
/// guide pill, confirmation card). The notch command bar is deliberately not glass: it stays
/// solid black so it blends into the MacBook notch.
///
/// Per the HIG ("Materials", "Adopting Liquid Glass"), Liquid Glass is the functional-layer
/// material for controls and navigation that float above content, and it adapts automatically
/// to Light/Dark, Reduce Transparency, Increase Contrast, and (macOS 27) the system glass
/// transparency slider. A painted approximation of glass does none of that, so on macOS 26+
/// Benson uses the real material, tinted toward its signature near-black so the floating-HUD
/// identity and the white foreground colors layered on top survive.
///
/// That adaptivity is also a hazard: in Light Mode the tinted glass resolves to a pale gray
/// over white content, and Benson's white text disappears. Every call site therefore goes
/// through `darkBackdrop(in:)`, which pins the glass to the dark scheme and lays a near-black
/// scrim over it, so the chrome stays dark over any content in either appearance while the
/// glass rim and sheen still show through.
///
/// On macOS 14–25 (the deployment floor) every glass call site falls back to the legacy
/// frosted-dark stack, visually unchanged.
enum BensonGlass {
    /// Benson's signature near-black chrome color (glass tint on 26+, legacy scrim below).
    static let darkTint = Color(red: 0.07, green: 0.08, blue: 0.11)

    /// Near-black scrim opacity layered over `.ultraThinMaterial` on macOS < 26.
    static let legacyScrimOpacity: Double = 0.84

    /// Near-black scrim opacity layered over real Liquid Glass on macOS 26+.
    /// Over pure white this still leaves white text at roughly 8:1 contrast.
    static let glassScrimOpacity: Double = 0.76

    /// Benson's glass recipe: the regular variant (legibility-first; used for surfaces that
    /// carry text), tinted toward near-black. The clear variant is reserved for components
    /// floating over media-rich content, which Benson's chrome never is.
    @available(macOS 26.0, *)
    static var tintedRegular: Glass {
        .regular.tint(darkTint)
    }

    /// The single macOS 26+ backdrop for Benson's floating chrome: real Liquid Glass in `shape`,
    /// pinned to the dark color scheme, with a near-black scrim on top so white foreground text
    /// stays readable in Light Mode over white windows.
    @available(macOS 26.0, *)
    @MainActor
    static func darkBackdrop<S: Shape>(in shape: S) -> some View {
        Color.clear
            .glassEffect(tintedRegular, in: shape)
            .overlay(shape.fill(darkTint.opacity(glassScrimOpacity)))
            .environment(\.colorScheme, .dark)
    }
}
