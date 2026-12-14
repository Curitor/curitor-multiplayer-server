using System;
using System.Collections.Generic;
using System.Text;

namespace Curitor.Data
{
    /// <summary>What a content pack changes (ADR-0026): only the look, or values the simulation runs on.</summary>
    public enum ContentPackKind : byte
    {
        /// <summary>Looks, sounds, presentation. A machine without the pack shows default content and may still join.</summary>
        Cosmetic = 0,

        /// <summary>Content with game values (for example a car's driving values). Every machine needs the same pack, or the simulation drifts apart.</summary>
        Simulation = 1,
    }

    /// <summary>A pack as the handshake sees it: id, version, kind and the fingerprint of its content.</summary>
    public readonly struct ContentPackInfo
    {
        public string Id { get; }
        public string Version { get; }
        public ContentPackKind Kind { get; }
        public ulong Fingerprint { get; }

        public ContentPackInfo(string id, string version, ContentPackKind kind, ulong fingerprint)
        {
            Id = id ?? string.Empty;
            Version = version ?? string.Empty;
            Kind = kind;
            Fingerprint = fingerprint;
        }
    }

    /// <summary>Engine-free rules of content packs: the content fingerprint and the join check of the handshake (ADR-0026).</summary>
    public static class ContentPackRules
    {
        /// <summary>
        /// Fingerprint of a pack's content: FNV-1a 64 over the parts (ids and game values, never asset references), sorted so the authoring order does not matter.
        /// The same parts give the same number on every machine.
        /// </summary>
        public static ulong Fingerprint(IEnumerable<string> parts)
        {
            var list = new List<string>();
            if (parts != null) foreach (string p in parts) list.Add(p ?? string.Empty);
            list.Sort(StringComparer.Ordinal);
            ulong hash = 14695981039346656037UL;
            foreach (string p in list)
            {
                foreach (byte b in Encoding.UTF8.GetBytes(p)) { hash ^= b; hash *= 1099511628211UL; }
                hash ^= 0x0A; hash *= 1099511628211UL;   // separator, so "ab"+"c" differs from "a"+"bc"
            }
            return hash;
        }

        /// <summary>
        /// Why a client may not join a server, as texts with the fix; empty when it may. Only simulation packs count: each one the server has must be on the client
        /// with the same fingerprint, and the client must not bring one the server lacks. Cosmetic packs never block a join (a missing one shows default content).
        /// </summary>
        public static List<string> JoinProblems(IReadOnlyList<ContentPackInfo> server, IReadOnlyList<ContentPackInfo> client)
        {
            var problems = new List<string>();
            var onClient = Index(client);
            var onServer = Index(server);
            foreach (ContentPackInfo s in server ?? Array.Empty<ContentPackInfo>())
            {
                if (s.Kind != ContentPackKind.Simulation) continue;
                if (!onClient.TryGetValue(s.Id, out ContentPackInfo c) || c.Kind != ContentPackKind.Simulation)
                    problems.Add("The server plays with the content pack '" + s.Id + "' (version " + s.Version + "), which this game does not have. Install the pack, then join again.");
                else if (c.Fingerprint != s.Fingerprint)
                    problems.Add("The content pack '" + s.Id + "' differs from the server's (server " + s.Version + ", this game " + c.Version + "). Install the same version on both, then join again.");
            }
            foreach (ContentPackInfo c in client ?? Array.Empty<ContentPackInfo>())
            {
                if (c.Kind != ContentPackKind.Simulation) continue;
                if (!onServer.TryGetValue(c.Id, out ContentPackInfo s) || s.Kind != ContentPackKind.Simulation)
                    problems.Add("This game has the content pack '" + c.Id + "' (version " + c.Version + "), which the server does not play with. Install it on the server or remove it here, then join again.");
            }
            return problems;
        }

        private static Dictionary<string, ContentPackInfo> Index(IReadOnlyList<ContentPackInfo> packs)
        {
            var map = new Dictionary<string, ContentPackInfo>(StringComparer.Ordinal);
            if (packs != null) foreach (ContentPackInfo p in packs) if (!map.ContainsKey(p.Id)) map.Add(p.Id, p);
            return map;
        }
    }
}
