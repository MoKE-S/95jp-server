using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// 只盘点真实语法节点；动态模板/未解析表达式保留身份，不冒充已展开SQL。
if (args.Length != 2 || !Directory.Exists(args[0]) || File.Exists(args[1]))
    throw new ArgumentException("Usage: StorageSqlInventory <source directory> <new output JSON>");
string root = Path.GetFullPath(args[0]);
var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
    .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
    .Order(StringComparer.Ordinal).ToArray();
var queries = new List<Query>();
var transactions = new List<object>();
var identities = new Dictionary<string, string>();
foreach (string file in files)
{
    string content = File.ReadAllText(file);
    string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
    identities.Add(relative, Hash(content));
    var tree = CSharpSyntaxTree.ParseText(content, path: file);
    if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        throw new InvalidDataException("Source syntax cannot be inventoried: " + relative);
    var syntax = tree.GetRoot();
    foreach (var assignment in syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>())
    {
        if (assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CommandText" } member)
            continue;
        string owner = Member(assignment);
        int line = tree.GetLineSpan(assignment.Span).StartLinePosition.Line + 1;
        string receiver = member.Expression.ToString();
        var method = assignment.Ancestors().FirstOrDefault(n => n is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax) ?? syntax;
        string[] parameters = method.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression.ToString().StartsWith(receiver + ".Parameters.", StringComparison.Ordinal))
            .Select(call => call.ArgumentList.Arguments.FirstOrDefault()?.Expression)
            .OfType<LiteralExpressionSyntax>().Where(p => p.IsKind(SyntaxKind.StringLiteralExpression))
            .Select(p => p.Token.ValueText).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var value in Values(assignment.Right))
        {
            string id = Hash(relative + "\n" + owner + "\n" + line + "\n" + value.Text);
            queries.Add(new(id, relative, owner, line, receiver, assignment.OperatorToken.ValueText, value.Kind, value.Text, parameters));
        }
    }
    foreach (var invocation in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
    {
        string name = invocation.Expression is MemberAccessExpressionSyntax access ? access.Name.Identifier.ValueText : invocation.Expression.ToString();
        if (name is "BeginWrite" or "BeginRead" or "BeginTransaction" or "Commit" or "Rollback" or "Execute" or "ExecuteTogether" or "ExecuteGroup" or "ExecuteRaidGroup" or "ExecuteRaid")
            transactions.Add(new { File = relative, Member = Member(invocation), Line = tree.GetLineSpan(invocation.Span).StartLinePosition.Line + 1,
                Call = invocation.Expression.ToString(), Arguments = invocation.ArgumentList.ToString() });
    }
}
using (var output = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.None))
    JsonSerializer.Serialize(output, new { Format = 1, Files = identities, Queries = queries, TransactionCalls = transactions,
        Coverage = "CommandText assignments only; dynamic expressions and helper-built SQL require call-chain review; not runtime measurements" }, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine(JsonSerializer.Serialize(new { Files = files.Length, CommandTextVariants = queries.Count,
    LiteralAssignments = queries.Count(q => q.Kind == "literal" && q.AssignmentOperator == "="),
    AppendFragments = queries.Count(q => q.AssignmentOperator != "="), Templates = queries.Count(q => q.Kind == "template"), Unresolved = queries.Count(q => q.Kind == "unresolved") }));

static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
static string Member(SyntaxNode node) => string.Join(".", node.Ancestors().Reverse().Select(n => n switch
{
    TypeDeclarationSyntax type => type.Identifier.ValueText,
    MethodDeclarationSyntax method => method.Identifier.ValueText,
    ConstructorDeclarationSyntax ctor => ctor.Identifier.ValueText,
    LocalFunctionStatementSyntax local => local.Identifier.ValueText,
    _ => null
}).Where(n => n is not null));

static IEnumerable<(string Kind, string Text)> Values(ExpressionSyntax expression)
{
    if (expression is ConditionalExpressionSyntax choice)
    {
        foreach (var result in Values(choice.WhenTrue).Concat(Values(choice.WhenFalse))) yield return result;
        yield break;
    }
    if (expression is SwitchExpressionSyntax selection)
    {
        foreach (var result in selection.Arms.SelectMany(arm => Values(arm.Expression))) yield return result;
        yield break;
    }
    yield return Render(expression);
}
static (string Kind, string Text) Render(ExpressionSyntax expression)
{
    if (expression is ParenthesizedExpressionSyntax parenthesized) return Render(parenthesized.Expression);
    if (expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
        return ("literal", literal.Token.ValueText);
    if (expression is InterpolatedStringExpressionSyntax interpolation)
        return ("template", string.Concat(interpolation.Contents.Select(part => part is InterpolatedStringTextSyntax text
            ? text.TextToken.ValueText : "{" + ((InterpolationSyntax)part).Expression + "}")));
    if (expression is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
    {
        var left = Render(binary.Left); var right = Render(binary.Right);
        return (left.Kind == "literal" && right.Kind == "literal" ? "literal" : "template",
            (left.Kind == "unresolved" ? "{" + left.Text + "}" : left.Text) + (right.Kind == "unresolved" ? "{" + right.Text + "}" : right.Text));
    }
    return ("unresolved", expression.ToString());
}
internal sealed record Query(string Id, string File, string Member, int Line, string Receiver, string AssignmentOperator, string Kind, string SqlOrExpression, string[] ParameterCandidates);
