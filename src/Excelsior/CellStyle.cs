namespace Excelsior;

public class CellStyle
{
    public CellFont Font { get; } = new();
    public string? BackgroundColor { get; set; }
    public CellAlignment Alignment { get; } = new();
    public bool Locked { get; set; } = true;
    internal string? NumberFormat { get; set; }

    /// <summary>
    /// Puts back what a new style has, so one can serve many cells.
    /// </summary>
    internal void Reset()
    {
        Font.Bold = false;
        Font.Underline = false;
        Font.Color = null;
        Font.Size = null;
        Font.Name = null;
        BackgroundColor = null;
        Alignment.Horizontal = HorizontalAlignmentValues.General;
        Alignment.Vertical = VerticalAlignmentValues.Bottom;
        Alignment.WrapText = false;
        Locked = true;
        NumberFormat = null;
    }
}
