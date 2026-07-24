// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Analyzers.Infrastructure;
using Microsoft.AspNetCore.App.Analyzers.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Microsoft.Extensions.Validation;

/// <summary>
/// Performs the compilation-end traversal of the validatable object graph and reports diagnostics for
/// validation that the source generator would silently skip. Mirrors the traversal in
/// <see cref="ValidationsGenerator"/> so the analyzer and generator stay in agreement.
/// </summary>
internal sealed class GraphAnalysis
{
    private static readonly SymbolDisplayFormat s_fullyQualifiedFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    private readonly WellKnownTypes _wellKnownTypes;
    private readonly INamedTypeSymbol _iValidatableObject;
    private readonly INamedTypeSymbol _jsonIgnoreAttribute;
    private readonly INamedTypeSymbol _skipValidationAttribute;
    private readonly INamedTypeSymbol _fromServiceMetadata;
    private readonly INamedTypeSymbol _fromKeyedServiceAttribute;
    private readonly Dictionary<ITypeSymbol, bool> _validatableTypeCache = new(SymbolEqualityComparer.Default);

    public GraphAnalysis(WellKnownTypes wellKnownTypes)
    {
        _wellKnownTypes = wellKnownTypes;
        _iValidatableObject = wellKnownTypes.Get(WellKnownTypeData.WellKnownType.System_ComponentModel_DataAnnotations_IValidatableObject);
        _jsonIgnoreAttribute = wellKnownTypes.Get(WellKnownTypeData.WellKnownType.System_Text_Json_Serialization_JsonIgnoreAttribute);
        _skipValidationAttribute = wellKnownTypes.Get(WellKnownTypeData.WellKnownType.Microsoft_Extensions_Validation_SkipValidationAttribute);
        _fromServiceMetadata = wellKnownTypes.GetOptional(WellKnownTypeData.WellKnownType.Microsoft_AspNetCore_Http_Metadata_IFromServiceMetadata);
        _fromKeyedServiceAttribute = wellKnownTypes.GetOptional(WellKnownTypeData.WellKnownType.Microsoft_Extensions_DependencyInjection_FromKeyedServicesAttribute);
    }

    public void Run(
        CompilationAnalysisContext context,
        ICollection<ITypeSymbol> attributeRoots,
        IEnumerable<INamedTypeSymbol> caseDCandidates)
    {
        var validatableTypes = new HashSet<ValidatableType>(ValidatableTypeComparer.Instance);
        var visitedTypes = new List<ITypeSymbol>();

        foreach (var root in attributeRoots)
        {
            if (IsInaccessibleFromGeneratedCode(root))
            {
                // ASP0031: the generator silently skips this [ValidatableType].
                ReportOnSymbol(context, ValidationDiagnosticDescriptors._validatableTypeIsNotAccessible, GetAttributeLocation(root) ?? GetSourceLocation(root), root.ToDisplayString());
                continue;
            }

            ValidationsGenerator.TryExtractValidatableType(root, _wellKnownTypes, validatableTypes, visitedTypes);
        }

        ReportNonPublicValidatableProperties(context, visitedTypes);

        var graphTypeFqns = new HashSet<string>(validatableTypes.Select(v => v.TypeFQN));
        ReportTypesNotInGraph(context, caseDCandidates, graphTypeFqns);
    }

    // ASP0032: properties reached in the graph that would contribute validation but are silently skipped
    // because they are not public.
    private void ReportNonPublicValidatableProperties(CompilationAnalysisContext context, List<ITypeSymbol> visitedTypes)
    {
        foreach (var type in visitedTypes)
        {
            // The generator only inspects members of non-parsable types.
            if (ParsabilityHelper.GetParsability(type, _wellKnownTypes) is not Parsability.NotParsable)
            {
                continue;
            }

            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsImplicitlyDeclared
                    || property.IsIndexer
                    || property.IsStatic
                    || property.IsWriteOnly
                    || property.GetMethod is null
                    || property.IsEqualityContract(_wellKnownTypes)
                    || property.IsServiceProperty(_fromServiceMetadata, _fromKeyedServiceAttribute)
                    || property.IsJsonIgnoredProperty(_jsonIgnoreAttribute)
                    || property.IsSkippedValidationProperty(_skipValidationAttribute))
                {
                    continue;
                }

                // Public properties with a public getter are handled by the generator.
                if (property.DeclaredAccessibility is Accessibility.Public
                    && property.GetMethod.DeclaredAccessibility is Accessibility.Public)
                {
                    continue;
                }

                if (!ValidationsGenerator.HasValidationAttributes(property, _wellKnownTypes)
                    && !IsTypeValidatable(property.Type))
                {
                    continue;
                }

                var location = GetSourceLocation(property);
                if (location is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ValidationDiagnosticDescriptors._validatablePropertyIsNotAccessible,
                        location,
                        property.Name,
                        type.ToDisplayString()));
                }
            }
        }
    }

    // ASP0033: concrete types that are not part of the graph but implement/extend a graphed interface or
    // base type and add validation that would be silently skipped at run time.
    private void ReportTypesNotInGraph(CompilationAnalysisContext context, IEnumerable<INamedTypeSymbol> caseDCandidates, HashSet<string> graphTypeFqns)
    {
        foreach (var candidate in caseDCandidates)
        {
            var candidateFqn = candidate.ToDisplayString(s_fullyQualifiedFormat);
            if (graphTypeFqns.Contains(candidateFqn))
            {
                continue;
            }

            var graphedSupertype = GetGraphedSupertype(candidate, graphTypeFqns);
            if (graphedSupertype is null)
            {
                continue;
            }

            if (!AddsUncoveredValidation(candidate, graphedSupertype, graphTypeFqns))
            {
                continue;
            }

            var location = GetSourceLocation(candidate);
            if (location is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ValidationDiagnosticDescriptors._validatableTypeNotInGraph,
                    location,
                    candidate.ToDisplayString(),
                    graphedSupertype.ToDisplayString()));
            }
        }
    }

    private static INamedTypeSymbol? GetGraphedSupertype(INamedTypeSymbol candidate, HashSet<string> graphTypeFqns)
    {
        foreach (var @interface in candidate.AllInterfaces)
        {
            if (graphTypeFqns.Contains(@interface.ToDisplayString(s_fullyQualifiedFormat)))
            {
                return @interface;
            }
        }

        for (var baseType = candidate.BaseType; baseType is not null && baseType.SpecialType != SpecialType.System_Object; baseType = baseType.BaseType)
        {
            if (graphTypeFqns.Contains(baseType.ToDisplayString(s_fullyQualifiedFormat)))
            {
                return baseType;
            }
        }

        return null;
    }

    private bool AddsUncoveredValidation(INamedTypeSymbol candidate, INamedTypeSymbol graphedSupertype, HashSet<string> graphTypeFqns)
    {
        // The concrete type provides its own IValidatableObject.Validate implementation that is not part of
        // the graph, so it is silently skipped at run time.
        if (candidate.ImplementsInterface(_iValidatableObject)
            && _iValidatableObject.GetMembers("Validate").OfType<IMethodSymbol>().FirstOrDefault() is { } validateMethod
            && candidate.FindImplementationForInterfaceMember(validateMethod) is { } validateImplementation)
        {
            var implementationOwnerFqn = validateImplementation.ContainingType.ToDisplayString(s_fullyQualifiedFormat);
            if (!graphTypeFqns.Contains(implementationOwnerFqn))
            {
                return true;
            }
        }

        // Compute the validatable member names already covered by the graphed interface/base type.
        var coveredPropertyNames = new HashSet<string>();
        foreach (var property in graphedSupertype.GetMembers().OfType<IPropertySymbol>())
        {
            if (ValidationsGenerator.HasValidationAttributes(property, _wellKnownTypes) || IsTypeValidatable(property.Type))
            {
                coveredPropertyNames.Add(property.Name);
            }
        }

        // Validatable properties declared on the concrete type that are not covered by the graphed supertype.
        foreach (var property in candidate.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsImplicitlyDeclared || property.IsIndexer || property.IsStatic || property.IsWriteOnly || property.GetMethod is null)
            {
                continue;
            }

            if ((ValidationsGenerator.HasValidationAttributes(property, _wellKnownTypes) || IsTypeValidatable(property.Type))
                && !coveredPropertyNames.Contains(property.Name))
            {
                return true;
            }
        }

        // Type-level validation attributes declared on the concrete type but not on the graphed supertype.
        if (ValidationsGenerator.HasValidationAttributes(candidate, _wellKnownTypes)
            && !ValidationsGenerator.HasValidationAttributes(graphedSupertype, _wellKnownTypes))
        {
            return true;
        }

        return false;
    }

    private bool IsTypeValidatable(ITypeSymbol type)
    {
        if (_validatableTypeCache.TryGetValue(type, out var cached))
        {
            return cached;
        }

        var throwawayTypes = new HashSet<ValidatableType>(ValidatableTypeComparer.Instance);
        var throwawayVisited = new List<ITypeSymbol>();
        var result = ValidationsGenerator.TryExtractValidatableType(type, _wellKnownTypes, throwawayTypes, throwawayVisited);
        _validatableTypeCache[type] = result;
        return result;
    }

    private static bool IsInaccessibleFromGeneratedCode(ITypeSymbol type)
        => type is INamedTypeSymbol { IsFileLocal: true } ||
            type.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal);

    private static Location? GetAttributeLocation(ITypeSymbol type)
    {
        var validatableTypeAttribute = type.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.Name == "ValidatableTypeAttribute");
        return validatableTypeAttribute?.ApplicationSyntaxReference?.GetSyntax().GetLocation();
    }

    private static Location? GetSourceLocation(ISymbol symbol)
        => symbol.Locations.FirstOrDefault(l => l.IsInSource);

    private static void ReportOnSymbol(CompilationAnalysisContext context, DiagnosticDescriptor descriptor, Location? location, params object[] messageArgs)
    {
        if (location is not null && location.IsInSource)
        {
            context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));
        }
    }
}
