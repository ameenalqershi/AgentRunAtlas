using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentRunAtlas.Intelligence.Changes;

/// <param name="Id">Qualified name with type parameters and parameter types, so overloads differ.</param>
/// <param name="Name">Simple name that other code uses.</param>
/// <param name="Part">Another declaration of the same partial type can exist in another file.</param>
public sealed record DeclaredSymbol(string Id, string Name, string Kind, int StartLine, int EndLine, bool Part, string Digest);

/// <summary>Declarations of one C# file from its syntax alone. Nothing is compiled, restored or run,
/// so names are as written and types are not resolved.</summary>
public static class CSharpSymbols
{
    private static readonly CSharpParseOptions Options = new(LanguageVersion.Preview, DocumentationMode.None);

    public static IReadOnlyList<DeclaredSymbol> Read(string text, CancellationToken cancellationToken = default)
    {
        var tree = CSharpSyntaxTree.ParseText(text, Options, cancellationToken: cancellationToken);
        var symbols = new List<DeclaredSymbol>();
        // An explicit stack keeps deeply nested or generated code from using up the thread's stack.
        var pending = new Stack<(SyntaxNode Node, string Scope)>();
        pending.Push((tree.GetRoot(cancellationToken), ""));
        while (pending.TryPop(out var item))
        {
            foreach (var node in item.Node.ChildNodes())
                switch (node)
                {
                    case BaseNamespaceDeclarationSyntax space:
                        pending.Push((space, Join(item.Scope, space.Name.ToString())));
                        break;
                    case TypeDeclarationSyntax type:
                        var id = Join(item.Scope, type.Identifier.Text + type.TypeParameterList);
                        Add(type, id, type.Identifier.Text, type.Keyword.Text, type.Modifiers.Any(SyntaxKind.PartialKeyword), Header(type));
                        pending.Push((type, id));
                        break;
                    case EnumDeclarationSyntax e:
                        Add(e, Join(item.Scope, e.Identifier.Text), e.Identifier.Text, "enum");
                        break;
                    case DelegateDeclarationSyntax d:
                        Add(d, Join(item.Scope, d.Identifier.Text + Parameters(d.ParameterList)), d.Identifier.Text, "delegate");
                        break;
                    case MethodDeclarationSyntax m:
                        Add(m, Join(item.Scope, $"{m.ExplicitInterfaceSpecifier}{m.Identifier.Text}{m.TypeParameterList}{Parameters(m.ParameterList)}"), m.Identifier.Text, "method", m.Modifiers.Any(SyntaxKind.PartialKeyword));
                        break;
                    case ConstructorDeclarationSyntax c:
                        Add(c, Join(item.Scope, "constructor" + Parameters(c.ParameterList)), c.Identifier.Text, "constructor");
                        break;
                    case DestructorDeclarationSyntax d:
                        Add(d, Join(item.Scope, "finalizer"), d.Identifier.Text, "finalizer");
                        break;
                    case OperatorDeclarationSyntax o:
                        Add(o, Join(item.Scope, "operator " + o.OperatorToken.Text + Parameters(o.ParameterList)), "", "operator");
                        break;
                    case ConversionOperatorDeclarationSyntax o:
                        Add(o, Join(item.Scope, "operator " + o.Type + Parameters(o.ParameterList)), "", "operator");
                        break;
                    case IndexerDeclarationSyntax i:
                        Add(i, Join(item.Scope, $"{i.ExplicitInterfaceSpecifier}this{Parameters(i.ParameterList)}"), "", "indexer");
                        break;
                    case PropertyDeclarationSyntax p:
                        Add(p, Join(item.Scope, $"{p.ExplicitInterfaceSpecifier}{p.Identifier.Text}"), p.Identifier.Text, "property");
                        break;
                    case EventDeclarationSyntax e:
                        Add(e, Join(item.Scope, e.Identifier.Text), e.Identifier.Text, "event");
                        break;
                    case BaseFieldDeclarationSyntax f:
                        foreach (var variable in f.Declaration.Variables)
                            Add(f, Join(item.Scope, variable.Identifier.Text), variable.Identifier.Text, f is EventFieldDeclarationSyntax ? "event" : "field", false,
                                $"{f.AttributeLists} {f.Modifiers} {f.Declaration.Type} {variable}");
                        break;
                }

            void Add(SyntaxNode node, string id, string name, string kind, bool part = false, string? content = null)
            {
                var span = tree.GetLineSpan(node.Span, cancellationToken);
                symbols.Add(new(id, name, kind, span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, part, Digest(content is null ? node.DescendantTokens() : SyntaxFactory.ParseTokens(content))));
            }
        }
        return symbols;
    }

    /// <summary>Names that a file uses, without comments and strings.</summary>
    public static IReadOnlySet<string> Identifiers(string text, CancellationToken cancellationToken = default)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in SyntaxFactory.ParseTokens(text, options: Options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (token.IsKind(SyntaxKind.IdentifierToken))
                names.Add(token.ValueText);
        }
        return names;
    }

    // Members of a type are separate symbols, so only its own declaration counts as a change to it.
    private static string Header(TypeDeclarationSyntax type) => $"{type.AttributeLists} {type.Modifiers} {type.Keyword} {(type as RecordDeclarationSyntax)?.ClassOrStructKeyword} {type.Identifier}{type.TypeParameterList}{type.ParameterList} {type.BaseList} {type.ConstraintClauses}";
    private static string Join(string scope, string name) => scope.Length == 0 ? name : scope + "." + name;
    private static string Parameters(BaseParameterListSyntax list) =>
        "(" + string.Join(", ", list.Parameters.Select(p => string.Join(' ', p.Modifiers.Where(m => m.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword).Select(m => m.Text).Append(p.Type?.ToString() ?? "?")))) + ")";
    // Tokens leave out white space and comments, so formatting alone is not a change.
    private static string Digest(IEnumerable<SyntaxToken> tokens)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var token in tokens)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(token.Text));
            hash.AppendData([0]);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
