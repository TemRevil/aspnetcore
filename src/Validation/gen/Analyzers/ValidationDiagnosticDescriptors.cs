// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.CodeAnalysis;

namespace Microsoft.Extensions.Validation;

internal static class ValidationDiagnosticDescriptors
{
    private const string Usage = "Usage";

    private static string GetHelpLinkUri(string id) => $"https://learn.microsoft.com/aspnet/core/diagnostics/{id.ToLowerInvariant()}";

    internal static readonly DiagnosticDescriptor _validatableTypeIsNotAccessible = new(
        "ASP0031",
        "[ValidatableType] is applied to an inaccessible type",
        "The type '{0}' is marked with [ValidatableType] but is not accessible from the generated validation code. The type must be public or internal and must not be a file-local type, otherwise its validation is silently skipped.",
        Usage,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: null,
        helpLinkUri: GetHelpLinkUri("ASP0031"),
        WellKnownDiagnosticTags.CompilationEnd);

    internal static readonly DiagnosticDescriptor _validatablePropertyIsNotAccessible = new(
        "ASP0032",
        "Validatable property is not accessible",
        "The property '{0}' on type '{1}' declares validation but is not public, so it is silently skipped by the validation source generator. Make the property and its getter public for it to be validated.",
        Usage,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: null,
        helpLinkUri: GetHelpLinkUri("ASP0032"),
        WellKnownDiagnosticTags.CompilationEnd);

    internal static readonly DiagnosticDescriptor _validatableTypeNotInGraph = new(
        "ASP0033",
        "Type participating in validation is not part of the validatable graph",
        "The type '{0}' implements or derives from '{1}', which participates in validation, but '{0}' itself is not part of the validatable graph and declares validation that is silently skipped at run time. Add [ValidatableType] to '{0}'.",
        Usage,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: null,
        helpLinkUri: GetHelpLinkUri("ASP0033"),
        WellKnownDiagnosticTags.CompilationEnd);
}
