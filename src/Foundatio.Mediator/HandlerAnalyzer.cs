using System.Globalization;
using Foundatio.Mediator.Models;
using Foundatio.Mediator.Utility;

namespace Foundatio.Mediator;

internal static class HandlerAnalyzer
{
    public static bool IsMatch(SyntaxNode node)
    {
        if (node is not ClassDeclarationSyntax { Identifier.ValueText: var name } classDecl)
            return false;

        if (name.EndsWith("Handler") || name.EndsWith("Consumer"))
            return true;

        if (classDecl.BaseList is { Types.Count: > 0 })
        {
            foreach (var bt in classDecl.BaseList.Types)
            {
                string? typeName = bt.Type switch
                {
                    SimpleNameSyntax sns => sns.Identifier.ValueText,
                    QualifiedNameSyntax qns => qns.Right.Identifier.ValueText,
                    AliasQualifiedNameSyntax aq => aq.Name.Identifier.ValueText,
                    _ => (bt.Type as IdentifierNameSyntax)?.Identifier.ValueText
                };

                if (typeName == "IHandler")
                    return true;
            }
        }

        if (classDecl.AttributeLists.Count > 0 && classDecl.AttributeLists
                .SelectMany(al => al.Attributes)
                .Any(a => a.Name is IdentifierNameSyntax { Identifier.ValueText: "Handler" }
                    or QualifiedNameSyntax
                {
                    Right.Identifier.ValueText: "Handler"
                }))
        {
            return true;
        }

        foreach (var member in classDecl.Members)
        {
            if (member is not MethodDeclarationSyntax m || m.AttributeLists.Count <= 0)
                continue;

            if (m.AttributeLists.SelectMany(al => al.Attributes)
                .Any(a => a.Name is IdentifierNameSyntax { Identifier.ValueText: "Handler" }
                    or QualifiedNameSyntax
                {
                    Right.Identifier.ValueText: "Handler"
                }))
            {
                return true;
            }
        }

        return false;
    }

    public static List<HandlerInfo> GetHandlers(GeneratorSyntaxContext context)
    {
        var classDeclaration = (ClassDeclarationSyntax)context.Node;
        var semanticModel = context.SemanticModel;

        if (semanticModel.GetDeclaredSymbol(classDeclaration) is not { } classSymbol
            || classSymbol.HasIgnoreAttribute(context.SemanticModel.Compilation))
            return [];

        // Exclude generated handler classes in Foundatio.Mediator namespace with names ending in "_Handler"
        if (classSymbol.ContainingNamespace?.ToDisplayString() == "Foundatio.Mediator" &&
            classSymbol.Name.EndsWith("_Handler"))
            return [];

        // Exclude nested classes inside generic types
        if (SymbolUtilities.IsNestedInGenericType(classSymbol))
            return [];

        // Determine if the class should be treated as a handler class
        bool nameMatches = classSymbol.Name.EndsWith("Handler") || classSymbol.Name.EndsWith("Consumer");
        bool implementsMarker = classSymbol.AllInterfaces.Any(i => i.ToDisplayString() == WellKnownTypes.IHandler);
        bool hasClassHandlerAttribute = classSymbol.GetAttributes().Any(attr => attr.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAttribute);

        // Explicit discovery: IHandler interface or [Handler] attribute on class
        bool isExplicitlyDeclared = implementsMarker || hasClassHandlerAttribute;

        bool treatAsHandlerClass = nameMatches || implementsMarker || hasClassHandlerAttribute;

        var handlerMethods = SymbolUtilities.GetMethods(classSymbol)
            .Where(m => IsHandlerMethod(m, context.SemanticModel.Compilation, treatAsHandlerClass))
            .ToList();

        if (handlerMethods.Count == 0)
            return [];

        // Count only methods that will actually produce endpoints (exclude parameterless and generic methods)
        int effectiveHandlerMethodCount = handlerMethods.Count(m => !m.IsGenericMethod && m.Parameters.Length > 0);

        var handlers = new List<HandlerInfo>();

        foreach (var handlerMethod in handlerMethods)
        {
            if (handlerMethod.Parameters.Length == 0)
                continue;

            if (handlerMethod.IsGenericMethod)
                continue; // do not support generic handler methods, only generic classes

            var messageParameter = handlerMethod.Parameters[0];
            var messageType = messageParameter.Type;

            var parameterInfos = new List<ParameterInfo>();

            foreach (var parameter in handlerMethod.Parameters)
            {
                bool isMessage = SymbolEqualityComparer.Default.Equals(parameter, messageParameter);

                parameterInfos.Add(new ParameterInfo
                {
                    Name = parameter.Name,
                    Type = TypeSymbolInfo.From(parameter.Type, context.SemanticModel.Compilation),
                    IsMessageParameter = isMessage
                });
            }

            string? messageGenericDefinition = null;
            int messageGenericArity = 0;
            if (messageType is INamedTypeSymbol namedMsg && namedMsg.IsGenericType)
            {
                messageGenericDefinition = namedMsg.ConstructUnboundGenericType().ToDisplayString();
                messageGenericArity = namedMsg.TypeArguments.Length;
            }

            string[] genericParamNames;
            string[] genericConstraints;
            if (classSymbol.IsGenericType)
            {
                genericParamNames = classSymbol.TypeParameters.Select(tp => tp.Name).ToArray();
                genericConstraints = classSymbol.TypeParameters.Select(SymbolUtilities.BuildConstraintClause).Where(s => s.Length > 0).ToArray();
            }
            else
            {
                genericParamNames = [];
                genericConstraints = [];
            }

            var messageInterfaces = new List<string>();
            var messageBaseClasses = new List<string>();

            if (messageType is INamedTypeSymbol namedMessageType)
            {
                foreach (var iface in namedMessageType.AllInterfaces)
                {
                    messageInterfaces.Add(iface.ToDisplayString());
                }

                var currentBase = namedMessageType.BaseType;
                while (currentBase != null && currentBase.SpecialType != SpecialType.System_Object)
                {
                    messageBaseClasses.Add(currentBase.ToDisplayString());
                    currentBase = currentBase.BaseType;
                }
            }

            // A handler method is explicitly declared if:
            // 1. The class implements IHandler interface (isExplicitlyDeclared includes implementsMarker)
            // 2. The class has [Handler] attribute (isExplicitlyDeclared includes hasClassHandlerAttribute)
            // 3. The method has [Handler] attribute
            bool hasMethodHandlerAttribute = handlerMethod.GetAttributes().Any(attr => attr.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAttribute);
            bool methodIsExplicitlyDeclared = isExplicitlyDeclared || hasMethodHandlerAttribute;

            // Extract Order and Lifetime from [Handler] attribute (method attribute takes precedence over class attribute)
            int order = int.MaxValue;
            string? lifetime = null;
            var handlerAttr = hasMethodHandlerAttribute
                ? handlerMethod.GetAttributes().FirstOrDefault(attr => attr.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAttribute)
                : hasClassHandlerAttribute
                    ? classSymbol.GetAttributes().FirstOrDefault(attr => attr.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAttribute)
                    : null;

            if (handlerAttr != null)
            {
                // Check constructor argument for order
                if (handlerAttr.ConstructorArguments.Length > 0 && handlerAttr.ConstructorArguments[0].Value is int orderValue)
                    order = orderValue;

                // Check named argument (property) for Order
                var orderArg = handlerAttr.NamedArguments.FirstOrDefault(na => na.Key == "Order");
                if (orderArg.Value.Value is int namedOrderValue)
                    order = namedOrderValue;

                // Check named argument (property) for Lifetime
                // The enum value is stored as an int in the attribute data
                var lifetimeArg = handlerAttr.NamedArguments.FirstOrDefault(na => na.Key == "Lifetime");
                if (lifetimeArg.Value.Value is int lifetimeValue && lifetimeValue > 0)
                {
                    // Map enum values: 0=Default, 1=Transient, 2=Scoped, 3=Singleton, 4=ScopedPerInvoke
                    lifetime = lifetimeValue switch
                    {
                        1 => WellKnownTypes.LifetimeTransient,
                        2 => WellKnownTypes.LifetimeScoped,
                        3 => WellKnownTypes.LifetimeSingleton,
                        4 => WellKnownTypes.LifetimeScopedPerInvoke,
                        _ => null // 0 (Default) means use project-level default
                    };
                }
            }

            // Extract OrderBefore and OrderAfter from [Handler] attribute
            var orderBefore = ExtractTypeArrayArgument(handlerAttr, "OrderBefore");
            var orderAfter = ExtractTypeArrayArgument(handlerAttr, "OrderAfter");

            // Check if the handler has constructor parameters (indicating DI dependencies)
            bool hasConstructorParameters = !handlerMethod.IsStatic &&
                classSymbol.InstanceConstructors.Any(c => c.Parameters.Length > 0);

            // Extract XML documentation summary (method first, then class if single handler)
            var xmlDocSummary = ExtractXmlDocSummary(handlerMethod)
                ?? (effectiveHandlerMethodCount == 1 ? ExtractXmlDocSummary(classSymbol) : null);

            // Extract authorization metadata from [HandlerAuthorize], [HandlerAllowAnonymous], [AllowAnonymous]
            var authorizationInfo = ExtractAuthorizationInfo(classSymbol, handlerMethod, context.SemanticModel.Compilation);

            // Extract endpoint metadata
            var endpointInfo = ExtractEndpointInfo(
                classSymbol,
                handlerMethod,
                messageType as INamedTypeSymbol,
                xmlDocSummary,
                context.SemanticModel.Compilation,
                handlerMethod.ReturnType,
                authorizationInfo,
                effectiveHandlerMethodCount);

            // Extract handler-specific middleware references from [UseMiddleware] and custom attributes
            var handlerMiddlewareRefs = ExtractHandlerMiddlewareReferences(
                classSymbol,
                handlerMethod,
                context.SemanticModel.Compilation);

            var attributeMetadata = ExtractAttributeMetadata(classSymbol, handlerMethod, context.SemanticModel.Compilation);

            handlers.Add(new HandlerInfo
            {
                Identifier = classSymbol.Name.ToIdentifier(),
                Namespace = classSymbol.ContainingNamespace?.ToDisplayString() ?? string.Empty,
                FullName = classSymbol.ToDisplayString(),
                MethodName = handlerMethod.Name,
                MessageType = TypeSymbolInfo.From(messageType, context.SemanticModel.Compilation),
                MessageInterfaces = new(messageInterfaces.ToArray()),
                MessageBaseClasses = new(messageBaseClasses.ToArray()),
                ReturnType = TypeSymbolInfo.From(handlerMethod.ReturnType, context.SemanticModel.Compilation),
                IsStatic = handlerMethod.IsStatic,
                IsGenericHandlerClass = classSymbol.IsGenericType,
                GenericArity = classSymbol.IsGenericType ? classSymbol.TypeParameters.Length : 0,
                GenericTypeParameters = new(genericParamNames),
                MessageGenericTypeDefinitionFullName = messageGenericDefinition,
                MessageGenericArity = messageGenericArity,
                GenericConstraints = new(genericConstraints),
                Parameters = new(parameterInfos.ToArray()),
                CallSites = [],
                Middleware = [],
                AttributeMetadata = new(attributeMetadata.ToArray()),
                HandlerMiddlewareReferences = new(handlerMiddlewareRefs.ToArray()),
                IsExplicitlyDeclared = methodIsExplicitlyDeclared,
                Order = order,
                OrderBefore = new(orderBefore),
                OrderAfter = new(orderAfter),
                Lifetime = lifetime,
                HasConstructorParameters = hasConstructorParameters,
                Authorization = authorizationInfo,
                Endpoint = endpointInfo,
                XmlDocSummary = xmlDocSummary,
            });
        }

        return handlers;
    }

    private static List<HandlerAttributeMetadataInfo> ExtractAttributeMetadata(INamedTypeSymbol classSymbol, IMethodSymbol handlerMethod, Compilation compilation)
    {
        var metadata = new List<HandlerAttributeMetadataInfo>();

        foreach (var attr in classSymbol.GetAttributes())
        {
            var entry = CreateAttributeMetadata(attr, isMethodLevel: false, compilation);
            if (entry.HasValue)
                metadata.Add(entry.Value);
        }

        foreach (var attr in handlerMethod.GetAttributes())
        {
            var entry = CreateAttributeMetadata(attr, isMethodLevel: true, compilation);
            if (entry.HasValue)
                metadata.Add(entry.Value);
        }

        return metadata;
    }

    private static HandlerAttributeMetadataInfo? CreateAttributeMetadata(AttributeData attributeData, bool isMethodLevel, Compilation compilation)
    {
        var attributeClass = attributeData.AttributeClass;
        if (attributeClass == null)
            return null;

        // Capture extension attribute metadata only when the attribute type comes from
        // a referenced assembly. This avoids churn from app-local attributes while
        // enabling external middleware packages to project their own metadata.
        if (string.Equals(attributeClass.ContainingAssembly?.Name, compilation.AssemblyName, StringComparison.Ordinal))
            return null;

        // Exclude framework attributes defined in the Abstractions assembly —
        // the generator already processes these internally.
        if (string.Equals(attributeClass.ContainingAssembly?.Name, "Foundatio.Mediator.Abstractions", StringComparison.Ordinal))
            return null;

        var attributeTypeNameRaw = attributeClass
            .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty);
        if (string.IsNullOrWhiteSpace(attributeTypeNameRaw))
            return null;

        var attributeTypeName = attributeTypeNameRaw!;

        var constructorArguments = attributeData.ConstructorArguments
            .Select(value => new AttributeValueInfo { Value = FormatTypedConstant(value) })
            .ToArray();

        var namedArguments = attributeData.NamedArguments
            .Select(na => new NamedAttributeArgumentInfo
            {
                Name = na.Key,
                Value = FormatTypedConstant(na.Value)
            })
            .ToArray();

        return new HandlerAttributeMetadataInfo
        {
            AttributeTypeName = attributeTypeName,
            IsMethodLevel = isMethodLevel,
            ConstructorArguments = new(constructorArguments),
            NamedArguments = new(namedArguments)
        };
    }

    private static string? FormatTypedConstant(TypedConstant constant)
    {
        if (constant.IsNull)
            return null;

        if (constant.Kind == TypedConstantKind.Array)
        {
            var values = constant.Values
                .Select(FormatTypedConstant)
                .Select(v => v ?? "null")
                .ToArray();
            return "[" + string.Join(",", values) + "]";
        }

        if (constant.Value is ITypeSymbol typeSymbol)
            return typeSymbol.ToDisplayString();

        if (constant.Value is INamedTypeSymbol namedType)
            return namedType.ToDisplayString();

        if (constant.Value is bool boolean)
            return boolean ? "true" : "false";

        if (constant.Value is IFormattable formattable)
            return formattable.ToString(null, CultureInfo.InvariantCulture);

        return constant.Value?.ToString();
    }

    /// <summary>
    /// Formats a <see cref="TypedConstant"/> as a valid C# source literal.
    /// Strings are quoted, booleans lowercase, types use typeof(), etc.
    /// Used for convention attribute reconstruction in generated code.
    /// </summary>
    private static string? FormatTypedConstantAsSourceLiteral(TypedConstant constant)
    {
        if (constant.IsNull)
            return "null";

        if (constant.Kind == TypedConstantKind.Array)
        {
            var values = constant.Values
                .Select(FormatTypedConstantAsSourceLiteral)
                .ToArray();
            return "new[] { " + string.Join(", ", values) + " }";
        }

        if (constant.Kind == TypedConstantKind.Enum)
        {
            // Emit as a cast: (EnumType)value
            var enumType = constant.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return $"({enumType}){constant.Value}";
        }

        if (constant.Value is ITypeSymbol typeSymbol)
            return $"typeof({typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})";

        if (constant.Value is string str)
            return SymbolDisplay.FormatLiteral(str, true);

        if (constant.Value is bool boolean)
            return boolean ? "true" : "false";

        if (constant.Value is char c)
            return SymbolDisplay.FormatLiteral(c, true);

        if (constant.Value is float f)
            return f.ToString("R", CultureInfo.InvariantCulture) + "f";

        if (constant.Value is double d)
            return d.ToString("R", CultureInfo.InvariantCulture) + "d";

        if (constant.Value is decimal m)
            return m.ToString(CultureInfo.InvariantCulture) + "m";

        if (constant.Value is long l)
            return l.ToString(CultureInfo.InvariantCulture) + "L";

        if (constant.Value is IFormattable formattable)
            return formattable.ToString(null, CultureInfo.InvariantCulture);

        return constant.Value?.ToString() ?? "null";
    }

    private static bool IsHandlerMethod(IMethodSymbol method, Compilation compilation, bool treatAsHandlerClass)
    {
        if (method.DeclaredAccessibility != Accessibility.Public)
            return false;

        bool hasMethodHandlerAttribute = method.GetAttributes().Any(attr => attr.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAttribute);
        if (!treatAsHandlerClass && !hasMethodHandlerAttribute)
            return false;

        if (treatAsHandlerClass && !SymbolUtilities.ValidHandlerMethodNames.Contains(method.Name))
            return false;

        if (method.HasIgnoreAttribute(compilation))
            return false;

        return true;
    }



    #region Endpoint Extraction

    /// <summary>
    /// Extracts a Type[] named argument from an attribute, returning the fully qualified type names.
    /// </summary>
    private static string[] ExtractTypeArrayArgument(AttributeData? attr, string argumentName)
    {
        if (attr == null)
            return [];

        var arg = attr.NamedArguments.FirstOrDefault(na => na.Key == argumentName);
        if (arg.Value.Kind != TypedConstantKind.Array || arg.Value.Values.IsDefaultOrEmpty)
            return [];

        var types = new List<string>();
        foreach (var typedConstant in arg.Value.Values)
        {
            if (typedConstant.Value is INamedTypeSymbol typeSymbol)
                types.Add(typeSymbol.ToDisplayString());
        }

        return types.ToArray();
    }

    /// <summary>
    /// Extracts the XML documentation summary from a symbol (method, class, etc.) using syntax trivia.
    /// Requires GenerateDocumentationFile to be enabled for the trivia to be parsed as documentation.
    /// </summary>
    private static string? ExtractXmlDocSummary(ISymbol symbol)
    {
        var syntaxRef = symbol.DeclaringSyntaxReferences.FirstOrDefault();
        if (syntaxRef == null)
            return null;

        var syntax = syntaxRef.GetSyntax();

        // Check leading trivia for documentation comments
        foreach (var trivia in syntax.GetLeadingTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                continue;

            if (trivia.GetStructure() is not DocumentationCommentTriviaSyntax docComment)
                continue;

            // Find the <summary> element
            var summaryElement = docComment.Content
                .OfType<XmlElementSyntax>()
                .FirstOrDefault(e => e.StartTag.Name.ToString() == "summary");

            if (summaryElement == null)
                continue;

            // Extract text content from the summary element
            var textParts = new List<string>();
            foreach (var content in summaryElement.Content)
            {
                if (content is XmlTextSyntax textSyntax)
                {
                    foreach (var token in textSyntax.TextTokens)
                    {
                        textParts.Add(token.ValueText);
                    }
                }
            }

            var text = string.Join("", textParts).Trim();
            if (!string.IsNullOrEmpty(text))
            {
                // Normalize whitespace
                return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts endpoint metadata from handler attributes and message type.
    /// </summary>
    private static EndpointInfo? ExtractEndpointInfo(
        INamedTypeSymbol classSymbol,
        IMethodSymbol handlerMethod,
        INamedTypeSymbol? messageType,
        string? xmlDocSummary,
        Compilation compilation,
        ITypeSymbol returnType,
        AuthorizationInfo authorizationInfo,
        int handlerMethodCount)
    {
        if (messageType == null)
            return null;

        // Get [HandlerEndpoint] attribute from method or class
        var methodEndpointAttr = handlerMethod.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerEndpointAttribute);
        var classEndpointAttr = classSymbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerEndpointAttribute);

        // Get [HandlerEndpointGroup] attribute from class
        var groupAttr = classSymbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerEndpointGroupAttribute);

        // Check if explicitly excluded via attribute
        bool isExcluded = GetBoolProperty(methodEndpointAttr, "Exclude") ??
                          GetBoolProperty(classEndpointAttr, "Exclude") ??
                          false;

        if (isExcluded)
        {
            return new EndpointInfo { GenerateEndpoint = false, ExcludeReason = "excluded by attribute" };
        }

        // Auto-exclude events/notifications from endpoint generation
        // Skip heuristic if the handler has an explicit [HandlerEndpoint] attribute
        bool hasExplicitEndpointAttr = methodEndpointAttr != null || classEndpointAttr != null;
        if (!hasExplicitEndpointAttr)
        {
            var eventExcludeReason = GetEventExcludeReason(classSymbol, messageType);
            if (eventExcludeReason != null)
            {
                return new EndpointInfo { GenerateEndpoint = false, ExcludeReason = eventExcludeReason };
            }
        }

        // Resolve the endpoint group. A handler joins a group via a class-level [HandlerEndpointGroup]
        // and/or by referencing an assembly-level [MediatorEndpointGroup] by name through
        // [HandlerEndpoint(Group = "...")]. Class-level settings take precedence per-property; the
        // referenced named group fills the gaps.
        var groupRef = GetStringProperty(methodEndpointAttr, "Group") ??
                       GetStringProperty(classEndpointAttr, "Group");

        AttributeData? namedGroupAttr = null;
        if (!string.IsNullOrEmpty(groupRef))
        {
            namedGroupAttr = compilation.Assembly.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == WellKnownTypes.MediatorEndpointGroupAttribute &&
                string.Equals(GetGroupAttributeName(a), groupRef, StringComparison.Ordinal));
        }

        var classGroup = ReadGroupSettings(groupAttr);
        var namedGroup = ReadGroupSettings(namedGroupAttr);

        // A handler is "in a group" when it has a class group attribute, resolves a named group, or
        // references a group by name (an unresolved reference behaves like an inline named group).
        bool hasGroup = groupAttr != null || namedGroupAttr != null || !string.IsNullOrEmpty(groupRef);

        string? groupName = classGroup.Name ?? namedGroup.Name ?? groupRef;
        string? groupRoutePrefix = classGroup.RoutePrefix ?? namedGroup.RoutePrefix;
        string[]? groupTags = classGroup.Tags ?? namedGroup.Tags;
        var groupPolicies = classGroup.Policies ?? namedGroup.Policies ?? [];
        var groupExcludeFromDescription = classGroup.ExcludeFromDescription ?? namedGroup.ExcludeFromDescription ?? false;

        // Extract endpoint info (method takes precedence over class)
        // Extract streaming configuration
        var streamingEnumValue = GetIntProperty(methodEndpointAttr, "Streaming") ??
                                 GetIntProperty(classEndpointAttr, "Streaming") ?? 0;
        var sseEventType = GetStringProperty(methodEndpointAttr, "SseEventType") ??
                           GetStringProperty(classEndpointAttr, "SseEventType");
        // 0 = Default, 1 = ServerSentEvents
        string streamingFormat = streamingEnumValue == 1 ? "ServerSentEvents" : "Default";

        // Detect IAsyncEnumerable return type for streaming
        bool isAsyncEnumerable = returnType.IsAsyncEnumerable(compilation, out var asyncElementType);
        string? streamingItemType = asyncElementType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool isStreaming = isAsyncEnumerable;

        // If SSE is explicitly requested via attribute but return type isn't IAsyncEnumerable, clear it
        if (!isAsyncEnumerable)
        {
            streamingFormat = "Default";
            isStreaming = false;
        }

        var httpMethodEnum = GetConstructorIntArg(methodEndpointAttr, 0) ??
                             GetIntProperty(methodEndpointAttr, "Method") ??
                             GetConstructorIntArg(classEndpointAttr, 0) ??
                             GetIntProperty(classEndpointAttr, "Method") ?? 0;

        var explicitRoute = GetConstructorStringArg(methodEndpointAttr, 0) ??
                            GetConstructorStringArg(methodEndpointAttr, 1) ??
                            GetStringProperty(methodEndpointAttr, "Route") ??
                            GetConstructorStringArg(classEndpointAttr, 0) ??
                            GetConstructorStringArg(classEndpointAttr, 1) ??
                            GetStringProperty(classEndpointAttr, "Route");

        // Detect action verb early (needed for route param extraction)
        var actionVerb = GetActionVerb(messageType.Name);

        // Compute HTTP method (needed for AnalyzeMessageParameters before calling shared route logic)
        var httpMethod = httpMethodEnum switch
        {
            1 => "GET",
            2 => "POST",
            3 => "PUT",
            4 => "DELETE",
            5 => "PATCH",
            6 => "QUERY",
            _ => isStreaming ? "GET" : InferHttpMethod(messageType.Name)
        };

        // Honor an explicit [FromBody] on the handler's message parameter as an opt-out from the
        // route/query binding conventions: the whole message binds from the request body and no
        // properties are lifted into route/query parameters. Explicit {placeholder} segments and
        // [FromRoute]/[FromQuery]/[FromHeader] property attributes are still honored, since those
        // express deliberate intent to bind a value from somewhere other than the body.
        bool explicitFromBody = handlerMethod.Parameters.Length > 0 &&
            handlerMethod.Parameters[0].GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() == "Microsoft.AspNetCore.Mvc.FromBodyAttribute");

        // Analyze message type for parameters (before route computation, since route params go into the shared input)
        var (routeParams, queryParams, bindingParams, formParams, bindFromForm, supportsAsParameters, hasParameterlessConstructor) = AnalyzeMessageParameters(messageType, httpMethod, compilation, isActionVerb: actionVerb != null, explicitRoute: explicitRoute, bindWholeMessageFromBody: explicitFromBody);

        // ── Shared route computation ───────────────────────────────
        // Uses the same code path as MediatorInfoAnalyzer (FMED017 diagnostic).
        var routeResult = RouteConventions.ComputeEndpointRouteInfo(new RouteConventions.EndpointRouteInput
        {
            HandlerClassName = classSymbol.Name,
            MessageTypeName = messageType.Name,
            HandlerMethodCount = handlerMethodCount,
            RouteParams = routeParams.Select(p => new RouteParam(p.Name, p.Type.QualifiedName)).ToArray(),
            GlobalRoutePrefix = "",
            HasGroupAttribute = hasGroup,
            GroupName = groupName,
            GroupRoutePrefix = groupRoutePrefix,
            HttpMethodEnum = httpMethodEnum,
            ExplicitRoute = explicitRoute,
            IsStreaming = isStreaming,
        });

        // Apply shared results back to local variables used by downstream logic
        httpMethod = routeResult.HttpMethod;
        groupName = routeResult.GroupName;
        groupRoutePrefix = routeResult.GroupRoutePrefix;
        var groupBypassGlobalPrefix = routeResult.GroupBypassGlobalPrefix;
        var hasExplicitRoute = routeResult.HasExplicitRoute;
        var routeBypassPrefixes = routeResult.RouteBypassPrefixes;
        var route = routeResult.Route;

        // If no explicit group RoutePrefix, apply default kebab-case from groupName for tags
        if (groupAttr != null && string.IsNullOrEmpty(GetStringProperty(groupAttr, "RoutePrefix")) && !string.IsNullOrEmpty(groupName))
        {
            // groupRoutePrefix already set by shared logic
        }

        var name = GetStringProperty(methodEndpointAttr, "Name") ??
                   GetStringProperty(classEndpointAttr, "Name") ??
                   GetEndpointName(messageType);

        var summary = GetStringProperty(methodEndpointAttr, "Summary") ??
                      GetStringProperty(classEndpointAttr, "Summary") ??
                      xmlDocSummary;

        var description = GetStringProperty(methodEndpointAttr, "Description") ??
                          GetStringProperty(classEndpointAttr, "Description");

        var displayName = GetStringProperty(methodEndpointAttr, "DisplayName") ??
                          GetStringProperty(classEndpointAttr, "DisplayName");

        var excludeFromDescription = GetBoolProperty(methodEndpointAttr, "ExcludeFromDescription") ??
                                     GetBoolProperty(classEndpointAttr, "ExcludeFromDescription") ?? false;

        var tags = GetStringArrayProperty(methodEndpointAttr, "Tags") ??
                   GetStringArrayProperty(classEndpointAttr, "Tags");

        // Auth derived from unified AuthorizationInfo (populated from [HandlerAuthorize], [HandlerAllowAnonymous], assembly defaults)
        var allowAnonymous = authorizationInfo.AllowAnonymous;
        var requireAuth = authorizationInfo.Required;
        var roles = authorizationInfo.Roles.ToArray();
        var allPolicies = authorizationInfo.Policies.ToArray();

        // Extract endpoint filters (method -> class -> merge; group is separate)
        var methodFilters = GetTypeArrayProperty(methodEndpointAttr, "EndpointFilters");
        var classFilters = GetTypeArrayProperty(classEndpointAttr, "EndpointFilters");
        var endpointFilters = (methodFilters ?? []).Concat(classFilters ?? []).Distinct().ToArray();
        var groupFilters = classGroup.Filters ?? namedGroup.Filters ?? [];

        // Extract endpoint convention attributes (IEndpointConvention<TBuilder>)
        var conventions = ExtractEndpointConventions(classSymbol, handlerMethod, compilation);

        // Extract ProducesStatusCodes from [HandlerEndpoint] attribute (method -> class)
        var explicitStatusCodes = GetIntArrayProperty(methodEndpointAttr, "ProducesStatusCodes") ??
                                  GetIntArrayProperty(classEndpointAttr, "ProducesStatusCodes");

        var acceptsContentTypes = GetStringArrayProperty(methodEndpointAttr, "AcceptsContentTypes") ??
                      GetStringArrayProperty(classEndpointAttr, "AcceptsContentTypes");

        var producesContentTypes = GetStringArrayProperty(methodEndpointAttr, "ProducesContentTypes") ??
                       GetStringArrayProperty(classEndpointAttr, "ProducesContentTypes");

        // Handler-level antiforgery override (method -> class). Null when unset; the generator then
        // falls back to the assembly-level EndpointDisableAntiforgery default.
        var disableAntiforgery = GetBoolProperty(methodEndpointAttr, "DisableAntiforgery") ??
                                 GetBoolProperty(classEndpointAttr, "DisableAntiforgery");

        // Auto-detect Result factory method calls in the handler body (Created, Accepted, NotFound, Invalid, etc.)
        var detectedStatusCodes = DetectResultStatusCodes(handlerMethod, returnType, compilation, out var successStatusCodes, out var detectedValidationStatusCodes);

        // If no explicit status codes, use auto-detected ones
        var producesStatusCodes = explicitStatusCodes ?? detectedStatusCodes;

        // Validation provenance is only known for auto-detected codes (from Result.Invalid()).
        // Explicit ProducesStatusCodes are documented as plain problems since their semantics are unknown.
        int[] validationProblemStatusCodes = explicitStatusCodes != null ? [] : detectedValidationStatusCodes;

        // Read explicit success status codes (method -> class). When absent, use auto-detected values.
        var explicitSuccessStatusCodes = GetIntArrayProperty(methodEndpointAttr, "SuccessStatusCodes") ??
                                         GetIntArrayProperty(classEndpointAttr, "SuccessStatusCodes");

        var effectiveSuccessStatusCodes = explicitSuccessStatusCodes ?? successStatusCodes;

        // Extract ProducesType from return type for auto Produces<T>() generation
        string? producesType = ExtractProducesType(returnType, compilation);

        // Determine binding strategy. Form-bound messages (multipart upload) bind from the form,
        // not from a JSON body, so the two are mutually exclusive.
        bool bindFromBody = (httpMethod is "POST" or "PUT" or "PATCH" or "QUERY") && !bindFromForm;

        // An explicit [FromBody] on the message parameter forces whole-message body binding
        // regardless of HTTP method, and below it suppresses the "all properties covered by the
        // route → skip body" shortcuts. It never overrides form binding (IFormFile messages
        // cannot be deserialized from a JSON body).
        if (explicitFromBody && !bindFromForm)
            bindFromBody = true;

        // For auto-generated action verb routes, check if all properties are already
        // covered by route params (IDs). If so, skip body binding.
        if (bindFromBody && httpMethod != "QUERY" && !explicitFromBody && actionVerb != null && !hasExplicitRoute)
        {
            var allProperties = messageType.GetMembers()
                .OfType<IPropertySymbol>()
                .Where(p => p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null)
                .ToList();

            if (allProperties.Count > 0 && allProperties.All(p =>
                    routeParams.Any(rp => string.Equals(rp.PropertyName, p.Name, StringComparison.Ordinal))))
            {
                bindFromBody = false;
            }
        }

        // If we have an explicit route with placeholders that cover all message properties,
        // skip body binding — all data comes from the route (e.g., POST /{todoId}/complete).
        // An explicit [FromBody] opts out of this: the message binds from the body even when the
        // route could cover every property.
        if (bindFromBody && httpMethod != "QUERY" && !explicitFromBody && hasExplicitRoute && !string.IsNullOrEmpty(route))
        {
            var allProperties = messageType.GetMembers()
                .OfType<IPropertySymbol>()
                .Where(p => p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null)
                .ToList();

            if (allProperties.Count > 0)
            {
                bool allCoveredByRoute = allProperties.All(p =>
                    route!.Contains($"{{{p.Name.ToCamelCase()}}}", StringComparison.OrdinalIgnoreCase) ||
                    route!.Contains($"{{{p.Name}}}", StringComparison.OrdinalIgnoreCase));

                if (allCoveredByRoute)
                {
                    bindFromBody = false;

                    // Re-extract route params since AnalyzeMessageParameters only extracts
                    // ID properties for GET/DELETE/PUT — now we need all matched properties
                    routeParams = allProperties.Select(p => new EndpointParameterInfo
                    {
                        Name = p.Name.ToCamelCase(),
                        PropertyName = p.Name,
                        Type = TypeSymbolInfo.From(p.Type, compilation),
                        IsRouteParameter = true,
                        IsOptional = p.Type.NullableAnnotation == NullableAnnotation.Annotated ||
                                     p.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T,
                    }).ToArray();
                }
            }
        }

        // When the body-bound message type defines its own minimal-API binding, the generator must
        // omit [FromBody] (which would otherwise preempt it by binding precedence).
        bool messageHasCustomBinding = bindFromBody && MessageDefinesCustomBinding(messageType, compilation);

        return new EndpointInfo
        {
            HttpMethod = httpMethod,
            Route = route!,
            HasExplicitRoute = hasExplicitRoute,
            Name = name,
            Summary = summary,
            Description = description,
            DisplayName = displayName,
            ExcludeFromDescription = excludeFromDescription,
            Group = groupName ?? tags?.FirstOrDefault(),
            GroupTags = new(groupTags ?? []),
            GroupRoutePrefix = groupRoutePrefix,
            GroupPolicies = new(groupPolicies),
            GroupExcludeFromDescription = groupExcludeFromDescription,
            GroupBypassGlobalPrefix = groupBypassGlobalPrefix,
            RouteBypassPrefixes = routeBypassPrefixes,
            RouteParameters = new(routeParams),
            QueryParameters = new(queryParams),
            BindingParameters = new(bindingParams),
            FormParameters = new(formParams),
            BindFromBody = bindFromBody,
            MessageHasCustomBinding = messageHasCustomBinding,
            BindFromForm = bindFromForm,
            DisableAntiforgery = disableAntiforgery,
            SupportsAsParameters = supportsAsParameters,
            HasParameterlessConstructor = hasParameterlessConstructor,
            GenerateEndpoint = true,
            HasExplicitEndpointAttribute = methodEndpointAttr != null || classEndpointAttr != null || groupAttr != null,
            AllowAnonymous = allowAnonymous,
            RequireAuth = requireAuth,
            Roles = new(roles),
            Policies = new(allPolicies),
            Filters = new(endpointFilters),
            GroupFilters = new(groupFilters),
            ProducesType = producesType,
            ProducesStatusCodes = new(producesStatusCodes),
            ValidationProblemStatusCodes = new(validationProblemStatusCodes),
            AcceptsContentTypes = new(acceptsContentTypes ?? []),
            ProducesContentTypes = new(producesContentTypes ?? []),
            SuccessStatusCodes = new(effectiveSuccessStatusCodes),
            IsStreaming = isStreaming,
            StreamingFormat = streamingFormat,
            StreamingItemType = streamingItemType,
            SseEventType = sseEventType,
            Conventions = new(conventions),
        };
    }

    /// <summary>
    /// Extracts authorization metadata from [HandlerAuthorize], [HandlerAllowAnonymous], [AllowAnonymous] attributes.
    /// Cascading order: method → class → assembly-level defaults (assembly defaults are applied later by MediatorGenerator).
    /// </summary>
    private static AuthorizationInfo ExtractAuthorizationInfo(
        INamedTypeSymbol classSymbol,
        IMethodSymbol handlerMethod,
        Compilation compilation)
    {
        // Check for [HandlerAuthorize] on method then class
        var methodAuthAttr = handlerMethod.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAuthorizeAttribute);
        var classAuthAttr = classSymbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAuthorizeAttribute);

        // The presence of [HandlerAuthorize] on either method or class means auth is required
        bool hasHandlerAuthorize = methodAuthAttr != null || classAuthAttr != null;

        // Check for [HandlerAllowAnonymous] or [AllowAnonymous] on method or class
        bool allowAnonymous = handlerMethod.GetAttributes()
            .Any(a => a.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAllowAnonymousAttribute
                    || a.AttributeClass?.ToDisplayString() == WellKnownTypes.AllowAnonymousAttribute)
            || classSymbol.GetAttributes()
            .Any(a => a.AttributeClass?.ToDisplayString() == WellKnownTypes.HandlerAllowAnonymousAttribute
                    || a.AttributeClass?.ToDisplayString() == WellKnownTypes.AllowAnonymousAttribute);

        if (!hasHandlerAuthorize)
        {
            // No [HandlerAuthorize] found — return default (Required=false).
            // Assembly-level AuthorizationRequired will be merged later in MediatorGenerator.
            return new AuthorizationInfo
            {
                Required = false,
                AllowAnonymous = allowAnonymous,
                Roles = EquatableArray<string>.Empty,
                Policies = EquatableArray<string>.Empty,
            };
        }

        // Extract roles: method takes precedence over class
        var roles = GetStringArrayProperty(methodAuthAttr, "Roles") ??
                    GetStringArrayProperty(classAuthAttr, "Roles") ??
                    [];

        // Extract policies: method takes precedence over class
        var allPolicies = GetStringArrayProperty(methodAuthAttr, "Policies") ??
                          GetStringArrayProperty(classAuthAttr, "Policies") ??
                          [];

        return new AuthorizationInfo
        {
            Required = true,
            AllowAnonymous = allowAnonymous,
            Roles = new(roles),
            Policies = new(allPolicies),
        };
    }

    /// <summary>
    /// Extracts endpoint convention attributes that implement <c>IEndpointConvention&lt;TBuilder&gt;</c>
    /// from the handler method and class. These conventions customize endpoint or group builders at startup.
    /// </summary>
    private static EndpointConventionInfo[] ExtractEndpointConventions(
        INamedTypeSymbol classSymbol,
        IMethodSymbol handlerMethod,
        Compilation compilation)
    {
        var conventions = new List<EndpointConventionInfo>();

        var conventionInterface = compilation.GetTypeByMetadataName(WellKnownTypes.IEndpointConventionOfT);
        if (conventionInterface == null)
            return [];

        // Process method-level attributes first
        foreach (var attr in handlerMethod.GetAttributes())
        {
            var convention = TryGetEndpointConvention(attr, conventionInterface, ConventionScope.Method);
            if (convention != null)
                conventions.Add(convention.Value);
        }

        // Process class-level attributes
        foreach (var attr in classSymbol.GetAttributes())
        {
            var convention = TryGetEndpointConvention(attr, conventionInterface, ConventionScope.Class);
            if (convention != null)
                conventions.Add(convention.Value);
        }

        return conventions.ToArray();
    }

    /// <summary>
    /// Attempts to extract an endpoint convention from an attribute that implements
    /// <c>IEndpointConvention&lt;TBuilder&gt;</c>.
    /// </summary>
    internal static EndpointConventionInfo? TryGetEndpointConvention(
        AttributeData attr,
        INamedTypeSymbol conventionInterface,
        ConventionScope scope)
    {
        var attrClass = attr.AttributeClass;
        if (attrClass == null)
            return null;

        // Check if the attribute class implements IEndpointConvention<TBuilder>
        var implementedConvention = attrClass.AllInterfaces
            .FirstOrDefault(i => i.IsGenericType &&
                                  SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, conventionInterface));

        if (implementedConvention == null)
            return null;

        // Extract TBuilder type argument
        var builderType = implementedConvention.TypeArguments[0];
        var builderTypeName = builderType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        var attributeTypeName = attrClass.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        var constructorArguments = attr.ConstructorArguments
            .Select(value => new AttributeValueInfo { Value = FormatTypedConstantAsSourceLiteral(value) })
            .ToArray();

        var namedArguments = attr.NamedArguments
            .Select(na => new NamedAttributeArgumentInfo
            {
                Name = na.Key,
                Value = FormatTypedConstantAsSourceLiteral(na.Value)
            })
            .ToArray();

        return new EndpointConventionInfo
        {
            AttributeTypeName = attributeTypeName,
            BuilderTypeName = builderTypeName,
            Scope = scope,
            ConstructorArguments = new(constructorArguments),
            NamedArguments = new(namedArguments),
        };
    }

    /// <summary>
    /// Infers the HTTP method from the message type name.
    /// </summary>
    private static string InferHttpMethod(string messageTypeName) => RouteConventions.InferHttpMethod(messageTypeName);

    /// <summary>
    /// Analyzes message type properties to determine route and query parameters.
    /// </summary>
    private static (EndpointParameterInfo[] routeParams, EndpointParameterInfo[] queryParams, EndpointParameterInfo[] bindingParams, EndpointParameterInfo[] formParams, bool bindFromForm, bool supportsAsParameters, bool hasParameterlessConstructor)
        AnalyzeMessageParameters(INamedTypeSymbol messageType, string httpMethod, Compilation compilation, bool isActionVerb = false, string? explicitRoute = null, bool bindWholeMessageFromBody = false)
    {
        var routeParams = new List<EndpointParameterInfo>();
        var queryParams = new List<EndpointParameterInfo>();
        var bindingParams = new List<EndpointParameterInfo>();
        var formParams = new List<EndpointParameterInfo>();

        // Placeholder names declared in an explicit [HandlerEndpoint] route template (case-insensitive).
        var routePlaceholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var placeholder in RouteConventions.ExtractRoutePlaceholderNames(explicitRoute))
            routePlaceholders.Add(placeholder);

        // True when the handler supplied a literal route template. The *Id → route-parameter
        // convention below only weaves a {placeholder} into a *generated* route; with an explicit
        // template the route string is taken verbatim, so the convention must not run (matches
        // RouteConventions.ComputeEndpointRouteInfo's HasExplicitRoute definition).
        bool hasExplicitRoute = !string.IsNullOrEmpty(explicitRoute);

        // Check if message supports [AsParameters] binding
        // It needs a parameterless constructor or a record with optional parameters
        bool hasParameterlessConstructor = messageType.InstanceConstructors
            .Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);

        bool isRecordWithDefaults = messageType.IsRecord &&
            messageType.InstanceConstructors.Any(c =>
                c.DeclaredAccessibility == Accessibility.Public &&
                c.Parameters.All(p => p.HasExplicitDefaultValue));

        bool supportsAsParameters = hasParameterlessConstructor || isRecordWithDefaults;

        // Get all public properties with getters
        var properties = messageType.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(p => p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null)
            .ToList();

        // A body-bound (POST/PUT/PATCH/QUERY) message that exposes an IFormFile/IFormFileCollection/IFormCollection
        // property binds from multipart/form-data rather than from a JSON body: files bind by name and other
        // fields use [FromForm]. Without this the whole message gets [FromBody] and multipart requests fail
        // (415, and IFormFile cannot be deserialized from JSON anyway).
        bool bindFromForm = httpMethod is "POST" or "PUT" or "PATCH" or "QUERY"
            && properties.Any(p => IsFormParameterType(p.Type));

        foreach (var prop in properties)
        {
            var paramInfo = new EndpointParameterInfo
            {
                Name = prop.Name.ToCamelCase(),
                PropertyName = prop.Name,
                Type = TypeSymbolInfo.From(prop.Type, compilation),
                IsOptional = prop.Type.NullableAnnotation == NullableAnnotation.Annotated ||
                             prop.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T,
            };

            // Check for explicit binding attributes ([FromHeader], [FromQuery], [FromRoute])
            var bindingAttrSyntax = GetBindingAttributeSyntax(prop);
            if (bindingAttrSyntax != null)
            {
                // [FromRoute] properties must also be added as route parameters so the
                // route template includes the {placeholder}; other binding attrs go to bindingParams.
                if (IsFromRouteAttribute(prop))
                    routeParams.Add(paramInfo with { IsRouteParameter = true, BindingAttributeSyntax = bindingAttrSyntax });
                else
                    bindingParams.Add(paramInfo with { BindingAttributeSyntax = bindingAttrSyntax });
                continue;
            }

            // A property whose name matches a {placeholder} in an explicit route template binds from
            // the route, regardless of naming convention or HTTP method. Without this, a handler with
            // an explicit "Path/{param}" template falls through to [FromQuery]/[FromBody] and the path
            // value is never bound (GET → 400, POST → value silently lost).
            if (routePlaceholders.Contains(prop.Name))
            {
                routeParams.Add(paramInfo with { IsRouteParameter = true });
                continue;
            }

            // In form mode every remaining property is bound from the form: file types by name (no
            // attribute) and other fields via [FromForm].
            if (bindFromForm)
            {
                var formAttr = IsFormParameterType(prop.Type) ? null : "[Microsoft.AspNetCore.Mvc.FromForm]";
                formParams.Add(paramInfo with { IsFormParameter = true, BindingAttributeSyntax = formAttr });
                continue;
            }

            // Determine if this should be a route parameter
            bool isIdProperty = prop.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) ||
                                prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase);

            // For GET/DELETE/PUT/PATCH, ID properties become route parameters.
            // For action verbs (POST), IDs are also promoted to route params
            // (e.g., CompleteTodo(string TodoId) → POST /todos/{todoId}/complete).
            //
            // This convention only applies when the route is generated. With an explicit route
            // template, an *Id property is bound from the route only when it appears as a
            // {placeholder} (handled above) or carries [FromRoute]. Promoting it here would emit a
            // phantom route/query parameter the body client never supplies — a required-query 400
            // for non-nullable types, or a silent null overwrite of the body value for nullable
            // ones — so the property must instead fall through to query (GET/DELETE) or body binding.
            //
            // An explicit [FromBody] on the message (bindWholeMessageFromBody) opts out of both
            // conventions entirely: every remaining property stays in the body.
            if (isIdProperty && !hasExplicitRoute && !bindWholeMessageFromBody && (httpMethod is "GET" or "DELETE" or "PUT" or "PATCH" || isActionVerb))
            {
                routeParams.Add(paramInfo with { IsRouteParameter = true });
            }
            else if (!bindWholeMessageFromBody && httpMethod is "GET" or "DELETE")
            {
                // Non-ID properties become query parameters for GET/DELETE
                queryParams.Add(paramInfo with { IsRouteParameter = false });
            }
        }

        return (routeParams.ToArray(), queryParams.ToArray(), bindingParams.ToArray(), formParams.ToArray(), bindFromForm, supportsAsParameters, hasParameterlessConstructor || isRecordWithDefaults);
    }

    /// <summary>
    /// Whether the type is an ASP.NET Core form file type bound directly from multipart/form-data:
    /// <c>IFormFile</c>, <c>IFormFileCollection</c>, or <c>IFormCollection</c>.
    /// </summary>
    private static bool IsFormParameterType(ITypeSymbol type)
    {
        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) is
            "global::Microsoft.AspNetCore.Http.IFormFile" or
            "global::Microsoft.AspNetCore.Http.IFormFileCollection" or
            "global::Microsoft.AspNetCore.Http.IFormCollection";
    }

    /// <summary>
    /// Checks a property for [FromHeader], [FromQuery], or [FromRoute] attributes
    /// and returns the full attribute syntax string for emission, or null if none found.
    /// </summary>
    private static string? GetBindingAttributeSyntax(IPropertySymbol prop)
    {
        foreach (var attr in prop.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null)
                continue;

            var fullName = attrClass.ToDisplayString();
            if (fullName is not ("Microsoft.AspNetCore.Mvc.FromHeaderAttribute"
                              or "Microsoft.AspNetCore.Mvc.FromQueryAttribute"
                              or "Microsoft.AspNetCore.Mvc.FromRouteAttribute"))
                continue;

            // Strip "Attribute" suffix for emission: FromHeaderAttribute → FromHeader
            var attrName = fullName.Substring(0, fullName.Length - "Attribute".Length);

            // Reconstruct attribute arguments
            var args = new List<string>();

            foreach (var ctorArg in attr.ConstructorArguments)
            {
                if (ctorArg.Value is string s)
                    args.Add($"\"{s}\"");
                else if (ctorArg.Value is not null)
                    args.Add(ctorArg.Value.ToString());
            }

            foreach (var namedArg in attr.NamedArguments)
            {
                if (namedArg.Value.Value is string s)
                    args.Add($"{namedArg.Key} = \"{s}\"");
                else if (namedArg.Value.Value is not null)
                    args.Add($"{namedArg.Key} = {namedArg.Value.Value}");
            }

            return args.Count > 0
                ? $"[{attrName}({string.Join(", ", args)})]"
                : $"[{attrName}]";
        }

        return null;
    }

    private static bool IsFromRouteAttribute(IPropertySymbol prop)
    {
        return prop.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == "Microsoft.AspNetCore.Mvc.FromRouteAttribute");
    }

    /// <summary>
    /// Generates a route template from message name and parameters.
    /// Thin wrapper that maps EndpointParameterInfo[] to RouteParam[] for the shared RouteConventions.
    /// </summary>
    private static string GenerateRoute(
        string messageTypeName,
        string? groupRoutePrefix,
        string? groupName,
        EndpointParameterInfo[] routeParams,
        string httpMethod,
        string? actionVerb = null,
        string? handlerClassName = null)
    {
        var routeParamInfos = routeParams.Select(p => new RouteParam(p.Name, p.Type.QualifiedName)).ToArray();
        return RouteConventions.GenerateRoute(messageTypeName, groupRoutePrefix, groupName, routeParamInfos, httpMethod, actionVerb, handlerClassName);
    }

    private static string? GetActionVerb(string messageTypeName) => RouteConventions.GetActionVerb(messageTypeName);

    private static string RemoveVerbPrefix(string name) => RouteConventions.RemoveVerbPrefix(name);

    private static (string entityName, string? routeSuffix) NormalizeEntityName(string entityName) => RouteConventions.NormalizeEntityName(entityName);

    #region Event Detection

    /// <summary>
    /// Common suffixes that indicate a message is an event/notification rather than a command/query.
    /// </summary>
    private static readonly string[] EventSuffixes =
    [
        "Created", "Updated", "Deleted", "Changed", "Removed", "Added",
        "Event", "Notification", "Published", "Occurred", "Happened",
        "Started", "Completed", "Failed", "Cancelled", "Expired"
    ];

    /// <summary>
    /// Determines if a handler/message should be excluded from endpoint generation because it's an event.
    /// </summary>
    private static bool ShouldExcludeAsEvent(INamedTypeSymbol classSymbol, INamedTypeSymbol messageType)
        => GetEventExcludeReason(classSymbol, messageType) != null;

    /// <summary>
    /// Returns a human-readable reason string if the handler/message should be excluded from endpoint generation
    /// because it's an event, or null if it should not be excluded.
    /// </summary>
    private static string? GetEventExcludeReason(INamedTypeSymbol classSymbol, INamedTypeSymbol messageType)
    {
        // 1. Check if message implements INotification (MediatR-style)
        var notificationInterface = messageType.AllInterfaces.FirstOrDefault(i =>
            i.Name == "INotification" ||
            i.ToDisplayString() == "Foundatio.Mediator.INotification" ||
            i.ToDisplayString() == "MediatR.INotification");
        if (notificationInterface != null)
        {
            return $"implements {notificationInterface.Name}";
        }

        // 2. Check if message implements common event marker interfaces
        var eventInterface = messageType.AllInterfaces.FirstOrDefault(i =>
            i.Name == "IEvent" ||
            i.Name == "IDomainEvent" ||
            i.Name == "IIntegrationEvent");
        if (eventInterface != null)
        {
            return $"implements {eventInterface.Name}";
        }

        // 3. Check if handler class name ends with "EventHandler" or "NotificationHandler"
        if (classSymbol.Name.EndsWith("EventHandler"))
        {
            return "handler name ends with 'EventHandler'";
        }

        if (classSymbol.Name.EndsWith("NotificationHandler"))
        {
            return "handler name ends with 'NotificationHandler'";
        }

        // 4. Check if message type name has common event suffixes
        var messageName = messageType.Name;
        foreach (var suffix in EventSuffixes)
        {
            if (messageName.EndsWith(suffix, StringComparison.Ordinal))
            {
                return $"message name ends with '{suffix}'";
            }
        }

        return null;
    }

    #endregion

    #region Attribute Helper Methods

    private static string? GetConstructorStringArg(AttributeData? attr, int index)
    {
        if (attr == null || attr.ConstructorArguments.Length <= index)
            return null;

        return attr.ConstructorArguments[index].Value as string;
    }

    private static int? GetConstructorIntArg(AttributeData? attr, int index)
    {
        if (attr == null || attr.ConstructorArguments.Length <= index)
            return null;

        var value = attr.ConstructorArguments[index].Value;
        if (value is int i)
            return i;

        return null;
    }

    private static string? GetStringProperty(AttributeData? attr, string propertyName)
    {
        if (attr == null)
            return null;

        var arg = attr.NamedArguments.FirstOrDefault(na => na.Key == propertyName);
        return arg.Value.Value as string;
    }

    private static bool? GetBoolProperty(AttributeData? attr, string propertyName)
    {
        if (attr == null)
            return null;

        var arg = attr.NamedArguments.FirstOrDefault(na => na.Key == propertyName);
        if (arg.Value.Value is bool value)
            return value;

        return null;
    }

    private static int? GetIntProperty(AttributeData? attr, string propertyName)
    {
        if (attr == null)
            return null;

        var arg = attr.NamedArguments.FirstOrDefault(na => na.Key == propertyName);
        if (arg.Value.Value is int value)
            return value;

        return null;
    }

    private static string[]? GetStringArrayProperty(AttributeData? attr, string propertyName)
    {
        if (attr == null)
            return null;

        var arg = attr.NamedArguments.FirstOrDefault(na => na.Key == propertyName);
        if (arg.Value.IsNull)
            return null;

        if (arg.Value.Kind == TypedConstantKind.Array)
        {
            return arg.Value.Values
                .Where(v => v.Value is string)
                .Select(v => (string)v.Value!)
                .ToArray();
        }

        return null;
    }

    /// <summary>
    /// Gets an int[] property value from an attribute.
    /// </summary>
    private static int[]? GetIntArrayProperty(AttributeData? attr, string propertyName)
    {
        if (attr == null)
            return null;

        var arg = attr.NamedArguments.FirstOrDefault(na => na.Key == propertyName);
        if (arg.Value.IsNull)
            return null;

        if (arg.Value.Kind == TypedConstantKind.Array)
        {
            return arg.Value.Values
                .Where(v => v.Value is int)
                .Select(v => (int)v.Value!)
                .ToArray();
        }

        return null;
    }

    /// <summary>
    /// Gets a Type[] property value from an attribute as fully qualified type name strings.
    /// </summary>
    private static string[]? GetTypeArrayProperty(AttributeData? attr, string propertyName)
    {
        if (attr == null)
            return null;

        var arg = attr.NamedArguments.FirstOrDefault(na => na.Key == propertyName);
        if (arg.Value.IsNull)
            return null;

        if (arg.Value.Kind == TypedConstantKind.Array)
        {
            return arg.Value.Values
                .Where(v => v.Value is INamedTypeSymbol)
                .Select(v => ((INamedTypeSymbol)v.Value!).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                .ToArray();
        }

        return null;
    }

    /// <summary>
    /// Extracts the Produces type from a handler return type.
    /// For Result&lt;T&gt; returns the fully qualified name of T.
    /// For non-Result non-void returns the full return type name.
    /// Returns null for void handlers or non-generic Result.
    /// </summary>
    private static string? ExtractProducesType(ITypeSymbol returnType, Compilation compilation)
    {
        // Unwrap Task/ValueTask
        var unwrapped = returnType.UnwrapTask(compilation);

        // Unwrap nullable
        unwrapped = unwrapped.UnwrapNullable(compilation);

        // Check for void
        if (unwrapped.IsVoid(compilation) || unwrapped.IsTask(compilation))
            return null;

        // Check for IAsyncEnumerable<T> — extract element type T
        if (unwrapped.IsAsyncEnumerable(compilation, out var asyncElementType) && asyncElementType != null)
        {
            return asyncElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        // Check for tuple (cascading messages) - use the first item as the result type
        if (unwrapped is INamedTypeSymbol { IsTupleType: true } tupleType && tupleType.TupleElements.Length > 0)
        {
            unwrapped = tupleType.TupleElements[0].Type;
        }

        // Check for Result<T>
        if (unwrapped.IsResult(compilation) && unwrapped is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: > 0 } resultType)
        {
            return resultType.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        // Non-generic Result (no inner type)
        if (unwrapped.IsResult(compilation))
            return null;

        // Direct return type (not Result, not void)
        return unwrapped.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    /// <summary>
    /// Group settings read from a <c>[HandlerEndpointGroup]</c> (class) or <c>[MediatorEndpointGroup]</c>
    /// (assembly) attribute. Both expose the same property names, so the same reader handles both.
    /// </summary>
    private readonly record struct GroupSettings(
        string? Name,
        string? RoutePrefix,
        string[]? Tags,
        string[]? Filters,
        string[]? Policies,
        bool? ExcludeFromDescription);

    /// <summary>
    /// Determines whether a message type defines its own minimal-API custom binding: it implements
    /// <c>Microsoft.AspNetCore.Http.IBindableFromHttpContext&lt;TSelf&gt;</c> or declares a public
    /// static <c>BindAsync</c> method. ASP.NET Core checks these (binding-precedence rule 3) only when
    /// the parameter is not already pinned by an explicit <c>[FromBody]</c>.
    /// </summary>
    private static bool MessageDefinesCustomBinding(INamedTypeSymbol messageType, Compilation compilation)
    {
        var bindableInterface = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.IBindableFromHttpContext`1");
        if (bindableInterface != null &&
            messageType.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, bindableInterface)))
        {
            return true;
        }

        // Non-interface form: a valid public static BindAsync method on the type.
        return messageType.GetMembers("BindAsync")
            .OfType<IMethodSymbol>()
            .Any(m => m.IsStatic && m.DeclaredAccessibility == Accessibility.Public);
    }

    /// <summary>
    /// Gets the group name from an attribute's constructor argument or its <c>Name</c> property.
    /// </summary>
    private static string? GetGroupAttributeName(AttributeData attr)
    {
        if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string ctorName)
            return ctorName;
        return GetStringProperty(attr, "Name");
    }

    /// <summary>
    /// Reads group settings from a class-level or assembly-level group attribute. Returns an empty
    /// <see cref="GroupSettings"/> (all nulls) when <paramref name="attr"/> is null.
    /// </summary>
    private static GroupSettings ReadGroupSettings(AttributeData? attr)
    {
        if (attr == null)
            return default;

        return new GroupSettings(
            GetGroupAttributeName(attr),
            GetStringProperty(attr, "RoutePrefix"),
            GetStringArrayProperty(attr, "Tags"),
            GetTypeArrayProperty(attr, "EndpointFilters"),
            GetStringArrayProperty(attr, "Policies"),
            GetBoolProperty(attr, "ExcludeFromDescription"));
    }

    /// <summary>
    /// Maps Result factory method names to HTTP status codes.
    /// </summary>
    private static readonly Dictionary<string, int> ResultMethodToStatusCode = new(StringComparer.Ordinal)
    {
        ["BadRequest"] = 400,
        ["Unauthorized"] = 401,
        ["Forbidden"] = 403,
        ["NotFound"] = 404,
        ["Conflict"] = 409,
        ["Invalid"] = 400,
        ["RateLimited"] = 429,
        ["Error"] = 500,
        ["CriticalError"] = 500,
        ["Unavailable"] = 503,
    };

    /// <summary>
    /// Maps successful Result factory method names to HTTP status codes.
    /// </summary>
    private static readonly Dictionary<string, int> ResultMethodToSuccessHttpStatus = new(StringComparer.Ordinal)
    {
        ["Ok"] = 200,
        ["Success"] = 200,
        ["Created"] = 201,
        ["Accepted"] = 202,
        ["NoContent"] = 204,
    };

    /// <summary>
    /// Scans the handler method body for <c>Result.Created()</c>, <c>Result.NotFound()</c>, <c>Result.Invalid()</c>, etc.
    /// factory method calls and returns the corresponding error HTTP status codes.
    /// Success HTTP status codes are returned via <paramref name="successStatusCodes"/>.
    /// Only runs when the return type involves <c>Result</c> or <c>Result&lt;T&gt;</c>.
    /// </summary>
    private static int[] DetectResultStatusCodes(IMethodSymbol handlerMethod, ITypeSymbol returnType, Compilation compilation, out int[] successStatusCodes, out int[] validationStatusCodes)
    {
        successStatusCodes = [];
        validationStatusCodes = [];

        // Only scan if the return type involves Result/Result<T>
        var unwrapped = returnType.UnwrapTask(compilation).UnwrapNullable(compilation);

        // Unwrap tuple — check if first element is Result
        if (unwrapped is INamedTypeSymbol { IsTupleType: true } tupleType && tupleType.TupleElements.Length > 0)
            unwrapped = tupleType.TupleElements[0].Type;

        if (!unwrapped.IsResult(compilation))
            return [];

        // Get the syntax node for the method body
        var syntaxRef = handlerMethod.DeclaringSyntaxReferences.FirstOrDefault();
        if (syntaxRef == null)
            return [];

        var syntaxNode = syntaxRef.GetSyntax();
        var semanticModel = compilation.GetSemanticModel(syntaxNode.SyntaxTree);

        var detectedCodes = new HashSet<int>();
        var detectedSuccessCodes = new HashSet<int>();
        var detectedValidationCodes = new HashSet<int>();

        // Walk all descendant nodes looking for invocations of Result factory methods
        foreach (var invocation in syntaxNode.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var methodSymbol = semanticModel.GetSymbolInfo(invocation).Symbol as IMethodSymbol
                ?? semanticModel.GetSymbolInfo(invocation).CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();

            if (methodSymbol?.ContainingType?.IsResult(compilation) != true)
                continue;

            var methodName = methodSymbol.Name;

            if (ResultMethodToStatusCode.TryGetValue(methodName, out var statusCode))
            {
                detectedCodes.Add(statusCode);

                // Result.Invalid() is rendered as Results.ValidationProblem (HttpValidationProblemDetails)
                // by the default mapper, so its status code is documented as a validation problem.
                if (methodName == "Invalid")
                    detectedValidationCodes.Add(statusCode);
            }

            if (ResultMethodToSuccessHttpStatus.TryGetValue(methodName, out var successHttpStatus))
            {
                detectedSuccessCodes.Add(successHttpStatus);
            }
        }

        successStatusCodes = detectedSuccessCodes.OrderBy(c => c).ToArray();
        validationStatusCodes = detectedValidationCodes.OrderBy(c => c).ToArray();
        return detectedCodes.OrderBy(c => c).ToArray();
    }

    /// <summary>
    /// Gets a unique endpoint name for a message type, including generic type arguments.
    /// For EntityAction&lt;Order&gt; returns "EntityAction_Order".
    /// </summary>
    private static string GetEndpointName(INamedTypeSymbol messageType)
    {
        if (messageType.IsGenericType && !messageType.IsUnboundGenericType && messageType.TypeArguments.Length > 0)
        {
            var typeArgs = string.Join("_", messageType.TypeArguments.Select(GetTypeArgumentName));
            return $"{messageType.Name}_{typeArgs}";
        }

        return messageType.Name;
    }

    /// <summary>
    /// Gets a name for a type argument, recursively handling nested generic types.
    /// </summary>
    private static string GetTypeArgumentName(ITypeSymbol typeSymbol)
    {
        if (typeSymbol is INamedTypeSymbol namedType && namedType.IsGenericType && !namedType.IsUnboundGenericType)
        {
            var inner = string.Join("_", namedType.TypeArguments.Select(GetTypeArgumentName));
            return $"{namedType.Name}_{inner}";
        }

        return typeSymbol.Name;
    }

    #endregion

    #endregion

    #region Handler Middleware Extraction

    /// <summary>
    /// Extracts middleware references from [UseMiddleware] and custom attributes deriving from UseMiddlewareAttribute.
    /// </summary>
    private static List<HandlerMiddlewareReference> ExtractHandlerMiddlewareReferences(
        INamedTypeSymbol classSymbol,
        IMethodSymbol handlerMethod,
        Compilation compilation)
    {
        var references = new List<HandlerMiddlewareReference>();

        var useMiddlewareAttr = compilation.GetTypeByMetadataName(WellKnownTypes.UseMiddlewareAttribute);
        if (useMiddlewareAttr == null)
            return references;

        // Process method-level attributes first (higher priority)
        foreach (var attr in handlerMethod.GetAttributes())
        {
            var middlewareRef = TryGetMiddlewareReference(attr, useMiddlewareAttr, isMethodLevel: true, compilation);
            if (middlewareRef != null)
                references.Add(middlewareRef.Value);
        }

        // Process class-level attributes
        foreach (var attr in classSymbol.GetAttributes())
        {
            var middlewareRef = TryGetMiddlewareReference(attr, useMiddlewareAttr, isMethodLevel: false, compilation);
            if (middlewareRef != null)
                references.Add(middlewareRef.Value);
        }

        return references;
    }

    /// <summary>
    /// Attempts to extract a middleware reference from an attribute.
    /// Supports:
    /// 1. Direct [UseMiddleware(typeof(X))] usage on handlers
    /// 2. Custom attributes that have [UseMiddleware(typeof(X))] applied to them
    /// </summary>
    private static HandlerMiddlewareReference? TryGetMiddlewareReference(
        AttributeData attr,
        INamedTypeSymbol useMiddlewareAttr,
        bool isMethodLevel,
        Compilation compilation)
    {
        if (attr.AttributeClass == null)
            return null;

        string? middlewareTypeName = null;
        int order = int.MaxValue;

        // Case 1: Direct [UseMiddleware(typeof(X))] usage
        if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, useMiddlewareAttr))
        {
            if (attr.ConstructorArguments.Length > 0 &&
                attr.ConstructorArguments[0].Value is ITypeSymbol middlewareType)
            {
                middlewareTypeName = middlewareType.ToDisplayString();
            }

            // Get Order from named argument
            var orderArg = attr.NamedArguments.FirstOrDefault(na => na.Key == "Order");
            if (orderArg.Value.Value is int orderValue)
                order = orderValue;
        }
        // Case 2: Custom attribute that has [UseMiddleware(typeof(X))] applied to it
        else
        {
            // Check if the attribute class has [UseMiddleware] applied to it
            middlewareTypeName = GetMiddlewareTypeFromAttribute(attr.AttributeClass, useMiddlewareAttr);
        }

        if (middlewareTypeName == null)
            return null;

        return new HandlerMiddlewareReference
        {
            MiddlewareTypeName = middlewareTypeName,
            Order = order,
            IsMethodLevel = isMethodLevel
        };
    }

    /// <summary>
    /// Extracts the middleware type from a custom attribute that has [UseMiddleware(typeof(X))] applied to it.
    /// </summary>
    private static string? GetMiddlewareTypeFromAttribute(INamedTypeSymbol attributeClass, INamedTypeSymbol useMiddlewareAttr)
    {
        foreach (var attr in attributeClass.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, useMiddlewareAttr) &&
                attr.ConstructorArguments.Length > 0 &&
                attr.ConstructorArguments[0].Value is ITypeSymbol middlewareType)
            {
                return middlewareType.ToDisplayString();
            }
        }

        return null;
    }

    #endregion
}
