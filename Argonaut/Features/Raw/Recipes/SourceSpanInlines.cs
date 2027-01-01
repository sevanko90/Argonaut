using System.Collections.Generic;
using Avalonia.Controls.Documents;
using Avalonia.Data.Converters;

namespace Argonaut.Features.Raw.Recipes;

/// <summary>Whole lines of the recipe editor's source, all matching the pattern or all not.</summary>
public readonly record struct SourceSpan(string Text, bool IsUnmatched);

/// <summary>Draws <see cref="SourceSpan"/>s as one selectable text, the unmatched ones with the
/// <c>unmatched</c> class for the dialog's styles to dim.</summary>
public static class SourceSpanInlines
{
    public static readonly IValueConverter Converter =
        new FuncValueConverter<IReadOnlyList<SourceSpan>?, InlineCollection>(spans =>
        {
            var inlines = new InlineCollection();
            foreach (var span in spans ?? [])
            {
                var run = new Run(span.Text);
                if (span.IsUnmatched)
                    run.Classes.Add("unmatched");

                inlines.Add(run);
            }

            return inlines;
        });
}
