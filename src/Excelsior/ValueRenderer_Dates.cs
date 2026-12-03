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
    /// 1900-01-01, which Excel cannot show as a date. Defaults to
    /// <see cref="UnrepresentableDate.Throw"/>.
    /// </summary>
    public static UnrepresentableDate UnrepresentableDates
    {
        internal get;
        set
        {
            ThrowIfBookBuilderUsed();
            field = value;
        }
    } = UnrepresentableDate.Throw;

    internal static string DefaultFormatFor(TemporalKind kind) =>
        kind switch
        {
            TemporalKind.Date => DefaultDateFormat,
            TemporalKind.Time => DefaultTimeFormat,
            TemporalKind.DateTimeOffset => DefaultDateTimeOffsetFormat,
            _ => DefaultDateTimeFormat
        };
}
