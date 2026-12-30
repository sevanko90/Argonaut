using System.Threading.Tasks;
using Argonaut.Engine.Transforms;
using Argonaut.Ui.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Argonaut.Features.Raw.Recipes;

/// <summary>
/// Edits, previews and saves recipes over a <see cref="RecipeEditorViewModel"/>. Closes with
/// true when the user chose to apply; applying is the caller's, so the document changes only
/// after the dialog has gone.
/// </summary>
public partial class RecipeEditorDialog : Window
{
    public RecipeEditorDialog()
    {
        InitializeComponent();

        // A text block handles the click itself, to select.
        SourceLines.AddHandler(PointerReleasedEvent, OnSourceClicked, handledEventsToo: true);
    }

    private RecipeEditorViewModel Editor => (RecipeEditorViewModel)DataContext!;

    private void OnToggleExamples(object? sender, RoutedEventArgs e) => Editor.IsExampleSectionOpen = !Editor.IsExampleSectionOpen;

    private void OnLearn(object? sender, RoutedEventArgs e) => Editor.LearnFromExamples();

    private void OnStartExamplesAgain(object? sender, RoutedEventArgs e) => Editor.StartExamplesAgain();

    private void OnRemoveExample(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecipeExampleRow row })
            Editor.RemoveExample(row);
    }

    /// <summary>Enter fills in the pattern rather than pressing Apply.</summary>
    private void OnExampleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        Editor.LearnFromExamples();
    }

    private void OnSourceClicked(object? sender, PointerReleasedEventArgs e)
    {
        // Dragging selects text to copy, and is not a choice of line.
        if (!Editor.IsExampleSectionOpen || e.InitialPressMouseButton != MouseButton.Left || SourceLines.SelectedText.Length > 0)
            return;

        Editor.PickExampleLine((int)(e.GetPosition(SourceLines).Y / SourceLines.LineHeight) + 1);
    }

    private void OnForward(object? sender, RoutedEventArgs e) => Editor.Reverse = false;

    private void OnReverse(object? sender, RoutedEventArgs e) => Editor.Reverse = true;

    private void OnMakeList(object? sender, RoutedEventArgs e) => Editor.Action = RecipeAction.MakeList;

    private void OnReshapeLines(object? sender, RoutedEventArgs e) => Editor.Action = RecipeAction.ReshapeLines;

    private void OnReplaceInLines(object? sender, RoutedEventArgs e) => Editor.Action = RecipeAction.ReplaceInLines;

    private void OnCreate(object? sender, RoutedEventArgs e)
    {
        if (Editor.CreateFromCurrent())
        {
            NameBox.Focus();
            NameBox.SelectAll();
        }
    }

    private void OnDelete(object? sender, RoutedEventArgs e) => Editor.Delete();

    private void OnSaveChanges(object? sender, RoutedEventArgs e) => Editor.SaveChanges();

    private void OnRevert(object? sender, RoutedEventArgs e) => Editor.Revert();

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnApply(object? sender, RoutedEventArgs e) => Close(true);

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        Editor.Rename();
    }

    /// <summary>Enter ends a sentence out of habit, and would otherwise press Apply: the dialog would
    /// close with the description unsaved.</summary>
    private void OnDescriptionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            e.Handled = true;
    }

    /// <summary>A rename rebuilds the list, and focus leaving the name box is often a click on
    /// that list - whose selection commit would then index into rows that have gone. So it waits
    /// for the click to finish (see CLAUDE.md, UiDeferral).</summary>
    private void OnNameLostFocus(object? sender, RoutedEventArgs e)
    {
        var editor = Editor;
        UiDeferral.AfterCurrentInput(() => editor.Rename());
    }

    /// <summary>Shows the dialog over <paramref name="owner"/>; true when the user chose to apply.</summary>
    public static Task<bool> ShowAsync(Window owner, RecipeEditorViewModel editor) =>
        new RecipeEditorDialog { DataContext = editor }.ShowDialog<bool>(owner);
}
