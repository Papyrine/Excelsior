using System.Runtime.CompilerServices;

namespace Excelsior.Benchmarks;

public static class ModuleInitializer
{
    [ModuleInitializer]
    public static void Init() =>
        ValueRenderer.UnrepresentableDates = UnrepresentableDate.Throw;
}
