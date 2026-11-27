using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// Marks a type as a stable extension point (ADR-0009). Only extension points belong to the public API that follows
    /// SemVer; everything else may change in a minor release. Each extension point has a contract test suite that custom
    /// implementations inherit, and a reference implementation that passes it.
    /// </summary>
    [AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
    public sealed class ExtensionPointAttribute : Attribute
    {
        /// <summary>Package version in which the extension point became stable, e.g. "0.1".</summary>
        public string Since { get; }

        public ExtensionPointAttribute(string since = "0.1")
        {
            Since = since ?? string.Empty;
        }
    }
}
