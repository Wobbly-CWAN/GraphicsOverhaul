using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraphicsOverhaul.Bake
{
    /// <summary>One game build the package was baked on.</summary>
    internal sealed class ManifestBuild
    {
        /// <summary>version.txt's line, e.g. STANDALONEWINDOWS64_1.2.0.0-e212af2372d.</summary>
        public string Version = "";
        /// <summary>boot.config's build-guid (Application.buildGUID): the fast path's match.</summary>
        public string Guid = "";
        public string Holiday = "";
        /// <summary>Scene name to chunk file key (32 hex digits).</summary>
        public SortedDictionary<string, string> Scenes = new SortedDictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>A file's counts, for the restore check.</summary>
    internal struct FileCounts
    {
        public int Bricks, Probes;
        public FileCounts(int bricks, int probes) { Bricks = bricks; Probes = probes; }
    }

    /// <summary>
    /// baked/manifest.json (r7-bake.md section 3.1). The reader refuses a format or model it doesn't know, which sends every
    /// chunk to the runtime path. keys, layers and spacing describe the island's files; each file's own header is what the
    /// reader trusts.
    /// </summary>
    internal sealed class Manifest
    {
        public const string FileName = "manifest.json";

        public int Format = BakeFormat.Format, Model = BakeFormat.Model;
        /// <summary>The mod's material-table version at bake time. Logged on a difference, never refused (r7 question 6).</summary>
        public int Materials;
        public float Spacing = BakeFormat.OutdoorSpacing;
        public float[] Keys = (float[])BakeFormat.KeyAngles.Clone();
        public string[] Layers = Names(LayerDesc.Outdoor());
        public List<ManifestBuild> Builds = new List<ManifestBuild>();
        /// <summary>Key to counts, one entry per file in data/.</summary>
        public SortedDictionary<string, FileCounts> Files = new SortedDictionary<string, FileCounts>(StringComparer.Ordinal);

        public static string[] Names(LayerDesc[] layers)
        {
            var n = new string[layers.Length];
            for (int i = 0; i < layers.Length; i++) n[i] = layers[i].Name;
            return n;
        }

        /// <summary>The listed build with this GUID, or null (then every chunk is checked by its hash).</summary>
        public ManifestBuild FindBuild(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            foreach (var b in Builds)
                if (string.Equals(b.Guid, guid, StringComparison.OrdinalIgnoreCase)) return b;
            return null;
        }

        public string ToJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"format\": ").Append(Format).Append(",\n");
            sb.Append("  \"model\": ").Append(Model).Append(",\n");
            sb.Append("  \"materials\": ").Append(Materials).Append(",\n");
            sb.Append("  \"spacing\": ").Append(Num(Spacing)).Append(",\n");
            sb.Append("  \"keys\": [");
            for (int i = 0; i < Keys.Length; i++) sb.Append(i > 0 ? ", " : "").Append(Num(Keys[i]));
            sb.Append("],\n  \"layers\": [");
            for (int i = 0; i < Layers.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                MiniJson.Quote(sb, Layers[i]);
            }
            sb.Append("],\n  \"builds\": [");
            for (int i = 0; i < Builds.Count; i++)
            {
                var b = Builds[i];
                sb.Append(i > 0 ? ",\n    {\n" : "\n    {\n");
                sb.Append("      \"version\": "); MiniJson.Quote(sb, b.Version); sb.Append(",\n");
                sb.Append("      \"guid\": "); MiniJson.Quote(sb, b.Guid); sb.Append(",\n");
                sb.Append("      \"holiday\": "); MiniJson.Quote(sb, b.Holiday); sb.Append(",\n");
                sb.Append("      \"scenes\": {");
                bool first = true;
                foreach (var kv in b.Scenes)
                {
                    sb.Append(first ? "\n        " : ",\n        ");
                    MiniJson.Quote(sb, kv.Key);
                    sb.Append(": ");
                    MiniJson.Quote(sb, kv.Value);
                    first = false;
                }
                sb.Append(first ? "}\n    }" : "\n      }\n    }");
            }
            sb.Append(Builds.Count > 0 ? "\n  ],\n" : "],\n");
            sb.Append("  \"files\": {");
            bool f1 = true;
            foreach (var kv in Files)
            {
                sb.Append(f1 ? "\n    " : ",\n    ");
                MiniJson.Quote(sb, kv.Key);
                sb.Append(": {\"bricks\": ").Append(kv.Value.Bricks).Append(", \"probes\": ").Append(kv.Value.Probes).Append('}');
                f1 = false;
            }
            sb.Append(f1 ? "}\n}\n" : "\n  }\n}\n");
            return sb.ToString();
        }

        /// <summary>Parses and checks a manifest. Never throws.</summary>
        public static bool TryParse(string json, out Manifest manifest, out string error)
        {
            manifest = null;
            try
            {
                if (!(MiniJson.Parse(json) is Dictionary<string, object> o)) { error = "not a JSON object"; return false; }
                var m = new Manifest();
                m.Format = Int(o, "format");
                if (m.Format != BakeFormat.Format) { error = "format " + m.Format + ", this reader knows " + BakeFormat.Format; return false; }
                m.Model = Int(o, "model");
                if (m.Model != BakeFormat.Model) { error = "model " + m.Model + ", this reader knows " + BakeFormat.Model; return false; }
                m.Materials = Int(o, "materials");
                m.Spacing = (float)Number(Get(o, "spacing"));
                var keys = List(o, "keys");
                m.Keys = new float[keys.Count];
                for (int i = 0; i < keys.Count; i++) m.Keys[i] = (float)Number(keys[i]);
                var layers = List(o, "layers");
                m.Layers = new string[layers.Count];
                for (int i = 0; i < layers.Count; i++) m.Layers[i] = Str(layers[i]);
                foreach (var bo in List(o, "builds"))
                {
                    var bd = Obj(bo);
                    var b = new ManifestBuild { Version = Str(Get(bd, "version")), Guid = Str(Get(bd, "guid")), Holiday = Str(Get(bd, "holiday")) };
                    foreach (var kv in Obj(Get(bd, "scenes"))) b.Scenes[kv.Key] = KeyHex(Str(kv.Value));
                    m.Builds.Add(b);
                }
                foreach (var kv in Obj(Get(o, "files")))
                {
                    var c = Obj(kv.Value);
                    m.Files[KeyHex(kv.Key)] = new FileCounts(Int(c, "bricks"), Int(c, "probes"));
                }
                manifest = m;
                error = null;
                return true;
            }
            catch (Exception e)
            {
                error = "bad manifest (" + e.Message + ")";
                return false;
            }
        }

        /// <summary>A key as 16 bytes from its 32 hex digits, or null.</summary>
        public static byte[] ParseKey(string hex)
        {
            if (hex == null || hex.Length != 32) return null;
            var k = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                int hi = HexDigit(hex[2 * i]), lo = HexDigit(hex[2 * i + 1]);
                if (hi < 0 || lo < 0) return null;
                k[i] = (byte)(hi * 16 + lo);
            }
            return k;
        }

        private static int HexDigit(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;

        private static string KeyHex(string s)
        {
            if (ParseKey(s) == null) throw new FormatException("'" + s + "' isn't a 32-digit key");
            return s.ToLowerInvariant();
        }

        private static string Num(float f) => ((double)f).ToString("R", CultureInfo.InvariantCulture);
        private static object Get(Dictionary<string, object> o, string k) => o.TryGetValue(k, out var v) ? v : throw new FormatException("no \"" + k + "\"");
        private static Dictionary<string, object> Obj(object v) => v as Dictionary<string, object> ?? throw new FormatException("an object expected");
        private static List<object> List(Dictionary<string, object> o, string k) => Get(o, k) as List<object> ?? throw new FormatException("\"" + k + "\" isn't a list");
        private static string Str(object v) => v as string ?? throw new FormatException("a string expected");
        private static double Number(object v) => v is double d ? d : throw new FormatException("a number expected");

        private static int Int(Dictionary<string, object> o, string k)
        {
            double d = Number(Get(o, k));
            if (d != Math.Floor(d) || d < int.MinValue || d > int.MaxValue) throw new FormatException("\"" + k + "\" isn't an integer");
            return (int)d;
        }
    }

    /// <summary>
    /// A small JSON reader and string quoting, for the manifest: objects become Dictionary&lt;string, object&gt;, arrays
    /// List&lt;object&gt;, numbers double. Throws FormatException on anything malformed (the manifest's TryParse catches it).
    /// </summary>
    internal static class MiniJson
    {
        private const int MaxDepth = 32;

        public static object Parse(string text)
        {
            if (text == null) throw new FormatException("no text");
            int i = 0;
            object v = Value(text, ref i, 0);
            Ws(text, ref i);
            if (i != text.Length) throw new FormatException("trailing text at " + i);
            return v;
        }

        public static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s ?? "")
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private static void Ws(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
        }

        private static object Value(string s, ref int i, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("nested too deep");
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("unexpected end");
            char c = s[i];
            if (c == '{')
            {
                var o = new Dictionary<string, object>(StringComparer.Ordinal);
                i++;
                Ws(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                while (true)
                {
                    Ws(s, ref i);
                    if (i >= s.Length || s[i] != '"') throw new FormatException("a key expected at " + i);
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw new FormatException("':' expected at " + i);
                    i++;
                    o[k] = Value(s, ref i, depth + 1);
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return o; }
                    throw new FormatException("',' or '}' expected at " + i);
                }
            }
            if (c == '[')
            {
                var a = new List<object>();
                i++;
                Ws(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return a; }
                while (true)
                {
                    a.Add(Value(s, ref i, depth + 1));
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return a; }
                    throw new FormatException("',' or ']' expected at " + i);
                }
            }
            if (c == '"') return Str(s, ref i);
            if (Lit(s, ref i, "true")) return true;
            if (Lit(s, ref i, "false")) return false;
            if (Lit(s, ref i, "null")) return null;
            if (c == '-' || (c >= '0' && c <= '9'))
            {
                int start = i;
                while (i < s.Length && "+-.eE0123456789".IndexOf(s[i]) >= 0) i++;
                if (!double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    throw new FormatException("bad number at " + start);
                return d;
            }
            throw new FormatException("unexpected '" + c + "' at " + i);
        }

        private static bool Lit(string s, ref int i, string lit)
        {
            if (string.CompareOrdinal(s, i, lit, 0, lit.Length) != 0) return false;
            i += lit.Length;
            return true;
        }

        private static string Str(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++;   // the opening quote
            while (true)
            {
                if (i >= s.Length) throw new FormatException("unterminated string");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException("unterminated escape");
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length || !int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int u))
                            throw new FormatException("bad \\u escape");
                        sb.Append((char)u);
                        i += 4;
                        break;
                    default: throw new FormatException("bad escape \\" + e);
                }
            }
        }
    }
}
