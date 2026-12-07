namespace Excelsior;

public static partial class ValueRenderer
{
    [StringSyntax(StringSyntaxAttribute.DateOnlyFormat)]
    public static string DefaultDateFormat
    {
        internal get;
        set
        {
            ThrowIfBookBuilderUsed();
            field = value;
        }
    } = "yyyy-MM-dd";

    [StringSyntax(StringSyntaxAttribute.DateTimeFormat)]
    public static string DefaultDateTimeFormat
    {
        internal get;
        set
        {
            ThrowIfBookBuilderUsed();
            field = value;
        }
    } = "yyyy-MM-dd HH:mm:ss";

    [StringSyntax(StringSyntaxAttribute.DateTimeFormat)]
    public static string DefaultDateTimeOffsetFormat
    {
        internal get;
        set
        {
            ThrowIfBookBuilderUsed();
            field = value;
        }
    } = "yyyy-MM-dd HH:mm:ss zzz";

    [StringSyntax(StringSyntaxAttribute.TimeOnlyFormat)]
    public static string DefaultTimeFormat
    {
        internal get;
        set
        {
            ThrowIfBookBuilderUsed();
            field = value;
        }
    } = "HH:mm:ss";

    /// <summary>
    /// What to write in place of a <see cref="DateTime"/> or <see cref="DateOnly"/> before
    /// 1900-01-01, which Excel cannot show as a date. There is no default: a sheet with a
    /// <see cref="DateTime"/> or <see cref="DateOnly"/> column throws until this is set, so the
    /// choice is made when the export is first built rather than when such a date first turns up.
    /// </summary>
    public static UnrepresentableDate UnrepresentableDates
    {
        internal get => unrepresentableDates ?? throw UnrepresentableDatesNotSet();
        set
        {
            ThrowIfBookBuilderUsed();
            unrepresentableDates = value;
        }
    }

    static UnrepresentableDate? unrepresentableDates;

    internal static bool UnrepresentableDatesSet =>
        unrepresentableDates != null;

    internal static Exception UnrepresentableDatesNotSet() =>
        new(
            """
            ValueRenderer.UnrepresentableDates must be set before writing a DateTime or DateOnly column. Excel cannot show a date before 1900-01-01, and this says what to write in place of one. Set it from a [ModuleInitializer] to one of:
             * UnrepresentableDate.Throw: throw when such a date is written.
             * UnrepresentableDate.Blank: leave the cell blank.
             * UnrepresentableDate.Formatted: write the date as text, using the column's date format.
             * UnrepresentableDate.Text("..."): write fixed text.
             * UnrepresentableDate.Custom(_ => ...): write the text a delegate returns.
            """);

    internal static string DefaultFormatFor(TemporalKind kind) =>
        kind switch
        {
            TemporalKind.Date => DefaultDateFormat,
            TemporalKind.Time => DefaultTimeFormat,
            TemporalKind.DateTimeOffset => DefaultDateTimeOffsetFormat,
            _ => DefaultDateTimeFormat
        };
}
