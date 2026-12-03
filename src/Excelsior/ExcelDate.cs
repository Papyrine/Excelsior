namespace Excelsior;

// Converts between DateTime and the serial numbers of Excel's 1900 date system.
//
// Excel counts 1900 as a leap year, a bug kept from Lotus 1-2-3, so its serial 60 is
// 1900-02-29, a day that never happened. The OLE Automation dates of DateTime.ToOADate and
// FromOADate start a day earlier (day 0 is 1899-12-30) to make up for it. The two agree from
// 1900-03-01 (serial 61) on. Before that, an OADate is one more than Excel's serial for the same
// day, so a date written as its OADate showed a day early in Excel.
static class ExcelDate
{
    // The earliest date of the 1900 date system, serial 1. Excel shows nothing before it as a date.
    public static readonly DateTime Min = new(1900, 1, 1);
    public static readonly DateTime Max = new(9999, 12, 31);
    static readonly DateTime leapBugEnd = new(1900, 3, 1);

    public static double ToSerial(DateTime value)
    {
        var oaDate = value.ToOADate();
        if (value >= Min &&
            value < leapBugEnd)
        {
            return oaDate - 1;
        }

        return oaDate;
    }

    // Serial 60, Excel's 1900-02-29, has no DateTime. It reads as 1900-02-28, the day its OADate
    // names. Serials below 1 are left alone: they are what a TimeOnly is written as.
    public static DateTime FromSerial(double serial)
    {
        if (serial is >= 1 and < 60)
        {
            return DateTime.FromOADate(serial + 1);
        }

        return DateTime.FromOADate(serial);
    }
}
