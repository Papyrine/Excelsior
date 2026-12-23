using System.IO.Compression;
using System.Xml;

namespace Excelsior;

/// <summary>
/// One worksheet of a <see cref="StreamedBook"/>. The rows are written as they come, and the rest
/// of the sheet is taken from the worksheet the part holds, whose <c>sheetData</c> stays empty.
/// </summary>
class StreamedSheet : IDisposable
{
    // The settings the Open XML SDK saves a part with, so the xml is what it would have written.
    internal static XmlWriterSettings Settings = new()
    {
        CloseOutput = false,
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
    };

    StreamedBook book;
    WorksheetPart part;
    HeldRows? held;
    Stream? entry;

    // Writes the rows. For rows that are held it is not the writer of the sheet they end up in.
    XmlWriter rows;

    public StreamedSheet(StreamedBook book, WorksheetPart part, bool holdRows)
    {
        this.book = book;
        this.part = part;

        if (!holdRows)
        {
            entry = book.OpenEntry(part);
            rows = XmlWriter.Create(entry, Settings);
            StartRows(rows);
            return;
        }

        held = new();
        rows = XmlWriter.Create(held.Target, Settings);
        // The rows have to be written inside a worksheet for the namespace to be in scope, or each
        // would declare it. That start is written and thrown away; the sheet has its own.
        StartRoot(rows);
        rows.WriteStartElement(Worksheet.Prefix, "sheetData", Worksheet.NamespaceUri);
        CloseStartTag(rows);
        held.Start();
    }

    Worksheet Worksheet => part.Worksheet!;

    public ValueTask WriteRow(Row row, Cancel cancel)
    {
        row.WriteTo(rows);
        return book.Drain(cancel);
    }

    /// <summary>
    /// Writes what is left of the sheet. The worksheet is let go of after, since it is written.
    /// </summary>
    public async Task Complete(Cancel cancel)
    {
        if (held == null)
        {
            EndRows(rows);
            rows.Dispose();
        }
        else
        {
            rows.Flush();
            entry = book.OpenEntry(part);
            await using var content = held.Read();
            using (var sheet = XmlWriter.Create(entry, Settings))
            {
                StartRows(sheet);
                CloseStartTag(sheet);
                await book.Copy(content, entry, cancel);
                EndRows(sheet);
            }
        }

        Dispose();
        part.Worksheet = new(new SheetData());
        await book.Drain(cancel);
    }

    void StartRoot(XmlWriter writer)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement(Worksheet.Prefix, Worksheet.LocalName, Worksheet.NamespaceUri);
    }

    // Everything up to the first row.
    void StartRows(XmlWriter writer)
    {
        StartRoot(writer);
        foreach (var child in Worksheet.ChildElements)
        {
            if (child is SheetData)
            {
                break;
            }

            child.WriteTo(writer);
        }

        writer.WriteStartElement(Worksheet.Prefix, "sheetData", Worksheet.NamespaceUri);
    }

    // Everything after the last row.
    void EndRows(XmlWriter writer)
    {
        writer.WriteEndElement();
        for (var child = Worksheet.GetFirstChild<SheetData>()!.NextSibling(); child != null; child = child.NextSibling())
        {
            child.WriteTo(writer);
        }

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    // The > of a start tag is not written until something follows it.
    static void CloseStartTag(XmlWriter writer)
    {
        writer.WriteRaw("");
        writer.Flush();
    }

    public void Dispose()
    {
        rows.Dispose();
        entry?.Dispose();
        held?.Dispose();
    }

    /// <summary>
    /// Rows waiting for the start of their sheet. They are compressed, since the xml of a large
    /// sheet is far larger than the file it ends up as.
    /// </summary>
    class HeldRows : IDisposable
    {
        MemoryStream compressed = new();
        SwitchedStream target;

        public HeldRows() =>
            target = new(new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true));

        public Stream Target => target;

        /// <summary>
        /// Keeps what is written from here on.
        /// </summary>
        public void Start() =>
            target.On = true;

        public Stream Read()
        {
            target.On = false;
            target.Inner.Dispose();
            compressed.Position = 0;
            return new DeflateStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        }

        public void Dispose()
        {
            target.On = false;
            target.Inner.Dispose();
            compressed.Dispose();
        }
    }

    // Drops what it is given while it is off.
    class SwitchedStream(Stream inner) : Stream
    {
        public Stream Inner { get; } = inner;
        public bool On { get; set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            if (On)
            {
                Inner.Write(bytes);
            }
        }

        public override void Write(byte[] bytes, int offset, int count) =>
            Write(bytes.AsSpan(offset, count));

        // The writer is flushed to find where the rows start and end, which is no reason to end a
        // block of the compression.
        public override void Flush()
        {
        }

        public override int Read(byte[] bytes, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();
    }
}
