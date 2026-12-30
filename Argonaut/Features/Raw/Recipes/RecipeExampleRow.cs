using Argonaut.Ui.ViewModels;

namespace Argonaut.Features.Raw.Recipes;

/// <summary>One source line and what the user wants it to become, to work a pattern out from.</summary>
public sealed class RecipeExampleRow(int line, string before, string startsAs) : ObservableObject
{
    private readonly string unedited = startsAs;
    private string after = startsAs;

    /// <summary>1-based, as the source shows it.</summary>
    public int Line { get; } = line;

    public string Caption { get; } = $"Line {line:N0}";

    public string Before { get; } = before;

    public string After
    {
        get => this.after;
        set => SetField(ref this.after, value ?? "");
    }

    /// <summary>The user has said what this line becomes. Until then the row is only a line that was
    /// clicked, and says nothing about the pattern.</summary>
    public bool IsEdited => After != this.unedited;
}
