using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Oxide.CompilerServices;
using Oxide.Core;
using Oxide.Core.Extensions;
using Oxide.Core.Logging;
using Oxide.CSharp.Common;
using Oxide.CSharp.CompilerStream;
using Oxide.Logging;
using Oxide.Plugins;
using Oxide.Pooling;

namespace Oxide.CSharp
{
    internal partial class CompilerService
    {
        private readonly Hash<int, Compilation> _compilations = new();
        private volatile int _lastId;
        private HashSet<string> _preprocessor;

        private void ExpireFileCache()
        {
            lock (CompilerFile.FileCache)
            {
                string[] toRemove = new string[CompilerFile.FileCache.Count];
                int index = 0;
                foreach (KeyValuePair<string, CompilerFile> file in CompilerFile.FileCache)
                {
                    if (file.Value.KeepCached)
                    {
                        continue;
                    }

                    toRemove[index] = file.Key;
                    index++;
                }

                for (int i = 0; i < index; i++)
                {
                    string key = toRemove[i];
                    Log(LogType.Info, $"Removing cached dependency {Path.GetFileName(key)}");
                    CompilerFile.FileCache.Remove(key);
                }
            }
        }

        internal bool Precheck()
        {
            HashSet<string> preprocessors = new()
            {
                "OXIDE",
                "OXIDEMOD"
            };

            IEnumerable<Extension> extensions = Interface.Oxide.GetAllExtensions();

            Extension? gameExtension = extensions.SingleOrDefault(extension => extension.IsGameExtension);
            if (gameExtension != null)
            {
                string name = gameExtension.Name.ToUpperInvariant();
                string branch = gameExtension.Branch?.ToUpperInvariant() ?? "PUBLIC";
                preprocessors.Add(EscapeSymbolName(name));
                preprocessors.Add(EscapeSymbolName(name + "_" + branch));

                if (gameExtension.Version != default)
                {
                    preprocessors.Add(EscapeSymbolName(name + "_" + gameExtension.Version));
                    preprocessors.Add(EscapeSymbolName(name + "_" + gameExtension.Version + "_" + branch));
                }
            }

            foreach (Extension extension in extensions)
            {
                try
                {
                    string prefix = $"{extension.Name.ToUpper()}_EXT";
                    foreach (string directive in extension.GetPreprocessorDirectives())
                    {
                        if (extension is { IsGameExtension: false, IsCoreExtension: false } && !directive.StartsWith(prefix))
                        {
                            Interface.Oxide.LogWarning("Missing extension preprocessor prefix '{0}' for directive '{1}' (by extension '{2}')", prefix, directive, extension.Name);
                        }

                        preprocessors.Add(EscapeSymbolName(directive));
                    }
                }
                catch (Exception exception)
                {
                    Interface.Oxide.LogException($"An error occurred processing preprocessor directives for extension `{extension.Name}`", exception);
                }
            }

#if DEBUG
            preprocessors.Add("DEBUG");
#endif

            int preprocessorCount = Interface.Oxide.Config.Compiler.PreprocessorDirectives.Count;
            for (int i = 0; i < preprocessorCount; i++)
            {
                preprocessors.Add(Interface.Oxide.Config.Compiler.PreprocessorDirectives[i]);
            }

            if (Interface.Oxide.Config.Compiler.Publicize ?? false)
            {
                EnvironmentHelper.SetVariable("AllowPublicize", "true", force: true);
                preprocessors.Add("OXIDE_PUBLICIZED");
            }

            _preprocessor = preprocessors;

#if DEBUG
            Log(LogType.Debug, $"Preprocessors are: {_preprocessor.JoinValues(", ")}");
#endif

            return EnsureInstalled();
        }

        internal void Compile(List<CompilablePlugin> plugins, Action<Compilation> callback)
        {
            int id = _lastId++;
            Compilation compilation = new(id, callback, plugins);
            _compilations[id] = compilation;
            compilation.Prepare(() => EnqueueCompilation(compilation));
        }

        private void EnqueueCompilation(Compilation compilation)
        {
            if (compilation.plugins.Count < 1)
            {
                return;
            }

            if (!EnsureStarted())
            {
                OnCompilerFailed($"compiler couldn't be started");
                Stop(false, "failed to start");
                return;
            }

            compilation.Started();

            HashSet<string> includedFiles = PoolFactory<HashSet<string>>.Shared.Take();
            List<CompilerFile> sourceFiles = PoolFactory<List<CompilerFile>>.Shared.Take();
            try
            {
                foreach (CompilablePlugin plugin in compilation.plugins)
                {
                    string name = Path.GetFileName(plugin.ScriptPath ?? plugin.ScriptName);
                    byte[]? scriptSource = plugin.ScriptSource;
                    if (scriptSource == null || scriptSource.Length == 0)
                    {
                        plugin.CompilerErrors.Add("No data contained in .cs file");
                        Log(LogType.Error, $"Ignoring plugin {name}, file is empty");
                        continue;
                    }

                    foreach (string include in plugin.IncludePaths)
                    {
                        if (includedFiles.Contains(include))
                        {
                            Interface.Oxide.LogWarning($"Tried to include {include} but it has already been added to the compilation");
                            continue;
                        }

                        CompilerFile includeFile = new(include);
                        if (includeFile.Data == null || includeFile.Data.Length == 0)
                        {
                            Interface.Oxide.LogWarning($"Ignoring plugin {includeFile.Name}, file is empty");
                            continue;
                        }

                        Interface.Oxide.LogWarning($"Adding {includeFile.Name} to compilation project");

                        sourceFiles.Add(includeFile);
                        includedFiles.Add(include);
                    }

                    Log(LogType.Info, $"Adding plugin {name} to compilation project");
                    sourceFiles.Add(new CompilerFile(plugin.ScriptPath ?? plugin.ScriptName, scriptSource));
                }

                if (sourceFiles.Count == 0)
                {
                    Interface.Oxide.LogError("Compilation job contained no valid plugins");
                    _compilations.Remove(compilation.id);
                    compilation.Completed();
                    return;
                }

                CompilerData compilerData = new()
                {
                    OutputFile = compilation.name,
                    SourceFiles = sourceFiles,
                    ReferenceFiles = compilation.references.Values.ToArray(),
                    Preprocessor = _preprocessor,
                    Debug = Debugger.IsAttached,
                };

                Send(compilation, compilerData);
            }
            finally
            {
                includedFiles.Clear();
                sourceFiles.Clear();

                PoolFactory<HashSet<string>>.Shared.Return(includedFiles);
                PoolFactory<List<CompilerFile>>.Shared.Return(sourceFiles);
            }
        }

        private void OnCompilationFinished(Compilation compilation, CompilationResult? result, IReadOnlyList<CompilerError>? errors)
        {
            compilation.endedAt = Interface.Oxide.Now;
            Log(LogType.Info, $"Compiler returned data for compilation {compilation.name} (Took: {Math.Round((compilation.endedAt - compilation.startedAt) * 1000f)}ms) | Errors: {errors?.Count}");

            if (errors != null)
            {
                foreach (CompilerError error in errors)
                {
                    ReportError(compilation, error);
                }
            }

            if (result?.Data == null || result.Data.Length == 0)
            {
                compilation.Completed();
            }
            else
            {
                compilation.Completed(result.Data, result.Symbols);
            }

            _compilations.Remove(compilation.id);
        }

        private static void ReportError(Compilation compilation, CompilerError error)
        {
            Log(LogType.Error, $"Compiler error for compilation {compilation.name}: {error.Message}");

            CompilablePlugin? compilablePlugin = compilation.plugins.SingleOrDefault(pl => pl.ScriptName == error.File);
            if (compilablePlugin == null)
            {
                Interface.Oxide.LogError($"Unable to resolve script error to {error.File}: {error.Message}");
                return;
            }

            string[] missingRequirements = compilablePlugin.Requires.Where(name => !compilation.IncludesRequiredPlugin(name)).ToArray();
            if (missingRequirements.Length > 0)
            {
                compilablePlugin.CompilerErrors.Add($"Missing dependencies: {missingRequirements.JoinValues(',')}");
                Log(LogType.Error, $"[{error.File}] Missing dependencies: {missingRequirements.JoinValues(',')}");
            }
            else
            {
                compilablePlugin.CompilerErrors.Add(error.Message);
                Log(LogType.Error, $"[{error.File}] {error.Message}");
            }
        }

        private void OnCompilationFailed(Compilation compilation, string errorMessage)
        {
            _compilations.Remove(compilation.id);

            foreach (CompilablePlugin compilablePlugin in compilation.plugins)
            {
                compilablePlugin.CompilerErrors.Add(errorMessage);
            }

            compilation.Completed();
        }

        private void OnCompilerFailed(string reason)
        {
            foreach (Compilation compilation in _compilations.Values)
            {
                foreach (CompilablePlugin plugin in compilation.plugins)
                {
                    plugin.CompilerErrors.Add(reason);
                }

                compilation.Completed();
            }

            _compilations.Clear();
        }

        private static void Log(LogType type, string message, Exception exception = null) =>
            Interface.Oxide.RootLogger.WriteDebug(type, LogEvent.Compile, "CSharp", message, exception);

        /// <summary>
        /// This allows to handle cases where injected symbols have inappropriate characters (e.g. git branches can have "/", "-" etc. while #define disallows them)
        /// </summary>
        /// <param name="name"></param>
        /// <returns></returns>
        private string EscapeSymbolName(string name)
        {
            return Constants.SymbolEscapeRegex.Replace(name, "_");
        }
    }
}
