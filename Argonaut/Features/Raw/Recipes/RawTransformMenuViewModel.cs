using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Transforms;
using Argonaut.Engine.Transforms.Formatting;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Features.Raw.Recipes;

/// <summary>
/// The raw toolbar's Transform menu: the formatters and the built-in encodings, which apply at once, the line-ending
/// conversion, which the next save applies, and the saved recipes, which apply at once or open in
/// the recipe dialog. Every item replaces the whole
/// document as one undoable edit (<see cref="RawViewModel.ApplyRecipeAsync"/>,
/// <see cref="RawViewModel.ApplyCodecAsync"/>) - undo is the preview for an encoding.
///
/// The menu's items are built when it opens rather than bound, so a recipe saved from the dialog
/// - or dropped into the folder by hand - is there the next time without anything watching.
/// </summary>
public sealed class RawTransformMenuViewModel : ObservableObject
{
    private readonly RawViewModel document;
    private readonly IRecipeStore? recipes;
    private readonly IReadOnlyList<IDocumentFormatter> formatters;
    private bool eachLine;

    /// <param name="recipes">Where recipes are kept; null offers only the encodings.</param>
    /// <param name="formatters">The languages a document can be laid out in.</param>
    public RawTransformMenuViewModel(RawViewModel document, IRecipeStore? recipes, IReadOnlyList<IDocumentFormatter> formatters)
    {
        this.document = document;
        this.recipes = recipes;
        this.formatters = formatters;
        document.PropertyChanged += OnDocumentPropertyChanged;
    }

    /// <summary>Only in edit mode - a transform is an edit, and a document not being edited is
    /// read-only to the user - and otherwise whatever lets the document be saved: a finished
    /// scan, with no save or transform already reading it.</summary>
    public bool CanTransform => this.document.IsEditing && this.document.CanSave;

    /// <summary>Encode or decode each line on its own rather than the document as one text.</summary>
    public bool EachLine
    {
        get => this.eachLine;
        set => SetField(ref this.eachLine, value);
    }

    public bool HasRecipes => this.recipes is not null;

    public IReadOnlyList<RecipeEntry> ListRecipes() => this.recipes?.Enumerate() ?? [];

    /// <summary>The recipes that can also be run backwards: the ones that make a list. Reads each
    /// recipe's file, a few hundred bytes, as the menu opens.</summary>
    public IReadOnlyList<RecipeEntry> ListReversibleRecipes() =>
        ListRecipes().Where(entry => this.recipes?.Load(entry) is { IsReversible: true }).ToList();

    /// <summary>The formatters that suit this document's file.</summary>
    public IReadOnlyList<IDocumentFormatter> ListFormatters()
    {
        string? path = (this.document.Origin?.Locator as FileLocator)?.Path;
        return this.formatters.Where(formatter => formatter.CanFormat(path)).ToList();
    }

    public Task<bool> FormatAsync(IDocumentFormatter formatter) => this.document.FormatAsync(formatter);

    public Task<bool> ApplyCodecAsync(TextCodec codec, TransformDirection direction) =>
        this.document.ApplyCodecAsync(codec, direction, EachLine ? CodecScope.EachLine : CodecScope.WholeText);

    public async Task<bool> ApplyRecipeAsync(RecipeEntry entry, TransformDirection direction)
    {
        if (this.recipes?.Load(entry) is not { } recipe)
        {
            ToastService.Show($"“{entry.DisplayName}” could not be read.");
            return false;
        }

        return await this.document.ApplyRecipeAsync(recipe, direction);
    }

    /// <summary>The recipe dialog's view model over this document, or null when there are no
    /// recipes or nothing loaded to preview.</summary>
    public RecipeEditorViewModel? CreateEditor(RecipeEntry? initial = null) =>
        this.recipes is { } store && this.document.Document is { } bytes
            ? new RecipeEditorViewModel(store, bytes, initial)
            : null;

    /// <summary>The kind of break the next save writes: a pending conversion's, or what the input
    /// uses throughout; null when the input mixes them and nothing is pending.</summary>
    public LineEndingStyle? SavedLineEnding => this.document.PendingLineEnding ?? this.document.InputLineEnding;

    /// <summary>Has the next save write every line break as <paramref name="target"/>; see
    /// <see cref="RawViewModel.ConvertLineEndingsOnSave"/>.</summary>
    public void ConvertLineEndings(LineEndingStyle target) => this.document.ConvertLineEndingsOnSave(target);

    /// <summary>Applies what the dialog was closed with.</summary>
    public Task<bool> ApplyFromEditorAsync(RecipeEditorViewModel editor) =>
        this.document.ApplyRecipeAsync(editor.CurrentRecipe, editor.Direction);

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RawViewModel.IsEditing) or nameof(RawViewModel.CanSave) or nameof(RawViewModel.CanEdit)
            or nameof(RawViewModel.IsSaving) or nameof(RawViewModel.IsTransforming))
            OnPropertyChanged(nameof(CanTransform));
    }
}
