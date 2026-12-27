using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Foundatio.Mediator.Tests;

public class IdentifierGenerationTests(ITestOutputHelper output) : GeneratorTestBase(output)
{
    [Fact]
    public async Task GeneratesValidIdentifierForAssemblyNameStartingWithDigit()
    {
        var source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Foundatio.Mediator;

            public record Ping(string Message) : IQuery<string>;

            public class PingHandler {
                public Task<string> HandleAsync(Ping message, CancellationToken ct) => Task.FromResult(message.Message + " Pong");
            }
            """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CreateCompilation(source, parseOptions, assemblyName: "123ABC");

        var generator = new MediatorGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator.AsSourceGenerator()],
            additionalTexts: null,
            parseOptions: parseOptions,
            optionsProvider: null);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var outputDiagnostics, TestCancellationToken);

        var genResult = driver.GetRunResult();
        var generatedSources = genResult.Results
            .SelectMany(r => r.GeneratedSources)
            .ToList();

        // Find the FoundatioModule file which should have the prefixed assembly name in the class
        var foundatioModuleFile = generatedSources.FirstOrDefault(s => s.HintName == "_FoundatioModule.g.cs");
        Assert.NotNull(foundatioModuleFile.HintName);

        var sourceText = foundatioModuleFile.SourceText.ToString();

        // The class name should be _123ABC_MediatorHandlers (prefixed with underscore)
        Assert.Contains("public static class _123ABC_MediatorHandlers", sourceText);

        // Verify generated code compiles cleanly
        AssertNoCompilationDiagnostics(outputCompilation);
    }

    private const string SameNamesInTwoNamespaces = """
        using System.Threading;
        using System.Threading.Tasks;
        using Foundatio.Mediator;

        namespace Shop.V1
        {
            public record Ping(string Message);

            public class PingHandler
            {
                public Task<string> HandleAsync(Ping message, CancellationToken ct) => Task.FromResult("v1");
            }
        }

        namespace Shop.V2
        {
            public record Ping(string Message);

            public class PingHandler
            {
                public Task<string> HandleAsync(Ping message, CancellationToken ct) => Task.FromResult("v2");
            }
        }

        namespace Shop
        {
            public record Pong(string Message);

            public class PongHandler
            {
                public Task<string> HandleAsync(Pong message, CancellationToken ct) => Task.FromResult("pong");
            }
        }
        """;

    [Fact]
    public void Generate_WithSameHandlerAndMessageNamesInTwoNamespaces_QualifiesOnlyCollidingWrappers()
    {
        var (_, diagnostics, trees) = RunGenerator(SameNamesInTwoNamespaces, [new MediatorGenerator()]);

        Assert.Empty(diagnostics);
        Assert.Contains(trees, t => t.HintName == "Shop_V1_PingHandler_Shop_V1_Ping_Handler.g.cs");
        Assert.Contains(trees, t => t.HintName == "Shop_V2_PingHandler_Shop_V2_Ping_Handler.g.cs");
        Assert.Contains(trees, t => t.HintName == "PongHandler_Pong_Handler.g.cs");
    }

    [Fact]
    public void Generate_WithOneHandlerForSameMessageNameInTwoNamespaces_QualifiesWrappers()
    {
        var source = """
            using Foundatio.Mediator;

            namespace V1 { public record Ping; }
            namespace V2 { public record Ping; }

            public class PingHandler
            {
                public void Handle(V1.Ping message) { }
                public void Handle(V2.Ping message) { }
            }
            """;

        var (_, diagnostics, trees) = RunGenerator(source, [new MediatorGenerator()]);

        Assert.Empty(diagnostics);
        Assert.Contains(trees, t => t.HintName == "PingHandler_V1_Ping_Handler.g.cs");
        Assert.Contains(trees, t => t.HintName == "PingHandler_V2_Ping_Handler.g.cs");
    }

    [Fact]
    public void Generate_WithCollidingHandlersInReferencedAssembly_InterceptorCallsMatchingWrapper()
    {
        var (module, _, _) = RunGenerator(SameNamesInTwoNamespaces, [new MediatorGenerator()]);

        var consumer = """
            using System.Threading;
            using System.Threading.Tasks;
            using Foundatio.Mediator;

            public class Consumer(IMediator mediator)
            {
                public ValueTask<string> PingAsync(CancellationToken ct) => mediator.InvokeAsync<string>(new Shop.V2.Ping("hi"), ct);
                public ValueTask<string> PongAsync(CancellationToken ct) => mediator.InvokeAsync<string>(new Shop.Pong("hi"), ct);
            }
            """;

        var (_, diagnostics, trees) = RunGenerator(consumer, [new MediatorGenerator()], additionalReferences: [module.ToMetadataReference()]);

        Assert.Empty(diagnostics);
        var interceptors = trees.Single(t => t.HintName == "_CrossAssemblyInterceptors.g.cs").Source;
        Assert.Contains("Generated.Shop_V2_PingHandler_Shop_V2_Ping_Handler.", interceptors);
        Assert.Contains("Generated.PongHandler_Pong_Handler.", interceptors);
    }
}
