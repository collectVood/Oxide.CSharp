#if NET
using System;
using System.IO;
using System.Linq;
using System.Threading;
using Ferrite.Mods;
using Oxide.Core;
using Oxide.Core.Extensions;
using Oxide.CSharp.CompilerStream;
using Oxide.Plugins;

namespace Oxide.CSharp
{
    internal partial class CompilerService
    {
        public CompilerService(Extension _)
        {
        }

        public bool Installed => true;

        private static bool EnsureInstalled() => true;

        private static bool EnsureStarted() => true;

        internal void Stop(bool synchronous, string reason) => ExpireFileCache();

        private void Send(Compilation compilation, CompilerData compilerData)
        {
            compilation.startedAt = Interface.Oxide.Now;

            string assemblyName = Path.GetFileNameWithoutExtension(compilerData.OutputFile);
            CompilerFile[] sources = compilerData.SourceFiles.ToArray();
            CompilerFile[] references = compilerData.ReferenceFiles;
            string[] symbols = compilerData.Preprocessor.Concat(ModFix.Defines).Distinct().ToArray();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var (result, errors) = RoslynCompiler.Compile(assemblyName, sources, references, symbols);
                    Interface.Oxide.NextTick(() => OnCompilationFinished(compilation, result, errors));
                }
                catch (Exception exception)
                {
                    Interface.Oxide.NextTick(() => OnCompilationFailed(compilation, $"Compiler threw an error: {exception}"));
                }
            });
        }
    }
}
#endif
