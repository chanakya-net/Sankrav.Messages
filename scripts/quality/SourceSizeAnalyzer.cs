using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace MessageBridge.Quality;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SourceSizeAnalyzer : DiagnosticAnalyzer
{
    private const int MaxLineLength = 140;
    private const int MaxFileLines = 500;
    private const int MaxMemberLines = 80;
    private const int MaxParameters = 6;
    private const int MaxNesting = 4;

    private static readonly DiagnosticDescriptor LineLength = Rule("IB1001", "Line length", MaxLineLength);
    private static readonly DiagnosticDescriptor FileLength = Rule("IB1002", "File lines", MaxFileLines);
    private static readonly DiagnosticDescriptor MethodLength = Rule("IB1003", "Member lines", MaxMemberLines);
    private static readonly DiagnosticDescriptor Parameters = Rule("IB1004", "Parameters", MaxParameters);
    private static readonly DiagnosticDescriptor Nesting = Rule("IB1005", "Nesting depth", MaxNesting);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [LineLength, FileLength, MethodLength, Parameters, Nesting];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxTreeAction(Analyze);
    }

    private static DiagnosticDescriptor Rule(string id, string label, int limit) =>
        new(id, label, $"{label} {{0}} exceeds {limit}", "Maintainability", DiagnosticSeverity.Info, true);

    private static void Analyze(SyntaxTreeAnalysisContext context)
    {
        var tree = context.Tree;
        var lines = tree.GetText(context.CancellationToken).Lines;
        var count = lines.Count - (lines[^1].Span.IsEmpty ? 1 : 0);
        if (count > MaxFileLines)
        {
            context.ReportDiagnostic(Diagnostic.Create(FileLength, Location.Create(tree, default(TextSpan)), count));
        }

        foreach (var line in lines)
        {
            if (line.Span.Length > MaxLineLength && !line.ToString().Contains("://", StringComparison.Ordinal))
            {
                context.ReportDiagnostic(Diagnostic.Create(LineLength, Location.Create(tree, line.Span), line.Span.Length));
            }
        }

        foreach (var node in tree.GetRoot(context.CancellationToken).DescendantNodes())
        {
            if (node is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax)
            {
                CheckMember(context, node);
            }
            else if (node is ClassDeclarationSyntax { ParameterList: { } constructor })
            {
                CheckParameters(context, constructor);
            }
        }
    }

    private static void CheckMember(SyntaxTreeAnalysisContext context, SyntaxNode node)
    {
        var span = node.GetLocation().GetLineSpan();
        var count = span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
        var location = node.GetFirstToken().GetLocation();
        if (count > MaxMemberLines)
        {
            context.ReportDiagnostic(Diagnostic.Create(MethodLength, location, count));
        }

        CheckParameters(context, node.ChildNodes().OfType<ParameterListSyntax>().FirstOrDefault());

        var depth = Depth(node);
        if (depth > MaxNesting)
        {
            context.ReportDiagnostic(Diagnostic.Create(Nesting, location, depth));
        }
    }

    private static void CheckParameters(SyntaxTreeAnalysisContext context, ParameterListSyntax? parameters)
    {
        if (parameters is not null && parameters.Parameters.Count > MaxParameters)
        {
            context.ReportDiagnostic(Diagnostic.Create(Parameters, parameters.OpenParenToken.GetLocation(), parameters.Parameters.Count));
        }
    }

    private static int Depth(SyntaxNode node)
    {
        var nested = node is IfStatementSyntax { Parent: not ElseClauseSyntax } or SwitchStatementSyntax
            or ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
            or TryStatementSyntax or LockStatementSyntax;
        var deepest = 0;
        foreach (var child in node.ChildNodes())
        {
            if (child is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
            {
                deepest = Math.Max(deepest, Depth(child));
            }
        }

        return deepest + (nested ? 1 : 0);
    }
}
