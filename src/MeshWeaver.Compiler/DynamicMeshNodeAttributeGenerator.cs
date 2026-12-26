using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using MeshWeaver.ContentCollections;
using MeshWeaver.Mesh;
using Microsoft.CodeAnalysis.CSharp;

namespace MeshWeaver.Compiler;

/// <summary>
/// Generates C# source code for dynamic MeshNodeProviderAttribute classes.
/// The generated attribute includes any user code and HubConfiguration.
/// </summary>
internal class DynamicMeshNodeAttributeGenerator
{
    /// <summary>
    /// The namespaces the generated skeleton puts in scope for user code. Immutable, written once,
    /// never mutated at runtime — a constant lookup, not a cache.
    ///
    /// <para>🚨 This list is the ONE declaration of "what a NodeType source can assume is imported",
    /// and BOTH compile paths must read it from here. The emit path gets it by concatenating user
    /// code INTO the skeleton file (<c>GenerateAttributeSource</c>, so these are ordinary
    /// file-scoped usings that cover the concatenated whole); the language-service path keeps one
    /// syntax tree PER source file for Monaco positions, so it gets it from
    /// <see cref="GenerateGlobalUsingsSource"/> instead. Two renderings of one list — never two
    /// lists (Systemorph/MeshWeaver#1802).</para>
    /// </summary>
    internal static readonly ImmutableArray<string> StandardUsings =
    [
        "System",
        "System.Collections.Generic",
        "System.ComponentModel",
        "System.ComponentModel.DataAnnotations",
        "System.Linq",
        "System.Reactive.Linq",
        "System.Text.Json.Serialization",
        "MeshWeaver.Mesh",
        "MeshWeaver.Messaging",
        "MeshWeaver.Data",
        "MeshWeaver.Domain",
        "MeshWeaver.Graph",
        "MeshWeaver.Graph.Configuration",
        "MeshWeaver.Layout",
        "MeshWeaver.Layout.Composition",
        "MeshWeaver.Layout.Domain",
        "MeshWeaver.Layout.Views",
        "MeshWeaver.Application.Styles",
        "MeshWeaver.ContentCollections",
        "MeshWeaver.Mesh.Services",
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Configuration",
    ];

    /// <summary>
    /// Renders the compile's import scope as <c>global using</c> directives, for the
    /// language-service path — which keeps ONE SYNTAX TREE PER SOURCE FILE so a diagnostic, hover
    /// or completion carries the MeshNode path the user is actually editing.
    ///
    /// <para><b>Why this exists (#1802).</b> The emit path concatenates every source into the
    /// skeleton file, so <see cref="StandardUsings"/> and every file's own <c>using</c>s cover the
    /// whole compilation. A C# <c>using</c> is <b>file-scoped</b>, so under per-file trees the
    /// skeleton's imports reach NOTHING — and the language service reported phantom CS0246/CS0308
    /// on source that compiles and ships. <c>global using</c> is the language feature for exactly
    /// this: declared in one tree, in scope for the whole compilation. That restores emit's scope
    /// WITHOUT collapsing the per-file trees the language service exists to provide.</para>
    ///
    /// <para>The union of the authored <c>using</c>s is included for the same reason: concatenation
    /// hoists them to the top of the single emitted file, so under emit every file already sees
    /// every other file's imports. Reproducing that here uses the SAME
    /// <see cref="ExtractUsingStatements"/> the emit path hoists with, so the two cannot drift.</para>
    /// </summary>
    /// <param name="userSources">The effective source bodies of the compilation — for a speculative
    /// check, with the proposed body already substituted, so a <c>using</c> the user just typed
    /// counts.</param>
    public string GenerateGlobalUsingsSource(IEnumerable<string?> userSources)
    {
        // Ordinal set: `using` directives are case-sensitive, and a stable order keeps the
        // generated document byte-identical across calls (it is a cache key upstream).
        var namespaces = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var ns in StandardUsings)
            namespaces.Add(ns);

        foreach (var code in userSources)
        {
            var (usings, _) = ExtractUsingStatements(code);
            foreach (var directive in usings)
            {
                // ExtractUsingStatements returns whole lines ("using X;", possibly indented, and
                // possibly `using static X;` or an alias). Only a plain namespace import can be
                // promoted to `global using` verbatim; an alias/static form is emitted as-is with
                // the global modifier, which C# also accepts.
                var trimmed = directive.Trim();
                if (trimmed.StartsWith("using ", StringComparison.Ordinal))
                    namespaces.Add(trimmed["using ".Length..].TrimEnd(';', ' '));
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("// Auto-generated import scope for language services — do not edit.");
        sb.AppendLine("// Mirrors the emit path's concatenated-file scope; see #1802.");
        foreach (var ns in namespaces)
            sb.AppendLine($"global using {ns};");
        return sb.ToString();
    }

    /// <summary>
    /// The SOURCE-BEARING half of the generated skeleton: the import block the compile puts in
    /// scope, and the authored code with its <c>using</c> lines removed. Everything a diagnostic
    /// about AUTHORED text can be about is in here, and <see cref="GenerateAttributeSource"/>
    /// emits exactly this between its header and the assembly attribute.
    ///
    /// <para>🚨 <b>It is a separate member so the PRE-PUSH GATE can be pinned to it</b>
    /// (Systemorph/MeshWeaver#4711). <c>.github/scripts/compile-check.py</c> used to hand each of a
    /// NodeType's sources to MSBuild as its OWN <c>&lt;Compile&gt;</c> item, while this path
    /// concatenates them into ONE compilation unit. Under
    /// <c>NullableContextOptions.Annotations</c> — what <c>EmitPipeline.CreateCompilationOptions</c>
    /// sets, and what the gate mirrors — that difference is not cosmetic: nullable analysis runs
    /// only in text that opted in with <c>#nullable enable</c>, and in one concatenated unit a
    /// directive in the FIRST file is still in force in the LAST. The gate was therefore
    /// structurally blind to a class of diagnostics the bake then reported — aggregated under the
    /// NODETYPE's name, with no file and no line, against content that could not reproduce them.
    /// Measured on MeshWeaver.Plugins/BusinessRules/Scope, 2026-09-18, same tree both ways: the
    /// gate said <c>98 clean</c> while the bake said <c>CS8601 12× / CS8602 12×</c>, all 24 in
    /// committed generated proxies that inherit a <c>#nullable enable</c> from a file sorting ahead
    /// of them.</para>
    ///
    /// <para>The script now reproduces this shaping line for line, and
    /// <c>ConcatenatedUnitParityTest</c> compares the two outputs against each other instead of
    /// trusting two careful implementations to stay equal — the same reasoning as
    /// <c>ModulePlatformFloorScriptParityTest</c>: two call sites computing the same fold
    /// differently either never converge or never fire, and both are silent.</para>
    /// </summary>
    /// <param name="code">The COMBINED source text — <see cref="NodeCompileShaping.CombineSources"/>
    /// output, i.e. every source file of the compile joined in node-path order.</param>
    /// <returns>The import lines, to be emitted verbatim in this order, and the authored code with
    /// its <c>using</c> directives removed.</returns>
    internal static (ImmutableArray<string> Imports, string CodeWithoutUsings)
        ShapeAuthoredSource(string? code)
    {
        // Extract using statements from user code (they must go at the top)
        var (userUsings, userCodeWithoutUsings) = ExtractUsingStatements(code);

        // Using statements (standard ones) — read from the single declaration so the emit path and
        // the language service's `global using` rendering cannot drift apart (#1802).
        var imports = ImmutableArray.CreateBuilder<string>();
        foreach (var ns in StandardUsings)
            imports.Add($"using {ns};");

        // User-defined using statements (extracted from code files), DEDUPED — against each other
        // and against StandardUsings.
        //
        // 🚨 This is the platform emitting a warning into content it does not own. Every source
        // file the compile consumes contributes its own `using` lines, and the skeleton is ONE
        // concatenated tree, so an author who correctly writes `using MeshWeaver.Layout;` at the
        // top of each of three files — or writes it once where the standard set already has it —
        // gets CS0105 "the using directive … appeared previously in this namespace" on source that
        // is right. Measured on samples/Graph/Data before this landed: 119 occurrences over 20
        // distinct directives across 23 of 27 NodeTypes, every one of them the concatenation's
        // doing and none of them an authored mistake. A ratchet that baselined those would be
        // recording the generator's debt against the content's name, in every repo in the fleet.
        //
        // The language-service path (GlobalUsings) has ALWAYS deduped — it builds a HashSet — so
        // this also closes the drift #1802 exists to prevent: the two renderings of the same import
        // scope now agree about what that scope contains.
        var alreadyEmitted = new HashSet<string>(imports, StringComparer.Ordinal);
        foreach (var userUsing in userUsings)
        {
            // Whole lines arrive, possibly indented and possibly `using static X;` or an alias.
            // The trimmed text is the identity (C# ignores the leading whitespace); the line is
            // emitted trimmed so two spellings of one import cannot both survive.
            var directive = userUsing.Trim();
            if (directive.Length > 0 && alreadyEmitted.Add(directive))
                imports.Add(directive);
        }

        return (imports.ToImmutable(), userCodeWithoutUsings);
    }

    /// <summary>
    /// Generates the complete C# source code for a dynamic node assembly.
    /// </summary>
    /// <param name="node">The MeshNode being compiled.</param>
    /// <param name="codeFile">The CodeConfiguration containing user code.</param>
    /// <param name="hubConfiguration">The HubConfiguration lambda expression (from NodeTypeDefinition).</param>
    /// <param name="contentCollections">Content collections to register for this node type.</param>
    /// <returns>Complete C# source code ready for compilation.</returns>
    public string GenerateAttributeSource(
        MeshNode node,
        CodeConfiguration? codeFile,
        string? hubConfiguration,
        IReadOnlyList<ContentCollectionConfig>? contentCollections = null)
    {
        var safeClassName = SanitizeName(node.Path);
        var code = codeFile?.Code;

        var (imports, userCodeWithoutUsings) = ShapeAuthoredSource(code);

        var sb = new StringBuilder();

        // Header comment
        sb.AppendLine($"// Auto-generated from MeshNode: {node.Path}");
        sb.AppendLine($"// Generated at: {DateTimeOffset.UtcNow:O}");
        sb.AppendLine("// Source file for debugging support - do not edit manually");
        sb.AppendLine();

        foreach (var directive in imports)
            sb.AppendLine(directive);
        sb.AppendLine();

        // Assembly attribute - MUST come before any namespace declarations
        sb.AppendLine($"[assembly: MeshWeaver.Graph.Generated.{safeClassName}MeshNodeProvider]");
        sb.AppendLine();

        // User code directly (no namespace wrapper so types are accessible by simple name)
        if (!string.IsNullOrWhiteSpace(userCodeWithoutUsings))
        {
            sb.AppendLine("// User-defined types");
            sb.AppendLine(userCodeWithoutUsings);
            sb.AppendLine();
        }

        // Generated namespace
        sb.AppendLine("namespace MeshWeaver.Graph.Generated");
        sb.AppendLine("{");

        // MeshNodeProviderAttribute class.
        //
        // 🚨 The doc comments are NOT decoration. These two members are `public`, the parse options
        // have always been DocumentationMode.Diagnose, and without them every dynamic NodeType in
        // the fleet emits exactly two CS1591 "missing XML comment" warnings that no author can fix
        // — the declaration is the generator's. Measured on samples/Graph/Data: 54 of 325 CS1591
        // sites, i.e. 2 × 27 types, and the same two on every type of every node repo. Baselining
        // the platform's own undocumented API under the content's name is the band-aid; writing
        // the comment is the fix.
        sb.AppendLine("    /// <summary>");
        sb.AppendLine($"    /// The generated node provider for MeshNode <c>{EscapeXml(node.Path)}</c>.");
        sb.AppendLine("    /// Auto-generated by MeshWeaver's dynamic NodeType compile — do not edit.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine($"    public class {safeClassName}MeshNodeProviderAttribute : MeshNodeProviderAttribute");
        sb.AppendLine("    {");

        // Nodes property
        sb.AppendLine("        /// <summary>The single MeshNode this generated provider contributes.</summary>");
        sb.AppendLine("        public override IEnumerable<MeshNode> Nodes =>");
        sb.AppendLine("        [");
        sb.AppendLine($"            new MeshNode(\"{EscapeString(node.Path)}\")");
        sb.AppendLine("            {");
        sb.AppendLine($"                Name = \"{EscapeString(node.Name)}\",");
        sb.AppendLine($"                NodeType = \"{EscapeString(node.NodeType)}\",");
        sb.AppendLine($"                Icon = \"{EscapeString(node.Icon)}\",");
        sb.AppendLine($"                Order = {(node.Order.HasValue ? node.Order.Value.ToString() : "null")},");
        sb.AppendLine($"                LastModified = DateTimeOffset.Parse(\"{node.LastModified:O}\"),");
        sb.AppendLine("                HubConfiguration = ConfigureHub");
        sb.AppendLine("            }");
        sb.AppendLine("        ];");
        sb.AppendLine();

        // ConfigureHub method
        sb.AppendLine("        /// <summary>");
        sb.AppendLine("        /// Hub configuration - applies default views, then applies user's HubConfiguration.");
        sb.AppendLine("        /// </summary>");
        sb.AppendLine("        private static MessageHubConfiguration ConfigureHub(MessageHubConfiguration config)");
        sb.AppendLine("        {");
        sb.AppendLine("            var result = config;");
        sb.AppendLine();


        // Add MeshDataSource for data access
        sb.AppendLine("            // Add data source and default views");
        sb.AppendLine("            result = result.AddMeshDataSource();");
        sb.AppendLine();

        // Add content collections if configured
        if (contentCollections is { Count: > 0 })
        {
            sb.AppendLine("            // Register content collections");
            sb.AppendLine("            result = result.AddContentCollections(");

            for (var i = 0; i < contentCollections.Count; i++)
            {
                var collection = contentCollections[i];
                var comma = i < contentCollections.Count - 1 ? "," : "";

                sb.AppendLine($"                new ContentCollectionConfig");
                sb.AppendLine("                {");
                sb.AppendLine($"                    Name = \"{EscapeString(collection.Name)}\",");
                sb.AppendLine($"                    SourceType = \"{EscapeString(collection.SourceType)}\",");

                if (!string.IsNullOrEmpty(collection.DisplayName))
                    sb.AppendLine($"                    DisplayName = \"{EscapeString(collection.DisplayName)}\",");

                if (!string.IsNullOrEmpty(collection.BasePath))
                    sb.AppendLine($"                    BasePath = \"{EscapeString(collection.BasePath)}\",");

                if (collection.Order != 0)
                    sb.AppendLine($"                    Order = {collection.Order},");

                if (collection.Settings is { Count: > 0 })
                {
                    sb.AppendLine("                    Settings = new Dictionary<string, string>");
                    sb.AppendLine("                    {");
                    foreach (var kvp in collection.Settings)
                    {
                        sb.AppendLine($"                        [\"{EscapeString(kvp.Key)}\"] = \"{EscapeString(kvp.Value)}\",");
                    }
                    sb.AppendLine("                    },");
                }

                sb.AppendLine($"                }}{comma}");
            }

            sb.AppendLine("            );");
            sb.AppendLine();
        }

        // Apply user's HubConfiguration lambda if provided
        if (!string.IsNullOrWhiteSpace(hubConfiguration))
        {
            sb.AppendLine("            // Apply user's HubConfiguration lambda");
            sb.AppendLine($"            Func<MessageHubConfiguration, MessageHubConfiguration> userConfig = {hubConfiguration};");
            sb.AppendLine("            result = userConfig(result);");
            sb.AppendLine();
        }

        sb.AppendLine("            return result;");
        sb.AppendLine("        }");

        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    /// <summary>
    /// Sanitizes a node path to a valid C# identifier.
    /// </summary>
    public string SanitizeName(string nodePath)
    {
        // Replace invalid characters
        var sanitized = Regex.Replace(nodePath, @"[^a-zA-Z0-9]", "_");

        // Remove consecutive underscores
        while (sanitized.Contains("__"))
            sanitized = sanitized.Replace("__", "_");

        sanitized = sanitized.Trim('_');

        // Ensure it starts with a letter
        if (sanitized.Length > 0 && !char.IsLetter(sanitized[0]))
            sanitized = "Node_" + sanitized;

        // Ensure we have a valid identifier
        if (string.IsNullOrEmpty(sanitized))
            sanitized = "DynamicNode";

        return sanitized;
    }

    /// <summary>
    /// Extracts using statements from user code and returns them separately.
    /// Using statements must be at the top of the generated file.
    ///
    /// <para>🚨 A line that begins inside a string literal is the literal's text, whatever it looks
    /// like, and stays where it is (#10224): see <see cref="LinesInsideLiterals"/>.
    /// <c>.github/scripts/compile-check.py</c> mirrors this fold, and
    /// <c>ConcatenatedUnitParityTest</c> compares the two.</para>
    /// </summary>
    private static (List<string> Usings, string CodeWithoutUsings) ExtractUsingStatements(string? code)
    {
        var usings = new List<string>();

        if (string.IsNullOrWhiteSpace(code))
            return (usings, code ?? "");

        var lines = code.Split('\n');
        var codeLines = new List<string>();
        var inCommentBlock = false;
        var insideLiteral = LinesInsideLiterals(code, lines);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var trimmed = line.Trim();

            // Before the comment tracking: a `/*` in a literal opens no comment either.
            if (insideLiteral.Contains(i))
            {
                codeLines.Add(line);
                continue;
            }

            // Track multi-line comments
            if (trimmed.StartsWith("/*"))
                inCommentBlock = true;
            if (trimmed.EndsWith("*/"))
            {
                inCommentBlock = false;
                codeLines.Add(line);
                continue;
            }

            if (inCommentBlock)
            {
                codeLines.Add(line);
                continue;
            }

            // Check if this is a using DIRECTIVE (not a using DECLARATION inside a method).
            // `using var x = new T { ... };` has no parentheses and ends with ';', so the
            // paren check alone does not exclude it — hoisting it to the top of the
            // generated file yanks the variable out of its method and breaks compilation
            // (CS8805/CS0103). A directive never starts with `using var `.
            if (trimmed.StartsWith("using ")
                && !trimmed.StartsWith("using var ")
                && trimmed.EndsWith(";")
                && !trimmed.Contains("("))
            {
                // This is a using directive, extract it
                usings.Add(line);
            }
            else
            {
                codeLines.Add(line);
            }
        }

        return (usings, string.Join("\n", codeLines));
    }

    /// <summary>
    /// The indexes of the lines that begin inside a string literal. The C# lexer decides, not the
    /// parser: the concatenated text has directives after declarations, which a parse only recovers
    /// from. <c>SyntaxFactory.ParseTokens</c> yields every literal as one token, an interpolated string
    /// too (<c>InterpolatedStringToken</c>, holes included; only a parse splits it up). Comments and
    /// text switched off by <c>#if</c> are trivia, not tokens, so only a literal can span lines here.
    /// </summary>
    /// <param name="code">The combined source text.</param>
    /// <param name="lines"><paramref name="code"/> split on the line feed.</param>
    private static HashSet<int> LinesInsideLiterals(string code, string[] lines)
    {
        var inside = new HashSet<int>();

        // Only a raw or a verbatim literal can hold a line of its own; most sources have neither.
        if (!code.Contains("\"\"\"", StringComparison.Ordinal)
            && !code.Contains("@\"", StringComparison.Ordinal)
            && !code.Contains("@$\"", StringComparison.Ordinal))
            return inside;

        var line = 0;
        var lineStart = 0;
        foreach (var token in SyntaxFactory.ParseTokens(code, options: EmitPipeline.CreateParseOptions()))
        {
            while (line < lines.Length && lineStart <= token.SpanStart)
                lineStart += lines[line++].Length + 1;
            while (line < lines.Length && lineStart < token.Span.End)
            {
                inside.Add(line);
                lineStart += lines[line++].Length + 1;
            }
        }

        return inside;
    }

    /// <summary>
    /// Escapes a string for use in C# string literals.
    /// </summary>
    private static string EscapeString(string? value)
    {
        if (value == null) return "";

        return value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r")
            .Replace("\t", "\\t");
    }

    /// <summary>
    /// Escapes a value for use inside the generated XML doc comments.
    ///
    /// <para>🚨 A node path is author-controlled text landing inside a <c>///</c> comment, and an
    /// unescaped <c>&amp;</c> or <c>&lt;</c> there is not cosmetic: it produces CS1570 ("badly
    /// formed XML"), i.e. the generator would trade the two CS1591s it just fixed for a CS1570 on
    /// any node whose path carries one. The newline replacement keeps the comment on ONE line, so a
    /// path that somehow contains a line break cannot emit a second line outside the <c>///</c>.</para>
    /// </summary>
    /// <param name="value">The text to escape.</param>
    private static string EscapeXml(string? value) =>
        (value ?? string.Empty)
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\r", " ")
            .Replace("\n", " ");

    /// <summary>
    /// Indents code with the specified prefix.
    /// </summary>
    private static string IndentCode(string code, string indent)
    {
        var lines = code.Split('\n');
        return string.Join("\n", lines.Select(line => indent + line.TrimEnd('\r')));
    }
}
