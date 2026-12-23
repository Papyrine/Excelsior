namespace Excelsior.Benchmarks;

/// <summary>
/// Saving a sheet. With <see cref="Widths"/> every column states its width, so rows go straight to
/// the target. Without it the widths are measured, so the rows are held until the last is read.
/// </summary>
[MemoryDiagnoser]
public class BookBuilderBenchmark
{
    public class Model
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Email { get; set; } = "";
        public string City { get; set; } = "";
        public Date HireDate { get; set; }
        public decimal Amount { get; set; }
        public bool IsActive { get; set; }
        public string Note { get; set; } = "";
    }

    [Params(100, 10_000, 100_000)]
    public int Rows { get; set; }

    [Params(false, true)]
    public bool Widths { get; set; }

    [Benchmark]
    public async Task ToStream()
    {
        var builder = new BookBuilder();
        var sheet = builder.AddSheet(Generate());
        if (Widths)
        {
            sheet.Width(_ => _.Id, 10);
            sheet.Width(_ => _.Name, 20);
            sheet.Width(_ => _.Email, 30);
            sheet.Width(_ => _.City, 12);
            sheet.Width(_ => _.HireDate, 12);
            sheet.Width(_ => _.Amount, 12);
            sheet.Width(_ => _.IsActive, 10);
            sheet.Width(_ => _.Note, 40);
        }

        await builder.ToStream(Stream.Null);
    }

    IEnumerable<Model> Generate()
    {
        for (var i = 0; i < Rows; i++)
        {
            yield return new()
            {
                Id = i,
                Name = $"Person {i}",
                Email = $"person{i}@example.com",
                City = $"City {i % 97}",
                HireDate = new Date(2020, 1, 1).AddDays(i % 365),
                Amount = i * 1.25m,
                IsActive = i % 2 == 0,
                Note = $"Note number {i} with some words"
            };
        }
    }
}
