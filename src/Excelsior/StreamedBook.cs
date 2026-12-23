using System.Buffers;
using System.IO.Compression;
using System.Xml;

namespace Excelsior;

/// <summary>
/// Writes a workbook to a stream as its sheets are rendered, so the rows of one are never all held
/// as elements.
/// </summary>
/// <remarks>
/// Only worksheets are written this way. Everything else - the workbook, the styles, the
/// relationships, the content types - is small, and is known only once the last sheet is done. It
/// is built with the Open XML SDK as <see cref="BookBuilder.Build"/> builds it, into a package held
/// in memory whose worksheets have no rows, and <see cref="Complete"/> copies that package's entries
/// in after the worksheets.
/// <para>
/// Nothing is written to the target synchronously, which some streams do not allow - the response
/// body of ASP.NET Core is one. <see cref="ZipArchive"/> writes synchronously, so it writes to
/// <see cref="staged"/>, and <see cref="Drain"/> moves that on. It also means that disposing after a
/// failure writes nothing more: what is staged is dropped.
/// </para>
/// </remarks>
class StreamedBook : IDisposable
{
    const int drainSize = 81920;
    const int copySize = 16384;

    Stream target;
    StagedStream staged = new();
    ZipArchive archive;
    HashSet<string> written = new(StringComparer.Ordinal);
    StreamedSheet? currentSheet;
    bool started;

    public StreamedBook(Stream target)
    {
        this.target = target;
        archive = new(staged, ZipArchiveMode.Create, leaveOpen: true);
    }

    /// <summary>
    /// Starts a sheet whose worksheet already holds everything that goes before the rows, so each
    /// row goes to the target as it is written.
    /// </summary>
    public StreamedSheet StartSheet(WorksheetPart part) =>
        currentSheet = new(this, part, holdRows: false);

    /// <summary>
    /// Starts a sheet that has something to put before the rows that only the rows can tell it: the
    /// column widths. The rows are held as compressed xml until the sheet is completed.
    /// </summary>
    public StreamedSheet StartHeldSheet(WorksheetPart part) =>
        currentSheet = new(this, part, holdRows: true);

    /// <summary>
    /// Writes a sheet that could not be streamed, all of whose rows are in its worksheet. Left to
    /// <see cref="Complete"/> it would be compressed into the package and again out of it, and its
    /// rows held until the last sheet was done.
    /// </summary>
    public ValueTask WriteSheet(WorksheetPart part, Cancel cancel)
    {
        using (var entry = OpenEntry(part))
        using (var writer = XmlWriter.Create(entry, StreamedSheet.Settings))
        {
            writer.WriteStartDocument();
            part.Worksheet!.WriteTo(writer);
            writer.WriteEndDocument();
        }

        part.Worksheet = new(new SheetData());
        return Drain(cancel);
    }

    internal Stream OpenEntry(WorksheetPart part)
    {
        var name = part.Uri.OriginalString.TrimStart('/');
        written.Add(name);
        return archive.CreateEntry(name).Open();
    }

    /// <summary>
    /// Moves what has been staged to the target, once there is enough of it to be worth a write.
    /// </summary>
    internal ValueTask Drain(Cancel cancel)
    {
        if (staged.Length < drainSize)
        {
            return ValueTask.CompletedTask;
        }

        return DrainAll(cancel);
    }

    async ValueTask DrainAll(Cancel cancel)
    {
        if (!started)
        {
            started = true;
            // The workbook replaces what a stream holds. A stream that cannot be read was only
            // ever written to from where it stood. Left until there is something to write, so a
            // build that fails before then leaves the stream as it was.
            if (target is { CanRead: true, CanSeek: true })
            {
                target.SetLength(0);
            }
        }

        await target.WriteAsync(staged.Written, cancel);
        staged.Clear();
    }

    /// <summary>
    /// Copies in every entry of the finished package that has not been written already, and ends
    /// the zip.
    /// </summary>
    public async Task Complete(Stream package, Cancel cancel)
    {
        await using (var source = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                if (written.Contains(entry.FullName))
                {
                    continue;
                }

                await using var from = entry.Open();
                await using var to = archive.CreateEntry(entry.FullName).Open();
                await Copy(from, to, cancel);
            }
        }

        // Writes the central directory, to what is staged.
        archive.Dispose();
        await DrainAll(cancel);
    }

    internal async Task Copy(Stream from, Stream to, Cancel cancel)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(copySize);
        try
        {
            while (true)
            {
                var read = from.Read(buffer);
                if (read == 0)
                {
                    return;
                }

                to.Write(buffer.AsSpan(0, read));
                await Drain(cancel);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        // An entry still open when the archive is disposed is an error.
        currentSheet?.Dispose();
        archive.Dispose();
    }

    /// <summary>
    /// What the zip has written and the target has not been given. It cannot seek, which has the
    /// zip write each entry's size after its content rather than going back to put it in front.
    /// </summary>
    class StagedStream : Stream
    {
        // Left to grow. Started at the size it drains at it would be on the large object heap, and
        // most workbooks are far smaller than that.
        ArrayBufferWriter<byte> buffer = new();

        public ReadOnlyMemory<byte> Written => buffer.WrittenMemory;
        public override long Length => buffer.WrittenCount;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Clear() =>
            buffer.ResetWrittenCount();

        public override void Write(ReadOnlySpan<byte> bytes) =>
            buffer.Write(bytes);

        public override void Write(byte[] bytes, int offset, int count) =>
            buffer.Write(bytes.AsSpan(offset, count));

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
