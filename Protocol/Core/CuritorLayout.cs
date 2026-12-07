using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>Where a module folder lives in a Unity project.</summary>
    public enum CuritorFolderKind
    {
        /// <summary>Not a place Curitor knows (the buyer's own folder, an empty path).</summary>
        Unknown,
        /// <summary>A package of the project (<c>Packages/&lt;name&gt;</c>): the Curitor development project.</summary>
        Package,
        /// <summary>A module of the shared set: <c>Assets/Curitor/Shared/&lt;module&gt;</c> in a buyer's project.</summary>
        SharedModule,
        /// <summary>Product-specific code: <c>Assets/Curitor/&lt;Product&gt;/Modules/&lt;package&gt;</c> in a buyer's project.</summary>
        ProductModule,
    }

    /// <summary>
    /// The folder layout of a project that holds Curitor products (ADR-0023), as pure path rules. Editor code that needs "where is my product folder"
    /// finds its own script with the asset database, strips the script tail with <see cref="ModuleRootOfScript"/> and asks this class what that folder
    /// is. A module never assumes a product: the product is read from the path, and in the development project (packages) the caller names it.
    /// </summary>
    public static class CuritorLayout
    {
        public const string BuyerRoot = "Assets/Curitor";
        public const string SharedFolder = "Shared";
        public const string ProductModulesFolder = "Modules";

        /// <summary>The module folder of a script's asset path, or an empty string when the path does not end with <paramref name="scriptTail"/> (for example "/Editor/TdPaths.cs").</summary>
        public static string ModuleRootOfScript(string scriptAssetPath, string scriptTail)
        {
            if (scriptAssetPath == null || scriptTail == null) return string.Empty;
            string path = scriptAssetPath.Replace('\\', '/');
            return path.EndsWith(scriptTail, StringComparison.Ordinal) ? path.Substring(0, path.Length - scriptTail.Length) : string.Empty;
        }

        /// <summary>Classifies a module folder (asset path). <paramref name="productFolder"/> is the product's folder for a product module, else empty.</summary>
        public static CuritorFolderKind Classify(string moduleRoot, out string productFolder)
        {
            productFolder = string.Empty;
            if (string.IsNullOrEmpty(moduleRoot)) return CuritorFolderKind.Unknown;
            string path = moduleRoot.Replace('\\', '/').TrimEnd('/');
            if (path.StartsWith("Packages/", StringComparison.Ordinal)) return CuritorFolderKind.Package;

            string prefix = BuyerRoot + "/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) return CuritorFolderKind.Unknown;
            var parts = path.Substring(prefix.Length).Split('/');
            if (parts.Length >= 2 && parts[0] == SharedFolder && parts[1].Length > 0) return CuritorFolderKind.SharedModule;
            if (parts.Length >= 3 && parts[0].Length > 0 && parts[0] != SharedFolder && parts[1] == ProductModulesFolder && parts[2].Length > 0)
            {
                productFolder = prefix + parts[0];
                return CuritorFolderKind.ProductModule;
            }
            return CuritorFolderKind.Unknown;
        }

        /// <summary>The product folder (<c>Assets/Curitor/&lt;Product&gt;</c>) a product's module belongs to; empty for any other folder.</summary>
        public static string ProductFolderOfModule(string moduleRoot)
        {
            Classify(moduleRoot, out string productFolder);
            return productFolder;
        }

        /// <summary>
        /// The root folder of a product's content (Content, Resources, Scenes, Prefabs, Art ...) for a product's code module: the product folder in a
        /// buyer's project; in the development project the content is a package of its own, which the caller provides (and only looks up when needed).
        /// </summary>
        public static string ProductContentRoot(string codeModuleRoot, Func<string> developmentContentRoot)
        {
            string product = ProductFolderOfModule(codeModuleRoot);
            if (product.Length > 0) return product;
            return developmentContentRoot != null ? developmentContentRoot() ?? string.Empty : string.Empty;
        }
    }
}
