public static class ModuleInitializer
{
    [ModuleInitializer]
    public static void Init()
    {
        ValueRenderer.UnrepresentableDates = UnrepresentableDate.Throw;
        VerifierSettings.DontScrubDateTimes();
        VerifierSettings.DontScrubGuids();
        VerifierSettings.UseSsimForPng();
        VerifyOpenXml.UseLetterPageSize = false;
        VerifierSettings.Inline(maxLines: 10, applyMaxLinesToExisting: true);
        VerifierSettings.InitializePlugins();
    }
}
