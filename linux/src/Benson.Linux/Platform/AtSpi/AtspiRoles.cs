namespace Benson.Linux.Platform.AtSpi;

/// <summary>How an AT-SPI role is used in Benson's element list.</summary>
public enum AtspiRoleKind
{
    /// <summary>Not listed; children are still walked.</summary>
    Container,
    /// <summary>A control the model can press or type into.</summary>
    Interactive,
    /// <summary>Short visible text or an image, listed when it has a name.</summary>
    ContentLeaf,
    /// <summary>Never listed and never walked (separators, scroll bars, tooltips).</summary>
    Ignored
}

public readonly record struct AtspiRoleInfo(string Role, AtspiRoleKind Kind, bool IsLeaf, bool IsTextInput);

/// <summary>
/// Maps AT-SPI role names (GetRoleName, which is not localized) to the short role names the shared core
/// matches on, the same names the Windows app reports from UI Automation (Button, Edit, CheckBox...).
/// </summary>
public static class AtspiRoles
{
    public static AtspiRoleInfo Classify(string roleName, bool editable)
    {
        string r = (roleName ?? string.Empty).Trim().ToLowerInvariant();
        switch (r)
        {
            case "push button" or "push button menu" or "toggle button" or "button":
                return new("Button", AtspiRoleKind.Interactive, IsLeaf: true, IsTextInput: false);
            case "check box":
                return new("CheckBox", AtspiRoleKind.Interactive, true, false);
            case "switch" or "toggle switch":
                return new("Switch", AtspiRoleKind.Interactive, true, false);
            case "radio button":
                return new("RadioButton", AtspiRoleKind.Interactive, true, false);
            case "check menu item" or "radio menu item" or "menu item" or "tearoff menu item":
                return new("MenuItem", AtspiRoleKind.Interactive, false, false);
            case "menu":
                return new("MenuItem", AtspiRoleKind.Interactive, false, false);
            case "link":
                return new("Hyperlink", AtspiRoleKind.Interactive, true, false);
            case "entry" or "password text" or "editbar":
                return new("Edit", AtspiRoleKind.Interactive, true, true);
            case "spin button":
                return new("Spinner", AtspiRoleKind.Interactive, true, true);
            case "combo box" or "autocomplete":
                return new("ComboBox", AtspiRoleKind.Interactive, false, true);
            case "page tab":
                return new("TabItem", AtspiRoleKind.Interactive, false, false);
            case "list item":
                return new("ListItem", AtspiRoleKind.Interactive, false, false);
            case "tree item":
                return new("TreeItem", AtspiRoleKind.Interactive, false, false);
            case "table row":
                return new("Row", AtspiRoleKind.Interactive, false, false);
            case "table cell":
                return new("Cell", AtspiRoleKind.Interactive, false, false);
            case "slider":
                return new("Slider", AtspiRoleKind.Interactive, true, false);
            case "icon":
                return new("ListItem", AtspiRoleKind.Interactive, true, false);
            case "terminal":
                return new("Document", AtspiRoleKind.Interactive, true, true);
            case "document web" or "document frame" or "document text" or "document email" or "document spreadsheet" or "document presentation":
                return new("Document", AtspiRoleKind.Container, false, editable);
            case "text":
                return editable
                    ? new("Edit", AtspiRoleKind.Interactive, true, true)
                    : new("Text", AtspiRoleKind.ContentLeaf, false, false);
            case "label" or "static" or "heading" or "caption" or "status bar":
                return new("Text", AtspiRoleKind.ContentLeaf, true, false);
            case "image" or "image map":
                return new("Image", AtspiRoleKind.ContentLeaf, true, false);
            case "separator" or "scroll bar" or "tool tip" or "invalid" or "redundant object":
                return new(string.Empty, AtspiRoleKind.Ignored, true, false);
            default:
                // Editable sections (contenteditable editors in browsers) are typing targets.
                if (editable && r is "section" or "paragraph" or "panel" or "grouping")
                    return new("Edit", AtspiRoleKind.Interactive, false, true);
                return new(string.Empty, AtspiRoleKind.Container, false, false);
        }
    }

    public static bool IsPasswordRole(string roleName) =>
        string.Equals((roleName ?? string.Empty).Trim(), "password text", StringComparison.OrdinalIgnoreCase);

    /// <summary>Action names that mean "activate this", in order of preference.</summary>
    public static readonly string[] PressActionNames = ["click", "press", "activate", "jump", "toggle", "open", "select", "expand or contract", "switch"];

    /// <summary>Index of the best press action, or 0 when none of the names match but actions exist.</summary>
    public static int PickPressAction(IReadOnlyList<string> actionNames)
    {
        if (actionNames.Count == 0) return -1;
        foreach (var preferred in PressActionNames)
        {
            for (int i = 0; i < actionNames.Count; i++)
            {
                if (string.Equals(actionNames[i]?.Trim(), preferred, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return 0;
    }
}
