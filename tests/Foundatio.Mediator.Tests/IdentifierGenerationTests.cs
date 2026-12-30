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
        // Act
        var (_, diagnostics, trees) = RunGenerator(SameNamesInTwoNamespaces, [new MediatorGenerator()]);

        // Assert
        Assert.Empty(diagnostics);
        Assert.Contains(trees, t => String.Equals(t.HintName, "Shop_V1_PingHandler_Shop_V1_Ping_f875ba9ca53501c1_Handler.g.cs"));
        Assert.Contains(trees, t => String.Equals(t.HintName, "Shop_V2_PingHandler_Shop_V2_Ping_92098f8783568e9d_Handler.g.cs"));
        Assert.Contains(trees, t => String.Equals(t.HintName, "PongHandler_Pong_Handler.g.cs"));
    }

    [Fact]
    public void Generate_WithOneHandlerForSameMessageNameInTwoNamespaces_QualifiesWrappers()
    {
        // Arrange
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

        // Act
        var (_, diagnostics, trees) = RunGenerator(source, [new MediatorGenerator()]);

        // Assert
        Assert.Empty(diagnostics);
        Assert.Contains(trees, t => String.Equals(t.HintName, "PingHandler_V1_Ping_6f2234cbe004eec6_Handler.g.cs"));
        Assert.Contains(trees, t => String.Equals(t.HintName, "PingHandler_V2_Ping_28020f13ea8c4ead_Handler.g.cs"));
    }

    [Fact]
    public void Generate_WithCollidingHandlersInReferencedAssembly_InterceptorCallsMatchingWrapper()
    {
        // Arrange
        var (module, _, _) = RunGenerator(SameNamesInTwoNamespaces, [new MediatorGenerator()]);

        var consumer = """
            using System.Threading;
            using System.Threading.Tasks;
            using Foundatio.Mediator;

            public class Consumer(IMediator mediator)
            {
                public ValueTask<string> PingV1Async(CancellationToken ct) => mediator.InvokeAsync<string>(new Shop.V1.Ping("hi"), ct);
                public ValueTask<string> PingV2Async(CancellationToken ct) => mediator.InvokeAsync<string>(new Shop.V2.Ping("hi"), ct);
                public ValueTask<string> PongAsync(CancellationToken ct) => mediator.InvokeAsync<string>(new Shop.Pong("hi"), ct);
            }
            """;

        // Act
        var (_, diagnostics, trees) = RunGenerator(consumer, [new MediatorGenerator()], additionalReferences: [module.ToMetadataReference()]);

        // Assert
        Assert.Empty(diagnostics);
        var interceptors = trees.Single(t => String.Equals(t.HintName, "_CrossAssemblyInterceptors.g.cs")).Source;
        Assert.Contains("Generated.Shop_V1_PingHandler_Shop_V1_Ping_f875ba9ca53501c1_Handler.", interceptors);
        Assert.Contains("Generated.Shop_V2_PingHandler_Shop_V2_Ping_92098f8783568e9d_Handler.", interceptors);
        Assert.Contains("Generated.PongHandler_Pong_Handler.", interceptors);
    }

    [Theory]
    [InlineData("Shop.V1", "Shop_V1")]
    [InlineData("Shop.Api", "Shop.API")]
    public void Generate_WithNamespacesThatSanitizeToSameIdentifier_GeneratesAndCallsDistinctWrappers(string firstNamespace, string secondNamespace)
    {
        // Arrange
        string source = SameNamesInTwoNamespaces.Replace("Shop.V1", firstNamespace).Replace("Shop.V2", secondNamespace);
        var consumer = $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Foundatio.Mediator;

            public class Consumer(IMediator mediator)
            {
                public ValueTask<string> FirstAsync(CancellationToken ct) => mediator.InvokeAsync<string>(new {{firstNamespace}}.Ping("hi"), ct);
                public ValueTask<string> SecondAsync(CancellationToken ct) => mediator.InvokeAsync<string>(new {{secondNamespace}}.Ping("hi"), ct);
            }
            """;

        // Act
        var (module, moduleDiagnostics, moduleTrees) = RunGenerator(source, [new MediatorGenerator()]);
        var (_, consumerDiagnostics, consumerTrees) = RunGenerator(consumer, [new MediatorGenerator()], additionalReferences: [module.ToMetadataReference()]);

        // Assert
        Assert.Empty(moduleDiagnostics);
        Assert.Empty(consumerDiagnostics);

        var wrappers = moduleTrees
            .Where(t => t.HintName.Contains("PingHandler"))
            .Select(t => t.HintName.Replace(".g.cs", ""))
            .ToList();
        Assert.Equal(2, wrappers.Count);

        string interceptors = consumerTrees.Single(t => String.Equals(t.HintName, "_CrossAssemblyInterceptors.g.cs")).Source;
        Assert.All(wrappers, w => Assert.Contains($"Generated.{w}.", interceptors));
    }
}
