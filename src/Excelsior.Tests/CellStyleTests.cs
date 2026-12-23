using DocumentFormat.OpenXml.Spreadsheet;
using CellStyle = Excelsior.CellStyle;

public class CellStyleTests
{
    // A property left out of Reset would carry one cell's style on to the next.
    [Test]
    public async Task ResetCoversEveryProperty()
    {
        var style = new CellStyle();
        Change(style);
        Change(style.Font);
        Change(style.Alignment);

        style.Reset();

        var expected = new CellStyle();
        await Assert.That(Values(style)).IsEquivalentTo(Values(expected), CollectionOrdering.Matching);
        await Assert.That(Values(style.Font)).IsEquivalentTo(Values(expected.Font), CollectionOrdering.Matching);
        await Assert.That(Values(style.Alignment)).IsEquivalentTo(Values(expected.Alignment), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StyleOfOneCellDoesNotReachTheNext(bool streamed)
    {
        // A link is blue and underlined, and a date has a number format. The text cells beside and
        // below them have neither.
        var data = new List<Mixed>
        {
            new(new("https://example.com", "Site"), "first", new(2024, 1, 2), "second"),
            new(null, "third", null, "fourth")
        };
        var builder = new BookBuilder();
        builder.AddSheet(data);

        using var book = await Open(builder, streamed);
        var rows = book.WorkbookPart!.WorksheetParts.Single().Worksheet!.Descendants<Row>().Skip(1).ToList();
        var first = rows[0].Elements<Cell>().Select(_ => _.StyleIndex!.Value).ToList();
        var second = rows[1].Elements<Cell>().Select(_ => _.StyleIndex!.Value).ToList();

        var text = first[1];
        await Assert.That(first[0]).IsNotEqualTo(text);
        await Assert.That(first[2]).IsNotEqualTo(text);
        await Assert.That(first[3]).IsEqualTo(text);
        await Assert.That(second).IsEquivalentTo([text, text, text, text], CollectionOrdering.Matching);
    }

    [Test]
    public async Task CallbackGetsAStylePerCell()
    {
        var styles = new List<CellStyle>();
        var builder = new BookBuilder();
        builder.AddSheet(new List<Mixed>
            {
                new(null, "first", null, "second"),
                new(null, "third", null, "fourth")
            })
            .Column(_ => _.Text, _ => _.CellStyle = (style, _, _) => styles.Add(style));

        await builder.ToBytes();

        await Assert.That(styles.Count).IsEqualTo(2);
        await Assert.That(styles[0]).IsNotSameReferenceAs(styles[1]);
    }

    static async Task<SpreadsheetDocument> Open(BookBuilder builder, bool streamed)
    {
        if (streamed)
        {
            return SpreadsheetDocument.Open(await builder.ToMemoryStream(), false);
        }

        return await builder.Build();
    }

    static IEnumerable<PropertyInfo> Settable(object target) =>
        target.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(_ => _.CanWrite);

    static List<object?> Values(object target) =>
        Settable(target)
            .Select(_ => _.GetValue(target))
            .ToList();

    static void Change(object target)
    {
        foreach (var property in Settable(target))
        {
            var before = property.GetValue(target);
            object after = before switch
            {
                bool value => !value,
                HorizontalAlignmentValues => HorizontalAlignmentValues.Center,
                VerticalAlignmentValues => VerticalAlignmentValues.Center,
                null when property.PropertyType == typeof(string) => "changed",
                null when property.PropertyType == typeof(double?) => 20d,
                _ => throw new($"No changed value for {property.Name}")
            };
            property.SetValue(target, after);
        }
    }

    public record Mixed(Link? Site, string Text, Date? When, string Other);
}
