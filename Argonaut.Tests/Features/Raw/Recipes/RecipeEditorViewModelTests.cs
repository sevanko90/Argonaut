using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Transforms;
using Argonaut.Features.Raw.Recipes;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Features.Raw.Recipes;

public class RecipeEditorViewModelTests
{
    private static readonly Recipe SqlInList = new()
    {
        Description = "Quotes each line.",
        Template = "'{line}'",
        Escape = TextEscape.Sql,
        Separator = ",\n",
        Open = "(",
        Close = ")",
    };

    private static readonly Recipe CommaList = new() { Separator = ", " };

    private static InMemoryRecipeStore Store() => new(("SQL IN list", SqlInList), ("Comma-separated list", CommaList));

    private static RecipeEditorViewModel Editor(string document, InMemoryRecipeStore? store = null) =>
        new(store ?? Store(), new MemoryByteSource(Encoding.UTF8.GetBytes(document)));

    private static RecipeListRow Row(RecipeEditorViewModel editor, string name, bool isUser = false) =>
        editor.Rows.Single(r => r.Entry is { } e && e.DisplayName == name && e.IsUser == isUser);

    private static string[] Listed(RecipeEditorViewModel editor) => editor.Rows.Select(r => r.Text).ToArray();

    [Fact]
    public void Lists_PresetsThenYours_UnderHeadings_AndOpensOnTheFirstRecipe()
    {
        var store = Store();
        store.Save("Pipes", new Recipe { Separator = "|" });

        var editor = Editor("a\nb\n", store);

        Assert.Equal(["Presets", "Comma-separated list", "SQL IN list", "Yours", "Pipes"], Listed(editor));
        Assert.Equal("Comma-separated list", editor.Name);
    }

    [Fact]
    public void WithNoRecipesOfYourOwn_ThereIsNoYoursHeading()
    {
        Assert.DoesNotContain("Yours", Listed(Editor("a")));
    }

    [Fact]
    public void AHeading_CannotBeSelected()
    {
        var editor = Editor("a");
        var before = editor.SelectedRow;

        editor.SelectedRow = editor.Rows.First(r => r.IsHeading);

        Assert.Same(before, editor.SelectedRow);
    }

    [Fact]
    public void Selecting_LoadsTheSettingsInDisplayForm_AndPreviewsThem()
    {
        var editor = Editor("a\nb\n");

        editor.SelectedRow = Row(editor, "SQL IN list");

        Assert.Equal("'{line}'", editor.Template);
        Assert.Equal(@",\n", editor.Separator);
        Assert.Equal((int)TextEscape.Sql, editor.EscapeIndex);
        Assert.Equal("Quotes each line.", editor.Description);
        Assert.Equal("('a',\n'b')", editor.PreviewText);
        Assert.Equal("1\n2", editor.PreviewLineNumbers);
        Assert.False(editor.IsModified);
        Assert.False(editor.IsUserRecipe);
    }

    [Fact]
    public void Preview_FollowsEveryChange()
    {
        var editor = Editor("a\nb\n");
        Assert.Equal("a, b", editor.PreviewText);

        editor.Separator = @"\n";

        Assert.Equal("a\nb", editor.PreviewText);
        Assert.True(editor.IsModified);
        Assert.Equal("\n", editor.CurrentRecipe.Separator);
    }

    [Fact]
    public void TheDirectionSwitch_PreviewsTakingTheListApart_AndRelabelsApply()
    {
        var editor = Editor("x, y, z");

        editor.IsForward = false;

        Assert.True(editor.Reverse);
        Assert.Equal("x\ny\nz", editor.PreviewText);
        Assert.Equal("Take apart", editor.ApplyLabel);
        Assert.Equal(TransformDirection.Reverse, editor.Direction);
        Assert.False(editor.IsModified);
    }

    [Fact]
    public void APattern_ReshapesThePreview_CountsWhatDoesNotMatch_AndTurnsReverseOff()
    {
        var editor = Editor("[\n'a' => 1,\n'b' => 2\n];\n");
        editor.Reverse = true;
        Assert.True(editor.MakesList);

        editor.Action = RecipeAction.ReshapeLines;
        Assert.Contains("needs at least one marker", editor.PreviewProblem);

        editor.Pattern = "'{key}' => {value}";

        Assert.False(editor.Reverse);
        editor.Template = "{key}";
        Assert.Equal("[\na\nb\n];\n", editor.PreviewText);
        Assert.Equal("2 lines don’t match, left as is", editor.PreviewUnmatched);

        editor.DropUnmatchedLines = true;
        Assert.Equal("a\nb\n", editor.PreviewText);
        Assert.Equal("2 lines don’t match, dropped", editor.PreviewUnmatched);
        Assert.Equal("'{key}' => {value}", editor.CurrentRecipe.Pattern);
        Assert.True(editor.CurrentRecipe.DropUnmatchedLines);
    }

    [Fact]
    public void ReplacingInLines_ChangesOnlyThePiece_AndTheCaptions()
    {
        var editor = Editor("  id=7,Password=abc,user=bob\n");
        editor.Action = RecipeAction.ReshapeLines;
        editor.TrimLines = false;
        editor.Pattern = "password={secret}";
        editor.Template = "password=redacted";
        Assert.Equal("Each line looks like", editor.PatternCaption);

        editor.Action = RecipeAction.ReplaceInLines;
        editor.IgnoreCase = true;

        Assert.Equal("  id=7,password=redacted,user=bob\n", editor.PreviewText);
        Assert.Equal("Find", editor.PatternCaption);
        Assert.Equal("Replace with", editor.TemplateCaption);
        Assert.True(editor.CurrentRecipe is { Action: RecipeAction.ReplaceInLines, IgnoreCase: true });
    }

    [Fact]
    public void ChoosingAPatternRecipe_WhileReversed_GoesForward()
    {
        var store = Store();
        store.Save("Keys", new Recipe { Action = RecipeAction.ReshapeLines, Pattern = "{k}={v}", Template = "{k}" });
        var editor = Editor("a=1\nb=2\n", store);
        editor.Reverse = true;

        editor.SelectedRow = Row(editor, "Keys", isUser: true);

        Assert.False(editor.Reverse);
        Assert.True(editor.ReshapesLines);
        Assert.False(editor.IsModified);
        Assert.Equal("a\nb\n", editor.PreviewText);
        Assert.Null(editor.PreviewUnmatched);
    }

    [Fact]
    public void AnInputTheRecipeCannotRead_IsAProblem_NotAPreview()
    {
        var editor = Editor("plain\n");
        editor.SelectedRow = Row(editor, "SQL IN list");

        editor.Reverse = true;

        Assert.StartsWith("Line 1:", editor.PreviewProblem);
        Assert.Equal("", editor.PreviewText);
    }

    [Fact]
    public void Preview_ReadsOnlyTheStartOfALongDocument()
    {
        string document = string.Concat(Enumerable.Range(0, 2 * RecipeEditorViewModel.PreviewLines).Select(i => $"line{i}\n"));

        var editor = Editor(document);

        Assert.Equal($"first {RecipeEditorViewModel.PreviewLines} lines", editor.PreviewCaption);
        Assert.EndsWith($"line{RecipeEditorViewModel.PreviewLines - 1}", editor.PreviewText);
    }

    [Fact]
    public void TheSource_StaysAsItIs_WithADotOnEachLineThatDoesNotMatch()
    {
        var editor = Editor("[\r\n'a' => 1,\r\n\r\n'b' => 2\r\n];\r\n");
        Assert.Equal("", editor.SourceMarks);

        editor.Action = RecipeAction.ReshapeLines;
        editor.Template = "{key}";
        editor.Pattern = "'{key}' => {value}";

        Assert.Equal("[\n'a' => 1,\n\n'b' => 2\n];\n", editor.SourceText);
        Assert.Equal("1\n2\n3\n4\n5", editor.SourceLineNumbers);
        Assert.Equal("●\n\n\n\n●", editor.SourceMarks);
        Assert.Equal([new("[\n", true), new("'a' => 1,\n\n'b' => 2\n", false), new("];\n", true)], editor.SourceSpans);

        editor.Pattern = "{key";
        Assert.NotNull(editor.PreviewProblem);
        Assert.Equal("", editor.SourceMarks);
        Assert.Equal([new(editor.SourceText, false)], editor.SourceSpans);
    }

    [Theory]
    [InlineData('\r')]
    [InlineData('\v')]
    [InlineData('\f')]
    [InlineData('\u0085')]
    [InlineData('\u2028')]
    [InlineData('\u2029')]
    public void ABreakInsideALine_IsNotShownAsOne_SoTheNumbersAndDotsStayBesideTheirLines(char alsoBreaks)
    {
        var editor = Editor($"a=1{alsoBreaks}2\nplain\n");
        editor.Action = RecipeAction.ReshapeLines;
        editor.Pattern = "{k}={v}";

        Assert.Equal("a=1 2\nplain\n", editor.SourceText);
        Assert.Equal("a=1 2\nplain\n", editor.PreviewText);
        Assert.Equal("\n●", editor.SourceMarks);
    }

    private static RecipeEditorViewModel EditorWithExamples(string document)
    {
        var editor = Editor(document);
        editor.Action = RecipeAction.ReshapeLines;
        editor.IsExampleSectionOpen = true;
        return editor;
    }

    private static int[] ExampleLines(RecipeEditorViewModel editor) => editor.Examples.Select(e => e.Line).ToArray();

    [Fact]
    public void AnEditedLine_FillsInThePattern()
    {
        var editor = EditorWithExamples("[\n  'name' => 'Full name',\n  'age' => 12,\n];\n");
        var example = Assert.Single(editor.Examples);
        Assert.Equal((2, "'name' => 'Full name',"), (example.Line, example.Before));

        Assert.False(editor.LearnFromExamples());
        Assert.Equal("", editor.Pattern);

        example.After = "name";
        Assert.True(editor.LearnFromExamples());

        Assert.Equal(("'{part}' => {rest}", "{part}"), (editor.Pattern, editor.Template));
        Assert.Equal("[\nname\nage\n];\n", editor.PreviewText);
    }

    [Fact]
    public void ClickingAround_KeepsOnlyTheLinesThatWereEdited()
    {
        var editor = EditorWithExamples("a=1\nb=2\nc=3\n");
        editor.PickExampleLine(2);
        Assert.Equal([2], ExampleLines(editor));

        editor.Examples[0].After = "b";
        editor.PickExampleLine(1);
        editor.PickExampleLine(3);
        Assert.Equal([2, 3], ExampleLines(editor));

        editor.PickExampleLine(2);
        Assert.Equal([2, 3], ExampleLines(editor));
        Assert.Equal("b", editor.Examples[0].After);
    }

    [Fact]
    public void AnotherLine_StartsFromItsResult_AndHasToComeOutRightToo()
    {
        var editor = EditorWithExamples("- [One](https://a.b/c)\n- [Two, too](https://d.e)\n");
        editor.Examples[0].After = "<a href=\"https://a.b/c\">One</a>";
        Assert.True(editor.LearnFromExamples());

        editor.PickExampleLine(2);
        Assert.Equal(editor.PreviewText.Split('\n')[1], editor.Examples[1].After);
        editor.Examples[1].After = "<a href=\"https://d.e\">Two, too</a>";
        Assert.True(editor.LearnFromExamples());

        Assert.Equal("<a href=\"https://a.b/c\">One</a>\n<a href=\"https://d.e\">Two, too</a>\n", editor.PreviewText);
    }

    [Fact]
    public void ExamplesThatDisagree_AreNamed_AndRemovingOneSettlesIt()
    {
        var editor = EditorWithExamples("a=1\nb=2\n");
        editor.Pattern = "{mine}";
        editor.Template = "{mine}";
        editor.Examples[0].After = "a";
        editor.PickExampleLine(2);
        editor.Examples[1].After = "2";

        Assert.False(editor.LearnFromExamples());
        Assert.Contains("lines 1 and 2", editor.ExampleNote);
        Assert.Equal("{mine}", editor.Pattern);

        editor.RemoveExample(editor.Examples[1]);
        Assert.Null(editor.ExampleNote);
        Assert.True(editor.LearnFromExamples());
        Assert.Equal("a\nb\n", editor.PreviewText);
    }

    [Fact]
    public void StartingAgain_LeavesOneUneditedLine()
    {
        var editor = EditorWithExamples("a=1\nb=2\n");
        editor.Examples[0].After = "a";
        editor.PickExampleLine(2);

        editor.StartExamplesAgain();

        Assert.False(Assert.Single(editor.Examples).IsEdited);
    }

    [Fact]
    public void ChangingTheKindOrTheRecipe_ForgetsTheExamples()
    {
        var editor = EditorWithExamples("a=1\nb=2\n");
        editor.Examples[0].After = "a";
        Assert.True(editor.LearnFromExamples());

        editor.Action = RecipeAction.ReplaceInLines;
        Assert.Null(editor.ExampleNote);
        editor.Examples[0].After = "a=x";
        Assert.True(editor.LearnFromExamples());
        Assert.Equal("a=x\nb=2\n", editor.PreviewText);

        editor.SelectedRow = Row(editor, "SQL IN list");
        Assert.Empty(editor.Examples);
    }

    [Fact]
    public void ADescription_IsEditedAndSavedWithTheRecipe()
    {
        var store = Store();
        store.Save("Pipes", new Recipe { Separator = "|" });
        var editor = Editor("a\nb\n", store);
        editor.SelectedRow = Row(editor, "Pipes", isUser: true);
        Assert.Equal("", editor.Description);
        Assert.False(editor.IsModified);

        editor.Description = " Joins with pipes. ";
        Assert.True(editor.IsModified);

        Assert.True(editor.SaveChanges());
        Assert.False(editor.IsModified);
        Assert.Equal("Joins with pipes.", editor.Description);
        Assert.Equal("Joins with pipes.", store.Load(editor.SelectedEntry!.Value)!.Description);

        editor.Description = "Something else";
        editor.Revert();
        Assert.Equal("Joins with pipes.", editor.Description);

        editor.Description = " ";
        Assert.True(editor.SaveChanges());
        Assert.Null(store.Load(editor.SelectedEntry!.Value)!.Description);
    }

    [Fact]
    public void RenamingWithAnUnsavedDescription_KeepsIt()
    {
        var store = Store();
        store.Save("Pipes", new Recipe { Separator = "|" });
        var editor = Editor("a", store);
        editor.SelectedRow = Row(editor, "Pipes", isUser: true);

        editor.Description = "Joins with pipes.";
        editor.Name = "Bars";
        Assert.True(editor.Rename());

        Assert.Equal("Joins with pipes.", editor.Description);
        Assert.True(editor.IsModified);
    }

    [Fact]
    public void AShortDocument_IsPreviewedWhole()
    {
        Assert.Equal("whole document", Editor("a\nb").PreviewCaption);
    }

    [Fact]
    public void Revert_PutsTheSavedSettingsBack()
    {
        var editor = Editor("a\nb\n");
        editor.Separator = "|";

        editor.Revert();

        Assert.Equal(", ", editor.Separator);
        Assert.False(editor.IsModified);
    }

    [Fact]
    public void ChoosingAnotherRecipe_DropsTheDraft()
    {
        var editor = Editor("a\nb\n");
        editor.Separator = "|";

        editor.SelectedRow = Row(editor, "SQL IN list");
        editor.SelectedRow = Row(editor, "Comma-separated list");

        Assert.Equal(", ", editor.Separator);
    }

    [Fact]
    public void SavingAPresetsChanges_SavesYourOwn_WhichStandsInForThePreset()
    {
        var store = Store();
        var editor = Editor("a\nb\n", store);
        editor.Separator = "|";

        Assert.True(editor.SaveChanges());

        Assert.Equal(["Presets", "SQL IN list", "Yours", "Comma-separated list"], Listed(editor));
        Assert.True(editor.IsUserRecipe);
        Assert.False(editor.IsModified);
        Assert.Equal("|", store.Load(editor.SelectedEntry!.Value)!.Separator);
    }

    [Fact]
    public void DeletingYourOwn_BringsBackThePresetItStoodInFor()
    {
        var editor = Editor("a\nb\n");
        editor.Separator = "|";
        editor.SaveChanges();

        editor.Delete();

        Assert.Equal(["Presets", "Comma-separated list", "SQL IN list"], Listed(editor));
        Assert.Equal(", ", editor.Separator);
    }

    [Fact]
    public void CreateFromCurrent_AddsYourOwnUnderAFreeName_WithTheCurrentSettings()
    {
        var editor = Editor("a\nb\n");
        editor.Separator = "|";

        Assert.True(editor.CreateFromCurrent());
        Assert.True(editor.CreateFromCurrent());

        Assert.Equal(RecipeEditorViewModel.NewRecipeName + " 2", editor.Name);
        Assert.Contains(RecipeEditorViewModel.NewRecipeName, Listed(editor));
        Assert.True(editor.IsUserRecipe);
        Assert.Equal("|", editor.Separator);
        Assert.Equal("", editor.Description);
    }

    [Fact]
    public void Rename_MovesYourRecipe_KeepingAnUnsavedDraft()
    {
        var store = Store();
        var editor = Editor("a\nb\n", store);
        editor.CreateFromCurrent();
        editor.Separator = ";";

        editor.Name = "Semicolons";
        Assert.True(editor.Rename());

        Assert.Equal("Semicolons", editor.Name);
        Assert.DoesNotContain(RecipeEditorViewModel.NewRecipeName, Listed(editor));
        Assert.Equal(";", editor.Separator);
        Assert.True(editor.IsModified);
    }

    [Fact]
    public void Rename_ToAnotherOfYours_IsRefused()
    {
        var store = Store();
        store.Save("Pipes", new Recipe { Separator = "|" });
        var editor = Editor("a", store);
        editor.CreateFromCurrent();

        editor.Name = "pipes";

        Assert.False(editor.Rename());
        Assert.NotNull(editor.StoreProblem);
        Assert.Equal(RecipeEditorViewModel.NewRecipeName, editor.Name);
    }

    [Fact]
    public void APreset_CannotBeRenamedOrDeleted()
    {
        var editor = Editor("a");
        editor.Name = "Something else";

        Assert.False(editor.Rename());
        editor.Delete();

        Assert.Contains("Comma-separated list", Listed(editor));
    }
}
