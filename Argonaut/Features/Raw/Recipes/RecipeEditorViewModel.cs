using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Transforms;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Features.Raw.Recipes;

/// <summary>One row of the recipe list: a section heading, or a recipe.</summary>
public sealed record RecipeListRow(string Text, RecipeEntry? Entry)
{
    public bool IsHeading => Entry is null;
}

/// <summary>
/// The recipe dialog: a list of recipes (presets, then the user's own), the selected one's
/// settings, and the result on the start of the document as you type. Applying is the caller's -
/// the dialog only decides <see cref="CurrentRecipe"/> and <see cref="Direction"/>.
///
/// Edits to the settings are a draft until <see cref="SaveChanges"/>: choosing another recipe
/// drops them, as <see cref="Revert"/> does. Saving a preset's changes saves the user's own recipe
/// of the same name, which then stands in for the preset - deleting it brings the preset back.
///
/// The preview re-runs on every change, synchronously, over at most
/// <see cref="PreviewInputBytes"/> of the document read once when the dialog opens - small
/// enough that a keystroke never waits on it, and fixed so that typing never reads the document
/// again.
/// </summary>
public sealed class RecipeEditorViewModel : ObservableObject
{
    internal const int PreviewLines = 200;
    internal const int PreviewInputBytes = 64 * 1024;
    internal const int PreviewOutputChars = 64 * 1024;

    internal const string NewRecipeName = "New recipe";

    /// <summary>The escapes, in <see cref="TextEscape"/>'s order, as the combo shows them.</summary>
    public static IReadOnlyList<string> EscapeChoices { get; } =
    [
        "None",
        "SQL '",
        "CSV \"",
        "JSON \\",
    ];

    private readonly IRecipeStore store;
    private readonly byte[] previewInput;
    private readonly int previewInputLines;
    private readonly bool previewIsPartial;

    private Recipe loaded = new();
    private RecipeListRow? selectedRow;
    private string name = "";
    private string pattern = "";
    private string description = "";
    private RecipeAction action;
    private bool ignoreCase;
    private bool dropUnmatchedLines;
    private string template = "";
    private int escapeIndex;
    private string separator = "";
    private string open = "";
    private string close = "";
    private bool trimLines;
    private bool skipBlankLines;
    private bool reverse;
    private string previewText = "";
    private string previewLineNumbers = "";
    private string sourceMarks = "";
    private IReadOnlyList<SourceSpan> sourceSpans;
    private bool isExampleSectionOpen;
    private string? exampleNote;
    private string? previewUnmatched;
    private string? previewProblem;
    private string? storeProblem;

    /// <param name="document">The document the recipe will apply to; its start is read once,
    /// here, for the preview.</param>
    /// <param name="initial">The recipe selected on opening; the first one when null.</param>
    public RecipeEditorViewModel(IRecipeStore store, IByteSource document, RecipeEntry? initial = null)
    {
        this.store = store;
        (this.previewInput, this.previewInputLines, this.previewIsPartial) = ReadPreviewInput(document);
        SourceText = ShownLines(this.previewInput);
        SourceLineNumbers = LineNumbers(SourceText);
        this.sourceSpans = Spans(SourceText, []);

        Rows = new ObservableCollection<RecipeListRow>();
        Reload(initial);
        if (SelectedEntry is null)
            Load(new Recipe());
    }

    /// <summary>The list: a "Presets" heading and the shipped recipes, then "Yours" and the
    /// user's. A heading row is not selectable.</summary>
    public ObservableCollection<RecipeListRow> Rows { get; }

    /// <summary>
    /// Bound to the list. Loading the recipe into the fields neither closes a popup nor replaces
    /// <see cref="Rows"/>, so it needs no deferral (see CLAUDE.md); a heading is refused, keeping
    /// the selection where it was.
    /// </summary>
    public RecipeListRow? SelectedRow
    {
        get => this.selectedRow;
        set
        {
            if (value is { IsHeading: true } || !SetField(ref this.selectedRow, value))
                return;

            OnPropertyChanged(nameof(SelectedEntry));
            OnPropertyChanged(nameof(IsUserRecipe));
            StoreProblem = null;
            if (value?.Entry is { } entry)
                LoadEntry(entry);
        }
    }

    public RecipeEntry? SelectedEntry => SelectedRow?.Entry;

    /// <summary>The selected recipe is the user's own: it can be renamed and deleted.</summary>
    public bool IsUserRecipe => SelectedEntry is { IsUser: true };

    /// <summary>The selected recipe's name. Editable for the user's own recipes, and taking
    /// effect at <see cref="Rename"/>.</summary>
    public string Name
    {
        get => this.name;
        set => SetField(ref this.name, value);
    }

    /// <summary>One sentence on what the recipe is for, empty without one. Saved with the settings,
    /// but no part of what the recipe does, so the preview does not follow it.</summary>
    public string Description
    {
        get => this.description;
        set
        {
            if (SetField(ref this.description, value ?? ""))
                OnPropertyChanged(nameof(IsModified));
        }
    }

    /// <summary>What kind of recipe this is. Chosen first, as it decides which settings show; only a
    /// list has a <see cref="Reverse"/>, so choosing another kind turns that off.</summary>
    public RecipeAction Action
    {
        get => this.action;
        set
        {
            if (value != RecipeAction.MakeList)
                Reverse = false;

            SetSetting(ref this.action, value);
            foreach (string changed in ActionProperties)
                OnPropertyChanged(changed);

            ForgetExamples();
        }
    }

    private static readonly string[] ActionProperties =
        [nameof(MakesList), nameof(ReshapesLines), nameof(ReplacesInLines), nameof(UsesPattern), nameof(ActionSummary),
            nameof(PatternCaption), nameof(TemplateCaption), nameof(PatternExample)];

    public bool MakesList => Action == RecipeAction.MakeList;

    public bool ReshapesLines => Action == RecipeAction.ReshapeLines;

    public bool ReplacesInLines => Action == RecipeAction.ReplaceInLines;

    public bool UsesPattern => !MakesList;

    public string ActionSummary => Action switch
    {
        RecipeAction.ReshapeLines => "Rewrites each line from its parts.",
        RecipeAction.ReplaceInLines => "Changes a piece of text wherever it appears, and leaves the rest of the line.",
        _ => "Joins the lines into one list, or takes a list apart into lines.",
    };

    /// <summary>What a line, or the piece to replace, looks like, in display form.</summary>
    public string Pattern
    {
        get => this.pattern;
        set => SetSetting(ref this.pattern, value);
    }

    public string PatternCaption => ReplacesInLines ? "Find" : "Each line looks like";

    public string PatternExample => ReplacesInLines ? "e.g. password={secret}" : "e.g. '{key}' => {value}";

    public string TemplateCaption => ReplacesInLines ? "Replace with" : "Each line becomes";

    /// <summary>The section for working the pattern out from edited lines is unfolded.</summary>
    public bool IsExampleSectionOpen
    {
        get => this.isExampleSectionOpen;
        set
        {
            if (SetField(ref this.isExampleSectionOpen, value) && value && Examples.Count == 0)
                StartExamplesAgain();
        }
    }

    /// <summary>The lines the pattern is worked out from, each shown with what it should become.</summary>
    public ObservableCollection<RecipeExampleRow> Examples { get; } = [];

    /// <summary>What came of the last attempt, or what to do next.</summary>
    public string? ExampleNote
    {
        get => this.exampleNote;
        private set => SetField(ref this.exampleNote, value);
    }

    /// <summary>
    /// Adds a source line to <see cref="Examples"/>, starting from what the recipe makes of it now,
    /// so one that comes out wrong only needs correcting. It takes the place of a line that was
    /// picked and never edited, so clicking around the source does not pile them up.
    /// </summary>
    public void PickExampleLine(int line)
    {
        string[] lines = SourceText.Split('\n');
        if (!IsExampleSectionOpen || !UsesPattern || line < 1 || line > lines.Length || string.IsNullOrWhiteSpace(lines[line - 1]))
            return;

        foreach (var row in Examples)
        {
            if (row.Line == line)
                return;
        }

        for (int i = Examples.Count - 1; i >= 0; i--)
        {
            if (!Examples[i].IsEdited)
                Examples.RemoveAt(i);
        }

        string before = lines[line - 1].Trim(' ');
        Examples.Add(new RecipeExampleRow(line, before, Reshaped(before)));
        ExampleNote = null;
    }

    public void RemoveExample(RecipeExampleRow row)
    {
        Examples.Remove(row);
        ExampleNote = Examples.Count == 0 ? "Click a line in the source to use it as an example." : null;
    }

    /// <summary>Back to one unedited example: the first line with a word in it, as brackets on their
    /// own say nothing about the rest.</summary>
    public void StartExamplesAgain()
    {
        Examples.Clear();
        ExampleNote = null;
        string[] lines = SourceText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            foreach (char c in lines[i])
            {
                if (!char.IsLetterOrDigit(c))
                    continue;

                PickExampleLine(i + 1);
                return;
            }
        }
    }

    /// <summary>Fills in the pattern and template from <see cref="Examples"/>, or leaves them alone
    /// and says why not.</summary>
    public bool LearnFromExamples()
    {
        var given = new List<RecipeExample>();
        var lines = new List<int>();
        foreach (var row in Examples)
        {
            if (!row.IsEdited)
                continue;

            given.Add(new RecipeExample(row.Before, row.After));
            lines.Add(row.Line);
        }

        if (given.Count == 0)
        {
            ExampleNote = "Edit the line above into what you want it to become first.";
            return false;
        }

        if (ExampleLearner.TryLearn(CurrentRecipe, given, SourceText.Split('\n')) is not { } learned)
        {
            ExampleNote = given.Count == 1
                ? "Couldn’t work out a pattern from this line. Try another, or type the pattern below."
                : $"No single pattern fits lines {string.Join(", ", lines.GetRange(0, lines.Count - 1))} and {lines[^1]}. Correct one, or remove it.";
            return false;
        }

        Pattern = RecipeFieldText.ToDisplay(learned.Pattern);
        Template = RecipeFieldText.ToDisplay(learned.Template);
        ExampleNote = "Done. If another line comes out wrong, click it in the source to add it here and correct it.";
        return true;
    }

    private string Reshaped(string line)
    {
        var output = new ArrayBufferWriter<byte>();
        try
        {
            RecipeRunner.Run(CurrentRecipe with { DropUnmatchedLines = false }, TransformDirection.Forward,
                new MemoryByteSource(Encoding.UTF8.GetBytes(line)), output, CancellationToken.None);
        }
        catch (TransformException)
        {
            // Nothing usable in the boxes yet, which is when an example is wanted most.
            return line;
        }

        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    /// <summary>Examples of one recipe, or one kind of recipe, are not examples of another.</summary>
    private void ForgetExamples()
    {
        Examples.Clear();
        ExampleNote = null;
        if (IsExampleSectionOpen)
            StartExamplesAgain();
    }

    public bool IgnoreCase
    {
        get => this.ignoreCase;
        set => SetSetting(ref this.ignoreCase, value);
    }

    public bool DropUnmatchedLines
    {
        get => this.dropUnmatchedLines;
        set => SetSetting(ref this.dropUnmatchedLines, value);
    }

    public string Template
    {
        get => this.template;
        set => SetSetting(ref this.template, value);
    }

    /// <summary>Index into <see cref="EscapeChoices"/>.</summary>
    public int EscapeIndex
    {
        get => this.escapeIndex;
        set
        {
            if (value >= 0 && value < EscapeChoices.Count)
                SetSetting(ref this.escapeIndex, value);
        }
    }

    /// <summary>In display form (see <see cref="RecipeFieldText"/>), as are
    /// <see cref="Template"/>, <see cref="Open"/> and <see cref="Close"/>.</summary>
    public string Separator
    {
        get => this.separator;
        set => SetSetting(ref this.separator, value);
    }

    public string Open
    {
        get => this.open;
        set => SetSetting(ref this.open, value);
    }

    public string Close
    {
        get => this.close;
        set => SetSetting(ref this.close, value);
    }

    public bool TrimLines
    {
        get => this.trimLines;
        set => SetSetting(ref this.trimLines, value);
    }

    public bool SkipBlankLines
    {
        get => this.skipBlankLines;
        set => SetSetting(ref this.skipBlankLines, value);
    }

    /// <summary>Take a list apart instead of making one. Not part of the recipe: the same recipe
    /// is offered both ways.</summary>
    public bool Reverse
    {
        get => this.reverse;
        set
        {
            if (!SetField(ref this.reverse, value))
                return;

            OnPropertyChanged(nameof(IsForward));
            OnPropertyChanged(nameof(ApplyLabel));
            RefreshPreview();
        }
    }

    /// <summary>The other half of the direction switch, so each of its buttons binds one way.</summary>
    public bool IsForward
    {
        get => !Reverse;
        set => Reverse = !value;
    }

    public TransformDirection Direction => Reverse ? TransformDirection.Reverse : TransformDirection.Forward;

    public string ApplyLabel => Reverse ? "Take apart" : "Apply";

    /// <summary>The recipe as the fields now describe it.</summary>
    public Recipe CurrentRecipe => new()
    {
        Description = DescriptionToSave,
        Pattern = RecipeFieldText.FromDisplay(Pattern),
        Action = Action,
        IgnoreCase = IgnoreCase,
        DropUnmatchedLines = DropUnmatchedLines,
        Template = RecipeFieldText.FromDisplay(Template),
        Escape = (TextEscape)EscapeIndex,
        Separator = RecipeFieldText.FromDisplay(Separator),
        Open = RecipeFieldText.FromDisplay(Open),
        Close = RecipeFieldText.FromDisplay(Close),
        TrimLines = TrimLines,
        SkipBlankLines = SkipBlankLines,
    };

    /// <summary>As the file has it until it is edited, so one written by hand with stray spaces does
    /// not open as modified.</summary>
    private string? DescriptionToSave =>
        Description == (this.loaded.Description ?? "") ? this.loaded.Description
        : string.IsNullOrWhiteSpace(Description) ? null
        : Description.Trim();

    /// <summary>The fields differ from the recipe as it was loaded or last saved.</summary>
    public bool IsModified => CurrentRecipe != this.loaded;

    /// <summary>The start of the document as it is, shown above the result to write the recipe
    /// against.</summary>
    public string SourceText { get; }

    public string SourceLineNumbers { get; }

    /// <summary>A dot on each line of <see cref="SourceText"/> that does not look like the pattern,
    /// and nothing on the others, for the column beside it.</summary>
    public string SourceMarks
    {
        get => this.sourceMarks;
        private set => SetField(ref this.sourceMarks, value);
    }

    /// <summary><see cref="SourceText"/> split where matching lines meet ones that don't, so the
    /// latter can be drawn fainter.</summary>
    public IReadOnlyList<SourceSpan> SourceSpans
    {
        get => this.sourceSpans;
        private set => SetField(ref this.sourceSpans, value);
    }

    public string PreviewText
    {
        get => this.previewText;
        private set => SetField(ref this.previewText, value);
    }

    /// <summary>"1\n2\n…", one per line of <see cref="PreviewText"/>, for the gutter beside it.</summary>
    public string PreviewLineNumbers
    {
        get => this.previewLineNumbers;
        private set => SetField(ref this.previewLineNumbers, value);
    }

    /// <summary>How many of the preview's lines do not look like <see cref="Pattern"/>, and what
    /// happens to them; null when they all do.</summary>
    public string? PreviewUnmatched
    {
        get => this.previewUnmatched;
        private set => SetField(ref this.previewUnmatched, value);
    }

    /// <summary>Why there is no preview: the input does not fit the recipe. Applying would fail
    /// the same way.</summary>
    public string? PreviewProblem
    {
        get => this.previewProblem;
        private set => SetField(ref this.previewProblem, value);
    }

    public string PreviewCaption => this.previewIsPartial
        ? $"first {this.previewInputLines:N0} lines"
        : "whole document";

    /// <summary>Why the last save, rename or delete did not happen.</summary>
    public string? StoreProblem
    {
        get => this.storeProblem;
        private set => SetField(ref this.storeProblem, value);
    }

    /// <summary>Saves the fields over the selected recipe - as the user's own when it is a
    /// preset.</summary>
    public bool SaveChanges()
    {
        if (SelectedEntry is not { } entry)
            return false;

        return TrySave(entry.DisplayName, CurrentRecipe) is not null;
    }

    /// <summary>Puts the fields back to the selected recipe as saved.</summary>
    public void Revert()
    {
        if (SelectedEntry is { } entry)
            LoadEntry(entry);
    }

    /// <summary>Adds a recipe of the user's from the current fields, under a name not yet
    /// taken, and selects it - ready to be renamed.</summary>
    public bool CreateFromCurrent()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in this.store.Enumerate())
            taken.Add(entry.DisplayName);

        string candidate = NewRecipeName;
        for (int n = 2; taken.Contains(candidate); n++)
            candidate = $"{NewRecipeName} {n}";

        return TrySave(candidate, CurrentRecipe with { Description = null }) is not null;
    }

    /// <summary>
    /// Renames the selected user recipe to <see cref="Name"/>, carrying the fields as they are.
    /// Rebuilds <see cref="Rows"/>, so a caller reacting to focus leaving the name box must
    /// defer this past the input that moved it (see CLAUDE.md) - a click on the list would
    /// otherwise land on rows this has just replaced.
    /// </summary>
    public bool Rename()
    {
        if (SelectedEntry is not { IsUser: true } entry)
            return false;

        string wanted = Name.Trim();
        if (string.Equals(wanted, entry.DisplayName, StringComparison.Ordinal))
            return true;

        if (wanted.Length == 0)
        {
            Name = entry.DisplayName;
            return false;
        }

        foreach (var existing in this.store.Enumerate())
        {
            if (existing.IsUser && !existing.Equals(entry)
                && string.Equals(existing.DisplayName, wanted, StringComparison.OrdinalIgnoreCase))
            {
                StoreProblem = $"You already have a recipe called “{existing.DisplayName}”.";
                Name = entry.DisplayName;
                return false;
            }
        }

        var draft = CurrentRecipe;
        bool modified = IsModified;
        if (TrySave(wanted, this.loaded, select: false) is not { } renamed)
        {
            Name = entry.DisplayName;
            return false;
        }

        try
        {
            this.store.Delete(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StoreProblem = $"Saved as “{renamed.DisplayName}”, but the old one could not be removed: {ex.Message}";
        }

        Reload(renamed);
        if (modified)
            LoadDraft(draft);

        return true;
    }

    /// <summary>Deletes the selected user recipe - bringing back a preset it stood in for - and
    /// selects the first remaining recipe.</summary>
    public void Delete()
    {
        if (SelectedEntry is not { IsUser: true } entry)
            return;

        try
        {
            this.store.Delete(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StoreProblem = $"Could not delete: {ex.Message}";
            return;
        }

        Reload(null);
    }

    private RecipeEntry? TrySave(string displayName, Recipe recipe, bool select = true)
    {
        RecipeEntry saved;
        try
        {
            saved = this.store.Save(displayName, recipe);
        }
        catch (ArgumentException)
        {
            StoreProblem = "A recipe needs a name.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StoreProblem = $"Could not save: {ex.Message}";
            return null;
        }

        if (select)
            Reload(saved);

        return saved;
    }

    /// <summary>Re-lists the store and selects <paramref name="select"/> (matched by name and
    /// owner, since a save may have shadowed a preset), or the first recipe.</summary>
    private void Reload(RecipeEntry? select)
    {
        var presets = new List<RecipeEntry>();
        var mine = new List<RecipeEntry>();
        foreach (var entry in this.store.Enumerate())
            (entry.IsUser ? mine : presets).Add(entry);

        Rows.Clear();
        AddSection("Presets", presets);
        AddSection("Yours", mine);

        RecipeListRow? match = null, first = null;
        foreach (var row in Rows)
        {
            if (row.Entry is not { } entry)
                continue;

            first ??= row;
            if (select is { } wanted && entry.IsUser == wanted.IsUser
                && string.Equals(entry.DisplayName, wanted.DisplayName, StringComparison.OrdinalIgnoreCase))
                match = row;
        }

        this.selectedRow = null;
        SelectedRow = match ?? first;
    }

    private void AddSection(string heading, List<RecipeEntry> entries)
    {
        if (entries.Count == 0)
            return;

        Rows.Add(new RecipeListRow(heading, null));
        foreach (var entry in entries)
            Rows.Add(new RecipeListRow(entry.DisplayName, entry));
    }

    private void LoadEntry(RecipeEntry entry)
    {
        Name = entry.DisplayName;
        if (this.store.Load(entry) is { } recipe)
        {
            Load(recipe);
        }
        else
        {
            Load(new Recipe());
            PreviewProblem = $"“{entry.DisplayName}” could not be read.";
        }
    }

    private void Load(Recipe recipe)
    {
        this.loaded = recipe;
        LoadDraft(recipe);
        ForgetExamples();
    }

    /// <summary>Puts <paramref name="recipe"/> in the fields without making it the saved state.</summary>
    private void LoadDraft(Recipe recipe)
    {
        if (!recipe.IsReversible)
            Reverse = false;

        this.description = recipe.Description ?? "";
        this.pattern = RecipeFieldText.ToDisplay(recipe.Pattern);
        this.action = recipe.Action;
        this.ignoreCase = recipe.IgnoreCase;
        this.dropUnmatchedLines = recipe.DropUnmatchedLines;
        this.template = RecipeFieldText.ToDisplay(recipe.Template);
        this.escapeIndex = (int)recipe.Escape;
        this.separator = RecipeFieldText.ToDisplay(recipe.Separator);
        this.open = RecipeFieldText.ToDisplay(recipe.Open);
        this.close = RecipeFieldText.ToDisplay(recipe.Close);
        this.trimLines = recipe.TrimLines;
        this.skipBlankLines = recipe.SkipBlankLines;

        foreach (string changed in new[] { nameof(Action), nameof(Pattern), nameof(IgnoreCase), nameof(DropUnmatchedLines), nameof(Template), nameof(EscapeIndex), nameof(Separator), nameof(Open),
                     nameof(Close), nameof(TrimLines), nameof(SkipBlankLines), nameof(Description), nameof(IsModified) })
            OnPropertyChanged(changed);

        foreach (string changed in ActionProperties)
            OnPropertyChanged(changed);

        RefreshPreview();
    }

    private void SetSetting<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? changed = null)
    {
        if (!SetField(ref field, value, changed))
            return;

        OnPropertyChanged(nameof(IsModified));
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        var output = new ArrayBufferWriter<byte>();
        var unmatched = new List<int>();
        try
        {
            RecipeRunner.Run(CurrentRecipe, Direction, new MemoryByteSource(this.previewInput), output, CancellationToken.None, unmatched);
        }
        catch (TransformException ex)
        {
            PreviewProblem = ex.Message;
            PreviewUnmatched = null;
            ShowUnmatched([]);
            PreviewText = "";
            PreviewLineNumbers = "";
            return;
        }

        PreviewProblem = null;
        ShowUnmatched(unmatched);
        PreviewUnmatched = unmatched.Count == 0
            ? null
            : $"{unmatched.Count:N0} {(unmatched.Count == 1 ? "line doesn’t" : "lines don’t")} match, {(DropUnmatchedLines ? "dropped" : "left as is")}";
        string text = ShownLines(output.WrittenSpan);
        PreviewText = text.Length > PreviewOutputChars ? text[..PreviewOutputChars] + "\n…" : text;
        PreviewLineNumbers = LineNumbers(PreviewText);
    }

    /// <summary>The text with a break only where the runner ends a line, at <c>\n</c>. A text block
    /// also breaks at the characters replaced here, which would put the line numbers and dots beside
    /// the wrong lines from there down.</summary>
    private static string ShownLines(ReadOnlySpan<byte> utf8)
    {
        var shown = new StringBuilder(Encoding.UTF8.GetString(utf8)).Replace("\r\n", "\n");
        foreach (char alsoBreaks in "\r\v\f\u0085\u2028\u2029")
            shown.Replace(alsoBreaks, ' ');

        return shown.ToString();
    }

    private void ShowUnmatched(List<int> lines)
    {
        // The same lines as before leave the text alone, which keeps what is selected in it.
        string marks = Marks(lines);
        if (marks == SourceMarks)
            return;

        SourceMarks = marks;
        SourceSpans = Spans(SourceText, lines);
    }

    private static List<SourceSpan> Spans(string text, List<int> unmatchedLines)
    {
        var spans = new List<SourceSpan>();
        int spanStart = 0, lineStart = 0, next = 0;
        bool spanUnmatched = false;
        for (int line = 1; lineStart < text.Length; line++)
        {
            bool unmatched = next < unmatchedLines.Count && unmatchedLines[next] == line;
            if (unmatched)
                next++;

            if (unmatched != spanUnmatched)
            {
                if (lineStart > spanStart)
                    spans.Add(new SourceSpan(text[spanStart..lineStart], spanUnmatched));

                spanStart = lineStart;
                spanUnmatched = unmatched;
            }

            int newline = text.IndexOf('\n', lineStart);
            lineStart = newline < 0 ? text.Length : newline + 1;
        }

        if (spanStart < text.Length)
            spans.Add(new SourceSpan(text[spanStart..], spanUnmatched));

        return spans;
    }

    private static string Marks(List<int> lines)
    {
        var marks = new StringBuilder();
        int at = 1;
        foreach (int line in lines)
        {
            marks.Append('\n', line - at).Append('●');
            at = line;
        }

        return marks.ToString();
    }

    private static string LineNumbers(string text)
    {
        if (text.Length == 0)
            return "";

        int lines = 1;
        foreach (char c in text)
        {
            if (c == '\n')
                lines++;
        }

        // A final newline ends the last line rather than starting another.
        if (text[^1] == '\n')
            lines--;

        var numbers = new StringBuilder(lines * 4);
        for (int i = 1; i <= lines; i++)
            numbers.Append(i).Append(i < lines ? "\n" : "");

        return numbers.ToString();
    }

    /// <summary>The start of the document, cut after <see cref="PreviewLines"/> lines or
    /// <see cref="PreviewInputBytes"/> bytes, whichever comes first.</summary>
    private static (byte[] Input, int Lines, bool Partial) ReadPreviewInput(IByteSource document)
    {
        var buffer = new byte[(int)Math.Min(PreviewInputBytes, document.AvailableLength)];
        int read = document.CopyTo(0, buffer);

        int lines = 0;
        int end = read;
        for (int i = 0; i < read; i++)
        {
            if (buffer[i] == (byte)'\n' && ++lines == PreviewLines)
            {
                end = i + 1;
                break;
            }
        }

        // A last line without its newline - the document's end, or the byte cap - counts too.
        if (end > 0 && buffer[end - 1] != (byte)'\n')
            lines++;

        return (buffer[..end], lines, end < document.AvailableLength);
    }
}
