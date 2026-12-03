using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

// Excel shows nothing before 1900-01-01 as a date. Such a date was written as its OADate anyway,
// so Excel showed ##### or 1900-01-00, and one before the year 100 threw an OverflowException.
[NotInParallel]
public class UnrepresentableDates
{
    [After(Test)]
    public void Teardown() =>
        ValueRenderer.Reset();

    #region UnrepresentableDatesInit

    static void WriteUnrepresentableDatesAsText() =>
        ValueRenderer.UnrepresentableDates = UnrepresentableDate.Formatted;

    #endregion

    static List<Model> Data() =>
    [
        new()
        {
            DateTime = new(1850, 3, 2, 6, 30, 0),
            Date = new(1850, 3, 2)
        },
        new()
        {
            DateTime = DateTime.MinValue,
            Date = Date.MinValue
        },
        new()
        {
            DateTime = new(2020, 10, 1),
            Date = new(2020, 10, 1)
        }
    ];

    [Test]
    public async Task ThrowByDefault()
    {
        var builder = new BookBuilder();
        builder.AddSheet(Data());

        var exception = await Assert.That(() => builder.Build()).ThrowsExactly<Exception>();
        await Assert.That(exception!.Message).IsEqualTo("Column 'DateTime': 1850-03-02 is before 1900-01-01, the earliest date Excel can show. Set ValueRenderer.UnrepresentableDates to write something else in its place.");
    }

    [Test]
    public async Task Blank()
    {
        ValueRenderer.UnrepresentableDates = UnrepresentableDate.Blank;

        var cells = await Cells();

        await Assert.That(cells).IsEquivalentTo(
            [
                "", "",
                "", "",
                "44105", "44105"
            ],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task Text()
    {
        ValueRenderer.UnrepresentableDates = UnrepresentableDate.Text("Unknown");

        var cells = await Cells();

        await Assert.That(cells).IsEquivalentTo(
            [
                "Unknown", "Unknown",
                "Unknown", "Unknown",
                "44105", "44105"
            ],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task Formatted()
    {
        WriteUnrepresentableDatesAsText();
        ValueRenderer.Culture = CultureInfo.InvariantCulture;

        var cells = await Cells();

        await Assert.That(cells).IsEquivalentTo(
            [
                "1850-03-02 06:30:00", "1850-03-02",
                "0001-01-01 00:00:00", "0001-01-01",
                "44105", "44105"
            ],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task Custom()
    {
        ValueRenderer.UnrepresentableDates = UnrepresentableDate.Custom(
            _ =>
            {
                if (_ == DateTime.MinValue)
                {
                    return null;
                }

                return $"Year {_.Year}";
            });

        var cells = await Cells();

        await Assert.That(cells).IsEquivalentTo(
            [
                "Year 1850", "Year 1850",
                "", "",
                "44105", "44105"
            ],
            CollectionOrdering.Matching);
    }

    // Formatted text parses back as the date it was written from.
    [Test]
    public async Task FormattedRoundTrip()
    {
        ValueRenderer.UnrepresentableDates = UnrepresentableDate.Formatted;
        ValueRenderer.Culture = CultureInfo.InvariantCulture;

        var data = Data();
        var builder = new BookBuilder();
        builder.AddSheet(data);
        var stream = new MemoryStream();
        await builder.ToStream(stream);
        stream.Position = 0;

        var reader = new BookReader();
        var sheet = reader.AddSheet<Model>();
        reader.Convert(stream);

        await Assert.That(sheet.Rows.Select(_ => _.DateTime)).IsEquivalentTo(data.Select(_ => _.DateTime), CollectionOrdering.Matching);
        await Assert.That(sheet.Rows.Select(_ => _.Date)).IsEquivalentTo(data.Select(_ => _.Date), CollectionOrdering.Matching);
    }

    [Test]
    public async Task CannotSetAfterBookBuilder()
    {
        _ = new BookBuilder();

        await Assert.That(() => ValueRenderer.UnrepresentableDates = UnrepresentableDate.Blank).ThrowsExactly<Exception>();
    }

    // The text of each data cell, row by row, left to right.
    static async Task<List<string>> Cells()
    {
        var builder = new BookBuilder();
        builder.AddSheet(Data());
        using var book = await builder.Build();

        return book.WorkbookPart!.WorksheetParts.Single().Worksheet!
            .Descendants<Row>()
            .Skip(1)
            .SelectMany(_ => _.Elements<Cell>())
            .Select(_ => _.InlineString?.InnerText ?? _.CellValue?.Text ?? "")
            .ToList();
    }

    class Model
    {
        public DateTime DateTime { get; set; }
        public Date Date { get; set; }
    }
}
