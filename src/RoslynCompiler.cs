#if NET
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;
using Ferrite.Mods;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Oxide.CompilerServices;
using Oxide.Core;
using Oxide.CSharp.CompilerStream;

namespace Oxide.CSharp
{
    internal static class RoslynCompiler
    {
        private static readonly CSharpCompilationOptions CompilationOptions = new(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true);
        private static readonly EmitOptions EmitOptions = new(debugInformationFormat: DebugInformationFormat.PortablePdb);
        private static readonly string RuntimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        private static readonly Dictionary<string, string> FrameworkAssemblyPaths = FindFrameworkAssemblies();
        private static readonly Lazy<MetadataReference[]> FrameworkReferences = new(() => FrameworkAssemblyPaths.Values.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray());

        internal static (CompilationResult? Result, List<CompilerError> Errors) Compile(string assemblyName, IReadOnlyList<CompilerFile> sources, IReadOnlyList<CompilerFile> references, IReadOnlyList<string> symbols)
        {
            CSharpParseOptions parseOptions = new(LanguageVersion.CSharp14, preprocessorSymbols: symbols);
            SyntaxTree globalUsings = CSharpSyntaxTree.ParseText(SourceText.From(ModFix.GlobalUsings, Encoding.UTF8), parseOptions, "FerriteGlobalUsings.cs");
            List<SyntaxTree> pluginTrees = sources.Select(source => ParseFixed(source, parseOptions, symbols)).ToList();
            List<PortableExecutableReference> serverReferences = ServerReferences(references);
            SyntaxTree accessChecks = IgnoreAccessChecksTo(serverReferences, parseOptions);
            List<MetadataReference> metadataReferences = FrameworkReferences.Value.Concat(serverReferences).ToList();
            List<CompilerError> errors = new();

            while (pluginTrees.Count > 0)
            {
                CSharpCompilation compilation = CSharpCompilation.Create(assemblyName, pluginTrees.Append(globalUsings).Append(accessChecks), metadataReferences, CompilationOptions);
                using MemoryStream assembly = new();
                using MemoryStream assemblySymbols = new();
                EmitResult emitted = compilation.Emit(assembly, assemblySymbols, options: EmitOptions);
                if (emitted.Success)
                {
                    return (new CompilationResult { Name = assemblyName, Data = assembly.ToArray(), Symbols = assemblySymbols.ToArray() }, errors);
                }

                Diagnostic[] failures = emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
                errors.AddRange(failures.Select(ToCompilerError));

                HashSet<SyntaxTree> failingTrees = failures.Select(diagnostic => diagnostic.Location.SourceTree).OfType<SyntaxTree>().ToHashSet();
                if (pluginTrees.RemoveAll(failingTrees.Contains) == 0)
                {
                    break;
                }
            }

            return (null, errors);
        }

        private static SyntaxTree ParseFixed(CompilerFile source, CSharpParseOptions parseOptions, IReadOnlyList<string> symbols)
        {
            string text = SourceText.From(source.Data, source.Data.Length, Encoding.UTF8).ToString();
            SourceFixResult fix = ModFix.FixSource(source.Name, text, new SourceFixOptions { Defines = symbols.ToList() });
            LogFindings(source.Name, fix);
            return CSharpSyntaxTree.ParseText(SourceText.From(fix.Text, Encoding.UTF8), parseOptions, source.Name);
        }

        private static void LogFindings(string fileName, SourceFixResult fix)
        {
            if (fix.Changed)
            {
                Interface.Oxide.LogInfo($"[CSharp] Ferrite fixes applied to {fileName}: {fix}");
            }

            foreach (SourceFinding finding in fix.Left)
            {
                Interface.Oxide.LogWarning($"[CSharp] {fileName}({finding.Line},{finding.Column}): {finding.Rule} {finding.Message}");
            }
        }

        private static List<PortableExecutableReference> ServerReferences(IReadOnlyList<CompilerFile> references)
        {
            return references
                .Where(reference => !FrameworkAssemblyPaths.ContainsKey(Path.GetFileNameWithoutExtension(reference.Name)))
                .Select(reference => MetadataReference.CreateFromImage(reference.Data, filePath: reference.Name))
                .ToList();
        }

        private static SyntaxTree IgnoreAccessChecksTo(IEnumerable<PortableExecutableReference> references, CSharpParseOptions parseOptions)
        {
            IEnumerable<string> attributes = references
                .Select(AssemblyName)
                .Distinct()
                .Select(name => $"[assembly: global::System.Runtime.CompilerServices.IgnoresAccessChecksTo(\"{name}\")]");
            string source = string.Join("\n", attributes) + "\n" + IgnoresAccessChecksToAttributeSource;
            return CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), parseOptions, "FerriteIgnoresAccessChecksTo.cs");
        }

        private static string AssemblyName(PortableExecutableReference reference)
        {
            MetadataReader reader = ((AssemblyMetadata)reference.GetMetadata()).GetModules()[0].GetMetadataReader();
            return reader.GetString(reader.GetAssemblyDefinition().Name);
        }

        private const string IgnoresAccessChecksToAttributeSource = """
            namespace System.Runtime.CompilerServices
            {
                [global::System.AttributeUsage(global::System.AttributeTargets.Assembly, AllowMultiple = true)]
                internal sealed class IgnoresAccessChecksToAttribute : global::System.Attribute
                {
                    public IgnoresAccessChecksToAttribute(string assemblyName)
                    {
                    }
                }
            }
            """;

        private static CompilerError ToCompilerError(Diagnostic diagnostic)
        {
            FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
            int line = span.StartLinePosition.Line + 1;
            int position = span.StartLinePosition.Character + 1;
            return new CompilerError
            {
                File = Path.GetFileNameWithoutExtension(span.Path),
                Line = line,
                Position = position,
                Message = $"{diagnostic.Id}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)} | Line: {line}, Pos: {position}"
            };
        }

        private static Dictionary<string, string> FindFrameworkAssemblies()
        {
            string trustedAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
            return trustedAssemblies.Split(Path.PathSeparator)
                .Where(path => Path.GetDirectoryName(path) == RuntimeDirectory)
                .ToDictionary(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
        }
    }
}
#endif
