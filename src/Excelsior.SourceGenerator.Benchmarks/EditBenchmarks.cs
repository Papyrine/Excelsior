using Excelsior;
using Excelsior.SourceGenerator;

/// <summary>
/// What the generator costs on each edit the IDE makes, over a project of <see cref="ModelCount"/>
/// models of <see cref="MemberCount"/> members each. Every iteration replaces one file and runs a
/// warm driver, alternating between two versions of the file so that each run follows a real edit.
/// </summary>
[MemoryDiagnoser]
public class EditBenchmarks
{
    [Params(10, 50)]
    public int ModelCount { get; set; }

    [Params(10, 40)]
    public int MemberCount { get; set; }

    // A positional record carries its attributes on the constructor parameters, which the
    // generator finds by name; a class carries them on the properties
    [Params(ModelShape.Record, ModelShape.Class)]
    public ModelShape Shape { get; set; }

    public enum ModelShape
    {
        Record,
        Class
    }

    CSharpCompilation compilation = null!;
    GeneratorDriver? driver;

    // Two versions of a file no model reaches, and two of the first model's file: the second adds a
    // member, which changes that model and nothing else
    SyntaxTree[] noise = null!;
    SyntaxTree[] model = null!;
    int version;

    static readonly CSharpParseOptions parseOptions = new(LanguageVersion.Latest);

    [GlobalSetup]
    public void Setup()
    {
        version = 0;
        var trees = new List<SyntaxTree>
        {
            Parse(sharedSource, "Shared.cs")
        };
        for (var index = 1; index < ModelCount; index++)
        {
            trees.Add(Parse(ModelSource(index, MemberCount), $"Model{index}.cs"));
        }

        model =
        [
            Parse(ModelSource(0, MemberCount), "Model0.cs"),
            Parse(ModelSource(0, MemberCount + 1), "Model0.cs")
        ];
        noise =
        [
            Parse(NoiseSource(1), "Noise.cs"),
            Parse(NoiseSource(2), "Noise.cs")
        ];
        trees.Add(model[0]);
        trees.Add(noise[0]);

        compilation = CSharpCompilation.Create(
            "Benchmark",
            trees,
            References(),
            new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics().Where(_ => _.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new(string.Join(Environment.NewLine, errors.Take(5)));
        }

        driver = CSharpGeneratorDriver
            .Create([new SheetBuilderGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGenerators(compilation);

        var result = driver.GetRunResult();
        if (result.Diagnostics.Length > 0)
        {
            throw new(string.Join(Environment.NewLine, result.Diagnostics));
        }

        if (result.GeneratedTrees.Length < ModelCount)
        {
            throw new($"Expected a file per model, got {result.GeneratedTrees.Length}");
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        driver = null;
        compilation = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    // The edit alone, so the cases below can be read as what the generator adds to it
    [Benchmark]
    public Compilation EditOnly() =>
        Edit(noise);

    // Any edit that leaves every model alone: a method body, another type
    [Benchmark]
    public GeneratorDriver UnrelatedEdit() =>
        driver = driver!.RunGenerators(Edit(noise));

    // A member added to one model and taken away again
    [Benchmark]
    public GeneratorDriver ModelEdit() =>
        driver = driver!.RunGenerators(Edit(model));

    Compilation Edit(SyntaxTree[] versions)
    {
        var current = versions[version % 2];
        version++;
        compilation = compilation.ReplaceSyntaxTree(current, versions[version % 2]);
        return compilation;
    }

    static SyntaxTree Parse(string source, string path) =>
        CSharpSyntaxTree.ParseText(source, parseOptions, path);

    static MetadataReference[] References()
    {
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return ((string) AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(_ => Path.GetDirectoryName(_) == runtimeDirectory)
            .Append(typeof(SheetModelAttribute).Assembly.Location)
            .Select(MetadataReference (_) => MetadataReference.CreateFromFile(_))
            .ToArray();
    }

    const string sharedSource =
        """
        namespace Domain;

        public enum Status
        {
            Draft,
            Sent,
            Paid
        }

        public record Address(string Street, string City, string? Postcode);
        """;

    // A member of each kind a sheet usually has, every fifth with column settings and the last
    // one split into the address columns
    string ModelSource(int index, int memberCount)
    {
        string[] types = ["string", "int", "decimal", "System.DateTime", "Status", "bool?", "string?"];
        var builder = new StringBuilder(
            """
            using Excelsior;

            namespace Domain;

            [SheetModel]

            """);
        if (Shape == ModelShape.Record)
        {
            builder.AppendLine($"public record Model{index}(");
            for (var member = 0; member < memberCount; member++)
            {
                var attribute = member % 5 == 0 ? $"[Column(Heading = \"Heading {member}\", Width = 20)] " : "";
                builder.AppendLine($"    {attribute}{types[member % types.Length]} Member{member},");
            }

            builder.AppendLine("    [Split] Address Address);");
            return builder.ToString();
        }

        builder.AppendLine($"public class Model{index}");
        builder.AppendLine("{");
        for (var member = 0; member < memberCount; member++)
        {
            var attribute = member % 5 == 0 ? $"[Column(Heading = \"Heading {member}\", Width = 20)] " : "";
            builder.AppendLine($"    {attribute}public {types[member % types.Length]} Member{member} {{ get; set; }} = default!;");
        }

        builder.AppendLine("    [Split] public Address Address { get; set; } = default!;");
        builder.AppendLine("}");
        return builder.ToString();
    }

    static string NoiseSource(int value) =>
        $$"""
          namespace Domain;

          public static class Noise
          {
              public static int Value() => {{value}};
          }
          """;
}
