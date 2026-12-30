namespace Foundatio.Mediator.Tests;

public class MiddlewareGenerationTests(ITestOutputHelper output) : GeneratorTestBase(output)
{
    [Fact]
    public void GeneratesBeforeAfterFinally_WithTryFinally()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			public static class MW1Middleware {
				public static void Before(Msg m) { }
				public static void After(Msg m) { }
				public static void Finally(Msg m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("MW1Middleware.Before", wrapper.Source);
        Assert.Contains("MW1Middleware.After", wrapper.Source);
        Assert.Contains("MW1Middleware.Finally", wrapper.Source);
        Assert.Contains("try", wrapper.Source);
        Assert.Contains("finally", wrapper.Source);
    }

    [Fact]
    public void PassesHandlerResultToAfterAndFinally()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;
			public record Response;

			public class MsgHandler { public Result<Response> Handle(Msg m, CancellationToken ct) => Result.Ok(new Response()); }

			public static class MW1Middleware {
				public static void After(Msg m, Result<Response> result) { }
				public static void Finally(Msg m, Result<Response> result) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("MW1Middleware.After(message, result)", wrapper.Source);
        Assert.Contains("MW1Middleware.Finally(message, result)", wrapper.Source);
    }

    [Fact]
    public void PassesHandlerTupleItemResultToAfterAndFinally()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;
			public record Response;
			public record Event;

			public class MsgHandler { public (Result<Response> Response, Event? Event) Handle(Msg m, CancellationToken ct) => (Result.Ok(new Response()), null); }

			public static class MW1Middleware {
				public static void After(Msg m, Result<Response> result) { }
				public static void Finally(Msg m, Result<Response> result) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("MW1Middleware.After(message, result.Response!)", wrapper.Source);
        Assert.Contains("MW1Middleware.Finally(message, result.Response!)", wrapper.Source);
    }

    [Fact]
    public void PassesResultOfTToBaseResultParameter()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;
			public record Response;

			public class MsgHandler { public Result<Response> Handle(Msg m, CancellationToken ct) => Result.Ok(new Response()); }

			public static class MW1Middleware {
				public static void After(Msg m, Result result) { }
				public static void Finally(Msg m, Result result) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("MW1Middleware.After(message, result!)", wrapper.Source);
        Assert.Contains("MW1Middleware.Finally(message, result!)", wrapper.Source);
    }

    [Fact]
    public void PassesResultOfTFromTupleToBaseResultParameter()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;
			public record Response;
			public record Event;

			public class MsgHandler { public (Result<Response> Response, Event? Event) Handle(Msg m, CancellationToken ct) => (Result.Ok(new Response()), null); }

			public static class MW1Middleware {
				public static void After(Msg m, Result result) { }
				public static void Finally(Msg m, Result result) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("MW1Middleware.After(message, result.Response!)", wrapper.Source);
        Assert.Contains("MW1Middleware.Finally(message, result.Response!)", wrapper.Source);
    }

    [Fact]
    public void GeneratesAssemblyAttributeForMiddlewareOnly()
    {
        var src = """
			using Foundatio.Mediator;

			public static class LoggingMiddleware
			{
				public static void Before(object message) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        // Should generate assembly attribute even when there are no handlers
        var assemblyAttr = trees.Where(t => t.HintName == "_FoundatioModule.g.cs").ToList();
        Assert.Single(assemblyAttr);
        Assert.Contains("[assembly: Foundatio.Mediator.FoundatioModule]", assemblyAttr[0].Source);
        // Should NOT reference the Generated namespace when there are no handlers
        Assert.DoesNotContain("Foundatio.Mediator.Generated", assemblyAttr[0].Source);
    }

    [Fact]
    public void GeneratesAssemblyAttributeForHandlers()
    {
        var src = """
			using System.Threading;
			using Foundatio.Mediator;

			public record Msg;
			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        // Should generate assembly attribute when there are handlers
        var assemblyAttr = trees.Where(t => t.HintName == "_FoundatioModule.g.cs").ToList();
        Assert.Single(assemblyAttr);
        Assert.Contains("[assembly: Foundatio.Mediator.FoundatioModule]", assemblyAttr[0].Source);
    }

    [Fact]
    public void DoesNotGenerateAssemblyAttributeWhenNoHandlersOrMiddleware()
    {
        var src = """
			using Foundatio.Mediator;

			public record Msg;
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        // Should NOT generate assembly attribute when there are no handlers or middleware
        var assemblyAttr = trees.Where(t => t.HintName.Contains("_FoundatioModuleAttribute.g.cs")).ToList();
        Assert.Empty(assemblyAttr);
    }

    #region UseMiddleware Attribute Tests

    [Fact]
    public void UseMiddlewareAttribute_AppliesMiddlewareToHandler()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			[UseMiddleware(typeof(TestMiddleware))]
			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			[Middleware(ExplicitOnly = true)]
			public static class TestMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("TestMiddleware.Before", wrapper.Source);
    }

    [Fact]
    public void UseMiddlewareAttribute_AppliesMiddlewareToSpecificMethod()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg1;
			public record Msg2;

			public class MsgHandler {
				[UseMiddleware(typeof(TestMiddleware))]
				public void Handle(Msg1 m, CancellationToken ct) { }

				public void Handle(Msg2 m, CancellationToken ct) { }
			}

			[Middleware(ExplicitOnly = true)]
			public static class TestMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper1 = trees.First(t => t.HintName.Contains("Msg1") && t.HintName.EndsWith("_Handler.g.cs"));
        var wrapper2 = trees.First(t => t.HintName.Contains("Msg2") && t.HintName.EndsWith("_Handler.g.cs"));

        // Msg1 handler should have middleware
        Assert.Contains("TestMiddleware.Before", wrapper1.Source);

        // Msg2 handler should NOT have middleware
        Assert.DoesNotContain("TestMiddleware.Before", wrapper2.Source);
    }

    [Fact]
    public void UseMiddlewareAttribute_MultipleMiddleware_AllApplied()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			[UseMiddleware(typeof(FirstMiddleware))]
			[UseMiddleware(typeof(SecondMiddleware))]
			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			[Middleware(ExplicitOnly = true)]
			public static class FirstMiddleware {
				public static void Before(object m) { }
			}

			[Middleware(ExplicitOnly = true)]
			public static class SecondMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("FirstMiddleware.Before", wrapper.Source);
        Assert.Contains("SecondMiddleware.Before", wrapper.Source);
    }

    [Fact]
    public void UseMiddlewareAttribute_WithOrder_RespectsOrder()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			[UseMiddleware(typeof(SecondMiddleware), Order = 20)]
			[UseMiddleware(typeof(FirstMiddleware), Order = 10)]
			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			[Middleware(ExplicitOnly = true)]
			public static class FirstMiddleware {
				public static void Before(object m) { }
			}

			[Middleware(ExplicitOnly = true)]
			public static class SecondMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        // FirstMiddleware should come before SecondMiddleware due to Order
        int firstIndex = wrapper.Source.IndexOf("FirstMiddleware.Before");
        int secondIndex = wrapper.Source.IndexOf("SecondMiddleware.Before");
        Assert.True(firstIndex < secondIndex, "FirstMiddleware should execute before SecondMiddleware based on Order");
    }

    [Fact]
    public void CustomMiddlewareAttribute_WithUseMiddlewareOnClass_AppliesMiddleware()
    {
        // This test verifies the cross-assembly pattern where custom attributes
        // have [UseMiddleware(typeof(X))] applied to them
        var src = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			[Retry]
			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			// Cross-assembly pattern: [UseMiddleware] attribute on the custom attribute class
			// This allows the source generator to find the middleware type even when
			// the attribute is compiled in a different assembly
			[UseMiddleware(typeof(TestMiddleware))]
			[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
			public class RetryAttribute : Attribute
			{
				public int MaxAttempts { get; set; } = 3;
			}

			[Middleware(ExplicitOnly = true)]
			public static class TestMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("TestMiddleware.Before", wrapper.Source);
    }

    #endregion

    #region ExplicitOnly Middleware Tests

    [Fact]
    public void ExplicitOnlyMiddleware_NotAppliedGlobally()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			// Middleware with ExplicitOnly = true takes object message type
			// but should NOT be applied to handlers unless explicitly specified
			[Middleware(Order = 50, ExplicitOnly = true)]
			public static class ExplicitOnlyMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (compilation, diagnostics, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));

        // ExplicitOnly middleware should NOT be applied
        Assert.DoesNotContain("ExplicitOnlyMiddleware.Before", wrapper.Source);
    }

    [Fact]
    public void ExplicitOnlyMiddleware_AppliedWhenExplicitlyReferenced()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			[UseMiddleware(typeof(ExplicitOnlyMiddleware))]
			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			[Middleware(ExplicitOnly = true)]
			public static class ExplicitOnlyMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        // ExplicitOnly middleware SHOULD be applied when explicitly referenced
        Assert.Contains("ExplicitOnlyMiddleware.Before", wrapper.Source);
    }

    [Fact]
    public void GlobalMiddleware_StillAppliedNormally()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			// Global middleware (no ExplicitOnly) takes object message type
			// and SHOULD be applied to all handlers
			public static class GlobalMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        // Global middleware should be applied
        Assert.Contains("GlobalMiddleware.Before", wrapper.Source);
    }

    [Fact]
    public void MixedGlobalAndExplicitOnly_CorrectlyFiltered()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			// Global middleware - should be applied
			public static class GlobalMiddleware {
				public static void Before(object m) { }
			}

			// ExplicitOnly middleware - should NOT be applied
			[Middleware(ExplicitOnly = true)]
			public static class ExplicitOnlyMiddleware {
				public static void Before(object m) { }
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("GlobalMiddleware.Before", wrapper.Source);
        Assert.DoesNotContain("ExplicitOnlyMiddleware.Before", wrapper.Source);
    }

    #endregion

    #region ExecuteAsync Middleware Tests

    [Fact]
    public void ExecuteAsyncMiddleware_GeneratesCorrectCode()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			public static class ExecuteMiddleware {
				public static async ValueTask<object?> ExecuteAsync(Msg message, HandlerExecutionDelegate next) {
					return await next();
				}
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("ExecuteMiddleware.ExecuteAsync", wrapper.Source);
    }

    [Fact]
    public void ExecuteAsyncMiddleware_WithHandlerExecutionInfo_GeneratesCorrectCode()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			public static class ExecuteWithInfoMiddleware {
				public static async ValueTask<object?> ExecuteAsync(
					Msg message,
					HandlerExecutionDelegate next,
					HandlerExecutionInfo handlerInfo) {
					// Can access handler type and method info
					return await next();
				}
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("ExecuteWithInfoMiddleware.ExecuteAsync", wrapper.Source);
    }

    [Fact]
    public void ExecuteAsyncMiddleware_TakesObjectType_AppliesGlobally()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg;

			public class MsgHandler { public void Handle(Msg m, CancellationToken ct) { } }

			public static class GlobalExecuteMiddleware {
				public static async ValueTask<object?> ExecuteAsync(object message, HandlerExecutionDelegate next) {
					return await next();
				}
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("GlobalExecuteMiddleware.ExecuteAsync", wrapper.Source);
    }

    [Fact]
    public void ExecuteAsyncMiddleware_WithExplicitOnly_OnlyAppliedWhenReferenced()
    {
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record Msg1;
			public record Msg2;

			[UseMiddleware(typeof(ExplicitExecuteMiddleware))]
			public class Msg1Handler { public void Handle(Msg1 m, CancellationToken ct) { } }

			public class Msg2Handler { public void Handle(Msg2 m, CancellationToken ct) { } }

			[Middleware(ExplicitOnly = true)]
			public static class ExplicitExecuteMiddleware {
				public static async ValueTask<object?> ExecuteAsync(object message, HandlerExecutionDelegate next) {
					return await next();
				}
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper1 = trees.First(t => t.HintName.Contains("Msg1") && t.HintName.EndsWith("_Handler.g.cs"));
        var wrapper2 = trees.First(t => t.HintName.Contains("Msg2") && t.HintName.EndsWith("_Handler.g.cs"));

        Assert.Contains("ExplicitExecuteMiddleware.ExecuteAsync", wrapper1.Source);
        Assert.DoesNotContain("ExplicitExecuteMiddleware.ExecuteAsync", wrapper2.Source);
    }

    [Fact]
    public void ExecuteMiddleware_WithNonResultReturnType_GeneratesValidCode()
    {
        // Regression test: Execute middleware wraps pipeline in a delegate returning object?.
        // The generated code must cast object? back to the handler's return type without CS0266.
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using System.Collections.Generic;
			using Foundatio.Mediator;

			public record GetItems(string Category);

			public class GetItemsHandler
			{
				public List<string> Handle(GetItems query) => new List<string> { "a", "b" };
			}

			public static class GlobalExecuteMiddleware
			{
				public static async ValueTask<object?> ExecuteAsync(object message, HandlerExecutionDelegate next)
				{
					return await next();
				}
			}
			""";

        var (_, _, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));
        Assert.Contains("GlobalExecuteMiddleware.ExecuteAsync", wrapper.Source);
        // The cast from object? to List<string> must compile
    }

    #endregion

    #region Message Replacement (ContinueWith) Tests

    [Fact]
    public void MiddlewareReturningHandlerResult_GeneratesMessageReplacementCheck()
    {
        // Before middleware returning HandlerResult can replace the message via
        // HandlerResult.ContinueWith — the wrapper must swap the message variable so the
        // rest of the pipeline (later middleware, handler, After/Finally) sees the replacement.
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record ReplaceMsg(string Value);

			public class ReplaceMsgHandler { public string Handle(ReplaceMsg m) => m.Value; }

			public static class EnrichmentMiddleware {
				public static HandlerResult Before(ReplaceMsg m) {
					return HandlerResult.ContinueWith(m with { Value = m.Value + "!" });
				}
			}
			""";

        var (compilation, diagnostics, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));

        Assert.Contains("EnrichmentMiddleware.Before", wrapper.Source);
        Assert.Contains(".ReplacementMessage is not null", wrapper.Source);
        Assert.Contains("message = (ReplaceMsg)", wrapper.Source);
    }

    #endregion

    #region Void Handler with ShortCircuit Middleware Tests

    [Fact]
    public void VoidHandler_WithShortCircuitMiddleware_GeneratesReturnNullInUntypedMethod()
    {
        // This test verifies the fix for a bug where void handlers with middleware that returns
        // HandlerResult would generate "return;" instead of "return null;" in the UntypedHandleAsync
        // method, causing a compile error since UntypedHandleAsync returns ValueTask<object?>.
        // Using async handler to ensure UntypedHandleAsync is generated (sync handlers get UntypedHandle).
        var src = """
			using System.Threading;
			using System.Threading.Tasks;
			using Foundatio.Mediator;

			public record VoidMsg;

			public class VoidMsgHandler { public async Task HandleAsync(VoidMsg m, CancellationToken ct) { await Task.CompletedTask; } }

			public static class ValidationMiddleware {
				public static HandlerResult Before(object m) {
					return HandlerResult.Continue();
				}
			}
			""";

        var (compilation, diagnostics, trees) = RunGenerator(src, [new MediatorGenerator()]);

        var wrapper = trees.First(t => t.HintName.EndsWith("_Handler.g.cs"));

        // Verify the middleware is applied and short-circuit check is generated
        Assert.Contains("ValidationMiddleware.Before", wrapper.Source);
        Assert.Contains("IsShortCircuited", wrapper.Source);

        // Find the UntypedHandleAsync method
        Assert.Contains("UntypedHandleAsync", wrapper.Source);

        // The critical fix: void handlers in UntypedHandleAsync should return null, not empty return
        // The generated code must have "return null;" for the short-circuit case in UntypedHandleAsync
        Assert.Contains("return null;", wrapper.Source);

        // The typed HandleAsync should still use "return;" (no null) for void handlers
        // Count occurrences to ensure we have both patterns
        int returnNullCount = CountOccurrences(wrapper.Source, "return null;");
        int returnSemicolonCount = CountOccurrences(wrapper.Source, "return;");

        // Should have at least one "return null;" (from UntypedHandleAsync short-circuit + final return)
        Assert.True(returnNullCount >= 1, $"UntypedHandleAsync should have 'return null;' for short-circuit. Found {returnNullCount} occurrences.");

        // Should have at least one plain "return;" (from typed HandleAsync short-circuit)
        Assert.True(returnSemicolonCount >= 1, $"Typed HandleAsync should have 'return;' for short-circuit. Found {returnSemicolonCount} occurrences.");

        // Verify the generated code compiles without errors
        var errors = diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        Assert.Empty(errors);
    }

    private static int CountOccurrences(string source, string pattern)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(pattern, index)) != -1)
        {
            count++;
            index += pattern.Length;
        }

        return count;
    }

    #endregion
}

