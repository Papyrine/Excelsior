using DocumentFormat.OpenXml.Spreadsheet;

// A save streams its worksheets, and Build makes the whole document as elements. What they produce
// has to be the same workbook.
public class StreamedSaveTests
{
    public class Row
    {
        public required int Id { get; init; }
        public required string Name { get; init; }
        public required Date Started { get; init; }
        public required decimal Amount { get; init; }
        public required EmployeeStatus Status { get; init; }
        public required Link Site { get; init; }
        public required IEnumerable<string> Tags { get; init; }
    }

    static IEnumerable<Row> Rows(int count = 5)
    {
        for (var i = 0; i < count; i++)
        {
            yield return new()
            {
                Id = i,
                // The awkward ones: markup, a newline, leading space, characters outside the BMP.
                Name = i % 2 == 0 ? $"<b>{i}</b> & \"more\"" : $"  line one {i}\nline two 😀 {string.Concat(Enumerable.Repeat("long text ", 12))}",
                Started = new Date(2020, 1, 1).AddDays(i),
                Amount = i * 1.25m,
                Status = (EmployeeStatus)(i % 3),
                Site = new($"https://example.com/{i}", $"Site {i}"),
                Tags = ["one", "two"]
            };
        }
    }

    static void SetWidths(ISheetBuilder<Row> sheet)
    {
        sheet.Width(_ => _.Id, 10);
        sheet.Width(_ => _.Name, 20);
        sheet.Width(_ => _.Started, 12);
        sheet.Width(_ => _.Amount, 12);
        sheet.Width(_ => _.Status, 12);
        sheet.Width(_ => _.Site, 20);
        sheet.Width(_ => _.Tags, 20);
    }

    static void Decorate(ISheetBuilder<Row> sheet)
    {
        sheet.Banner("First line\nSecond line");
        sheet.Note(_ => _.Amount, "The amount.");
        sheet.Format(_ => _.Amount, "#,##0.00");
        sheet.Required(_ => _.Name);
        sheet.Range(_ => _.Id, 0, 1000);
    }

    static BookBuilder Everything(bool widths, int? maxRowHeight = null)
    {
        var builder = new BookBuilder(
            useAlternatingRowColors: true,
            alternateRowColor: "FFEEEEEE",
            maxRowHeight: maxRowHeight,
            protection: new()
            {
                Password = "password"
            },
            print: new()
            {
                Header = "Header",
                Orientation = PrintOrientation.Landscape
            });
        for (var i = 0; i < 2; i++)
        {
            var sheet = builder.AddSheet(Rows());
            Decorate(sheet);
            if (widths)
            {
                SetWidths(sheet);
            }
        }

        builder.AddTemplateSheet("Template").Column<string>("Name");
        builder.SetMetadata("""{"batch":7}""");
        builder.SetProperties(
            new()
            {
                Title = "Report",
                Company = "Acme"
            });
        return builder;
    }

    [Test]
    [Arguments(false, null)]
    [Arguments(true, null)]
    [Arguments(false, 31)]
    [Arguments(true, 31)]
    public async Task SavesWhatBuildBuilds(bool widths, int? maxRowHeight)
    {
        using var built = new MemoryStream();
        // What Build does, on a stream that can be read after. Cloning what Build returns would
        // reorder the relationships and rename parts.
        using (var document = SpreadsheetDocument.Create(built, SpreadsheetDocumentType.Workbook))
        {
            await Everything(widths, maxRowHeight).BuildOn(document, null, default);
        }

        using var saved = await Everything(widths, maxRowHeight).ToMemoryStream();

        var builtEntries = Entries(built);
        var savedEntries = Entries(saved);
        await Assert.That(savedEntries.Keys).IsEquivalentTo(builtEntries.Keys);
        foreach (var (name, text) in builtEntries)
        {
            // A sheet that knows its widths takes its column styles before its cell ones, so the
            // same styles are numbered in another order. The cells are compared by what their
            // style is, below.
            if (widths &&
                (name == "xl/styles.xml" || name.StartsWith("xl/worksheets/sheet")))
            {
                continue;
            }

            await Assert.That(savedEntries[name]).IsEqualTo(text).Because(name);
        }

        var builtSheets = SheetsWithStyles(builtEntries);
        var savedSheets = SheetsWithStyles(savedEntries);
        await Assert.That(builtSheets.Count).IsEqualTo(3);
        for (var i = 0; i < builtSheets.Count; i++)
        {
            await Assert.That(savedSheets[i]).IsEqualTo(builtSheets[i]);
        }

        // Proves the case is one where a row was limited.
        await Assert.That(savedSheets[0].Contains("ht=\"31\"")).IsEqualTo(maxRowHeight == 31);

        saved.Position = 0;
        using var opened = SpreadsheetDocument.Open(saved, false);
        var errors = new OpenXmlValidator(FileFormatVersions.Microsoft365)
            .Validate(opened)
            .Select(_ => $"{_.Part?.Uri}: {_.Description}")
            .ToList();
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task NoColumns()
    {
        var builder = new BookBuilder();
        builder.AddDictionarySheet([]);
        using var stream = await builder.ToMemoryStream();

        using var document = SpreadsheetDocument.Open(stream, false);
        await Assert.That(document.WorkbookPart!.WorksheetParts.Single().Worksheet!.Descendants<Cell>()).IsEmpty();
    }

    // Some targets refuse a synchronous write, the response body of ASP.NET Core among them.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OnlyWritesAsynchronously(bool widths)
    {
        var builder = new BookBuilder();
        var sheet = builder.AddSheet(Rows(20_000));
        if (widths)
        {
            SetWidths(sheet);
        }

        using var target = new AsyncOnlyStream();
        await builder.ToStream(target);

        target.Inner.Position = 0;
        using var document = SpreadsheetDocument.Open(target.Inner, false);
        var rowCount = document.WorkbookPart!
            .WorksheetParts
            .Single()
            .Worksheet!
            .Descendants<DocumentFormat.OpenXml.Spreadsheet.Row>()
            .Count();
        await Assert.That(rowCount).IsEqualTo(20_001);
    }

    [Test]
    public async Task RowsReachTheTargetBeforeTheDataEnds()
    {
        using var target = new AsyncOnlyStream();
        var lengthAtEnd = 0L;

        IEnumerable<Row> Data()
        {
            foreach (var row in Rows(20_000))
            {
                yield return row;
            }

            lengthAtEnd = target.Inner.Length;
        }

        var builder = new BookBuilder();
        SetWidths(builder.AddSheet(Data()));
        await builder.ToStream(target);

        await Assert.That(lengthAtEnd).IsGreaterThan(target.Inner.Length / 2);
    }

    // Nothing of a sheet that has to be held is written until its data has ended.
    [Test]
    public async Task FailureWhileHoldingRowsLeavesTheStreamAlone()
    {
        static IEnumerable<Row> Data()
        {
            foreach (var row in Rows(20_000))
            {
                yield return row;
            }

            throw new InvalidOperationException("No more.");
        }

        var builder = new BookBuilder();
        builder.AddSheet(Data());
        using var stream = new MemoryStream();
        stream.Write([1, 2, 3]);

        await Assert.That(async () => await builder.ToStream(stream)).ThrowsExactly<InvalidOperationException>();

        await Assert.That(stream.ToArray().SequenceEqual(new byte[] {1, 2, 3})).IsTrue();
    }

    // The failure is what the caller sees, and what was written cannot be taken for a workbook.
    [Test]
    public async Task FailureWhileStreamingDoesNotFinishTheFile()
    {
        static IEnumerable<Row> Data()
        {
            foreach (var row in Rows(20_000))
            {
                yield return row;
            }

            throw new InvalidOperationException("No more.");
        }

        var builder = new BookBuilder();
        SetWidths(builder.AddSheet(Data()));
        using var stream = new MemoryStream();

        await Assert.That(async () => await builder.ToStream(stream)).ThrowsExactly<InvalidOperationException>();

        await Assert.That(stream.Length).IsGreaterThan(0);
        await Assert.That(() => new ZipArchive(stream, ZipArchiveMode.Read)).Throws<InvalidDataException>();
    }

    static Dictionary<string, string> Entries(MemoryStream package)
    {
        using var archive = new ZipArchive(new MemoryStream(package.ToArray()), ZipArchiveMode.Read);
        var entries = new Dictionary<string, string>();
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            entries.Add(entry.FullName, reader.ReadToEnd());
        }

        return entries;
    }

    // The sheets, with each style index replaced by the style it stands for.
    static List<string> SheetsWithStyles(Dictionary<string, string> entries)
    {
        var styles = XDocument.Parse(entries["xl/styles.xml"]).Root!;
        var ns = styles.Name.Namespace;

        string? Part(XElement style, string attribute, string list) =>
            style.Attribute(attribute) is { } index
                ? styles.Element(ns + list)!.Elements().ElementAt((int)index).ToString()
                : null;

        // A format Excel has built in is not listed, and goes by its number.
        string? Format(string? id) =>
            styles
                .Descendants(ns + "numFmt")
                .FirstOrDefault(_ => _.Attribute("numFmtId")?.Value == id)
                ?.Attribute("formatCode")
                ?.Value ?? id;

        var resolved = styles.Element(ns + "cellXfs")!
            .Elements()
            .Select(_ =>
            {
                var style = new XElement(_);
                style.SetAttributeValue("numFmtId", Format(_.Attribute("numFmtId")?.Value));
                style.SetAttributeValue("fontId", Part(_, "fontId", "fonts"));
                style.SetAttributeValue("fillId", Part(_, "fillId", "fills"));
                style.SetAttributeValue("borderId", Part(_, "borderId", "borders"));
                return style.ToString();
            })
            .ToList();

        return entries
            .Where(_ => _.Key.StartsWith("xl/worksheets/sheet"))
            .OrderBy(_ => _.Key)
            .Select(_ =>
            {
                var sheet = XDocument.Parse(_.Value, LoadOptions.PreserveWhitespace);
                foreach (var attribute in sheet.Descendants().Attributes().Where(_ => _.Name == "s" || _.Name == "style").ToList())
                {
                    attribute.Value = resolved[(int)attribute];
                }

                return sheet.ToString(SaveOptions.DisableFormatting);
            })
            .ToList();
    }

    class AsyncOnlyStream : Stream
    {
        public MemoryStream Inner { get; } = new();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, Cancel cancel = default) =>
            Inner.WriteAsync(buffer, cancel);

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
