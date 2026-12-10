using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Oxide.Generators;

[Generator]
public sealed class OxideHookGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor MustBeStatic = new(
        "OX0001", "Hook must be static", "Hook method '{0}' must be static",
        "Oxide", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor TargetNotFound = new(
        "OX0002", "Target method not found", "Target method '{0}' not found on '{1}'",
        "Oxide", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor InvalidSpecialParam = new(
        "OX0003", "Invalid special parameter", "Hook '{0}' requests '{1}' which is invalid for '{2}.{3}'",
        "Oxide", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor InvalidDetourFirstParam = new(
        "OX0004", "Invalid detour signature", "Detour '{0}' must take a delegate as its first parameter",
        "Oxide", DiagnosticSeverity.Error, true);

    private static readonly string[] HookAttrNames =
    {
        "Oxide.OxidePrefixAttribute",
        "Oxide.OxidePostfixAttribute",
        "Oxide.OxideFinalizerAttribute",
        "Oxide.OxideDetourAttribute",
    };

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var candidates = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (node, _) => node is ClassDeclarationSyntax cds && cds.Members.Any(m => m is MethodDeclarationSyntax mds && mds.AttributeLists.Count > 0),
            transform: static (ctx, _) => InspectClass(ctx))
            .Where(static r => r is not null);

        context.RegisterSourceOutput(candidates, static (spc, model) =>
        {
            if (model is null)
                return;

            foreach (var diag in model.Diagnostics)
                spc.ReportDiagnostic(diag);

            if (model.IsPartial && model.Hooks.Count > 0)
                spc.AddSource($"{model.HintName}.OxideHooks.g.cs", EmitRegistrationClass(model));
        });
    }

    private sealed class HookSpec
    {
        public string Kind = "";
        public string HookMethodName = "";
        public string TargetTypeFullName = "";
        public string TargetMethodName = "";
        public int Priority = 400;
        public ImmutableArray<string> ArgTypeFullNames = ImmutableArray<string>.Empty;
    }

    private sealed class ClassModel
    {
        public string Namespace = "";
        public string ClassName = "";
        public string HintName = "";
        public string Accessibility = "internal";
        public bool IsStatic;
        public bool IsPartial;
        public List<HookSpec> Hooks = new();
        public List<Diagnostic> Diagnostics = new();
    }

    private static ClassModel? InspectClass(GeneratorSyntaxContext ctx)
    {
        var cds = (ClassDeclarationSyntax)ctx.Node;
        if (ctx.SemanticModel.GetDeclaredSymbol(cds) is not INamedTypeSymbol classSym)
            return null;

        AttributeData? classPatchAttr = classSym.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Oxide.OxidePatchAttribute");

        ITypeSymbol? defaultTargetType = null;
        string? defaultMethodName = null;
        if (classPatchAttr is not null)
        {
            if (classPatchAttr.ConstructorArguments.Length >= 1 && classPatchAttr.ConstructorArguments[0].Value is ITypeSymbol ts)
                defaultTargetType = ts;
            if (classPatchAttr.ConstructorArguments.Length >= 2 && classPatchAttr.ConstructorArguments[1].Value is string mn)
                defaultMethodName = mn;
        }

        var model = new ClassModel
        {
            Namespace = classSym.ContainingNamespace.IsGlobalNamespace ? "" : classSym.ContainingNamespace.ToDisplayString(),
            ClassName = classSym.Name,
            HintName = classSym.ToDisplayString().Replace('.', '_').Replace('<', '_').Replace('>', '_'),
            Accessibility = classSym.DeclaredAccessibility == Accessibility.Public ? "public" : "internal",
            IsStatic = classSym.IsStatic,
            IsPartial = cds.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)),
        };

        foreach (var member in classSym.GetMembers().OfType<IMethodSymbol>())
        {
            foreach (var attr in member.GetAttributes())
            {
                string? attrName = attr.AttributeClass?.ToDisplayString();
                if (attrName is null || !HookAttrNames.Contains(attrName))
                    continue;

                Location loc = member.Locations.FirstOrDefault() ?? Location.None;
                if (!member.IsStatic)
                {
                    model.Diagnostics.Add(Diagnostic.Create(MustBeStatic, loc, member.Name));
                    continue;
                }

                ITypeSymbol? targetType = defaultTargetType;
                string? targetMethodName = defaultMethodName;
                if (attr.ConstructorArguments.Length >= 2)
                {
                    if (attr.ConstructorArguments[0].Value is ITypeSymbol ts) targetType = ts;
                    if (attr.ConstructorArguments[1].Value is string mn) targetMethodName = mn;
                }

                int priority = 400;
                foreach (var named in attr.NamedArguments)
                {
                    if (named.Key == "Priority" && named.Value.Value is int p)
                        priority = p;
                }

                if (targetType is null || string.IsNullOrEmpty(targetMethodName))
                    continue;

                var matched = targetType.GetMembers(targetMethodName!).OfType<IMethodSymbol>().ToList();
                if (matched.Count == 0)
                {
                    model.Diagnostics.Add(Diagnostic.Create(TargetNotFound, loc, targetMethodName, targetType.ToDisplayString()));
                    continue;
                }

                IMethodSymbol targetMethod = matched[0];
                foreach (var p in member.Parameters)
                {
                    if (p.Name == "__instance" && targetMethod.IsStatic)
                        model.Diagnostics.Add(Diagnostic.Create(InvalidSpecialParam, loc, member.Name, "__instance", targetType.Name, targetMethod.Name));
                    if (p.Name == "__result" && targetMethod.ReturnsVoid)
                        model.Diagnostics.Add(Diagnostic.Create(InvalidSpecialParam, loc, member.Name, "__result", targetType.Name, targetMethod.Name));
                }

                if (attrName == "Oxide.OxideDetourAttribute" &&
                    (member.Parameters.Length == 0 || member.Parameters[0].Type.TypeKind != TypeKind.Delegate))
                {
                    model.Diagnostics.Add(Diagnostic.Create(InvalidDetourFirstParam, loc, member.Name));
                    continue;
                }

                string kind = attrName switch
                {
                    "Oxide.OxidePrefixAttribute" => "Prefix",
                    "Oxide.OxidePostfixAttribute" => "Postfix",
                    "Oxide.OxideFinalizerAttribute" => "Finalizer",
                    _ => "Detour",
                };

                model.Hooks.Add(new HookSpec
                {
                    Kind = kind,
                    HookMethodName = member.Name,
                    TargetTypeFullName = targetType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    TargetMethodName = targetMethodName!,
                    Priority = priority,
                    ArgTypeFullNames = targetMethod.Parameters
                        .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                        .ToImmutableArray(),
                });
            }
        }

        return model.Hooks.Count == 0 && model.Diagnostics.Count == 0 ? null : model;
    }

    private static string EmitRegistrationClass(ClassModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Reflection;");
        sb.AppendLine("using Oxide.Pipeline;");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        string staticKw = model.IsStatic ? "static " : "";
        sb.Append(model.Accessibility).Append(' ').Append(staticKw).Append("partial class ").AppendLine(model.ClassName);
        sb.AppendLine("{");
        sb.AppendLine("    private const BindingFlags __OxideAllFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;");
        sb.AppendLine();
        sb.AppendLine("    public static void ApplyTo(OxidePatcher patcher)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(patcher);");

        foreach (var h in model.Hooks)
        {
            string argTypesExpr = h.ArgTypeFullNames.Length == 0
                ? "Type.EmptyTypes"
                : $"new Type[] {{ {string.Join(", ", h.ArgTypeFullNames.Select(t => $"typeof({t})"))} }}";

            sb.AppendLine("        {");
            sb.AppendLine($"            var target = typeof({h.TargetTypeFullName}).GetMethod(\"{h.TargetMethodName}\", __OxideAllFlags, null, {argTypesExpr}, null)");
            sb.AppendLine($"                ?? throw new MissingMethodException(\"{h.TargetTypeFullName}\", \"{h.TargetMethodName}\");");
            sb.AppendLine($"            var hook = typeof({model.ClassName}).GetMethod(nameof({h.HookMethodName}), __OxideAllFlags)");
            sb.AppendLine($"                ?? throw new MissingMethodException(\"{model.ClassName}\", \"{h.HookMethodName}\");");
            sb.AppendLine($"            patcher.{h.Kind}(target, hook, {h.Priority});");
            sb.AppendLine("        }");
        }

        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static OxidePatcher Apply(string id)");
        sb.AppendLine("    {");
        sb.AppendLine("        var patcher = new OxidePatcher(id);");
        sb.AppendLine("        ApplyTo(patcher);");
        sb.AppendLine("        return patcher;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
