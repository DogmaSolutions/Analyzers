using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DogmaSolutions.Analyzers;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DSA005CodeFixProvider))]
[Shared]
// ReSharper disable once InconsistentNaming
public sealed class DSA005CodeFixProvider : CodeFixProvider
{
    private static readonly string[] StartKeywords = { "start", "begin", "init" };
    private static readonly string[] EndKeywords = { "stop", "finish", "end", "complete" };

    public override ImmutableArray<string> FixableDiagnosticIds => [DSA005Analyzer.DiagnosticId];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root == null)
            return;

        var diagnostic = context.Diagnostics[0];
        var diagnosticSpan = diagnostic.Location.SourceSpan;

        var node = root.FindNode(diagnosticSpan);
        var method = node as MethodDeclarationSyntax ?? node.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();

        if (method?.Body != null)
        {
            var expressions = FindMatchingExpressions(method.Body);
            var extractableGroups = expressions.GroupBy(BuildKey).Where(g => g.Count() >= 2).ToList();
            var hasExtractableGroup = extractableGroups.Count > 0;

            if (hasExtractableGroup)
            {
                var elapsedTimePairFound = false;
                var semanticModel = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
                if (semanticModel != null)
                {
                    var pairs = FindElapsedTimePairs(method.Body, semanticModel);
                    if (pairs.Count > 0)
                    {
                        var dateTimeProp = pairs[0].DateTimeProperty;
                        var typeName = pairs[0].TypeName;

                        var stopwatchTitle = dateTimeProp == "UtcNow"
                            ? $"Replace {typeName}.UtcNow with Stopwatch"
                            : $"Replace {typeName}.Now with Stopwatch";

                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: stopwatchTitle,
                                createChangedDocument: ct => ReplaceWithStopwatchAsync(context.Document, method, ct),
                                equivalenceKey: DSA005Analyzer.DiagnosticId + "_Stopwatch"),
                            diagnostic);

                        var getTimestampTitle = dateTimeProp == "UtcNow"
                            ? $"Replace {typeName}.UtcNow with Stopwatch.GetTimestamp"
                            : $"Replace {typeName}.Now with Stopwatch.GetTimestamp";

                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: getTimestampTitle,
                                createChangedDocument: ct => ReplaceWithGetTimestampAsync(context.Document, method, ct),
                                equivalenceKey: DSA005Analyzer.DiagnosticId + "_GetTimestamp"),
                            diagnostic);

                        elapsedTimePairFound = true;
                    }
                }

                // Collapsing the readings of an interval measurement into one variable would make the interval always zero.
                if (!elapsedTimePairFound && !extractableGroups.Any(g => g.Count(e => IsPartOfElapsedMeasurement(e, method.Body)) >= 2))
                {
                    context.RegisterCodeFix(
                        CodeAction.Create(
                            title: "Extract to single point-in-time variable",
                            createChangedDocument: ct => ExtractToVariableAsync(context.Document, method, ct),
                            equivalenceKey: DSA005Analyzer.DiagnosticId),
                        diagnostic);
                }
            }
        }

        ReviewCommentCodeFix.Register(
            context,
            diagnostic,
            node,
            DSA005Analyzer.DiagnosticId,
            nameof(Resources.DSA005ReviewComment));
    }

    #region Extract to variable (existing fix)

    private static async Task<Document> ExtractToVariableAsync(
        Document document,
        MethodDeclarationSyntax method,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root == null || method.Body == null)
            return document;

        var body = method.Body;
        var expressions = FindMatchingExpressions(body);
        var extractableGroups = expressions.GroupBy(BuildKey).Where(g => g.Count() >= 2).ToList();

        if (extractableGroups.Count == 0)
            return document;

        var existingNames = CollectExistingNames(method);
        var nameMap = new Dictionary<string, string>();
        foreach (var group in extractableGroups)
        {
            var propName = group.First().Name.Identifier.ValueText;
            var baseName = propName == "UtcNow" ? "utcNow" : "now";
            var varName = ResolveNameConflicts(baseName, existingNames);
            existingNames.Add(varName);
            nameMap[group.Key] = varName;
        }

        var expressionsToReplace = extractableGroups.SelectMany(g => g).ToList();
        var newBody = body.ReplaceNodes(
            expressionsToReplace,
            (original, rewritten) =>
            {
                var key = BuildKey(original);
                return SyntaxFactory.IdentifierName(nameMap[key]).WithLeadingTrivia(rewritten.GetLeadingTrivia()).WithTrailingTrivia(rewritten.GetTrailingTrivia());
            });

        var firstStmtTrivia = body.Statements.First().GetLeadingTrivia();
        var eolTrivia = SyntaxUtils.GetEndOfLineTrivia(body);

        var declarations = new List<StatementSyntax>();
        foreach (var group in extractableGroups)
        {
            var varName = nameMap[group.Key];
            var declaration = SyntaxFactory.LocalDeclarationStatement(
                    SyntaxFactory.VariableDeclaration(
                        SyntaxFactory.IdentifierName("var"),
                        SyntaxFactory.SingletonSeparatedList(
                            SyntaxFactory.VariableDeclarator(varName).
                                WithInitializer(
                                    SyntaxFactory.EqualsValueClause(
                                        group.First().WithoutTrivia()))))).
                NormalizeWhitespace().
                WithLeadingTrivia(firstStmtTrivia).
                WithTrailingTrivia(eolTrivia);

            declarations.Add(declaration);
        }

        var newStatements = newBody.Statements;
        for (var i = declarations.Count - 1; i >= 0; i--)
            newStatements = newStatements.Insert(0, declarations[i]);

        newBody = newBody.WithStatements(newStatements);

        var newRoot = root.ReplaceNode(body, newBody);
        return document.WithSyntaxRoot(newRoot);
    }

    #endregion

    #region Replace with timing pattern

    private static Task<Document> ReplaceWithStopwatchAsync(
        Document document,
        MethodDeclarationSyntax method,
        CancellationToken cancellationToken)
        => ReplaceWithTimingPatternAsync(
            document,
            method,
            CreateStopwatchStartNewExpression,
            CreateElapsedAccessExpression,
            CreateElapsedVarDeclaration,
            "stopwatch",
            cancellationToken);

    private static Task<Document> ReplaceWithGetTimestampAsync(
        Document document,
        MethodDeclarationSyntax method,
        CancellationToken cancellationToken)
        => ReplaceWithTimingPatternAsync(
            document,
            method,
            CreateGetTimestampExpression,
            CreateGetElapsedTimeExpression,
            CreateGetElapsedTimeVarDeclaration,
            "startTimestamp",
            cancellationToken);

    private static async Task<Document> ReplaceWithTimingPatternAsync(
        Document document,
        MethodDeclarationSyntax method,
        Func<ExpressionSyntax> createStartExpression,
        Func<string, ExpressionSyntax> createElapsedExpression,
        Func<string, string, LocalDeclarationStatementSyntax> createElapsedVarDecl,
        string preferredKeptName,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root == null || method.Body == null)
            return document;

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel == null)
            return document;

        var pairs = FindElapsedTimePairs(method.Body, semanticModel);
        if (pairs.Count == 0)
            return document;

        var existingNames = CollectExistingNames(method);

        var removeAnnotation = new SyntaxAnnotation("DSA005_remove");
        var replacements = new Dictionary<SyntaxNode, SyntaxNode>();
        var replaceAnnotations = new List<(SyntaxAnnotation Annotation, string ElapsedVarName, string StartVarName)>();

        var insertAnnotations = new List<(SyntaxAnnotation Annotation, string VarName)>();

        foreach (var pair in pairs)
        {
            if (pair.KeptStartStatement != null)
            {
                // The wall-clock variable is used elsewhere: keep it, and time the interval with a separate variable.
                var timingVarName = ResolveNameConflicts(preferredKeptName, existingNames);
                existingNames.Add(timingVarName);

                var insertAnnotation = new SyntaxAnnotation("DSA005_insert_" + timingVarName);
                insertAnnotations.Add((insertAnnotation, timingVarName));
                replacements[pair.KeptStartStatement] = pair.KeptStartStatement.WithAdditionalAnnotations(insertAnnotation);

                foreach (var sub in pair.Subtractions)
                    replacements[sub.Expression] = createElapsedExpression(timingVarName);

                continue;
            }

            replacements[pair.StartInitializerExpression] = createStartExpression();

            if (pair.EndStatement == null)
            {
                foreach (var sub in pair.Subtractions)
                    replacements[sub.Expression] = createElapsedExpression(pair.StartVarName);
            }
            else
            {
                bool singleAssigned = pair.Subtractions.Count == 1 && pair.Subtractions[0].IsAssignedToVariable;

                if (singleAssigned)
                {
                    replacements[pair.Subtractions[0].Expression] = createElapsedExpression(pair.StartVarName);
                    replacements[pair.EndStatement] = pair.EndStatement.WithAdditionalAnnotations(removeAnnotation);
                }
                else
                {
                    var elapsedVarName = DeriveElapsedVariableName(pair.StartVarName, existingNames);
                    existingNames.Add(elapsedVarName);

                    var annotation = new SyntaxAnnotation("DSA005_elapsed_" + elapsedVarName);
                    replaceAnnotations.Add((annotation, elapsedVarName, pair.StartVarName));
                    replacements[pair.EndStatement] = pair.EndStatement.WithAdditionalAnnotations(annotation);

                    foreach (var sub in pair.Subtractions)
                        replacements[sub.Expression] = SyntaxFactory.IdentifierName(elapsedVarName);
                }
            }
        }

        var newRoot = root.ReplaceNodes(
            replacements.Keys,
            (original, rewritten) =>
            {
                var replacement = replacements[original];
                return replacement.WithLeadingTrivia(rewritten.GetLeadingTrivia()).WithTrailingTrivia(rewritten.GetTrailingTrivia());
            });

        while (true)
        {
            var nodeToRemove = newRoot.GetAnnotatedNodes(removeAnnotation).FirstOrDefault();
            if (nodeToRemove == null)
                break;
            newRoot = newRoot.RemoveNode(nodeToRemove, SyntaxRemoveOptions.KeepNoTrivia);
        }

        foreach (var entry in replaceAnnotations)
        {
            var annotatedNode = newRoot.GetAnnotatedNodes(entry.Annotation).FirstOrDefault();
            if (annotatedNode == null)
                continue;

            var newDecl = createElapsedVarDecl(entry.ElapsedVarName, entry.StartVarName).
                WithLeadingTrivia(annotatedNode.GetLeadingTrivia()).
                WithTrailingTrivia(annotatedNode.GetTrailingTrivia());
            newRoot = newRoot.ReplaceNode(annotatedNode, newDecl);
        }

        foreach (var entry in insertAnnotations)
        {
            var annotatedStatement = newRoot.GetAnnotatedNodes(entry.Annotation).FirstOrDefault();
            if (annotatedStatement == null)
                continue;

            var timingDeclaration = SyntaxFactory.LocalDeclarationStatement(
                    SyntaxFactory.VariableDeclaration(
                        SyntaxFactory.IdentifierName("var"),
                        SyntaxFactory.SingletonSeparatedList(
                            SyntaxFactory.VariableDeclarator(entry.VarName).
                                WithInitializer(SyntaxFactory.EqualsValueClause(createStartExpression()))))).
                NormalizeWhitespace().
                WithLeadingTrivia(annotatedStatement.GetLeadingTrivia()).
                WithTrailingTrivia(annotatedStatement.GetTrailingTrivia());

            newRoot = newRoot.InsertNodesAfter(annotatedStatement, new[] { timingDeclaration });
        }

        newRoot = EnsureUsingDirective(newRoot, "System.Diagnostics");

        return document.WithSyntaxRoot(newRoot);
    }

    private static List<ElapsedTimePairInfo> FindElapsedTimePairs(BlockSyntax body, SemanticModel model)
    {
        var dateTimeVars = CollectDateTimeVars(body);
        var startVars = dateTimeVars.Where(v => ContainsStartKeyword(v.Declarator.Identifier.ValueText)).ToList();
        var endVars = dateTimeVars.Where(v => ContainsEndKeyword(v.Declarator.Identifier.ValueText)).ToList();

        var pairs = new List<ElapsedTimePairInfo>();
        var usedDeclarators = new HashSet<VariableDeclaratorSyntax>();

        // Pass 1: find start+end variable pairs
        foreach (var startVar in startVars.Where(v => !usedDeclarators.Contains(v.Declarator)))
        {
            var pair = TryCreateStartEndPair(startVar, endVars, usedDeclarators, body, model);
            if (pair != null)
                pairs.Add(pair);
        }

        // Pass 2: find start variables with inline DateTime subtraction (no end variable)
        foreach (var startVar in startVars.Where(v => !usedDeclarators.Contains(v.Declarator)))
        {
            var pair = TryCreateInlineSubtractionPair(startVar, usedDeclarators, body, model);
            if (pair != null)
                pairs.Add(pair);
        }

        return pairs;
    }

    /// <summary>
    /// The local variables initialized with DateTime.Now / UtcNow (or DateTimeOffset.Now / UtcNow).
    /// </summary>
    private static List<DateTimeVarInfo> CollectDateTimeVars(BlockSyntax body)
    {
        var dateTimeVars = new List<DateTimeVarInfo>();

        foreach (var localDecl in body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            foreach (var declarator in localDecl.Declaration.Variables)
            {
                if (declarator.Initializer?.Value is MemberAccessExpressionSyntax memberAccess &&
                    memberAccess.Expression is IdentifierNameSyntax { Identifier.ValueText: "DateTime" or "DateTimeOffset" } typeSyntax &&
                    memberAccess.Name?.Identifier.ValueText is "Now" or "UtcNow")
                {
                    dateTimeVars.Add(
                        new DateTimeVarInfo(
                            declarator,
                            localDecl,
                            memberAccess,
                            memberAccess.Name.Identifier.ValueText,
                            typeSyntax.Identifier.ValueText));
                }
            }
        }

        return dateTimeVars;
    }

    /// <summary>
    /// Pairs a start variable with the first end variable (same property and type) such that both are only used in
    /// subtractions. Marks both as used when a pair is found.
    /// </summary>
    private static ElapsedTimePairInfo TryCreateStartEndPair(
        DateTimeVarInfo startVar,
        IEnumerable<DateTimeVarInfo> endVars,
        HashSet<VariableDeclaratorSyntax> usedDeclarators,
        BlockSyntax body,
        SemanticModel model)
    {
        foreach (var endVar in endVars)
        {
            if (usedDeclarators.Contains(endVar.Declarator))
                continue;

            if (startVar.DateTimeProperty != endVar.DateTimeProperty || startVar.TypeName != endVar.TypeName)
                continue;
            if (startVar.Declarator == endVar.Declarator)
                continue;

            var subtractions = FindSubtractionExpressions(body, startVar.Declarator, endVar.Declarator, model);
            if (subtractions.Count == 0)
                continue;

            if (!AreVariablesOnlyUsedInSubtractions(body, startVar.Declarator, endVar.Declarator, subtractions, model))
                continue;

            usedDeclarators.Add(startVar.Declarator);
            usedDeclarators.Add(endVar.Declarator);

            return new ElapsedTimePairInfo(
                startVar.Declarator,
                endVar.Declarator,
                endVar.Statement,
                startVar.InitializerExpression,
                startVar.Declarator.Identifier.ValueText,
                endVar.Declarator.Identifier.ValueText,
                startVar.DateTimeProperty,
                startVar.TypeName,
                subtractions);
        }

        return null;
    }

    /// <summary>
    /// Pairs a start variable with the inline subtractions (DateTime.Now - start) using it, if it is only used there.
    /// Marks the start variable as used when a pair is found.
    /// </summary>
    private static ElapsedTimePairInfo TryCreateInlineSubtractionPair(
        DateTimeVarInfo startVar,
        HashSet<VariableDeclaratorSyntax> usedDeclarators,
        BlockSyntax body,
        SemanticModel model)
    {
        var inlineSubtractions = FindInlineSubtractionExpressions(
            body,
            startVar.Declarator,
            startVar.DateTimeProperty,
            startVar.TypeName,
            model);
        if (inlineSubtractions.Count == 0)
            return null;

        var onlyUsedInSubtractions = AreVariablesOnlyUsedInSubtractions(body, startVar.Declarator, null, inlineSubtractions, model);
        if (!onlyUsedInSubtractions && startVar.Statement.Parent is not BlockSyntax)
            return null;

        usedDeclarators.Add(startVar.Declarator);

        return new ElapsedTimePairInfo(
            startVar.Declarator,
            null,
            null,
            startVar.InitializerExpression,
            startVar.Declarator.Identifier.ValueText,
            null,
            startVar.DateTimeProperty,
            startVar.TypeName,
            inlineSubtractions,
            onlyUsedInSubtractions ? null : startVar.Statement);
    }

    private static List<SubtractionMatch> FindSubtractionExpressions(
        BlockSyntax body,
        VariableDeclaratorSyntax startDeclarator,
        VariableDeclaratorSyntax endDeclarator,
        SemanticModel model)
    {
        var startSymbol = model.GetDeclaredSymbol(startDeclarator);
        var endSymbol = model.GetDeclaredSymbol(endDeclarator);
        if (startSymbol == null || endSymbol == null)
            return [];

        var result = new List<SubtractionMatch>();

        foreach (var binary in body.DescendantNodes().OfType<BinaryExpressionSyntax>().Where(b => b.IsKind(SyntaxKind.SubtractExpression)))
        {
            var leftSymbol = model.GetSymbolInfo(binary.Left).Symbol;
            var rightSymbol = model.GetSymbolInfo(binary.Right).Symbol;

            if (SymbolEqualityComparer.Default.Equals(leftSymbol, endSymbol) &&
                SymbolEqualityComparer.Default.Equals(rightSymbol, startSymbol))
            {
                bool isAssigned = binary.Parent is EqualsValueClauseSyntax evc &&
                                  evc.Parent is VariableDeclaratorSyntax;
                result.Add(new SubtractionMatch(binary, isAssigned));
            }
        }

        return result;
    }

    private static List<SubtractionMatch> FindInlineSubtractionExpressions(
        BlockSyntax body,
        VariableDeclaratorSyntax startDeclarator,
        string dateTimeProperty,
        string typeName,
        SemanticModel model)
    {
        var startSymbol = model.GetDeclaredSymbol(startDeclarator);
        if (startSymbol == null)
            return [];

        var result = new List<SubtractionMatch>();

        foreach (var binary in body.DescendantNodes().OfType<BinaryExpressionSyntax>().Where(b => b.IsKind(SyntaxKind.SubtractExpression)))
        {
            if (binary.Left is MemberAccessExpressionSyntax memberAccess &&
                memberAccess.Expression is IdentifierNameSyntax { Identifier.ValueText: "DateTime" or "DateTimeOffset" } leftType &&
                leftType.Identifier.ValueText == typeName &&
                memberAccess.Name?.Identifier.ValueText == dateTimeProperty)
            {
                var rightSymbol = model.GetSymbolInfo(binary.Right).Symbol;
                if (SymbolEqualityComparer.Default.Equals(rightSymbol, startSymbol))
                {
                    bool isAssigned = binary.Parent is EqualsValueClauseSyntax evc &&
                                      evc.Parent is VariableDeclaratorSyntax;
                    result.Add(new SubtractionMatch(binary, isAssigned));
                }
            }
        }

        foreach (var invocation in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Subtract", Expression: MemberAccessExpressionSyntax nowAccess } &&
                IsDateTimeNowAccess(nowAccess, dateTimeProperty, typeName) &&
                invocation.ArgumentList.Arguments.Count == 1 &&
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(invocation.ArgumentList.Arguments[0].Expression).Symbol, startSymbol))
            {
                bool isAssigned = invocation.Parent is EqualsValueClauseSyntax evc &&
                                  evc.Parent is VariableDeclaratorSyntax;
                result.Add(new SubtractionMatch(invocation, isAssigned));
            }
        }

        return result;
    }

    private static bool IsDateTimeNowAccess(MemberAccessExpressionSyntax access, string dateTimeProperty, string typeName)
    {
        return access.Expression is IdentifierNameSyntax { Identifier.ValueText: "DateTime" or "DateTimeOffset" } type &&
               type.Identifier.ValueText == typeName &&
               access.Name?.Identifier.ValueText == dateTimeProperty;
    }

    private static bool AreVariablesOnlyUsedInSubtractions(
        BlockSyntax body,
        VariableDeclaratorSyntax startDeclarator,
        VariableDeclaratorSyntax endDeclarator,
        List<SubtractionMatch> subtractions,
        SemanticModel model)
    {
        var startSymbol = model.GetDeclaredSymbol(startDeclarator);
        if (startSymbol == null)
            return false;

        var endSymbol = endDeclarator != null ? model.GetDeclaredSymbol(endDeclarator) : null;
        if (endDeclarator != null && endSymbol == null)
            return false;

        var subtractionSpans = subtractions.Select(s => s.Expression.Span).ToList();

        foreach (var identifier in body.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var symbol = model.GetSymbolInfo(identifier).Symbol;
            if (!SymbolEqualityComparer.Default.Equals(symbol, startSymbol) &&
                (endSymbol == null || !SymbolEqualityComparer.Default.Equals(symbol, endSymbol)))
                continue;

            bool insideSubtraction = subtractionSpans.Any(span => span.Contains(identifier.Span));
            if (!insideSubtraction)
                return false;
        }

        return true;
    }

    private static ExpressionSyntax CreateStopwatchStartNewExpression()
    {
        return SyntaxFactory.InvocationExpression(
            SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.IdentifierName("Stopwatch"),
                SyntaxFactory.IdentifierName("StartNew")));
    }

    private static ExpressionSyntax CreateElapsedAccessExpression(string stopwatchVarName)
    {
        return SyntaxFactory.MemberAccessExpression(
            SyntaxKind.SimpleMemberAccessExpression,
            SyntaxFactory.IdentifierName(stopwatchVarName),
            SyntaxFactory.IdentifierName("Elapsed"));
    }

    private static LocalDeclarationStatementSyntax CreateElapsedVarDeclaration(
        string elapsedVarName,
        string startVarName)
    {
        return SyntaxFactory.LocalDeclarationStatement(
                SyntaxFactory.VariableDeclaration(
                    SyntaxFactory.IdentifierName("var"),
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.VariableDeclarator(elapsedVarName).
                            WithInitializer(
                                SyntaxFactory.EqualsValueClause(
                                    CreateElapsedAccessExpression(startVarName)))))).
            NormalizeWhitespace();
    }

    private static ExpressionSyntax CreateGetTimestampExpression()
    {
        return SyntaxFactory.InvocationExpression(
            SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.IdentifierName("Stopwatch"),
                SyntaxFactory.IdentifierName("GetTimestamp")));
    }

    private static ExpressionSyntax CreateGetElapsedTimeExpression(string startVarName)
    {
        return SyntaxFactory.InvocationExpression(
            SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.IdentifierName("Stopwatch"),
                SyntaxFactory.IdentifierName("GetElapsedTime")),
            SyntaxFactory.ArgumentList(
                SyntaxFactory.SingletonSeparatedList(
                    SyntaxFactory.Argument(
                        SyntaxFactory.IdentifierName(startVarName)))));
    }

    private static LocalDeclarationStatementSyntax CreateGetElapsedTimeVarDeclaration(
        string elapsedVarName,
        string startVarName)
    {
        return SyntaxFactory.LocalDeclarationStatement(
                SyntaxFactory.VariableDeclaration(
                    SyntaxFactory.IdentifierName("var"),
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.VariableDeclarator(elapsedVarName).
                            WithInitializer(
                                SyntaxFactory.EqualsValueClause(
                                    CreateGetElapsedTimeExpression(startVarName)))))).
            NormalizeWhitespace();
    }

    private static string DeriveElapsedVariableName(string startVarName, HashSet<string> existingNames)
    {
        var lower = startVarName.ToLowerInvariant();

        foreach (var keyword in StartKeywords)
        {
            var searchIdx = 0;
            while ((searchIdx = lower.IndexOf(keyword, searchIdx, StringComparison.Ordinal)) >= 0)
            {
                var endIdx = searchIdx + keyword.Length;
                var leftBoundary = searchIdx == 0 || startVarName[searchIdx - 1] == '_' || char.IsUpper(startVarName[searchIdx]);
                var rightBoundary = endIdx == startVarName.Length || startVarName[endIdx] == '_' || char.IsUpper(startVarName[endIdx]);

                if (leftBoundary && rightBoundary)
                {
                    var replacement = char.IsUpper(startVarName[searchIdx]) ? "Elapsed" : "elapsed";
                    var derived = startVarName.Substring(0, searchIdx) + replacement + startVarName.Substring(endIdx);
                    return ResolveNameConflicts(derived, existingNames);
                }

                searchIdx++;
            }
        }

        return ResolveNameConflicts(startVarName + "Elapsed", existingNames);
    }

    private static SyntaxNode EnsureUsingDirective(SyntaxNode root, string namespaceName)
    {
        if (root is not CompilationUnitSyntax compilationUnit)
            return root;

        if (compilationUnit.Usings.Any(u => u.Name?.ToString() == namespaceName))
            return root;

        var parts = namespaceName.Split('.');
        NameSyntax name = SyntaxFactory.IdentifierName(parts[0]);
        for (var i = 1; i < parts.Length; i++)
            name = SyntaxFactory.QualifiedName(name, SyntaxFactory.IdentifierName(parts[i]));

        var eol = SyntaxUtils.GetEndOfLineTrivia(compilationUnit);
        var usingDirective = SyntaxFactory.UsingDirective(name).NormalizeWhitespace().WithTrailingTrivia(eol);

        return compilationUnit.AddUsings(usingDirective);
    }

    #endregion

    #region Shared helpers

    /// <summary>
    /// True when the reading is one end of an interval: it is an operand of a subtraction, or it initializes a local
    /// variable that is. Two such readings of the same property delimit an interval, and collapsing them would zero it.
    /// </summary>
    private static bool IsPartOfElapsedMeasurement(MemberAccessExpressionSyntax reading, BlockSyntax body)
    {
        if (IsSubtractionOperand(reading))
            return true;

        if (reading.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator })
        {
            var name = declarator.Identifier.ValueText;
            return body.DescendantNodes().
                OfType<IdentifierNameSyntax>().
                Any(i => i.Identifier.ValueText == name && IsSubtractionOperand(i));
        }

        return false;
    }

    private static bool IsSubtractionOperand(ExpressionSyntax operand)
    {
        switch (operand.Parent)
        {
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.SubtractExpression):
                return true;
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Subtract" } access when access.Expression == operand:
                return true;
            case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Subtract" } } } }:
                return true;
            default:
                return false;
        }
    }

    private static bool ContainsStartKeyword(string name)
    {
        return StartKeywords.Any(k => ContainsKeywordAtWordBoundary(name, k));
    }

    private static bool ContainsEndKeyword(string name)
    {
        return EndKeywords.Any(k => ContainsKeywordAtWordBoundary(name, k));
    }

    private static bool ContainsKeywordAtWordBoundary(string name, string keyword)
    {
        var lower = name.ToLowerInvariant();
        var idx = 0;
        while ((idx = lower.IndexOf(keyword, idx, StringComparison.Ordinal)) >= 0)
        {
            var endIdx = idx + keyword.Length;
            var leftBoundary = idx == 0 || name[idx - 1] == '_' || char.IsUpper(name[idx]);
            var rightBoundary = endIdx == name.Length || name[endIdx] == '_' || char.IsUpper(name[endIdx]);

            if (leftBoundary && rightBoundary)
                return true;

            idx++;
        }

        return false;
    }

    private static List<MemberAccessExpressionSyntax> FindMatchingExpressions(SyntaxNode container)
    {
        return container.DescendantNodes().
            OfType<MemberAccessExpressionSyntax>().
            Where(m => m.Expression is IdentifierNameSyntax { Identifier.ValueText: "DateTime" or "DateTimeOffset" } &&
                       m.Name?.Identifier.ValueText is "Now" or "UtcNow").
            ToList();
    }

    private static string BuildKey(MemberAccessExpressionSyntax expr)
    {
        var typeName = ((IdentifierNameSyntax)expr.Expression).Identifier.ValueText;
        var propName = expr.Name.Identifier.ValueText;
        return typeName + "." + propName;
    }

    private static HashSet<string> CollectExistingNames(SyntaxNode scope)
    {
        var names = new HashSet<string>(
            scope.DescendantNodes().OfType<VariableDeclaratorSyntax>().Select(v => v.Identifier.ValueText));

        foreach (var param in scope.DescendantNodes().OfType<ParameterSyntax>())
            names.Add(param.Identifier.ValueText);

        return names;
    }

    private static string ResolveNameConflicts(string baseName, HashSet<string> existingNames)
    {
        if (!existingNames.Contains(baseName))
            return baseName;

        var suffix = 1;
        while (existingNames.Contains(baseName + suffix))
            suffix++;

        return baseName + suffix;
    }

    #endregion

    #region Data types

    private sealed class DateTimeVarInfo
    {
        public DateTimeVarInfo(
            VariableDeclaratorSyntax declarator,
            LocalDeclarationStatementSyntax statement,
            MemberAccessExpressionSyntax initializerExpression,
            string dateTimeProperty,
            string typeName)
        {
            Declarator = declarator;
            Statement = statement;
            InitializerExpression = initializerExpression;
            DateTimeProperty = dateTimeProperty;
            TypeName = typeName;
        }

        public VariableDeclaratorSyntax Declarator { get; }
        public LocalDeclarationStatementSyntax Statement { get; }
        public MemberAccessExpressionSyntax InitializerExpression { get; }
        public string DateTimeProperty { get; }
        public string TypeName { get; }
    }

    private sealed class ElapsedTimePairInfo
    {
        public ElapsedTimePairInfo(
            VariableDeclaratorSyntax startDeclarator,
            VariableDeclaratorSyntax endDeclarator,
            LocalDeclarationStatementSyntax endStatement,
            MemberAccessExpressionSyntax startInitializerExpression,
            string startVarName,
            string endVarName,
            string dateTimeProperty,
            string typeName,
            List<SubtractionMatch> subtractions,
            LocalDeclarationStatementSyntax keptStartStatement = null)
        {
            KeptStartStatement = keptStartStatement;
            StartDeclarator = startDeclarator;
            EndDeclarator = endDeclarator;
            EndStatement = endStatement;
            StartInitializerExpression = startInitializerExpression;
            StartVarName = startVarName;
            EndVarName = endVarName;
            DateTimeProperty = dateTimeProperty;
            TypeName = typeName;
            Subtractions = subtractions;
        }

        public VariableDeclaratorSyntax StartDeclarator { get; }
        public VariableDeclaratorSyntax EndDeclarator { get; } // null for inline pattern
        public LocalDeclarationStatementSyntax EndStatement { get; } // null for inline pattern
        public MemberAccessExpressionSyntax StartInitializerExpression { get; }
        public string StartVarName { get; }
        public string EndVarName { get; } // null for inline pattern
        public string DateTimeProperty { get; }
        public string TypeName { get; }
        public List<SubtractionMatch> Subtractions { get; }

        /// <summary>
        /// Set when the start variable is also used outside the subtractions (for example, it is stored or passed along):
        /// it is kept as is, and a separate timing variable is added right after its declaration.
        /// </summary>
        public LocalDeclarationStatementSyntax KeptStartStatement { get; } // null when the start variable is replaced
    }

    private sealed class SubtractionMatch
    {
        public SubtractionMatch(ExpressionSyntax expression, bool isAssignedToVariable)
        {
            Expression = expression;
            IsAssignedToVariable = isAssignedToVariable;
        }

        public ExpressionSyntax Expression { get; }
        public bool IsAssignedToVariable { get; }
    }

    #endregion
}