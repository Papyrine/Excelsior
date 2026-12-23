class Renderer<TModel>(
    string name,
    IAsyncEnumerable<TModel> data,
    List<ColumnConfig<TModel>> columns,
    int? minColumnWidth,
    int? maxColumnWidth,
    int? maxRowHeight,
    BookBuilder bookBuilder,
    int templateRowCount = 0)
{
    const int maxExcelRowHeight = 409;
    const double defaultExcelFontSize = 11;
    const double defaultRowHeight = defaultExcelFontSize + 4;
    const string requiredHighlightColor = "FFFFC7CE";
    // Excel's column upper bound is column XFD (1-indexed = 16,384; 0-indexed = 16,383).
    const int maxExcelColumnIndex = 16383;
    const int maxHeaderFooterLength = 255;

    internal bool AutoFilter { get; set; } = true;
    internal bool AutoInputMessages { get; set; } = true;
    internal Banner? Banner { get; set; }

    // The sheet's own print setup; null falls back to the book's.
    internal PrintSetup? Print { get; set; }

    // Number of rows inserted above the header. A banner occupies one; everything below
    // (header, data, validations, notes, freeze pane) shifts down by this amount.
    int BannerRows
    {
        get
        {
            if (Banner == null)
            {
                return 0;
            }

            return 1;
        }
    }

    StyleManager? styleManager;
    // The widest content seen in each column so far, in column-width units, and whether any
    // column needs it. Kept as cells are committed rather than worked out afterwards from the
    // sheet: that took a second walk over every cell, and a style and a display length held
    // for each one in the meantime.
    double[] autoWidths = [];
    bool measureWidths;

    // The length a cell shows at, where that differs from the length of what it stores - a date
    // is stored as a number. Set as the value is written and taken when the cell is committed.
    int displayLength = -1;
    Dictionary<int, double> finalColumnWidths = [];
    Dictionary<int, uint> columnLevelStyles = [];

    internal async Task AddSheet(SpreadsheetDocument book, StreamingSpreadsheetDocument? streamed, Cancel cancel)
    {
        ValidateFormulaColumnWidths();
        ThrowIfUnrepresentableDatesNotSet();
        // With an explicit width on every column there is nothing to measure.
        measureWidths = !columns.All(_ => _.Width != null);
        autoWidths = new double[columns.Count];
        Array.Fill(autoWidths, minAutoWidth);
        DropListsWithNoFormula();
        var heightLimit = ResolveRowHeightLimit();
        var sheet = BuildSheet(book);
        FreezeHeader(sheet);
        StartStreaming(sheet, streamed, heightLimit);
        CreateBanner(sheet);
        await sheet.CompleteRow(cancel);
        CreateHeadings(sheet);
        await sheet.CompleteRow(cancel);
        await PopulateData(sheet, heightLimit, cancel);

        var first = -1;
        var last = -1;
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (column.IsEnumerable || !(column.Filter ?? AutoFilter))
            {
                continue;
            }

            if (first == -1)
            {
                first = i;
            }

            last = i;
        }

        if (first != -1)
        {
            ApplyFilter(sheet, first, last);
        }

        // A sheet streamed with its widths known has them written already, ahead of its rows.
        if (measureWidths ||
            !sheet.IsStreamed)
        {
            WriteColumns(sheet);
        }

        if (heightLimit is { } limit &&
            !sheet.IsStreamed)
        {
            ApplyMaxRowHeight(sheet, limit);
        }

        ApplySheetProtection(sheet);
        MergeBanner(sheet);
        EmitConditionalFormatting(sheet);
        EmitDataValidations(sheet);
        // After the validations and before the notes: pageMargins, pageSetup and headerFooter sit
        // between <hyperlinks> and <legacyDrawing> in the CT_Worksheet sequence.
        EmitPrintSettings(book, sheet);
        EmitComments(sheet);
        RegisterMetadata();
        if (sheet.IsStreamed)
        {
            await sheet.Complete(cancel);
        }
        else if (streamed != null)
        {
            await streamed.StartWorksheet(sheet.WorksheetPart).CompleteAsync(cancel);
        }
    }

    void WriteColumns(SheetContext sheet)
    {
        AutoSizeColumns();
        BuildColumnLevelStyles();
        ResizeRows(sheet);
    }

    // <cols> comes before the rows, so how a sheet can be streamed turns on when its widths are
    // known. Where every column states one, that is now, and each row can go straight out. Where any
    // is measured it is after the last row, so the rows are held as xml until then. Limiting the
    // height of a row needs the widths too, and the row as elements to change, so a sheet that
    // measures widths and limits heights is not streamed at all.
    void StartStreaming(SheetContext sheet, StreamingSpreadsheetDocument? streamed, RowHeightLimit? heightLimit)
    {
        if (streamed == null)
        {
            return;
        }

        if (!measureWidths)
        {
            WriteColumns(sheet);
            sheet.StreamTo(streamed.StartWorksheet(sheet.WorksheetPart));
        }
        else if (heightLimit == null)
        {
            sheet.StreamTo(streamed.StartWorksheet(sheet.WorksheetPart, holdRows: true));
        }
    }

    void EmitPrintSettings(SpreadsheetDocument book, SheetContext sheet)
    {
        var options = Print ?? bookBuilder.Print;
        if (options == null)
        {
            return;
        }

        // Excel's defaults, written out because the header and footer print inside these margins.
        sheet.Worksheet.Append(
            new PageMargins
            {
                Left = 0.7,
                Right = 0.7,
                Top = 0.75,
                Bottom = 0.75,
                Header = 0.3,
                Footer = 0.3
            });

        if (options.Orientation != null ||
            options.PaperSize != null)
        {
            var setup = new PageSetup();
            if (options.PaperSize != null)
            {
                setup.PaperSize = (uint)options.PaperSize.Value;
            }

            if (options.Orientation != null)
            {
                setup.Orientation = ToOrientation(options.Orientation.Value);
            }

            sheet.Worksheet.Append(setup);
        }

        if (options.Header != null ||
            options.Footer != null)
        {
            var headerFooter = new HeaderFooter();
            if (options.Header != null)
            {
                headerFooter.Append(new OddHeader(HeaderFooterText(options.Header, nameof(options.Header))));
            }

            if (options.Footer != null)
            {
                headerFooter.Append(new OddFooter(HeaderFooterText(options.Footer, nameof(options.Footer))));
            }

            sheet.Worksheet.Append(headerFooter);
        }

        SetPrintArea(book, sheet);
    }

    static OrientationValues ToOrientation(PrintOrientation orientation)
    {
        if (orientation == PrintOrientation.Landscape)
        {
            return OrientationValues.Landscape;
        }

        return OrientationValues.Portrait;
    }

    // "&C" puts the text in the centre section. Any other & in it would be read as the start of a
    // header code - &P is the page number, &D the date - so a literal one is doubled.
    static string HeaderFooterText(string text, string member)
    {
        var escaped = $"&C{text.Replace("&", "&&")}";
        if (escaped.Length > maxHeaderFooterLength)
        {
            throw new($"PrintSetup.{member} is {escaped.Length} characters once escaped, and Excel holds at most {maxHeaderFooterLength} in a header or footer.");
        }

        return escaped;
    }

    // The print area is the sheet's own columns, all of them, down to whatever row is last used. A
    // banner is merged across the whole row (A1:XFD1), and left to work out the area itself Excel
    // can count that merge as used, printing page after empty page to the right of the data.
    void SetPrintArea(SpreadsheetDocument book, SheetContext sheet)
    {
        if (columns.Count == 0)
        {
            return;
        }

        var workbook = book.WorkbookPart!.Workbook!;
        // The typed setter places definedNames where CT_Workbook's sequence puts it (after <sheets>).
        var definedNames = workbook.DefinedNames ??= new();

        var lastColumn = SheetContext.GetColumnLetter(columns.Count - 1);
        // A sheet name is quoted in a reference, with any quote inside it doubled.
        var quotedName = $"'{name.Replace("'", "''")}'";
        definedNames.Append(
            new DefinedName($"{quotedName}!$A:${lastColumn}")
            {
                Name = "_xlnm.Print_Area",
                LocalSheetId = (uint)sheet.Index
            });
    }

    void RegisterMetadata()
    {
        var metadata = new List<(int Index, string PropertyName)>(columns.Count);
        for (var i = 0; i < columns.Count; i++)
        {
            metadata.Add((i + 1, columns[i].Name));
        }

        bookBuilder.RegisterSheetMetadata(name, metadata, Banner != null);
    }

    void ApplySheetProtection(SheetContext sheet)
    {
        var options = bookBuilder.Protection;
        if (options == null)
        {
            return;
        }

        var sheetProtection = new SheetProtection
        {
            Sheet = true,
            Password = ProtectionPasswordHasher.Hash(options.Password),
            Objects = options.Objects,
            Scenarios = options.Scenarios,
            FormatCells = options.FormatCells,
            FormatColumns = options.FormatColumns,
            FormatRows = options.FormatRows,
            InsertColumns = options.InsertColumns,
            InsertRows = options.InsertRows,
            InsertHyperlinks = options.InsertHyperlinks,
            DeleteColumns = options.DeleteColumns,
            DeleteRows = options.DeleteRows,
            SelectLockedCells = options.SelectLockedCells,
            SelectUnlockedCells = options.SelectUnlockedCells,
            Sort = options.Sort,
            AutoFilter = options.AutoFilter,
            PivotTables = options.PivotTables
        };
        sheet.Worksheet.InsertAfter(sheetProtection, sheet.SheetData);
    }

    // Renders the merged instruction row above the header. Runs before CreateHeadings so the
    // banner occupies row 1 and the header/data rows stay in ascending order in SheetData.
    void CreateBanner(SheetContext sheet)
    {
        if (Banner == null)
        {
            return;
        }

        var cell = sheet.GetCell(0, 0);
        var style = new CellStyle
        {
            Alignment =
            {
                Horizontal = HorizontalAlignmentValues.Left,
                Vertical = VerticalAlignmentValues.Top,
                WrapText = true
            }
        };
        if (bookBuilder.IsProtected)
        {
            // A protected sheet leaves the banner read-only — instructions are not meant to be
            // edited. Data columns opt back in to editable via their (un)Locked handling.
            style.Locked = true;
        }

        if (Banner.Render == null)
        {
            SetCellValue(cell, Banner.Text!);
        }
        else
        {
            Banner.Render(cell);
        }

        Banner.Style?.Invoke(style);
        // The banner spans every column (merged), so its text must not drive any single
        // column's width.
        CommitStyle(cell, style, columnIndex: null);
        ResizeBannerRow(cell);
    }

    // Spans the banner cell across the entire spreadsheet row (A1:XFD1) rather than only the
    // declared data columns. Excel needs the anchor cell (A1) plus a merge region; the cells
    // it merges over can stay absent. Merging the whole row keeps the banner reading as a
    // single horizontal stripe even when the user adds columns past the declared ones, and it
    // makes the single-column case work too — a 1x1 merge would be invalid, but 1xN where N is
    // the full row width is fine.
    void MergeBanner(SheetContext sheet)
    {
        if (Banner == null)
        {
            return;
        }

        var lastColumn = SheetContext.GetColumnLetter(maxExcelColumnIndex);
        var mergeCells = new MergeCells
        {
            Count = 1
        };
        mergeCells.Append(
            new MergeCell
            {
                Reference = $"A1:{lastColumn}1"
            });

        // mergeCells must sit after sheetData/sheetProtection/autoFilter but before the
        // conditionalFormatting and dataValidations that are appended later.
        var worksheet = sheet.Worksheet;
        OpenXmlElement? anchor = worksheet.GetFirstChild<AutoFilter>();
        anchor ??= worksheet.GetFirstChild<SheetProtection>();
        anchor ??= sheet.SheetData;
        worksheet.InsertAfter(mergeCells, anchor);
    }

    // Merged cells do not auto-size their row in Excel, so a multi-line banner would be clipped
    // at the default single-line height. The banner is merged across the entire row (A1:XFD1),
    // so text never wraps on the cell boundary — only on its explicit newlines. The line count
    // is therefore just `text.Split('\n').Length`; no chars-per-line / word-wrap estimation is
    // required, which is why the previous EstimateBannerLines / CountWrappedLines machinery
    // could be deleted.
    void ResizeBannerRow(Cell cell)
    {
        var fontSize = BannerFontSize();
        var text = string.Concat(EnumerateCellTexts(cell));
        var lines = text.AsSpan().Count('\n') + 1;
        var height = lines * (fontSize + 4);

        if (Banner!.MaxHeight is { } max &&
            height > max)
        {
            height = max;
        }

        if (height > maxExcelRowHeight)
        {
            height = maxExcelRowHeight;
        }

        if (Math.Abs(height - defaultRowHeight) < 0.01)
        {
            // A single default-font line needs no explicit height — Excel's default row height
            // already fits it, so leave the row attribute off.
            return;
        }

        var row = (Row)cell.Parent!;
        row.Height = height;
        row.CustomHeight = true;
    }

    double BannerFontSize()
    {
        var size = defaultExcelFontSize;
        ProbeFontSize(bookBuilder.GlobalStyle, ref size);
        ProbeFontSize(Banner!.Style, ref size);
        return size;
    }

    void CreateHeadings(SheetContext sheet)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];

            var cell = sheet.GetCell(BannerRows, i);

            SetCellValue(cell, column.Heading);
            var style = new CellStyle();
            ApplyHeadingStyling(column, style);
            if (column.Heading.AsSpan().IndexOfAny('\n', '\r') >= 0)
            {
                style.Alignment.WrapText = true;
            }
            CommitStyle(cell, style, i);
        }
    }

    void ApplyHeadingStyling(ColumnConfig<TModel> column, CellStyle style)
    {
        style.Font.Bold = true;
        bookBuilder.HeadingStyle?.Invoke(style);
        column.HeadingStyle?.Invoke(style);
    }

    void ResizeColumn(int index, ColumnConfig<TModel> columnConfig, double autoWidth)
    {
        var resultMinColumnWidth = minColumnWidth ?? bookBuilder.DefaultMinColumnWidth;
        var resultMaxColumnWidth = maxColumnWidth ?? bookBuilder.DefaultMaxColumnWidth;
        int width;
        if (columnConfig.Width == null)
        {
            width = (int)Math.Round(autoWidth);
            width += 1;

            if (columnConfig.IsEnumerable)
            {
                width += 5;
            }

            var effectiveMin = columnConfig.MinWidth ?? resultMinColumnWidth;
            if (effectiveMin is { } min && width < min)
            {
                width = min;
            }

            if (columnConfig.MaxWidth is { } max && width > max)
            {
                width = max;
            }

            if (width > resultMaxColumnWidth)
            {
                width = resultMaxColumnWidth;
            }
        }
        else
        {
            width = columnConfig.Width.Value;
        }

        finalColumnWidths[index] = width;
    }

    void AutoSizeColumns()
    {
        for (var index = 0; index < columns.Count; index++)
        {
            ResizeColumn(index, columns[index], autoWidths[index]);
        }
    }

    async Task PopulateData(SheetContext sheet, RowHeightLimit? heightLimit, Cancel cancel)
    {
        var columnIndexesByName = new Dictionary<string, int>(columns.Count);
        for (var i = 0; i < columns.Count; i++)
        {
            columnIndexesByName[columns[i].Name] = i;
        }

        // Every cell with no callback to style it. A callback can keep the style it is given, so a
        // cell with one gets its own.
        var sharedStyle = new CellStyle();

        var itemIndex = 0;
        await foreach (var item in data.WithCancellation(cancel))
        {
            var rowIndex = itemIndex + 1 + BannerRows; // +1 to skip heading, plus any banner

            for (var columnIndex = 0; columnIndex < columns.Count; columnIndex++)
            {
                var column = columns[columnIndex];
                var cell = sheet.GetCell(rowIndex, columnIndex);
                CellStyle style;
                if (bookBuilder.GlobalStyle == null &&
                    column.CellStyle == null)
                {
                    style = sharedStyle;
                    style.Reset();
                }
                else
                {
                    style = new();
                }

                style.Alignment.Horizontal = HorizontalAlignmentValues.Left;
                style.Alignment.Vertical = VerticalAlignmentValues.Top;
                style.Alignment.WrapText = true;
                if (bookBuilder.IsProtected)
                {
                    style.Locked = column.Locked ?? false;
                }

                // Avoid the box from GetValue when nobody downstream needs the boxed value.
                var canSkipBox = column.Formula == null &&
                                 column is
                                 {
                                     TypedEnumWriter: not null,
                                     Render: null,
                                     CellStyle: null
                                 };

                var value = canSkipBox ? null : column.GetValue(item);

                if (column.Formula != null)
                {
                    var context = new FormulaContext<TModel>(columnIndexesByName, rowIndex + 1);
                    var formula = column.Formula(item, context);
                    SetCellFormula(cell, formula);
                    if (column.Format != null)
                    {
                        style.NumberFormat = column.Format;
                    }
                }
                else if (column is
                         {
                             TypedEnumWriter: not null,
                             Render: null
                         })
                {
                    column.TypedEnumWriter(item, cell, column);
                }
                else
                {
                    SetCellValue(cell, sheet, style, value, column, item);
                }

                if (bookBuilder.UseAlternatingRowColors &&
                    rowIndex % 2 == 1)
                {
                    style.BackgroundColor = bookBuilder.AlternateRowColor!;
                }

                column.CellStyle?.Invoke(style, item, value);
                CommitStyle(cell, style, columnIndex);
            }

            if (heightLimit is { } limit &&
                sheet is { IsStreamed: true, CurrentRow: { } row })
            {
                LimitRowHeight(row, limit);
            }

            await sheet.CompleteRow(cancel);
            itemIndex++;
        }
    }

    // The last thing done to a cell: the global style goes over whatever the cell was given,
    // the result becomes the cell's style index, and the cell is measured for its column.
    void CommitStyle(Cell cell, CellStyle style, int? columnIndex)
    {
        bookBuilder.GlobalStyle?.Invoke(style);
        cell.StyleIndex = styleManager!.GetOrCreateStyleIndex(style);

        if (columnIndex is { } index &&
            measureWidths)
        {
            var length = displayLength;
            if (length < 0)
            {
                length = GetCellContentLength(cell);
            }

            var estimated = length * CharWidthFactor(style) + 2;
            if (estimated > autoWidths[index])
            {
                autoWidths[index] = estimated;
            }
        }

        displayLength = -1;
    }

    SheetContext BuildSheet(SpreadsheetDocument book)
    {
        styleManager = bookBuilder.StyleManager;

        var workbookPart = book.WorkbookPart!;
        var worksheetPart = workbookPart.AddNewPart<WorksheetPart>(RelationshipIds.Next(workbookPart, "rIdSheet"));
        worksheetPart.Worksheet = new(new SheetData());

        var sheets = workbookPart.Workbook!.Sheets!;
        var index = sheets.Count();
        sheets.Append(
            new Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = (uint)(index + 1),
                Name = name
            });

        return new(worksheetPart, index);
    }

    void FreezeHeader(SheetContext sheet)
    {
        // Frozen rows are always contiguous from the top, so freezing the header necessarily
        // freezes any banner above it. A banner with Freeze=false therefore frees the whole top
        // region (the header cannot stay pinned while the banner above it scrolls).
        var freezeRows = Banner is { Freeze: false } ? 0 : 1 + BannerRows;

        // Every sheet gets a view, frozen or not. Given a sheet with no view, Excel on a scaled
        // display opens a row that has a fixed height - the banner's - shorter than it was written
        // (75pt as 60pt at 125%), which cuts off the banner's last lines.
        var view = new SheetView
        {
            WorkbookViewId = 0
        };

        if (freezeRows > 0)
        {
            view.Append(
                new Pane
                {
                    VerticalSplit = freezeRows,
                    TopLeftCell = $"A{freezeRows + 1}",
                    ActivePane = PaneValues.BottomLeft,
                    State = PaneStateValues.Frozen
                });
        }

        // Only the first sheet is selected. Excel opens a workbook with more than one selected tab
        // as a group - "[Group]" in the title bar - and an edit made to one sheet lands on all of
        // them.
        if (sheet.Index == 0)
        {
            view.TabSelected = true;
        }

        // The typed setter places sheetViews where CT_Worksheet's sequence puts it.
        sheet.Worksheet.SheetViews = new(view);
    }

    static void SetCellValue(Cell cell, object value)
    {
        switch (value)
        {
            case bool b:
                cell.DataType = CellValues.Boolean;
                // Excel's spec for t="b" cells requires "1"/"0"; OpenXml's CellValue(bool)
                // ctor writes "true"/"false" (XmlConvert.ToString), which Excel itself
                // tolerates but downstream readers (and formulas like COUNTIF) may not.
                cell.AppendChild(new CellValue(b ? "1" : "0"));
                break;
            case DateTime dt:
                cell.AppendChild(new CellValue(ExcelDate.ToSerial(dt).ToString(CultureInfo.InvariantCulture)));
                break;
            case double d:
                cell.AppendChild(new CellValue(d.ToString(CultureInfo.InvariantCulture)));
                break;
            default:
                cell.DataType = CellValues.InlineString;
                cell.AppendChild(new InlineString(BuildText(value.ToString() ?? "")));
                break;
        }
    }

    static void SetCellFormula(Cell cell, string formula)
    {
        var text = formula.StartsWith('=') ? formula[1..] : formula;
        cell.AppendChild(new CellFormula(text));
    }

    static void SetCellValue(Cell cell, string value) =>
        CellWrite.String(cell, value);

    static Text BuildText(string value) =>
        CellWrite.BuildText(value);

    static void SetCellHtml(Cell cell, string value) =>
        CellWrite.Html(cell, value);

    static void SetCellList(Cell cell, IReadOnlyList<string> items)
    {
        cell.DataType = CellValues.InlineString;
        var inlineString = new InlineString();
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                inlineString.Append(new Run(BuildText("\n")));
            }

            inlineString.Append(
                new Run(
                    new RunProperties(new Bold()),
                    BuildText("● ")));
            inlineString.Append(new Run(BuildText(items[i])));
        }

        cell.AppendChild(inlineString);
    }

    static void SetCellLink(Cell cell, SheetContext sheet, CellStyle style, Link link)
    {
        var display = link.Text ?? link.Url;
        cell.DataType = CellValues.InlineString;
        cell.AppendChild(new InlineString(BuildText(display)));

        var rel = sheet.WorksheetPart.AddHyperlinkRelationship(new(link.Url, UriKind.RelativeOrAbsolute), true, sheet.RelationshipIds.Next("rIdLink"));
        var hyperlinks = sheet.Worksheet.GetFirstChild<Hyperlinks>();
        if (hyperlinks == null)
        {
            hyperlinks = new();
            sheet.Worksheet.InsertAfter(hyperlinks, sheet.SheetData);
        }

        hyperlinks.Append(
            new Hyperlink
            {
                Reference = cell.CellReference,
                Id = rel.Id
            });

        style.Font.Color = "0563C1";
        style.Font.Underline = true;
    }

    static void SetCellLinkList(Cell cell, SheetContext sheet, List<string> items, string? hyperlinkUrl)
    {
        cell.DataType = CellValues.InlineString;
        var inlineString = new InlineString();
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                inlineString.Append(new Run(BuildText("\n")));
            }

            inlineString.Append(
                new Run(
                    new RunProperties(new Bold()),
                    BuildText("● ")));
            inlineString.Append(
                new Run(
                    // CT_RPrElt requires color before u; the rgb must be 8-digit ARGB.
                    new RunProperties(
                        new Color
                        {
                            Rgb = "FF0563C1"
                        },
                        new Underline()),
                    BuildText(items[i])));
        }

        cell.AppendChild(inlineString);

        if (hyperlinkUrl == null)
        {
            return;
        }

        var rel = sheet.WorksheetPart.AddHyperlinkRelationship(new(hyperlinkUrl, UriKind.RelativeOrAbsolute), true, sheet.RelationshipIds.Next("rIdLink"));
        var hyperlinks = sheet.Worksheet.GetFirstChild<Hyperlinks>();
        if (hyperlinks == null)
        {
            hyperlinks = new();
            sheet.Worksheet.InsertAfter(hyperlinks, sheet.SheetData);
        }

        hyperlinks.Append(
            new Hyperlink
            {
                Reference = cell.CellReference,
                Id = rel.Id
            });
    }

    void ApplyFilter(SheetContext sheet, int firstColumn, int lastColumn)
    {
        if (sheet.RowCount == 0)
        {
            return;
        }

        var firstCol = SheetContext.GetColumnLetter(firstColumn);
        var lastCol = SheetContext.GetColumnLetter(lastColumn);
        var reference = $"{firstCol}{BannerRows + 1}:{lastCol}{sheet.RowCount}";
        sheet.Worksheet
            .InsertAfter(
                new AutoFilter
                {
                    Reference = reference
                },
                sheet.SheetData);
    }

    // The width a column gets when nothing in it is wider.
    const double minAutoWidth = 8;

    static double CharWidthFactor(CellStyle style)
    {
        // Per-char width factor for default Calibri 11 regular. Scaled up for larger fonts
        // (linear in point size) and bold text (~5% wider). Without this, columns sized for
        // bold headings or non-default font sizes clip to "########".
        const double baseFactor = 1.1;
        var size = style.Font.Size ?? defaultExcelFontSize;
        var factor = baseFactor * (size / defaultExcelFontSize);
        if (style.Font.Bold)
        {
            factor *= 1.05;
        }

        return factor;
    }

    // Excel's limit on a list typed into a data validation, quotes included.
    const int maxListFormulaLength = 255;

    /// <summary>
    /// The inline list a dropdown is written as: <c>"a,b,c"</c>. Returns <c>null</c> for a list
    /// that cannot be written that way.
    /// </summary>
    /// <remarks>
    /// The comma is the separator and there is no escaping it, so a value with one in it would
    /// be offered as two entries, neither of them the value in the cell. And Excel takes at most
    /// 255 characters: given more it reports the workbook as damaged and drops the validation.
    /// A quote is the one thing that can be escaped, by doubling it.
    /// </remarks>
    internal static string? BuildListFormula(IReadOnlyList<string> values)
    {
        var builder = new StringBuilder("\"");
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            if (value.Contains(','))
            {
                return null;
            }

            if (index > 0)
            {
                builder.Append(',');
            }

            builder.Append(value.Replace("\"", "\"\""));
            if (builder.Length >= maxListFormulaLength)
            {
                return null;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    // A column whose values cannot be written as an inline list goes without the dropdown. Most
    // such lists were never asked for - every enum column is given one - and a workbook without
    // a dropdown is better than one Excel has to repair. Cleared before anything reads the list,
    // so the messages and the other validations all see a column that has none.
    void DropListsWithNoFormula()
    {
        foreach (var column in columns)
        {
            if (column.AllowedValues is { Count: > 0 } values &&
                BuildListFormula(values) == null)
            {
                column.AllowedValues = null;
            }
        }
    }

    // A sheet with a DateTime or DateOnly column needs ValueRenderer.UnrepresentableDates, whatever
    // its data, so an export fails the first time it is built rather than the first time it meets a
    // date before 1900. A template sheet has no data, so it writes no dates.
    void ThrowIfUnrepresentableDatesNotSet()
    {
        if (ValueRenderer.UnrepresentableDatesSet ||
            typeof(TModel) == typeof(TemplateRow))
        {
            return;
        }

        if (columns.Any(_ => _.Formula == null &&
                             _.Temporal is TemporalKind.Date or TemporalKind.DateTime))
        {
            throw ValueRenderer.UnrepresentableDatesNotSet();
        }
    }

    void ValidateFormulaColumnWidths()
    {
        foreach (var column in columns)
        {
            if (column.Formula == null)
            {
                continue;
            }

            if (column.MinWidth != null ||
                column.MaxWidth != null)
            {
                throw new($"Column '{column.Name}': formula columns cannot use MinWidth/MaxWidth — Excel calculates the value at open time, so auto-sizing has no rendered text to measure. Set Width explicitly.");
            }

            if (column.Width == null)
            {
                throw new($"Column '{column.Name}': formula columns must set Width explicitly — Excel calculates the value at open time, so auto-sizing has no rendered text to measure.");
            }
        }
    }

    void RecordDateDisplayLength(DateTime value, string format) =>
        displayLength = value.ToString(format, ValueRenderer.Culture).Length;

    // A date Excel can hold is written as its serial, with the format as the cell's number
    // format. One before its earliest date is handled as ValueRenderer.UnrepresentableDates says.
    void SetDateCellValue(Cell cell, CellStyle style, ColumnConfig<TModel> column, DateTime value, string format)
    {
        if (value >= ExcelDate.Min)
        {
            style.NumberFormat = format;
            SetCellValue(cell, value);
            RecordDateDisplayLength(value, format);
            return;
        }

        // A date in a column not typed as one, such as a dictionary column of object, gets here
        // without the check in AddSheet, and the getter throws where the setting was never made.
        var render = ValueRenderer.UnrepresentableDates.Render;
        if (render == null)
        {
            throw new($"Column '{column.Name}': {value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} is before 1900-01-01, the earliest date Excel can show. Set ValueRenderer.UnrepresentableDates to write something else in its place.");
        }

        var text = render(value, format);
        if (!string.IsNullOrEmpty(text))
        {
            SetCellValue(cell, text);
        }
    }

    // The length of what a cell holds: its runs where it has any, else its text, else its value.
    // Walked child by child rather than through the typed accessors (cell.InlineString and the
    // like), each of which allocates, and this is asked of every cell.
    static int GetCellContentLength(Cell cell)
    {
        InlineString? inline = null;
        CellValue? cellValue = null;
        for (var child = cell.FirstChild; child != null; child = child.NextSibling())
        {
            if (child is InlineString inlineChild)
            {
                inline ??= inlineChild;
            }
            else if (child is CellValue valueChild)
            {
                cellValue ??= valueChild;
            }
        }

        if (inline != null)
        {
            var length = 0;
            var hasRuns = false;
            Text? text = null;
            for (var child = inline.FirstChild; child != null; child = child.NextSibling())
            {
                if (child is Run run)
                {
                    hasRuns = true;
                    length += GetRunTextLength(run);
                }
                else if (child is Text textChild)
                {
                    text ??= textChild;
                }
            }

            if (hasRuns)
            {
                return length;
            }

            if (text != null)
            {
                return text.Text.Length;
            }
        }

        return cellValue?.Text.Length ?? 0;
    }

    static int GetRunTextLength(Run run)
    {
        for (var child = run.FirstChild; child != null; child = child.NextSibling())
        {
            if (child is Text text)
            {
                return text.Text.Length;
            }
        }

        return 0;
    }

    void ResizeRows(SheetContext sheet)
    {
        if (finalColumnWidths.Count <= 0 && columnLevelStyles.Count <= 0)
        {
            return;
        }

        var indices = finalColumnWidths.Keys
            .Concat(columnLevelStyles.Keys)
            .Distinct()
            .OrderBy(_ => _);

        var cols = new Columns();
        foreach (var index in indices)
        {
            var col = new Column
            {
                Min = (uint)(index + 1),
                Max = (uint)(index + 1),
            };

            if (finalColumnWidths.TryGetValue(index, out var width))
            {
                col.Width = width;
                col.CustomWidth = true;
            }

            if (columnLevelStyles.TryGetValue(index, out var styleIndex))
            {
                col.Style = styleIndex;
            }

            cols.Append(col);
        }

        sheet.Worksheet.InsertBefore(cols, sheet.SheetData);
    }

    void BuildColumnLevelStyles()
    {
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            var hasFormat = column.Format != null;
            var hasLockOverride = bookBuilder.IsProtected;

            if (!hasFormat && !hasLockOverride)
            {
                continue;
            }

            var style = new CellStyle();
            if (hasFormat)
            {
                style.NumberFormat = column.Format;
            }

            if (hasLockOverride)
            {
                style.Locked = column.Locked ?? false;
            }

            columnLevelStyles[i] = styleManager!.GetOrCreateStyleIndex(style);
        }
    }

    void EmitConditionalFormatting(SheetContext sheet)
    {
        var validationFirstRow = 2 + BannerRows;
        var validationLastRow = ComputeValidationLastRow(sheet);
        if (validationLastRow < validationFirstRow)
        {
            return;
        }

        uint? dxfId = null;
        var priority = 1;
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (!column.Required)
            {
                continue;
            }

            dxfId ??= styleManager!.GetOrCreateDxfFillIndex(requiredHighlightColor);
            var letter = SheetContext.GetColumnLetter(i);
            var sqref = $"{letter}{validationFirstRow}:{letter}{validationLastRow}";
            var cf = new ConditionalFormatting
            {
                SequenceOfReferences = new()
                {
                    InnerText = sqref
                }
            };
            var rule = new ConditionalFormattingRule
            {
                Type = ConditionalFormatValues.ContainsBlanks,
                Priority = priority++,
                FormatId = dxfId
            };
            rule.Append(new Formula($"LEN(TRIM({letter}{validationFirstRow}))=0"));
            cf.Append(rule);
            AppendBeforeHyperlinks(sheet, cf);
        }
    }

    // conditionalFormatting and dataValidations must precede <hyperlinks> in the CT_Worksheet
    // sequence. Link cells insert <hyperlinks> right after <sheetData> during PopulateData, so a
    // plain Append here would land after it and make Excel flag the sheet for repair. Insert ahead
    // of the hyperlinks element when one is present; otherwise append as before.
    static void AppendBeforeHyperlinks(SheetContext sheet, OpenXmlElement element)
    {
        var hyperlinks = sheet.Worksheet.GetFirstChild<Hyperlinks>();
        if (hyperlinks == null)
        {
            sheet.Worksheet.Append(element);
        }
        else
        {
            sheet.Worksheet.InsertBefore(element, hyperlinks);
        }
    }

    void EmitDataValidations(SheetContext sheet)
    {
        var validationFirstRow = 2 + BannerRows;
        var validationLastRow = ComputeValidationLastRow(sheet);
        if (validationLastRow < validationFirstRow)
        {
            return;
        }

        DataValidations? validations = null;
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (column is
                {
                    HasValidation: false,
                    HasInputMessage: false
                })
            {
                continue;
            }

            var letter = SheetContext.GetColumnLetter(i);
            var firstCell = $"{letter}{validationFirstRow}";
            var sqref = $"{firstCell}:{letter}{validationLastRow}";
            var validation = BuildDataValidation(column, sqref, firstCell, AutoInputMessages);
            if (validation == null)
            {
                continue;
            }

            validations ??= new();
            validations.Append(validation);
        }

        if (validations == null)
        {
            return;
        }

        var count = 0u;
        foreach (var _ in validations.Elements<DataValidation>())
        {
            count++;
        }

        validations.Count = count;
        AppendBeforeHyperlinks(sheet, validations);
    }

    // Notes are anchored to the heading cell of each column that declares one. They survive
    // sheet protection (unlike an input-message tooltip, which only shows on an editable cell)
    // and are the natural place to explain a constraint or why a column is locked. A legacy
    // note needs three things: a comments part (the text), a VML drawing part (the box shape),
    // and a <legacyDrawing> on the worksheet pointing at the VML.
    void EmitComments(SheetContext sheet)
    {
        List<(int Index, string Reference, string Text)>? notes = null;
        for (var i = 0; i < columns.Count; i++)
        {
            var text = columns[i].Note;
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            notes ??= [];
            notes.Add((i, $"{SheetContext.GetColumnLetter(i)}{BannerRows + 1}", text));
        }

        if (notes == null)
        {
            return;
        }

        var worksheetPart = sheet.WorksheetPart;

        var commentList = new CommentList();
        foreach (var note in notes)
        {
            var comment = new Comment
            {
                Reference = note.Reference,
                AuthorId = 0U
            };
            comment.Append(
                new CommentText(
                    new Run(
                        new Text(note.Text)
                        {
                            Space = SpaceProcessingModeValues.Preserve
                        })));
            commentList.Append(comment);
        }

        var commentsPart = worksheetPart.AddNewPart<WorksheetCommentsPart>(sheet.RelationshipIds.Named("rIdComments"));
        // A single empty author keeps the note body clean — Excel shows just the text, with no
        // "Author:" prefix — while still satisfying the schema's required authors list.
        commentsPart.Comments = new(new Authors(new Author("")), commentList);

        var vmlPart = worksheetPart.AddNewPart<VmlDrawingPart>(sheet.RelationshipIds.Named("rIdVml"));
        WriteCommentVml(vmlPart, notes, BannerRows);

        sheet.Worksheet.Append(
            new LegacyDrawing
            {
                Id = worksheetPart.GetIdOfPart(vmlPart)
            });
    }

    static void WriteCommentVml(VmlDrawingPart part, List<(int Index, string Reference, string Text)> notes, int rowOffset)
    {
        var builder = new StringBuilder();
        builder.Append(
            """
            <xml xmlns:v="urn:schemas-microsoft-com:vml" xmlns:o="urn:schemas-microsoft-com:office:office" xmlns:x="urn:schemas-microsoft-com:office:excel"><o:shapelayout v:ext="edit"><o:idmap v:ext="edit" data="1"/></o:shapelayout><v:shapetype id="_x0000_t202" coordsize="21600,21600" o:spt="202" path="m,l,21600r21600,l21600,xe"><v:stroke joinstyle="miter"/><v:path gradientshapeok="t" o:connecttype="rect"/></v:shapetype>
            """);

        var shapeId = 1025;
        foreach (var note in notes)
        {
            var column = note.Index;
            var zIndex = shapeId - 1024;
            // The box is anchored a couple of columns to the right of the heading and stays
            // hidden until the cell is hovered, matching how Excel itself emits notes.
            builder.Append(
                $"""
                 <v:shape id="_x0000_s{shapeId}" type="#_x0000_t202" style="position:absolute;width:108pt;height:60pt;z-index:{zIndex};visibility:hidden" fillcolor="#ffffe1" o:insetmode="auto"><v:fill color2="#ffffe1"/><v:shadow on="t" color="black" obscured="t"/><v:path o:connecttype="none"/><v:textbox style="mso-direction-alt:auto"><div style="text-align:left"></div></v:textbox><x:ClientData ObjectType="Note"><x:MoveWithCells/><x:SizeWithCells/><x:Anchor>{column + 1}, 15, {rowOffset}, 2, {column + 3}, 15, {rowOffset + 4}, 16</x:Anchor><x:AutoFill>False</x:AutoFill><x:Row>{rowOffset}</x:Row><x:Column>{column}</x:Column></x:ClientData></v:shape>
                 """);
            shapeId++;
        }

        builder.Append("</xml>");

        using var stream = part.GetStream(FileMode.Create);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(builder.ToString());
    }

    int ComputeValidationLastRow(SheetContext sheet)
    {
        var headerRow = 1 + BannerRows;
        var dataRowCount = Math.Max(0, sheet.RowCount - headerRow);
        return headerRow + dataRowCount + templateRowCount;
    }

    static DataValidation? BuildDataValidation(ColumnConfig<TModel> column, string sqref, string firstCell, bool autoInputMessages)
    {
        var validation = new DataValidation
        {
            SequenceOfReferences = new()
            {
                InnerText = sqref
            }
        };

        var hasValidation = false;

        if (column.AllowedValues is { Count: > 0 } values)
        {
            hasValidation = true;
            validation.Type = DataValidationValues.List;
            validation.Formula1 = new(BuildListFormula(values)!);
        }
        else if (column.NumericMin.HasValue ||
                 column.NumericMax.HasValue)
        {
            hasValidation = true;
            validation.Type = DataValidationValues.Decimal;
            ApplyRangeOperator(validation, column.NumericMin, column.NumericMax);
        }
        else if (column.DateMin.HasValue ||
                 column.DateMax.HasValue)
        {
            hasValidation = true;
            validation.Type = DataValidationValues.Date;
            ApplyRangeOperator(
                validation,
                column.DateMin is { } min ? (decimal)ExcelDate.ToSerial(min) : null,
                column.DateMax is { } max ? (decimal)ExcelDate.ToSerial(max) : null);
        }
        else if (column.HasDateValidation)
        {
            // A date column with no explicit range still enforces date-ness: constrain it to
            // Excel's full supported date span so manually-typed text is rejected (the same role
            // ISNUMBER plays for numeric columns) while any real date the user picks is accepted.
            hasValidation = true;
            validation.Type = DataValidationValues.Date;
            ApplyRangeOperator(
                validation,
                (decimal)ExcelDate.ToSerial(ExcelDate.Min),
                (decimal)ExcelDate.ToSerial(ExcelDate.Max));
        }
        else if (column.HasNumericValidation)
        {
            hasValidation = true;
            validation.Type = DataValidationValues.Custom;
            validation.Formula1 = new($"ISNUMBER({firstCell})");
        }
        else if (column.Required)
        {
            // No type-specific constraint, but the column is required — block blank entries
            // (empty or whitespace-only) via a custom validation.
            hasValidation = true;
            validation.Type = DataValidationValues.Custom;
            validation.Formula1 = new($"LEN(TRIM({firstCell}))>0");
        }

        if (!hasValidation && !column.HasInputMessage)
        {
            return null;
        }

        if (hasValidation)
        {
            validation.AllowBlank = !column.Required;
            // Without ShowErrorMessage, Excel renders the dropdown but silently
            // accepts manually-typed invalid values. Force it on so the configured
            // (or default Stop) error popup actually fires.
            validation.ShowErrorMessage = true;
            validation.ErrorTitle = column.ErrorTitle ?? "Invalid value";
            validation.Error = column.ErrorMessage ?? BuildDefaultErrorMessage(column);
            if (column.ErrorStyle is { } errorStyle)
            {
                validation.ErrorStyle = ToOpenXmlErrorStyle(errorStyle);
            }
        }

        if (column.HasInputMessage)
        {
            validation.ShowInputMessage = true;
            if (column.InputTitle != null)
            {
                validation.PromptTitle = column.InputTitle;
            }

            if (column.InputMessage != null)
            {
                validation.Prompt = column.InputMessage;
            }
        }
        else if (autoInputMessages &&
                 hasValidation &&
                 !column.DisableInputMessage &&
                 BuildDefaultInputMessage(column) is { } autoPrompt)
        {
            // The column carries a constraint but the author hasn't written an input hint.
            // Surface the rule proactively so the editor sees it on cell select, not just
            // after tripping the error popup.
            validation.ShowInputMessage = true;
            validation.Prompt = autoPrompt;
        }

        return validation;
    }

    static DataValidationErrorStyleValues ToOpenXmlErrorStyle(ValidationErrorStyle style) =>
        style switch
        {
            ValidationErrorStyle.Warning => DataValidationErrorStyleValues.Warning,
            ValidationErrorStyle.Information => DataValidationErrorStyleValues.Information,
            _ => DataValidationErrorStyleValues.Stop
        };

    static string BuildDefaultErrorMessage(ColumnConfig<TModel> column)
    {
        if (column.AllowedValues is { Count: > 0 } values)
        {
            const int previewCount = 5;
            string preview;
            if (values.Count <= previewCount)
            {
                preview = string.Join(", ", values);
            }
            else
            {
                preview = string.Join(", ", values.Take(previewCount)) + ", …";
            }

            return $"Must be one of: {preview}.";
        }

        if (column is { NumericMin: not null, NumericMax: not null })
        {
            return $"Must be a number between {Num(column.NumericMin.Value)} and {Num(column.NumericMax.Value)}.";
        }

        if (column.NumericMin.HasValue)
        {
            return $"Must be a number greater than or equal to {Num(column.NumericMin.Value)}.";
        }

        if (column.NumericMax.HasValue)
        {
            return $"Must be a number less than or equal to {Num(column.NumericMax.Value)}.";
        }

        if (column is { DateMin: not null, DateMax: not null })
        {
            return $"Must be a date between {Day(column.DateMin.Value)} and {Day(column.DateMax.Value)}.";
        }

        if (column.DateMin.HasValue)
        {
            return $"Must be a date on or after {Day(column.DateMin.Value)}.";
        }

        if (column.DateMax.HasValue)
        {
            return $"Must be a date on or before {Day(column.DateMax.Value)}.";
        }

        if (column.HasDateValidation)
        {
            // Word the message for the actual temporal kind and surface the column's display
            // format so the user sees exactly what to type. Data-bound sheets leave Format
            // null and fall back at render time, so apply the same fallback here.
            var noun = column.Temporal switch
            {
                TemporalKind.Time => "time",
                TemporalKind.Date => "date",
                _ => "date and time"
            };

            if (EffectiveDateFormat(column) is {Length: > 0} format)
            {
                return
                    $"""
                     Must be a valid {noun}.
                     {format}
                     """;
            }

            return $"Must be a valid {noun}.";
        }

        if (column.HasNumericValidation)
        {
            return "Must be a number.";
        }

        if (column.Required)
        {
            return "This field is required.";
        }

        return "Invalid value.";

        static string Num(decimal value) =>
            value.ToString(CultureInfo.InvariantCulture);

        static string Day(DateTime value) =>
            value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Guidance text shown proactively as the cell's input hint, derived from the column's
    /// constraint. Mirrors <see cref="BuildDefaultErrorMessage"/> but phrased as instruction,
    /// and returns <c>null</c> for the bare <c>ISNUMBER</c> type check — that a numeric column
    /// holds numbers is self-evident, so nagging about it on every cell select is noise.
    /// </summary>
    static string? BuildDefaultInputMessage(ColumnConfig<TModel> column)
    {
        if (column.AllowedValues is { Count: > 0 } values)
        {
            const int previewCount = 5;
            var preview = values.Count <= previewCount
                ? string.Join(", ", values)
                : string.Join(", ", values.Take(previewCount)) + ", …";
            return $"Select one of: {preview}";
        }

        if (column is { NumericMin: not null, NumericMax: not null })
        {
            return $"Number between {Num(column.NumericMin.Value)} and {Num(column.NumericMax.Value)}";
        }

        if (column.NumericMin.HasValue)
        {
            return $"Number greater than or equal to {Num(column.NumericMin.Value)}";
        }

        if (column.NumericMax.HasValue)
        {
            return $"Number less than or equal to {Num(column.NumericMax.Value)}";
        }

        if (column is { DateMin: not null, DateMax: not null })
        {
            return $"Date between {Day(column.DateMin.Value)} and {Day(column.DateMax.Value)}";
        }

        if (column.DateMin.HasValue)
        {
            return $"Date on or after {Day(column.DateMin.Value)}";
        }

        if (column.DateMax.HasValue)
        {
            return $"Date on or before {Day(column.DateMax.Value)}";
        }

        if (column.HasDateValidation &&
            EffectiveDateFormat(column) is {Length: > 0} format)
        {
            // Unlike the bare ISNUMBER check, the expected format is not self-evident,
            // so surface it before the user trips the error popup.
            var noun = column.Temporal switch
            {
                TemporalKind.Time => "Time",
                TemporalKind.Date => "Date",
                _ => "Date and time"
            };
            return $"{noun} as {format}";
        }

        if (column.Required)
        {
            return "Required field";
        }

        return null;

        static string Num(decimal value) =>
            value.ToString(CultureInfo.InvariantCulture);

        static string Day(DateTime value) =>
            value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The format a temporal column's values are actually rendered with: the explicit column
    /// <see cref="ColumnConfig{TModel}.Format"/>, or the <see cref="ValueRenderer"/> default
    /// for the column's temporal kind.
    /// </summary>
    static string EffectiveDateFormat(ColumnConfig<TModel> column)
    {
        if (column.Format is {Length: > 0} format)
        {
            return format;
        }

        return ValueRenderer.DefaultFormatFor(column.Temporal!.Value);
    }

    static void ApplyRangeOperator(DataValidation validation, decimal? min, decimal? max)
    {
        if (min.HasValue && max.HasValue)
        {
            validation.Operator = DataValidationOperatorValues.Between;
            validation.Formula1 = new(min.Value.ToString(CultureInfo.InvariantCulture));
            validation.Formula2 = new(max.Value.ToString(CultureInfo.InvariantCulture));
        }
        else if (min.HasValue)
        {
            validation.Operator = DataValidationOperatorValues.GreaterThanOrEqual;
            validation.Formula1 = new(min.Value.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            validation.Operator = DataValidationOperatorValues.LessThanOrEqual;
            validation.Formula1 = new(max!.Value.ToString(CultureInfo.InvariantCulture));
        }
    }

    readonly record struct RowHeightLimit(int Height, double Lines);

    RowHeightLimit? ResolveRowHeightLimit()
    {
        var max = maxRowHeight ?? bookBuilder.MaxRowHeight;
        if (max == null)
        {
            return null;
        }

        var pointsPerLine = ComputePointsPerLine();
        var minRowHeight = (int)Math.Ceiling(pointsPerLine);

        if (max < minRowHeight || max > maxExcelRowHeight)
        {
            throw new($"MaxRowHeight ({max}) must be between {minRowHeight} (one line at the configured font size) and {maxExcelRowHeight}.");
        }

        return new(max.Value, max.Value / pointsPerLine);
    }

    void ApplyMaxRowHeight(SheetContext sheet, RowHeightLimit limit)
    {
        var lastPinnedRow = (uint)(1 + BannerRows);
        foreach (var row in sheet.SheetData.Elements<Row>())
        {
            if (row.RowIndex?.Value <= lastPinnedRow)
            {
                // Banner and header rows always auto-size; MaxRowHeight does not apply.
                continue;
            }

            LimitRowHeight(row, limit);
        }
    }

    // The widths have to be final by now.
    void LimitRowHeight(Row row, RowHeightLimit limit)
    {
        double maxLines = 1;
        foreach (var cell in row.Elements<Cell>())
        {
            var reference = cell.CellReference?.Value;
            if (reference == null)
            {
                continue;
            }

            var columnIndex = SheetContext.GetColumnIndex(reference);
            var width = finalColumnWidths.GetValueOrDefault(columnIndex, 8d);
            var lines = EstimateVisualLines(cell, width);
            if (lines > maxLines)
            {
                maxLines = lines;
            }
        }

        if (maxLines > limit.Lines)
        {
            row.Height = (double)limit.Height;
            row.CustomHeight = true;
        }
    }

    double ComputePointsPerLine()
    {
        var maxFontSize = defaultExcelFontSize;
        ProbeFontSize(bookBuilder.GlobalStyle, ref maxFontSize);
        ProbeFontSize(bookBuilder.HeadingStyle, ref maxFontSize);
        // Excel's row height in points is approximately font size + 4 padding (Calibri 11 → 15).
        return maxFontSize + 4;
    }

    static void ProbeFontSize(Action<CellStyle>? styleAction, ref double maxFontSize)
    {
        if (styleAction == null)
        {
            return;
        }

        var probe = new CellStyle();
        styleAction(probe);
        if (probe.Font.Size is { } size && size > maxFontSize)
        {
            maxFontSize = size;
        }
    }

    // Asked of every data cell when a max row height is set, so it reads the cell by walking its
    // children and counts lines over a span. The typed accessors (cell.InlineString and the
    // like) allocate on each call, and Split made an array and a string per line.
    static double EstimateVisualLines(Cell cell, double columnWidth)
    {
        var charsPerLine = Math.Max(1d, (columnWidth - 2) / 1.1);

        InlineString? inline = null;
        CellValue? cellValue = null;
        for (var child = cell.FirstChild; child != null; child = child.NextSibling())
        {
            if (child is InlineString inlineChild)
            {
                inline ??= inlineChild;
            }
            else if (child is CellValue valueChild)
            {
                cellValue ??= valueChild;
            }
        }

        double lines = 0;
        var hasContent = false;
        if (inline == null)
        {
            if (cellValue?.Text is { } valueText)
            {
                hasContent = true;
                lines = CountVisualLines(valueText, charsPerLine);
            }
        }
        else
        {
            var hasRuns = false;
            Text? text = null;
            for (var child = inline.FirstChild; child != null; child = child.NextSibling())
            {
                if (child is Run run)
                {
                    hasRuns = true;
                    if (GetRunText(run) is { } runText)
                    {
                        hasContent = true;
                        lines += CountVisualLines(runText, charsPerLine);
                    }
                }
                else if (child is Text textChild)
                {
                    text ??= textChild;
                }
            }

            if (!hasRuns &&
                text?.Text is { } inlineText)
            {
                hasContent = true;
                lines = CountVisualLines(inlineText, charsPerLine);
            }
        }

        if (hasContent)
        {
            return lines;
        }

        return 1;
    }

    static string? GetRunText(Run run)
    {
        for (var child = run.FirstChild; child != null; child = child.NextSibling())
        {
            if (child is Text text)
            {
                return text.Text;
            }
        }

        return null;
    }

    // Each line of the text takes at least one visual line, and one more for every
    // charsPerLine it runs past.
    static double CountVisualLines(ReadOnlySpan<char> text, double charsPerLine)
    {
        double lines = 0;
        while (true)
        {
            var newline = text.IndexOf('\n');
            var length = newline;
            if (newline < 0)
            {
                length = text.Length;
            }

            lines += Math.Max(1d, Math.Ceiling(length / charsPerLine));
            if (newline < 0)
            {
                return lines;
            }

            text = text[(newline + 1)..];
        }
    }

    static IEnumerable<string> EnumerateCellTexts(Cell cell)
    {
        if (cell.InlineString != null)
        {
            var hasRuns = false;
            foreach (var run in cell.InlineString.Elements<Run>())
            {
                hasRuns = true;
                if (run.Text?.Text is { } runText)
                {
                    yield return runText;
                }
            }

            if (!hasRuns && cell.InlineString.Text?.Text is { } inlineText)
            {
                yield return inlineText;
            }

            yield break;
        }

        if (cell.CellValue?.Text is { } cellValueText)
        {
            yield return cellValueText;
        }
    }

    // 2^53. Every integer up to it has a double of its own; past it they start to share.
    const long maxExactInteger = 9007199254740992;

    static bool IsBeyondDoublePrecision(object value) =>
        value switch
        {
            long number => number is > maxExactInteger or < -maxExactInteger,
            ulong number => number > maxExactInteger,
            decimal number => number is > maxExactInteger or < -maxExactInteger,
            _ => false
        };

    void SetCellValue(
        Cell cell,
        SheetContext sheet,
        CellStyle style,
        object? value,
        ColumnConfig<TModel> column,
        TModel item)
    {
        void SetStringOrHtml(string content)
        {
            if (column.IsHtml)
            {
                SetCellHtml(cell, content);
            }
            else
            {
                SetCellValue(cell, content);
            }
        }

        void ThrowIfHtml()
        {
            if (column.IsHtml)
            {
                throw new("TreatAsHtml is not compatible with this type");
            }
        }

        if (value == null)
        {
            if (column.NullDisplay != null)
            {
                SetCellValue(cell, column.NullDisplay);
            }

            return;
        }

        if (column.TryRender(item, value, out var render))
        {
            SetStringOrHtml(render);

            return;
        }

        if (value is Link link)
        {
            SetCellLink(cell, sheet, style, link);
            return;
        }

        if (column.IsEnumerable &&
            value is IEnumerable<Link?> linkEnumerable)
        {
            var links = new List<Link>();
            foreach (var l in linkEnumerable)
            {
                if (l == null)
                {
                    continue;
                }

                links.Add(l);
            }

            if (links.Count > 0)
            {
                var linkItems = new List<string>(links.Count);
                foreach (var l in links)
                {
                    linkItems.Add(l.Text == null ? l.Url : $"{l.Text} ({l.Url})");
                }

                var hyperlinkUrl = links.Count == 1 ? links[0].Url : null;
                SetCellLinkList(cell, sheet, linkItems, hyperlinkUrl);
            }

            return;
        }

        if (column.IsEnumerable &&
            value is IEnumerable enumerable)
        {
            var items = new List<string>();
            foreach (var obj in enumerable)
            {
                if (obj == null)
                {
                    continue;
                }

                var str = column.ItemRender == null ? obj.ToString() : column.ItemRender(obj);
                if (str != null &&
                    ValueRenderer.TrimWhitespace)
                {
                    str = str.Trim();
                }

                if (str != null)
                {
                    items.Add(str);
                }
            }

            if (items.Count > 0)
            {
                SetCellList(cell, items);
            }

            return;
        }

        if (value is DateTime dateTime)
        {
            ThrowIfHtml();
            var format = column.Format ?? ValueRenderer.DefaultDateTimeFormat;
            SetDateCellValue(cell, style, column, dateTime, format);

            return;
        }

        if (value is DateTimeOffset dateTimeOffset)
        {
            ThrowIfHtml();
            // Excel cells can't represent a timezone offset — written as a string
            // so the offset round-trips. Cell is text, not a date, so no NumberFormat.
            var format = column.Format ?? ValueRenderer.DefaultDateTimeOffsetFormat;
            SetCellValue(cell, dateTimeOffset.ToString(format, ValueRenderer.Culture));

            return;
        }

        if (value is Date date)
        {
            ThrowIfHtml();
            var format = column.Format ?? ValueRenderer.DefaultDateFormat;
            SetDateCellValue(cell, style, column, date.ToDateTime(new(0, 0)), format);

            return;
        }

        if (value is Time time)
        {
            ThrowIfHtml();
            var format = column.Format ?? ValueRenderer.DefaultTimeFormat;
            style.NumberFormat = format;
            var asDateTime = DateTime.FromOADate(0).Add(time.ToTimeSpan());
            SetCellValue(cell, asDateTime);
            RecordDateDisplayLength(asDateTime, format);

            return;
        }

        if (value is bool boolean)
        {
            ThrowIfHtml();
            var (trueDisplay, falseDisplay) = ValueRenderer.GetBoolDisplayValues();
            displayLength = boolean ? trueDisplay.Length : falseDisplay.Length;
            var format = column.Format ?? ValueRenderer.BoolFormat;
            if (format == null)
            {
                SetCellValue(cell, boolean);
                return;
            }

            // Excel ignores the number format of a boolean cell and shows TRUE or FALSE whatever
            // it says. So a bool that has a display is written as the number 1 or 0, which the
            // format does apply to. The readers take 1 and 0 back as a bool.
            style.NumberFormat = format;
            SetCellValue(cell, boolean ? 1d : 0d);
            return;
        }

        if (column.IsNumber)
        {
            ThrowIfHtml();
            if (IsBeyondDoublePrecision(value))
            {
                // A numeric cell is a double, and Excel shows 15 significant digits of it. An
                // integer too big for that - a 64-bit id, typically - would be stored as its
                // nearest double and read back as a different number. Text keeps every digit.
                SetCellValue(cell, Convert.ToString(value, CultureInfo.InvariantCulture)!);
                return;
            }

            var asDouble = Convert.ToDouble(value);
            if (column.Format != null)
            {
                style.NumberFormat = column.Format;
                displayLength = asDouble.ToString(column.Format, ValueRenderer.Culture).Length;
            }

            SetCellValue(cell, asDouble);
            return;
        }

        var valueAsString = value.ToString();
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (valueAsString != null &&
            ValueRenderer.TrimWhitespace)
        {
            valueAsString = valueAsString.Trim();
        }

        if (valueAsString != null)
        {
            SetStringOrHtml(valueAsString);
        }
    }
}
