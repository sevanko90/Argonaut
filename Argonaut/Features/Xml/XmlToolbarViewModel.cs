using System;
using Argonaut.Ui.Hints;
using Argonaut.Ui.Tree;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Features.Xml;

/// <summary>
/// Header toolbar for the XML tree view: the shared tree controls (expand depth, indent guides),
/// the date-hint choices and whether attributes have lines of their own.
/// </summary>
public sealed class XmlToolbarViewModel : ObservableObject
{
    private readonly Action<bool>? applyAttributesOnOwnLines;
    private bool attributesOnOwnLines;

    public XmlToolbarViewModel(DateHintSettings hintSettings, int initialExpandDepth, Action<int> applyExpandDepth, bool showIndentGuides = false,
        Action<bool>? applyIndentGuides = null, bool attributesOnOwnLines = false, Action<bool>? applyAttributesOnOwnLines = null)
    {
        this.attributesOnOwnLines = attributesOnOwnLines;
        this.applyAttributesOnOwnLines = applyAttributesOnOwnLines;
        HintSettings = hintSettings;
        DateHintControls = new DateHintToolbarState(hintSettings);
        TreeControls = new TreeToolbarState(initialExpandDepth, applyExpandDepth, showIndentGuides, applyIndentGuides);
    }

    /// <summary>The document's date-hint settings, which the date controls edit.</summary>
    public DateHintSettings HintSettings { get; }

    /// <summary>The date-hint scheme and time-zone choices every tree toolbar shares.</summary>
    public DateHintToolbarState DateHintControls { get; }

    /// <summary>The expand-depth and indent-guides controls every tree toolbar shares.</summary>
    public TreeToolbarState TreeControls { get; }

    /// <summary>Bound two-way to the attribute-lines toggle. Reports the choice to the document,
    /// which remembers it and applies it live to its tree.</summary>
    public bool AttributesOnOwnLines
    {
        get => attributesOnOwnLines;
        set
        {
            if (SetField(ref attributesOnOwnLines, value))
                applyAttributesOnOwnLines?.Invoke(value);
        }
    }
}
