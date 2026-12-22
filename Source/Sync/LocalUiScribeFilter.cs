using System.Xml;

namespace RimCoop.Sync;

/// <summary>
/// Generic sync-boundary filter that strips per-player local UI control state/position and
/// local visual-overlay fields from mod component Scribe XML so players never overwrite each
/// other's widget coordinates, collapse states, or personal visual overlays while still syncing
/// shared gameplay fields on mixed components.
/// </summary>
internal static class LocalUiScribeFilter
{
    private static readonly HashSet<string> ExactLocalUiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "isOpen",
        "isCollapsed",
        "isMinimized",
        "isExpanded",
        "isHidden",
        "isPinned",
        "panelOpen",
        "windowOpen",
        "menuOpen",
        "showWindow",
        "showPanel",
        "showHud",
        "showOverlay"
    };

    private static readonly string[] ScalarLocalUiSubstrings =
    [
        "overlayPos",
        "windowPos",
        "panelPos",
        "hudPos",
        "buttonPos",
        "widgetPos",
        "windowRect",
        "panelRect",
        "hudRect",
        "scrollPos",
        "scrollPosition",
        "uiScale",
        "uiOffset",
        "ShowRoofGraphic",
        "LayerVisible"
    ];

    private static readonly string[] CollectionLocalUiSubstrings =
    [
        "HiddenRecipe"
    ];

    private static bool ContainsSingularOverlayToken(string name)
    {
        int idx = 0;
        while ((idx = name.IndexOf("Overlay", idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int after = idx + "Overlay".Length;
            if (after >= name.Length || (name[after] != 's' && name[after] != 'S'))
                return true;
            idx = after;
        }
        return false;
    }

    internal static bool IsLocalUiCollectionFieldName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        for (int i = 0; i < CollectionLocalUiSubstrings.Length; i++)
        {
            if (name.IndexOf(CollectionLocalUiSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    internal static bool IsLocalUiScalarFieldName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        if (ExactLocalUiNames.Contains(name))
            return true;
        for (int i = 0; i < ScalarLocalUiSubstrings.Length; i++)
        {
            if (name.IndexOf(ScalarLocalUiSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return ContainsSingularOverlayToken(name);
    }

    internal static bool IsLocalUiFieldName(string? name) =>
        IsLocalUiCollectionFieldName(name) || IsLocalUiScalarFieldName(name);

    private static bool HasChildElements(XmlElement el)
    {
        for (XmlNode? c = el.FirstChild; c != null; c = c.NextSibling)
        {
            if (c is XmlElement)
                return true;
        }
        return false;
    }

    internal static bool IsLocalUiElement(XmlElement? el)
    {
        if (el == null)
            return false;
        if (IsLocalUiCollectionFieldName(el.Name))
            return true;
        if (!IsLocalUiScalarFieldName(el.Name))
            return false;
        // Scalar local-UI tokens must never strip complex collections/records or IsNull collection placeholders.
        return !HasChildElements(el) && !el.HasAttribute("IsNull");
    }

    private static bool MayContainLocalUiField(string? xml)
    {
        if (string.IsNullOrEmpty(xml) || xml.IndexOf('<') < 0)
            return false;
        if (xml.IndexOf("Overlay", StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        for (int i = 0; i < CollectionLocalUiSubstrings.Length; i++)
        {
            if (xml.IndexOf(CollectionLocalUiSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        for (int i = 0; i < ScalarLocalUiSubstrings.Length; i++)
        {
            if (xml.IndexOf(ScalarLocalUiSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        foreach (string exact in ExactLocalUiNames)
        {
            if (xml.IndexOf(exact, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Removes top-level local-UI child elements from a serialized component XML record so
    /// dragging/toggling local UI emits zero network deltas.
    /// </summary>
    internal static string StripLocalUiFields(string xml)
    {
        if (!MayContainLocalUiField(xml))
            return xml;

        try
        {
            var doc = ThingScribeSerializer.LoadXmlSafe(xml);
            var root = doc.DocumentElement;
            if (root == null) return xml;

            bool removedAny = false;
            for (XmlNode? node = root.FirstChild; node != null;)
            {
                XmlNode? next = node.NextSibling;
                if (node is XmlElement el && IsLocalUiElement(el))
                {
                    root.RemoveChild(node);
                    removedAny = true;
                }
                node = next;
            }
            return removedAny ? doc.OuterXml : xml;
        }
        catch
        {
            return xml;
        }
    }

    /// <summary>
    /// Removes top-level local-UI fields (and their <c>rimcoop_removed</c>/<c>rimcoop_before</c> entries)
    /// from an exposable top-level diff XML. Returns <c>false</c> when no gameplay field edits remain.
    /// </summary>
    internal static bool StripLocalUiFieldsFromDiff(string diffXml, out string filteredDiffXml)
    {
        filteredDiffXml = diffXml;
        if (string.IsNullOrWhiteSpace(diffXml))
            return false;
        if (!MayContainLocalUiField(diffXml))
            return true;

        try
        {
            var doc = ThingScribeSerializer.LoadXmlSafe(diffXml);
            var root = doc.DocumentElement;
            if (root == null)
                return false;

            bool changed = false;
            HashSet<string>? strippedNames = null;
            for (XmlNode? node = root.FirstChild; node != null;)
            {
                XmlNode? next = node.NextSibling;
                if (node is XmlElement el && IsLocalUiElement(el))
                {
                    (strippedNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(el.Name);
                    root.RemoveChild(node);
                    changed = true;
                }
                node = next;
            }

            if (root.HasAttribute("rimcoop_removed"))
            {
                string rawRemoved = root.GetAttribute("rimcoop_removed");
                var kept = new List<string>();
                foreach (string name in rawRemoved.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (IsLocalUiFieldName(name))
                    {
                        (strippedNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
                        changed = true;
                    }
                    else
                    {
                        kept.Add(name);
                    }
                }
                if (kept.Count == 0)
                    root.RemoveAttribute("rimcoop_removed");
                else if (changed)
                    root.SetAttribute("rimcoop_removed", string.Join(",", kept));
            }

            if (root.HasAttribute("rimcoop_before") && strippedNames != null && strippedNames.Count > 0)
            {
                string rawBefore = root.GetAttribute("rimcoop_before");
                var kept = new List<string>();
                foreach (string pair in rawBefore.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    string fieldName = eq > 0 ? pair[..eq] : pair;
                    if (strippedNames.Contains(fieldName))
                        changed = true;
                    else
                        kept.Add(pair);
                }
                if (kept.Count == 0)
                    root.RemoveAttribute("rimcoop_before");
                else if (changed)
                    root.SetAttribute("rimcoop_before", string.Join(",", kept));
            }

            bool hasRemoved = root.HasAttribute("rimcoop_removed") && !string.IsNullOrEmpty(root.GetAttribute("rimcoop_removed"));
            if (!root.HasChildNodes && !hasRemoved)
            {
                filteredDiffXml = string.Empty;
                return false;
            }

            filteredDiffXml = changed ? doc.OuterXml : diffXml;
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Splices the recipient's live top-level local-UI elements into an incoming full component XML
    /// so in-place Scribe refresh updates gameplay fields without clobbering local widget positions
    /// or personal visual overlay toggles.
    /// </summary>
    internal static string PreserveRecipientLocalUiFields(string incomingFullXml, string recipientLiveXml)
    {
        if (!MayContainLocalUiField(incomingFullXml) && !MayContainLocalUiField(recipientLiveXml))
            return incomingFullXml;

        try
        {
            var inDoc = ThingScribeSerializer.LoadXmlSafe(incomingFullXml);
            var inRoot = inDoc.DocumentElement;
            var liveDoc = ThingScribeSerializer.LoadXmlSafe(recipientLiveXml);
            var liveRoot = liveDoc.DocumentElement;
            if (inRoot == null || liveRoot == null || inRoot.Name != liveRoot.Name)
                return incomingFullXml;

            bool modified = false;
            for (XmlNode? node = inRoot.FirstChild; node != null;)
            {
                XmlNode? next = node.NextSibling;
                if (node is XmlElement el && IsLocalUiElement(el))
                {
                    inRoot.RemoveChild(node);
                    modified = true;
                }
                node = next;
            }

            for (XmlNode? node = liveRoot.FirstChild; node != null; node = node.NextSibling)
            {
                if (node is XmlElement el && IsLocalUiElement(el))
                {
                    inRoot.AppendChild(inDoc.ImportNode(el, true));
                    modified = true;
                }
            }

            return modified ? inDoc.OuterXml : incomingFullXml;
        }
        catch
        {
            return incomingFullXml;
        }
    }
}
