namespace Excelsior;

/// <summary>
/// What is written in place of a <see cref="DateTime"/> or <see cref="DateOnly"/> that Excel
/// cannot hold as a date: one before 1900-01-01, the earliest date of Excel's 1900 date system.
/// Set through <see cref="ValueRenderer.UnrepresentableDates"/>.
/// </summary>
public sealed class UnrepresentableDate
{
    UnrepresentableDate(Func<DateTime, string, string?>? render) =>
        Render = render;

    // Takes the date and the column's date format, and returns the text to write, or null to
    // leave the cell blank. Null for Throw.
    internal Func<DateTime, string, string?>? Render { get; }

    /// <summary>
    /// Throw when such a date is written. The default.
    /// </summary>
    public static UnrepresentableDate Throw { get; } = new(null);

    /// <summary>
    /// Leave the cell blank.
    /// </summary>
    public static UnrepresentableDate Blank { get; } = new((_, _) => null);

    /// <summary>
    /// Write the date as text, formatted with the column's date format and
    /// <see cref="ValueRenderer.Culture"/>. The cell is text, not a date, so Excel will not sort,
    /// filter or calculate with it as one, but a reader takes it back as the date.
    /// </summary>
    public static UnrepresentableDate Formatted { get; } =
        new((value, format) => value.ToString(format, ValueRenderer.Culture));

    /// <summary>
    /// Write <paramref name="text"/> in place of the date.
    /// </summary>
    public static UnrepresentableDate Text(string text) =>
        new((_, _) => text);

    /// <summary>
    /// Write the text <paramref name="render"/> returns for the date, or leave the cell blank where
    /// it returns null. A <see cref="DateOnly"/> is passed as midnight of its day.
    /// </summary>
    public static UnrepresentableDate Custom(Func<DateTime, string?> render) =>
        new((value, _) => render(value));
}
