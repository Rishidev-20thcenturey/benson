import SwiftUI

/// Which page the Settings window shows, the sidebar search, and which pages have "Show advanced"
/// open. Kept outside the window's views so the page survives closing and reopening the window.
@MainActor
final class SettingsNavigator: ObservableObject {
    enum SidebarItem: Hashable {
        case page(SettingsPage)
        case result(String)
    }

    @Published var page: SettingsPage = .general
    @Published var sidebarSelection: SidebarItem? = .page(.general)
    @Published var searchText: String = ""
    @Published private(set) var expandedPages: Set<SettingsPage> = []
    /// The row a search result points at; the page scrolls to it once and clears it.
    @Published var scrollTarget: String?
    /// The row briefly tinted after a search result opens it.
    @Published private(set) var highlightedID: String?

    private var highlightTask: Task<Void, Never>?

    func show(_ page: SettingsPage) {
        self.page = page
        sidebarSelection = .page(page)
    }

    /// Opens the page that holds `entry`, opens "Show advanced" when the row lives there, and
    /// scrolls to and briefly highlights the row.
    func reveal(_ entry: SettingsSearchEntry) {
        page = entry.page
        if entry.isAdvanced {
            expandedPages.insert(entry.page)
        }
        sidebarSelection = .result(entry.id)
        scrollTarget = entry.id
        highlightedID = entry.id
        highlightTask?.cancel()
        highlightTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 1_800_000_000)
            guard !Task.isCancelled else { return }
            withAnimation(.easeOut(duration: 0.4)) {
                self?.highlightedID = nil
            }
        }
    }

    func select(_ item: SidebarItem?) {
        guard let item else { return }
        switch item {
        case .page(let page):
            show(page)
        case .result(let id):
            if let entry = SettingsIndex.entry(withID: id) {
                reveal(entry)
            }
        }
    }

    func isAdvancedExpanded(_ page: SettingsPage) -> Bool {
        expandedPages.contains(page)
    }

    func setAdvancedExpanded(_ page: SettingsPage, _ expanded: Bool) {
        if expanded {
            expandedPages.insert(page)
        } else {
            expandedPages.remove(page)
        }
    }

    func searchChanged() {
        if SettingsSearch.tokens(searchText).isEmpty {
            sidebarSelection = .page(page)
        }
    }
}
