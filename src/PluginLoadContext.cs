#if NET
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace Oxide.CSharp
{
    internal sealed class PluginLoadContext : AssemblyLoadContext
    {
        internal static readonly PluginLoadContext Shared = new();

        private PluginLoadContext() : base("Oxide.Plugins")
        {
        }

        protected override Assembly? Load(AssemblyName assemblyName) =>
            Assemblies.LastOrDefault(assembly => assembly.GetName().Name == assemblyName.Name);
    }
}
#endif
