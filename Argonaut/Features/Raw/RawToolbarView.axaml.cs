using System;
using System.Threading.Tasks;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Transforms;
using Argonaut.Features.Raw.Recipes;
using Argonaut.Ui.Notifications;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;

namespace Argonaut.Features.Raw;

public partial class RawToolbarView : UserControl
{
    /// <summary>The codecs by what they do to any text, not by a format: an escaped string is as
    /// often XML or a log payload as it is JSON.</summary>
    private static readonly (TextCodec Codec, string Name, string? Tip)[] Codecs =
    [
        (TextCodec.JsonString, "Escaped string",
            "Backslash escapes (\\\", \\\\, \\n, \\uXXXX) as a JSON string writes them - RFC 8259. Works on any text, such as XML or JSON from a log."),
        (TextCodec.Url, "URL", null),
        (TextCodec.Base64, "Base64", null),
        (TextCodec.Base64Url, "Base64 (URL-safe)", null),
    ];

    public RawToolbarView()
    {
        InitializeComponent();
    }

    /// <summary>The Transform menu last shown, for tests to look inside.</summary>
    internal MenuFlyout? TransformMenu { get; private set; }

    /// <summary>
    /// Builds the whole menu, then shows it - never filled in while opening, which left the real
    /// app's popup measured empty: a sliver with nothing in it.
    /// </summary>
    private void OnTransformClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RawToolbarViewModel { Transforms: { } transforms })
            return;

        TransformMenu = BuildTransformMenu(transforms);
        TransformMenu.ShowAt(TransformButton);
    }

    /// <summary>
    /// The Transform menu: the formatters, the encodings and the line-ending conversion, then the saved recipes (forward, with a submenu to run
    /// one in reverse), then the recipe dialog. Each item replaces the whole document as one
    /// undoable edit.
    /// </summary>
    private MenuFlyout BuildTransformMenu(RawTransformMenuViewModel transforms)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var items = menu.Items;

        if (transforms.ListFormatters() is { Count: > 0 } formatters)
        {
            var format = new MenuItem { Header = "Format" };
            foreach (var formatter in formatters)
                format.Items.Add(Item(formatter.DisplayName, () => transforms.FormatAsync(formatter)));

            items.Add(format);
            items.Add(new Separator());
        }

        items.Add(CodecMenu("Encode", transforms, TransformDirection.Forward));
        items.Add(CodecMenu("Decode", transforms, TransformDirection.Reverse));
        var eachLine = new MenuItem
        {
            Header = "Each line separately",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = transforms.EachLine,
        };
        eachLine.Click += (_, _) => transforms.EachLine = !transforms.EachLine;
        items.Add(eachLine);
        items.Add(LineEndingsMenu(transforms));

        if (!transforms.HasRecipes)
            return menu;

        items.Add(new Separator());
        var recipes = transforms.ListRecipes();
        var reverse = new MenuItem { Header = "Reverse a recipe" };
        foreach (var entry in recipes)
            items.Add(Item(entry.DisplayName, () => transforms.ApplyRecipeAsync(entry, TransformDirection.Forward)));

        foreach (var entry in transforms.ListReversibleRecipes())
            reverse.Items.Add(Item(entry.DisplayName, () => transforms.ApplyRecipeAsync(entry, TransformDirection.Reverse)));

        if (reverse.Items.Count > 0)
            items.Add(reverse);

        items.Add(new Separator());
        items.Add(Item("Edit recipes…", () => EditRecipesAsync(transforms)));
        return menu;
    }

    /// <summary>Line endings ▸ LF / CRLF, the one the next save writes checked. Converted as the
    /// document is saved, not in memory - so unlike the encodings it is not an edit to undo, and
    /// picking the input's own kind again cancels it.</summary>
    private static MenuItem LineEndingsMenu(RawTransformMenuViewModel transforms)
    {
        var menu = new MenuItem { Header = "Line endings" };
        foreach (var (style, name) in new[] { (LineEndingStyle.Lf, "LF"), (LineEndingStyle.CrLf, "CRLF") })
        {
            var item = new MenuItem
            {
                Header = name,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = transforms.SavedLineEnding == style,
            };
            item.Click += (_, _) => transforms.ConvertLineEndings(style);
            menu.Items.Add(item);
        }

        return menu;
    }

    private static MenuItem CodecMenu(string header, RawTransformMenuViewModel transforms, TransformDirection direction)
    {
        var menu = new MenuItem { Header = header };
        foreach (var (codec, name, tip) in Codecs)
        {
            var item = Item(name, () => transforms.ApplyCodecAsync(codec, direction));
            if (tip is not null)
                ToolTip.SetTip(item, tip);
            menu.Items.Add(item);
        }

        return menu;
    }

    private static MenuItem Item(string header, Func<Task> action)
    {
        var item = new MenuItem { Header = header };
        item.Click += async (_, _) =>
        {
            // Started from a click and not awaited by anyone, so a failure would otherwise vanish
            // with the task - and the menu would look like it had done nothing.
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                ToastService.Show($"{header} failed: {ex.Message}");
            }
        };
        return item;
    }

    private async Task<bool> EditRecipesAsync(RawTransformMenuViewModel transforms)
    {
        // The window this toolbar is in, or failing that the app's: by the time a menu item's
        // click runs, the menu that held it may have gone.
        var owner = TopLevel.GetTopLevel(this) as Window
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null)
        {
            ToastService.Show("The recipe window could not be opened: no window to open it over.");
            return false;
        }

        if (transforms.CreateEditor() is not { } editor)
        {
            ToastService.Show("Recipes are not available for this document.");
            return false;
        }

        return await RecipeEditorDialog.ShowAsync(owner, editor) && await transforms.ApplyFromEditorAsync(editor);
    }
}
