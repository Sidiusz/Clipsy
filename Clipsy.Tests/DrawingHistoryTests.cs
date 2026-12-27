using Clipsy.Drawing;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Xunit;

namespace Clipsy.Tests;

public class DrawingHistoryTests
{
    private static StrokeElement Stroke(params (double x, double y)[] pts)
        => new() { Points = pts.Select(p => new Point(p.x, p.y)).ToList(), Thickness = 2, Color = Microsoft.UI.Colors.Red };

    [Fact]
    public void EraseIsUndoableAndRedoable()
    {
        var d = new DrawingController();
        var rect = new RectangleElement { Bounds = new Rect(0, 0, 50, 50), Thickness = 2 };
        d.Add(rect);

        Assert.True(d.WholeStrokeErase(new Point(0, 25), 3));
        Assert.Empty(d.Elements);

        Assert.True(d.Undo());
        Assert.Same(rect, Assert.Single(d.Elements));
        Assert.True(d.Redo());
        Assert.Empty(d.Elements);
        Assert.True(d.Undo());
        Assert.True(d.Undo());
        Assert.Empty(d.Elements);
    }

    [Fact]
    public void EraseGestureIsOneUndoStep()
    {
        var d = new DrawingController();
        d.Add(Stroke((0, 0), (100, 0)));
        d.Add(Stroke((0, 50), (100, 50)));

        d.BeginEdit();
        d.PartialErase(new Point(50, 0), 3);
        d.PartialErase(new Point(50, 50), 3);
        d.EndEdit();
        Assert.Equal(4, d.Elements.Count); // both strokes split in two

        Assert.True(d.Undo());
        Assert.Equal(2, d.Elements.Count);
    }

    [Fact]
    public void PartialEraseCutsLongSparseSegment()
    {
        var d = new DrawingController();
        d.Add(Stroke((0, 0), (200, 0))); // two points, eraser in the middle

        Assert.True(d.PartialErase(new Point(100, 0), 4));
        Assert.Equal(2, d.Elements.Count);
        var left = (StrokeElement)d.Elements.OrderBy(e => e.BoundingBox.X).First();
        Assert.True(left.BoundingBox.Right < 100);
    }

    [Fact]
    public void ClearDrawingsIsUndoable()
    {
        var d = new DrawingController();
        d.Add(Stroke((0, 0), (10, 10)));
        d.Add(Stroke((5, 5), (20, 20)));

        Assert.True(d.ClearDrawings());
        Assert.Empty(d.Elements);
        Assert.True(d.Undo());
        Assert.Equal(2, d.Elements.Count);
    }

    [Fact]
    public void TextStartsLeftAligned()
        => Assert.Equal(TextAlignment.Left, new TextElement { Position = default, Text = "A" }.Alignment);

    [Theory]
    [InlineData(TextAlignment.Left, 120)]
    [InlineData(TextAlignment.Center, 150)]
    [InlineData(TextAlignment.Right, 180)]
    public void TextAlignsInsideFixedFieldAndSurvivesMoveAndUndo(TextAlignment alignment, double left)
    {
        var d = new DrawingController();
        var text = new TextElement
        {
            Position = new Point(TextElement.AlignedLeft(120, 140, 80, alignment), 10),
            Text = "Wide\nI", Alignment = alignment, MeasuredSize = new Size(80, 40),
        };
        d.Add(text);
        var copy = (TextElement)text.Clone();
        Assert.Equal(alignment, copy.Alignment);
        Assert.Equal(new Rect(left, 10, 80, 40), copy.BoundingBox);
        text.Offset(15, 3);
        d.RecordMove(text, 15, 3);
        Assert.True(d.Undo());
        Assert.Equal(copy.BoundingBox, text.BoundingBox);
        Assert.True(d.Redo());
        Assert.Equal(alignment, text.Alignment);
        Assert.Equal(new Rect(left + 15, 13, 80, 40), text.BoundingBox);
    }

    [Theory]
    [InlineData(TextAlignment.Left, 120)]
    [InlineData(TextAlignment.Center, 79.5)]
    [InlineData(TextAlignment.Right, 39)]
    public void TextFieldGrowsAndShrinksAroundTheSelectedEdge(TextAlignment alignment, double expected)
    {
        double left = TextElement.AlignedLeft(120, 155, 236, alignment);
        Assert.Equal(expected, left);
        Assert.Equal(left, TextElement.AlignedLeft(left, 236, 236, alignment));
        Assert.Equal(120, TextElement.AlignedLeft(left, 236, 155, alignment));
    }

    [Fact]
    public void CenteredEditorKeepsBothEdgesOnThePixelGridWhileTypingAndDeleting()
    {
        foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
        {
            double minimum = Math.Round(155 * scale) / scale;
            double width = minimum;
            foreach (double required in new[] { 156.1, 171, 172, 190.5, 186, 171, 156.1, 110 })
            {
                double next = TextElement.EditorWidth(minimum, required, TextAlignment.Center, scale);
                double edgeMovement = (next - width) * scale / 2;
                Assert.Equal(Math.Round(edgeMovement), edgeMovement, 6);
                Assert.InRange(next, Math.Max(required, minimum), Math.Max(required, minimum) + 2 / scale);
                width = next;
            }
            Assert.Equal(minimum, width);
        }
    }

    [Theory]
    [InlineData(TextAlignment.Left, 120, 120)]
    [InlineData(TextAlignment.Center, 80, 70)]
    [InlineData(TextAlignment.Right, 40, 20)]
    public void SwitchingAlignmentRepositionsExistingOverflowAroundOriginalField(
        TextAlignment alignment, double expectedLeft, double expectedAfterTyping)
    {
        Assert.Equal(120, TextElement.AlignedLeft(120, 155, 155, alignment));
        Assert.Equal(expectedLeft, TextElement.AlignedLeft(120, 155, 235, alignment));
        Assert.Equal(expectedAfterTyping, TextElement.AlignedLeft(120, 155, 255, alignment));
        Assert.Equal(237, TextElement.EditorWidth(155, 236, TextAlignment.Center, 1));
    }

    [Fact]
    public void MoveIsUndoable()
    {
        var d = new DrawingController();
        var text = new TextElement { Position = new Point(10, 10), Text = "hi", FontSize = 12 };
        d.Add(text);

        text.Offset(30, 5);
        d.RecordMove(text, 30, 5);
        Assert.True(d.Undo());
        Assert.Equal(new Point(10, 10), text.Position);
        Assert.True(d.Redo());
        Assert.Equal(new Point(40, 15), text.Position);
    }

    [Fact]
    public void CloneIsUnaffectedByLaterMoves()
    {
        var stroke = Stroke((0, 0), (10, 10));
        var copy = (StrokeElement)stroke.Clone();

        stroke.Offset(5, 5);
        Assert.Equal(new Point(0, 0), copy.Points[0]);
        Assert.Equal(stroke.Thickness, copy.Thickness);
        Assert.Equal(stroke.Color, copy.Color);
    }
}
