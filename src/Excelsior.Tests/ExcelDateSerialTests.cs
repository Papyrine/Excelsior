using DocumentFormat.OpenXml.Spreadsheet;

// Excel counts 1900 as a leap year, so before 1900-03-01 its serial for a day is one less than
// the day's OADate. A date there was written as its OADate and showed a day early in Excel, and a
// serial typed there in Excel read back a day early.
public class ExcelDateSerialTests
{
    [Test]
    public async Task Write()
    {
        var builder = new BookBuilder();
        builder.AddSheet<Model>(
        [
            new()
            {
                Value = new(1900, 1, 1)
            },
            new()
            {
                Value = new(1900, 2, 28, 12, 0, 0)
            },
            new()
            {
                Value = new(1900, 3, 1)
            },
            new()
            {
                Value = new(2020, 10, 1)
            }
        ]);

        using var book = await builder.Build();

        var serials = book.WorkbookPart!.WorksheetParts.Single().Worksheet!
            .Descendants<Cell>()
            .Where(_ => _.CellReference!.Value != "A1")
            .Select(_ => _.CellValue!.Text);
        await Assert.That(serials).IsEquivalentTo(["1", "59.5", "61", "44105"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task RoundTrip()
    {
        List<Model> data =
        [
            new()
            {
                Value = new(1900, 1, 1)
            },
            new()
            {
                Value = new(1900, 2, 28, 12, 0, 0)
            },
            new()
            {
                Value = new(1900, 3, 1)
            }
        ];
        var builder = new BookBuilder();
        builder.AddSheet(data);
        var stream = new MemoryStream();
        await builder.ToStream(stream);
        stream.Position = 0;

        var reader = new BookReader();
        var sheet = reader.AddSheet<Model>();
        reader.Convert(stream);

        await Assert.That(sheet.Rows.Select(_ => _.Value)).IsEquivalentTo(data.Select(_ => _.Value), CollectionOrdering.Matching);
    }

    public class Model
    {
        public DateTime Value { get; set; }
    }
}
