namespace SparkyEdit.ScriptPanel;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;

/// <summary>
/// A guard rail, NOT a sandbox: after compiling, every name the script uses is resolved and checked against a deny list
/// (file system, processes, network, reflection, native interop) and against the editor's own internals (only the script API
/// namespace of SparkyEdit may be used). It stops an AI script from wandering off by accident; it does not stop a determined attacker.
/// </summary>
internal static class ScriptGuard
{
    private static readonly string[] BannedNamespaces =
    [
        "System.IO", "System.Diagnostics", "System.Reflection", "System.Net", "System.Runtime.InteropServices",
        "System.Runtime.Loader", "System.Security", "System.Threading.Tasks.Dataflow", "System.Diagnostics.Process",
        "System.Data", "System.Management", "System.Windows", "System.CodeDom", "System.Xml", "Microsoft.Win32",
        "Microsoft.CodeAnalysis", "Avalonia", "Veldrid", "NAudio", "Newtonsoft",
    ];

    private static readonly string[] BannedTypes =
    [
        "System.Environment", "System.AppDomain", "System.Activator", "System.Type", "System.GC",
        "System.Threading.Thread", "System.Threading.ThreadPool", "System.Console",
    ];

    private const string AllowedEditorNamespace = "SparkyEdit.ScriptPanel.Api";

    /// <summary>Messages like "line 3: 'System.IO.File' is not available to scripts." Empty = fine.</summary>
    public static List<string> Check(Compilation compilation)
    {
        var problems = new List<string>();
        var seen = new HashSet<string>();

        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            SemanticModel model = compilation.GetSemanticModel(tree);
            foreach (SyntaxNode node in tree.GetRoot().DescendantNodes())
            {
                if (node is not (IdentifierNameSyntax or GenericNameSyntax))
                    continue;

                ISymbol? symbol = model.GetSymbolInfo(node).Symbol;
                if (symbol == null)
                    continue;

                string? reason = Why(symbol);
                if (reason == null)
                    continue;

                int line = tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
                string message = $"line {line}: {reason}";
                if (seen.Add(message))
                    problems.Add(message);
            }
        }

        return problems;
    }

    private static string? Why(ISymbol symbol)
    {
        // Locals, parameters, type parameters and the like never leave the script
        if (symbol is ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or ILabelSymbol or IRangeVariableSymbol or IDiscardSymbol)
            return null;

        INamedTypeSymbol? type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        string ns = type?.ContainingNamespace?.ToDisplayString() ?? (symbol as INamespaceSymbol)?.ToDisplayString() ?? symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        string typeName = type == null ? string.Empty : TypeFullName(type);

        // The scripting globals type itself lives in the editor assembly; it is how the script reaches Sparky / Log
        if (ns == AllowedEditorNamespace || ns == "SparkyEdit.ScriptPanel")
            return null;

        if (ns.StartsWith("SparkyEdit", StringComparison.Ordinal))
            return $"'{(typeName.Length > 0 ? typeName : ns)}' is an editor internal. Scripts may only use the Sparky object (Sparky.Timeline, Sparky.Assets, ...).";

        foreach (string banned in BannedNamespaces)
        {
            if (ns == banned || ns.StartsWith(banned + ".", StringComparison.Ordinal))
                return $"'{(typeName.Length > 0 ? typeName : ns)}' is not available to scripts (namespace {banned}).";
        }

        foreach (string banned in BannedTypes)
        {
            if (typeName == banned || typeName.StartsWith(banned + ".", StringComparison.Ordinal))
                return $"'{typeName}' is not available to scripts.";
        }

        return null;
    }

    private static string TypeFullName(INamedTypeSymbol type)
    {
        INamedTypeSymbol t = type.OriginalDefinition;
        string name = t.Name;
        while (t.ContainingType != null)
        {
            t = t.ContainingType;
            name = t.Name + "." + name;
        }
        string ns = t.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns.Length > 0 ? ns + "." + name : name;
    }
}
