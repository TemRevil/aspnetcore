// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.AspNetCore.App.Analyzers.Infrastructure;
using Microsoft.AspNetCore.Http.RequestDelegateGenerator.StaticRouteHandlerModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Microsoft.Extensions.Validation;

/// <summary>
/// Reports cases where the validation source generator silently skips validation that the developer
/// likely intended to run. The analysis mirrors the traversal performed by the
/// <see cref="ValidationsGenerator"/> and only runs when an <c>AddValidation()</c> call is present in
/// the compilation, since without it the generator produces no code at all.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class ValidationsDiagnosticAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [
            ValidationDiagnosticDescriptors._validatableTypeIsNotAccessible,
            ValidationDiagnosticDescriptors._validatablePropertyIsNotAccessible,
            ValidationDiagnosticDescriptors._validatableTypeNotInGraph,
        ];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var compilation = context.Compilation;
        var validatableTypeAttribute = compilation.GetTypeByMetadataName("Microsoft.Extensions.Validation.ValidatableTypeAttribute");

        var wellKnownTypes = WellKnownTypes.GetOrCreate(compilation);

        var validatableTypes = new ConcurrentDictionary<ITypeSymbol, byte>(SymbolEqualityComparer.Default);

        if (validatableTypeAttribute is not null)
        {
            // This callback collects types that are attributed with [ValidatableType]
            context.RegisterOperationAction(context =>
            {
                var attributeOperation = (IAttributeOperation)context.Operation;
                if (context.ContainingSymbol is INamedTypeSymbol attributedType &&
                    attributeOperation.Operation is IObjectCreationOperation attributeObjectCreationOperation &&
                    validatableTypeAttribute.Equals(attributeObjectCreationOperation.Constructor?.ContainingType, SymbolEqualityComparer.Default))
                {
                    validatableTypes.TryAdd(attributedType, 0);
                }
            }, OperationKind.Attribute);
        }

        var addValidationFound = false;

        // This callback collects:
        // 1. Whether AddValidation is called.
        // 2. The types of minimal API parameters.
        context.RegisterOperationAction(context =>
        {
            var invocation = (IInvocationOperation)context.Operation;

            if (IsAddValidationInvocation(invocation))
            {
                addValidationFound = true;
                return;
            }

            var semanticModel = context.Operation.SemanticModel!;
            if (invocation.IsValidOperation(wellKnownTypes, out var endpointInvocation)
                && endpointInvocation.TryGetRouteHandlerMethod(semanticModel, out var routeHandlerMethod))
            {
                var fromServiceMetadata = wellKnownTypes.GetOptional(WellKnownTypeData.WellKnownType.Microsoft_AspNetCore_Http_Metadata_IFromServiceMetadata);
                var fromKeyedServiceAttribute = wellKnownTypes.GetOptional(WellKnownTypeData.WellKnownType.Microsoft_Extensions_DependencyInjection_FromKeyedServicesAttribute);
                var skipValidationAttribute = wellKnownTypes.Get(WellKnownTypeData.WellKnownType.Microsoft_Extensions_Validation_SkipValidationAttribute);

                foreach (var parameter in routeHandlerMethod.Parameters)
                {
                    if (parameter.IsServiceParameter(fromServiceMetadata, fromKeyedServiceAttribute)
                        || parameter.IsSkippedValidationParameter(skipValidationAttribute))
                    {
                        continue;
                    }

                    validatableTypes.TryAdd(parameter.Type, 0);
                }
            }
        }, OperationKind.Invocation);

        // Candidate types for the "not in graph" diagnostic (ASP0033).
        var caseDCandidates = new ConcurrentBag<INamedTypeSymbol>();

        context.RegisterSymbolAction(symbolContext =>
        {
            var type = (INamedTypeSymbol)symbolContext.Symbol;

            if (IsCaseDCandidate(type, wellKnownTypes))
            {
                caseDCandidates.Add(type);
            }
        }, SymbolKind.NamedType);

        context.RegisterCompilationEndAction(endContext =>
        {
            if (!addValidationFound)
            {
                // Only report if user calls AddValidation.
                // Consider reporting a diagnostic also if ValidatableTypeAttribute is explicitly used but AddValidation isn't.
                return;
            }

            var analysis = new GraphAnalysis(wellKnownTypes);
            analysis.Run(endContext, validatableTypes.Keys, caseDCandidates);
        });
    }

    private static bool IsAddValidationInvocation(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        return method.Name == "AddValidation"
            && method.ContainingType?.Name == "ValidationServiceCollectionExtensions"
            && method.ContainingAssembly?.Name == "Microsoft.Extensions.Validation";
    }

    private static bool IsCaseDCandidate(INamedTypeSymbol type, WellKnownTypes wellKnownTypes)
    {
        // Only concrete, non-static classes/structs/records can be instantiated behind an interface or base type.
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsStatic)
        {
            return false;
        }

        // Must implement an interface or extend a non-object base type to be reachable through the graph.
        var hasBaseType = type.BaseType is { SpecialType: not SpecialType.System_Object } baseType && baseType.SpecialType != SpecialType.System_ValueType;
        if (!type.AllInterfaces.Any() && !hasBaseType)
        {
            return false;
        }

        // Cheap pre-filter for a validation signal; the exact "adds uncovered validation" check happens at compilation end.
        if (ValidationsGenerator.HasIValidatableObjectInterface(type, wellKnownTypes)
            || ValidationsGenerator.HasValidationAttributes(type, wellKnownTypes))
        {
            return true;
        }

        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            if (ValidationsGenerator.HasValidationAttributes(property, wellKnownTypes))
            {
                return true;
            }
        }

        return false;
    }
}
