using Argonaut.Engine.Bytes;
using Argonaut.Features.Hex;
using Argonaut.Ui.Rows;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace Argonaut.Tests.Features.Hex;

/// <summary>
/// The hex surface over documents of any size: rows read only as they come on screen, the scroll
/// model exact even at billions of rows, and rows first reached while painting laid out inside
/// the frame without a visual change escaping the render pass. Harness rule
/// (docs/headless-test-dispatch-hole.md): the dispatch body returns true and the test returns the
/// dispatch task.
/// </summary>
public sealed class HexSurfaceTests
{
    /// <summary>A document of any length whose bytes are their offset's low byte, counting the
    /// rows it was asked for.</summary>
    private sealed class FakeDocument(long length) : IHexDocument
    {
        public long Length { get; set; } = length;

        public HashSet<long> RowsRead { get; } = [];

        public int ReadRow(long row, Span<byte> into)
        {
            long start = HexRows.StartOf(row);
            if (start >= Length)
                return 0;

            RowsRead.Add(row);
            int count = (int)Math.Min(HexRows.BytesPerRow, Length - start);
            for (int i = 0; i < count; i++)
                into[i] = (byte)(start + i);
            return count;
        }

        public HexCursor Cursor => field ??= new HexCursor(() => Length);

        public bool TryRead(ByteRange range, out byte[] bytes)
        {
            bytes = [];
            return false;
        }
    }

    private const int WindowHeight = 440;

    private static async Task PumpAsync()
    {
        await Task.Delay(30);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task With(FakeDocument document, Func<HexSurface, Window, Task> body)
    {
        var surface = new HexSurface { FontSize = 13 };
        var window = new Window { Width = 800, Height = WindowHeight, Content = surface };
        try
        {
            window.Show();
            await PumpAsync();
            window.UpdateLayout();
            surface.Document = document;
            window.CaptureRenderedFrame();
            await body(surface, window);
        }
        finally
        {
            window.Close();
        }
    }

    private static int ScreenRows => (int)(WindowHeight / RowSurface.RowHeight) + 1;

    [AvaloniaFact]
    public Task OnlyTheRowsOnScreen_AreRead() => With(new FakeDocument(10_000_000), (surface, _) =>
    {
        Assert.InRange(surface.CachedLayoutCount, 1, ScreenRows);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ScrollingThenPainting_LaysOutTheNewRowsInsideTheFrame_AndDropsTheOld() => With(new FakeDocument(10_000_000), (surface, window) =>
    {
        var document = (FakeDocument)surface.Document!;
        surface.ScrollToFraction(0.5);

        // No layout pass between: the rows newly on screen are first reached while painting.
        window.CaptureRenderedFrame();

        Assert.InRange(surface.CachedLayoutCount, 1, ScreenRows);
        Assert.Contains(surface.TopRow, document.RowsRead);
        Assert.InRange(surface.TopRow, HexRows.RowCount(document.Length) / 2 - 1, HexRows.RowCount(document.Length) / 2 + 1);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task FortyGigabytes_ScrollsExactlyToItsLastRow() => With(new FakeDocument(40L * 1024 * 1024 * 1024 + 5), (surface, window) =>
    {
        var document = (FakeDocument)surface.Document!;
        surface.ScrollToEnd();
        window.CaptureRenderedFrame();

        Assert.True(surface.ShowsEnd);
        Assert.Contains(HexRows.RowCount(document.Length) - 1, document.RowsRead);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task AGrowingDocument_CanBeScrolledIntoWhatArrived() => With(new FakeDocument(160), (surface, window) =>
    {
        var document = (FakeDocument)surface.Document!;
        Assert.Equal(1, surface.ViewportFraction);

        document.Length = 1_000_000;
        surface.ScrollToEnd();
        window.CaptureRenderedFrame();

        Assert.Contains(HexRows.RowCount(document.Length) - 1, document.RowsRead);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task EachByte_IsColouredByItsClass_InBothColumns() => With(new FakeDocument(0), (surface, _) =>
    {
        var muted = new SolidColorBrush(Colors.Gray);
        var text = new SolidColorBrush(Colors.White);
        var other = new SolidColorBrush(Colors.Orange);
        surface.GutterForeground = muted;
        surface.Foreground = text;
        surface.OtherByteForeground = other;
        surface.Document = new BytesDocument([0x00, (byte)'A', 0xFF, (byte)'B', 0x00]);

        var characters = surface.LaidOutCharacters(0);

        Assert.Same(muted, BrushAt(surface.LaidOutByte(0x00), 0));
        Assert.Same(text, BrushAt(surface.LaidOutByte((byte)'A'), 0));
        Assert.Same(other, BrushAt(surface.LaidOutByte(0xFF), 0));
        Assert.Equal("FF", surface.LaidOutByte(0xFF).TextLines[0].TextRuns.Single().Text.ToString());
        Assert.Same(muted, BrushAt(characters, 0));
        Assert.Same(text, BrushAt(characters, 1));
        Assert.Same(other, BrushAt(characters, 2));
        Assert.Same(muted, BrushAt(characters, 4));
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ZeroBytes_TakeTheirOwnFainterColour() => With(new FakeDocument(0), (surface, _) =>
    {
        var offsets = new SolidColorBrush(Colors.Gray);
        var zero = new SolidColorBrush(Colors.LightGray);
        surface.GutterForeground = offsets;
        surface.ZeroByteForeground = zero;
        surface.Document = new BytesDocument([0x00, (byte)'A']);

        Assert.Same(zero, BrushAt(surface.LaidOutByte(0x00), 0));
        Assert.Same(zero, BrushAt(surface.LaidOutCharacters(0), 0));
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task TheBytesUnderThePointer_IsTheSameInEitherPanel() => With(new FakeDocument(1000), (surface, _) =>
    {
        foreach (int column in new[] { 0, 7, 8, 15 })
        {
            surface.HoverAt(surface.CentreOfByte(column, inCharacters: false));
            Assert.Equal(column, surface.HoveredOffset);

            surface.HoverAt(surface.CentreOfByte(column, inCharacters: true));
            Assert.Equal(column, surface.HoveredOffset);
        }

        // The gutter and the header are no byte.
        surface.HoverAt(new Point(4, 60));
        Assert.Null(surface.HoveredOffset);
        surface.HoverAt(new Point(surface.CentreOfByte(3, inCharacters: false).X, 4));
        Assert.Null(surface.HoveredOffset);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task MovingToAnotherByte_IsReported_AndScrollingLetsItGo() => With(new FakeDocument(100_000), (surface, _) =>
    {
        var reported = new List<long?>();
        surface.HoveredOffsetChanged += (_, _) => reported.Add(surface.HoveredOffset);

        surface.HoverAt(surface.CentreOfByte(3, inCharacters: false));
        surface.HoverAt(surface.CentreOfByte(3, inCharacters: true));
        surface.ScrollByPixels(RowSurface.RowHeight * 10);

        Assert.Equal([3, null], reported);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ThePointerPastTheEnd_MarksNothing() => With(new FakeDocument(3), (surface, _) =>
    {
        surface.HoverAt(surface.CentreOfByte(2, inCharacters: false));
        Assert.Equal(2, surface.HoveredOffset);
        surface.HoverAt(surface.CentreOfByte(5, inCharacters: false));
        Assert.Null(surface.HoveredOffset);
        return Task.CompletedTask;
    });

    /// <summary>The brush the character at <paramref name="index"/> is drawn in.</summary>
    private static IBrush? BrushAt(TextLayout layout, int index)
    {
        int at = 0;
        foreach (var run in layout.TextLines[0].TextRuns)
        {
            if (index < at + run.Length)
                return run.Properties?.ForegroundBrush;
            at += run.Length;
        }

        return null;
    }

    private sealed class BytesDocument(byte[] bytes) : IHexDocument
    {
        public long Length => bytes.Length;

        public int ReadRow(long row, Span<byte> into)
        {
            long start = HexRows.StartOf(row);
            if (start >= bytes.Length)
                return 0;
            int count = (int)Math.Min(HexRows.BytesPerRow, bytes.Length - start);
            bytes.AsSpan((int)start, count).CopyTo(into);
            return count;
        }

        public HexCursor Cursor => field ??= new HexCursor(() => Length);

        public bool TryRead(ByteRange range, out byte[] selected)
        {
            selected = range.Length > 0 ? bytes[(int)range.Offset..(int)(range.Offset + range.Length)] : [];
            return selected.Length > 0;
        }
    }

    [AvaloniaFact]
    public Task AClick_PutsTheCaretOnTheByte_InEitherPanel_AndPicksThePanelTheKeysActIn() => With(new FakeDocument(1000), (surface, _) =>
    {
        surface.ClickAt(surface.CentreOfByte(9, inCharacters: true, screenRow: 2));
        Assert.Equal(HexCaret.At(41), surface.Document!.Cursor.Caret);
        Assert.True(surface.KeysInCharacters);

        surface.ClickAt(surface.CentreOfByte(3, inCharacters: false));
        Assert.Equal(HexCaret.At(3), surface.Document!.Cursor.Caret);
        Assert.False(surface.KeysInCharacters);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ADrag_SelectsBothEnds_EitherWay_AndAShiftClickExtends() => With(new FakeDocument(1000), (surface, _) =>
    {
        var cursor = surface.Document!.Cursor;
        surface.DragBetween(surface.CentreOfByte(4, inCharacters: false), surface.CentreOfByte(2, inCharacters: false, screenRow: 1));
        Assert.Equal((4L, 19L), (cursor.Caret!.Value.Start, cursor.Caret!.Value.End));

        surface.DragBetween(surface.CentreOfByte(4, inCharacters: true, screenRow: 1), surface.CentreOfByte(1, inCharacters: true));
        Assert.Equal((1L, 21L), (cursor.Caret!.Value.Start, cursor.Caret!.Value.End));

        surface.ClickAt(surface.CentreOfByte(2, inCharacters: false));
        surface.ClickAt(surface.CentreOfByte(5, inCharacters: true), extend: true);
        Assert.Equal((2L, 6L), (cursor.Caret!.Value.Start, cursor.Caret!.Value.End));
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task AClickAfterASmallSelection_SelectsTheSameWidthThere_AndEscapeClearsIt() => With(new FakeDocument(1000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        surface.DragBetween(surface.CentreOfByte(4, inCharacters: false), surface.CentreOfByte(6, inCharacters: false));
        surface.ClickAt(surface.CentreOfByte(9, inCharacters: false, screenRow: 1));
        Assert.Equal(new HexCaret(25, 28), cursor.Caret);

        surface.Focus();
        window.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, string.Empty);
        Assert.Equal(new HexCaret(28, 31), cursor.Caret);

        // The window's own Escape (clearing the search) sees the key first and steps aside for this.
        Assert.True(surface.ClaimsEscape);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, string.Empty);
        Assert.Equal(HexCaret.At(28), cursor.Caret);
        Assert.False(surface.ClaimsEscape);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task APressThatShiftsWithinItsByte_KeepsTheWidth_ButADragToAnotherSetsANewOne() => With(new FakeDocument(1000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        cursor.Select(new HexCaret(0, 4));

        var at = surface.CentreOfByte(9, inCharacters: false);
        window.MouseDown(at, MouseButton.Left);
        window.MouseMove(at + new Vector(1, 1));
        window.MouseUp(at + new Vector(1, 1), MouseButton.Left);
        Assert.Equal(new HexCaret(9, 13), cursor.Caret);

        window.MouseDown(at, MouseButton.Left);
        window.MouseMove(surface.CentreOfByte(10, inCharacters: false));
        window.MouseUp(surface.CentreOfByte(10, inCharacters: false), MouseButton.Left);
        Assert.Equal(new HexCaret(9, 11), cursor.Caret);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ARightClickInsideTheSelection_KeepsIt() => With(new FakeDocument(1000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        cursor.Select(new HexCaret(4, 40));

        var at = surface.CentreOfByte(4, inCharacters: false, screenRow: 1);
        window.MouseDown(at, MouseButton.Right, RawInputModifiers.RightMouseButton);
        window.MouseUp(at, MouseButton.Right);
        Assert.Equal(new HexCaret(4, 40), cursor.Caret);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ARightClickOutsideTheSelection_MovesTheCaretThere() => With(new FakeDocument(1000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        cursor.Select(new HexCaret(4, 40));

        var at = surface.CentreOfByte(0, inCharacters: false, screenRow: 4);
        window.MouseDown(at, MouseButton.Right, RawInputModifiers.RightMouseButton);
        window.MouseUp(at, MouseButton.Right);
        Assert.Equal(HexCaret.At(64), cursor.Caret);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ARightClickOnTheOutline_WithNothingSelected_LeavesTheCaret_AndTheMenuActsOnTheOutline() => With(new FakeDocument(1000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        cursor.Place(16);
        surface.OutlineRange = new ByteRange(16, 40);

        var at = surface.CentreOfByte(4, inCharacters: false, screenRow: 2);
        window.MouseDown(at, MouseButton.Right, RawInputModifiers.RightMouseButton);
        window.MouseUp(at, MouseButton.Right);
        Assert.Equal(HexCaret.At(16), cursor.Caret);
        Assert.Equal(new ByteRange(16, 40), surface.MenuRange);
        Assert.True(surface.MenuIsOnOutline);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ARightClickOnASelectionInsideTheOutline_ActsOnTheSelection() => With(new FakeDocument(1000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        cursor.Select(new HexCaret(20, 24));
        surface.OutlineRange = new ByteRange(16, 40);

        var at = surface.CentreOfByte(5, inCharacters: false, screenRow: 1);
        window.MouseDown(at, MouseButton.Right, RawInputModifiers.RightMouseButton);
        window.MouseUp(at, MouseButton.Right);
        Assert.Equal(new HexCaret(20, 24), cursor.Caret);
        Assert.False(surface.MenuIsOnOutline);
        Assert.Equal(new ByteRange(20, 4), surface.MenuRange);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ADoubleClick_LetsAKeptWidthGo() => With(new FakeDocument(1000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        cursor.Select(new HexCaret(0, 4));

        var at = surface.CentreOfByte(9, inCharacters: false);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Assert.Equal(HexCaret.At(9), cursor.Caret);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ADragPastThePanel_SelectsToTheNearestByte() => With(new FakeDocument(1000), (surface, _) =>
    {
        var cursor = surface.Document!.Cursor;
        var past = new Point(surface.CentreOfByte(15, inCharacters: false).X + 3, surface.CentreOfByte(0, inCharacters: false, screenRow: 1).Y);
        surface.DragBetween(surface.CentreOfByte(0, inCharacters: false), past);

        Assert.Equal((0L, 32L), (cursor.Caret!.Value.Start, cursor.Caret!.Value.End));
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task MovingTheCaretOffScreen_ScrollsJustEnoughToKeepIt() => With(new FakeDocument(1_000_000), (surface, window) =>
    {
        surface.MoveCaret(HexMove.PageDown);
        surface.MoveCaret(HexMove.PageDown);
        long caretRow = HexRows.RowOf(surface.Document!.Cursor.Caret!.Value.Byte);
        Assert.True(caretRow > surface.TopRow && caretRow <= surface.TopRow + ScreenRows);

        surface.MoveCaret(HexMove.DocumentEnd);
        window.CaptureRenderedFrame();
        Assert.True(surface.ShowsEnd);

        surface.MoveCaret(HexMove.DocumentStart);
        Assert.Equal(0, surface.TopRow);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task TheViewport_IsReportedToTheCursor_AsItScrolls() => With(new FakeDocument(1_000_000), (surface, _) =>
    {
        var cursor = surface.Document!.Cursor;
        Assert.Equal(0, cursor.ViewportRows!.Value.First);

        surface.ScrollToRow(5000);
        Assert.Equal(5000, cursor.ViewportRows!.Value.First);
        Assert.Equal(ByteRange.At(5000 * 16), cursor.Position);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ARevealOffScreen_ScrollsTheCaretIntoView() => With(new FakeDocument(1_000_000), (surface, window) =>
    {
        surface.Document!.Cursor.Reveal(new ByteRange(500_000, 10));
        window.CaptureRenderedFrame();

        long row = HexRows.RowOf(500_000);
        Assert.InRange(row, surface.TopRow, surface.TopRow + ScreenRows - 2);
        Assert.Equal(new ByteRange(500_000, 10), surface.Document!.Cursor.Position);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ARevealBeforeTheViewHasASize_WaitsForIt() => With(new FakeDocument(0), (surface, window) =>
    {
        var document = new FakeDocument(1_000_000);
        document.Cursor.Reveal(ByteRange.At(800_000));
        surface.Document = document;
        window.CaptureRenderedFrame();

        Assert.InRange(HexRows.RowOf(800_000), surface.TopRow, surface.TopRow + ScreenRows - 2);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task TheCaretAndSelection_DrawWhileScrolling_WithoutAVisualChangeInTheFrame() => With(new FakeDocument(1_000_000), (surface, window) =>
    {
        var cursor = surface.Document!.Cursor;
        cursor.Select(new HexCaret(100, 4000));
        surface.ScrollToRow(200);
        window.CaptureRenderedFrame();
        surface.MoveCaret(HexMove.Down, extend: true);
        window.CaptureRenderedFrame();
        Assert.Equal(4016, cursor.Caret!.Value.Offset);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task AnEmptyDocument_DrawsNothing() => With(new FakeDocument(0), (surface, window) =>
    {
        window.CaptureRenderedFrame();
        Assert.Equal(0, surface.CachedLayoutCount);
        Assert.Equal(0, surface.ScrollFraction);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task Grouped_AClickInTheHexPanel_TakesTheGroup_AndInTheCharacters_TheByte() => With(new FakeDocument(1000), (surface, _) =>
    {
        surface.GroupSize = 4;
        surface.ClickAt(surface.CentreOfByte(6, inCharacters: false));
        Assert.Equal(HexCaret.At(4), surface.Document!.Cursor.Caret);

        surface.ClickAt(surface.CentreOfByte(6, inCharacters: true));
        Assert.Equal(HexCaret.At(6), surface.Document!.Cursor.Caret);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task Grouped_EveryByteIsStillUnderThePointer_InBothPanels() => With(new FakeDocument(1000), (surface, _) =>
    {
        foreach (int size in HexRows.GroupSizes)
        {
            surface.GroupSize = size;
            for (int column = 0; column < HexRows.BytesPerRow; column++)
            {
                surface.HoverAt(surface.CentreOfByte(column, inCharacters: false));
                Assert.Equal(column, surface.HoveredOffset);
            }
        }

        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task Grouped_ADragTakesWholeGroups() => With(new FakeDocument(1000), (surface, _) =>
    {
        surface.GroupSize = 8;
        surface.DragBetween(surface.CentreOfByte(3, inCharacters: false), surface.CentreOfByte(9, inCharacters: false, screenRow: 1));
        Assert.Equal((0L, 32L), (surface.Document!.Cursor.Caret!.Value.Start, surface.Document!.Cursor.Caret!.Value.End));
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ChangingTheGrouping_LaysTheRowsOutAgain_AndDrawsAPartialLastGroup() => With(new FakeDocument(1_000_003), (surface, window) =>
    {
        surface.ScrollToEnd();
        window.CaptureRenderedFrame();
        var cursor = surface.Document!.Cursor;
        cursor.Place(1_000_001);

        surface.GroupSize = 4;
        surface.HoverAt(surface.CentreOfByte(0, inCharacters: false));
        window.CaptureRenderedFrame();

        // The panel narrows to the grouped text, plus a gap between each group's bytes.
        double groupedWidth = surface.HexPanelWidth;
        surface.GroupSize = 1;
        Assert.True(groupedWidth < surface.HexPanelWidth);
        surface.GroupSize = 4;

        // Not one of the sizes: the surface keeps to bytes one by one.
        surface.GroupSize = 3;
        Assert.Equal(1, surface.GroupSize);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task Grouped_AGrowingDocumentsLastGroup_FillsInAsItArrives() => With(new FakeDocument(18), (surface, window) =>
    {
        var document = (FakeDocument)surface.Document!;
        surface.GroupSize = 4;
        document.Cursor.Move(HexMove.DocumentEnd, extend: false, pageRows: 5, groupSize: 4);
        Assert.Equal(HexCaret.At(16), document.Cursor.Caret);
        surface.HoverAt(surface.CentreOfByte(1, inCharacters: false, screenRow: 1));
        window.CaptureRenderedFrame();

        document.Length = 23;
        surface.InvalidateVisual();
        window.CaptureRenderedFrame();
        document.Cursor.Move(HexMove.DocumentEnd, extend: false, pageRows: 5, groupSize: 4);
        Assert.Equal(HexCaret.At(20), document.Cursor.Caret);
        surface.HoverAt(surface.CentreOfByte(6, inCharacters: false, screenRow: 1));
        Assert.Equal(22, surface.HoveredOffset);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task ReadingUtf8_DrawsCharactersAcrossRows_WithoutAVisualChangeInTheFrame() => With(new FakeDocument(0), (surface, window) =>
    {
        // A euro sign whose first byte ends the first row, and an emoji inside the second.
        byte[] bytes = new byte[40];
        Array.Fill(bytes, (byte)'a');
        bytes[15] = 0xE2; bytes[16] = 0x82; bytes[17] = 0xAC;
        bytes[20] = 0xF0; bytes[21] = 0x9F; bytes[22] = 0x98; bytes[23] = 0x80;
        var document = new BytesDocument(bytes);
        surface.Document = document;
        surface.ReadsUtf8 = true;
        document.Cursor.Place(16);
        surface.Focus();
        window.CaptureRenderedFrame();

        surface.ClickAt(surface.CentreOfByte(5, inCharacters: true, screenRow: 1));
        window.CaptureRenderedFrame();
        Assert.Equal(HexCaret.At(21), document.Cursor.Caret);

        surface.ReadsUtf8 = false;
        window.CaptureRenderedFrame();
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task WhenAStreamedDocumentGrows_ItsPartialLastRowIsLaidOutAgain() => With(new FakeDocument(20), (surface, window) =>
    {
        var document = (FakeDocument)surface.Document!;
        window.CaptureRenderedFrame();
        Assert.Equal(4, surface.LaidOutCharacters(1).TextLines[0].Length);

        document.Length = 100;
        surface.ShowGrowth();
        window.CaptureRenderedFrame();

        Assert.Equal(16, surface.LaidOutCharacters(1).TextLines[0].Length);
        Assert.Contains(6L, document.RowsRead);
        return Task.CompletedTask;
    });
}
