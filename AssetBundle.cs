using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gears.World;
using Gears.Graphics;
using Gears.Utilities;

namespace Gears
{
    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(AssetBundleLoader.BundleMeta))]
    [JsonSerializable(typeof(AssetBundleLoader.AssetMeta))]
    internal partial class AssetBundleJsonContext : JsonSerializerContext
    {
    }

    // A loaded asset bundle. Holds the bundle's own identity and the UUIDs
    // of everything it loaded. The loaded objects themselves live in the
    // same Game.Textures/Meshes/Materials/Shaders lists as every other asset.
    public class AssetBundle
    {
        public string Name { get; set; }
        public string UUID { get; }
        public string RootPath { get; set; }

        public List<string> AssetUUIDs { get; } = new();

        public AssetBundle(string name, string uuid, string rootPath)
        {
            Name = name;
            UUID = uuid;
            RootPath = rootPath;
        }
    }

    public static class AssetBundleLoader
    {
        public static string BundlesRoot = AssetPaths.Assets;

        public static readonly Dictionary<string, string> LoadedRawShaders = new();

        // Uniform interface precomputed in each RawShader asset's .nlam. Used for engine-internal
        // shaders and as the fallback when a Shader asset has no merged uniform list.
        public static readonly Dictionary<string, ShaderUniformLayout> RawShaderLayouts = new();

        internal sealed class BundleMeta
        {
            public string? Name { get; set; }

            [JsonPropertyName("Asset")]
            public List<string>? Asset { get; set; } = new();

            public string? UUID { get; set; }
        }

        internal sealed class AssetMeta
        {
            public string? Type { get; set; }
            public string? Location { get; set; }
            public string? UUID { get; set; }
            public string? Name { get; set; }

            // Parsed out of the .nlam Extra array while the JsonDocument is alive. Never
            // serialized; the raw JsonElement is not kept because its document is disposed.
            [JsonIgnore]
            public List<ShaderUniformInfo>? Uniforms { get; set; }
        }

        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        // -----------------------------------------------------------------
        // Load
        // -----------------------------------------------------------------

        public static AssetBundle LoadAssetBundle(string pathOrName)
        {
            string root = ResolveBundleRoot(pathOrName);

            if (!Directory.Exists(root))
            {
                Logger.Instance.LogError($"LoadAssetBundle: bundle folder not found at '{root}'.");
                return new AssetBundle(pathOrName, Guid.NewGuid().ToString(), root);
            }

            var nlabf = ReadBundleMeta(root);
            string bundleName = nlabf?.Name ?? Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
            string bundleUuid = nlabf?.UUID ?? Guid.NewGuid().ToString();

            var bundle = new AssetBundle(bundleName, bundleUuid, root);

            string metadataRoot = Path.Combine(root, "Metadata");
            if (!Directory.Exists(metadataRoot))
            {
                Logger.Instance.LogWarning($"LoadAssetBundle: '{bundleName}' has no Metadata folder, nothing to load.");
                Game.Bundles.Add(bundle);
                return bundle;
            }

            var metas = new List<AssetMeta>();
            foreach (string metaFile in Directory.GetFiles(metadataRoot, "*.nlam", SearchOption.AllDirectories))
            {
                AssetMeta? meta;
                string json = File.ReadAllText(metaFile);
                try
                {
                    meta = JsonSerializer.Deserialize(
    json,
    AssetBundleJsonContext.Default.AssetMeta);

                    if (meta?.Type is "Shader" or "RawShader")
                    {
                        using JsonDocument doc = JsonDocument.Parse(json);
                        meta.Uniforms = ParseUniforms(doc.RootElement);
                    }
                }
                catch (JsonException e)
                {
                    Logger.Instance.LogError($"LoadAssetBundle: '{metaFile}' failed to parse ({e.Message}), skipped.");
                    continue;
                }

                if (meta == null || meta.UUID == null || meta.Type == null || meta.Name == null)
                {
                    Logger.Instance.LogWarning($"LoadAssetBundle: '{metaFile}' is missing Type/Name/UUID, skipped.");
                    continue;
                }

                metas.Add(meta);
            }

            var rawShaders = new Dictionary<string, string>();

            // Directory order is by folder name (Materials before Textures), but a Material looks its
            // textures and shader up by name when it loads, and a Model looks its materials up by name
            // when it parses. So load in dependency order. OrderBy is stable.
            foreach (var meta in metas.OrderBy(m => LoadPriority(m.Type)))
            {
                LoadAssetFromMeta(bundle, root, meta, rawShaders);
                bundle.AssetUUIDs.Add(meta.UUID!);
            }

            Game.Bundles.Add(bundle);
            return bundle;
        }

        private static int LoadPriority(string? type) => type switch
        {
            "Texture" => 0,
            "RawShader" => 1,
            "Shader" => 2,
            "Material" => 3,
            "Model" => 4,
            "Scene" => 5,
            "Prefab" => 6,
            "Component" => 7,
            _ => 8
        };

        private static string ResolveBundleRoot(string pathOrName)
        {
            if (Directory.Exists(pathOrName))
                return Path.GetFullPath(pathOrName);

            return Path.GetFullPath(Path.Combine(BundlesRoot, pathOrName)) + "\\";
        }

        private static BundleMeta? ReadBundleMeta(string root)
        {
            string nlabfPath = Path.Combine(root, "Bundle.nlabf");
            if (!File.Exists(nlabfPath)) return null;

            try
            {
                return JsonSerializer.Deserialize(
    File.ReadAllText(nlabfPath),
    AssetBundleJsonContext.Default.BundleMeta);
            }
            catch (JsonException e)
            {
                Logger.Instance.LogError($"LoadAssetBundle: 'Bundle.nlabf' at '{root}' failed to parse ({e.Message}).");
                return null;
            }
        }

        private static void LoadAssetFromMeta(AssetBundle bundle, string bundleRoot, AssetMeta meta, Dictionary<string, string> rawShaders)
        {
            string name = meta.Name!;

            string assetPath = meta.Location != null
                ? Path.Combine(bundleRoot, "Assets", meta.Location.TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar))
                : "";

            // Deterministic across runs for the same nlab UUID: Guid.GetHashCode()
            // hashes the GUID's actual bytes. string.GetHashCode() would NOT work
            // here - .NET randomizes it per process by default.
            int? uuid = Guid.TryParse(meta.UUID, out Guid parsed) ? parsed.GetHashCode() : null;
            if (uuid == null)
                Logger.Instance.LogWarning($"Bundle '{bundle.Name}': '{name}' has a malformed UUID ('{meta.UUID}'), falling back to a random one.");

            switch (meta.Type)
            {
                case "Texture":
                    if (!File.Exists(assetPath))
                    {
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': texture '{name}' missing at '{assetPath}', skipped.");
                        break;
                    }
                    AssetLoader.LoadTexture(name, assetPath, uuid);
                    break;

                case "Model":
                    if (!File.Exists(assetPath))
                    {
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': model '{name}' missing at '{assetPath}', skipped.");
                        break;
                    }
                    AssetLoader.LoadMesh(name, assetPath, uuid);
                    break;

                case "Shader":
                    if (!File.Exists(assetPath))
                    {
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': shader '{name}' missing at '{assetPath}', skipped.");
                        break;
                    }
                    AssetLoader.LoadShader(name, assetPath, uuid, rawShaders, BuildUniformLayout(meta));
                    break;

                case "Material":
                    if (!File.Exists(assetPath))
                    {
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': material '{name}' missing at '{assetPath}', skipped.");
                        break;
                    }
                    AssetLoader.LoadMaterial(name, assetPath, uuid);
                    break;

                case "Scene":
                    if (!File.Exists(assetPath))
                    {
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': scene '{name}' missing at '{assetPath}', skipped.");
                        break;
                    }
                    // The file text stays in memory and each load parses it again. A scene or prefab
                    // file can then be loaded or attached many times, each time with new objects.
                    string sceneJson = File.ReadAllText(assetPath);
                    SceneManager.Register(name, () => SceneSerializer.Load(sceneJson, name), bundle); // keyed by Name, matching how Game.cs registers/loads scenes
                    break;

                case "Prefab":
                    if (!File.Exists(assetPath))
                    {
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': prefab '{name}' missing at '{assetPath}', skipped.");
                        break;
                    }
                    SceneSerializer.RegisterPrefab(name, File.ReadAllText(assetPath)); // keyed by Name, used by SceneSerializer.InstantiatePrefab
                    break;

                case "Component":
                    if (!SceneSerializer.ComponentTypes.ContainsKey(name))
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': component type '{name}' not found in engine, skipped.");
                    break;

                case "RawShader":
                    if (!File.Exists(assetPath))
                        Logger.Instance.LogWarning($"Bundle '{bundle.Name}': raw shader '{name}' missing at '{assetPath}', skipped.");
                    else
                    {
                        string fullPath = Path.GetFullPath(assetPath);
                        rawShaders[name] = fullPath; // used by the Shader entries that load after this
                        LoadedRawShaders[name] = fullPath; // global lookup for ShaderProgram

                        ShaderUniformLayout? layout = BuildUniformLayout(meta);
                        if (layout != null)
                            RawShaderLayouts[name] = layout;
                    }
                    break;

                default:
                    Logger.Instance.LogWarning($"Bundle '{bundle.Name}': unknown asset type '{meta.Type}' for '{name}', skipped.");
                    break;
            }
        }

        /// <summary>
        /// Reads the bundle maker's Extra[Key="uniforms"] array. Called while the .nlam JsonDocument
        /// is still open, so no JsonElement is retained past the document's lifetime.
        /// </summary>
        private static List<ShaderUniformInfo>? ParseUniforms(JsonElement root)
        {
            if (!root.TryGetProperty("Extra", out JsonElement extra) || extra.ValueKind != JsonValueKind.Array)
                return null;

            foreach (JsonElement entry in extra.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                if (!entry.TryGetProperty("Key", out JsonElement keyElement) ||
                    keyElement.ValueKind != JsonValueKind.String ||
                    !string.Equals(keyElement.GetString(), "uniforms", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!entry.TryGetProperty("Value", out JsonElement value) || value.ValueKind != JsonValueKind.Array)
                    return null;

                var uniforms = new List<ShaderUniformInfo>();

                foreach (JsonElement uniform in value.EnumerateArray())
                {
                    if (uniform.ValueKind != JsonValueKind.Object)
                        continue;

                    string? name = GetStringProperty(uniform, "name");
                    string? type = GetStringProperty(uniform, "type");

                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(type))
                        continue;

                    uniforms.Add(new ShaderUniformInfo(
                        name,
                        type,
                        GetIntProperty(uniform, "location", -1),
                        GetIntProperty(uniform, "binding", -1)));
                }

                return uniforms;
            }

            return null;
        }

        private static string? GetStringProperty(JsonElement element, string property)
        {
            return element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static int GetIntProperty(JsonElement element, string property, int fallback)
        {
            if (element.TryGetProperty(property, out JsonElement value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out int number))
                return number;

            return fallback;
        }

        private static ShaderUniformLayout? BuildUniformLayout(AssetMeta meta)
        {
            return meta.Uniforms is { Count: > 0 } uniforms
                ? new ShaderUniformLayout(uniforms)
                : null;
        }

        /// <summary>
        /// Merges the precomputed uniform lists of the raw shader stages a Shader program uses.
        /// Names that are not loaded raw shader assets (or are already full paths) are ignored.
        /// </summary>
        public static ShaderUniformLayout? MergeRawShaderLayouts(params string?[] stageNames)
        {
            ShaderUniformLayout? merged = null;

            foreach (string? stageName in stageNames)
            {
                if (string.IsNullOrEmpty(stageName) || Path.IsPathFullyQualified(stageName))
                    continue;

                if (!RawShaderLayouts.TryGetValue(stageName, out ShaderUniformLayout? layout))
                    continue;

                merged = ShaderUniformLayout.Merge(merged, layout);
            }

            return merged;
        }

        // -----------------------------------------------------------------
        // Unload
        // -----------------------------------------------------------------

        public static void UnloadAssetBundle(AssetBundle bundle)
        {
            if (bundle == null) return;

            string metadataRoot = Path.Combine(bundle.RootPath, "Metadata");
            if (!Directory.Exists(metadataRoot))
            {
                Logger.Instance.LogWarning($"UnloadAssetBundle: '{bundle.Name}' has no Metadata folder to re-scan; removing the bundle entry only.");
                Game.Bundles.Remove(bundle);
                return;
            }

            var metas = new List<AssetMeta>();
            foreach (string metaFile in Directory.GetFiles(metadataRoot, "*.nlam", SearchOption.AllDirectories))
            {
                AssetMeta? meta;
                try { meta = JsonSerializer.Deserialize(File.ReadAllText(metaFile), AssetBundleJsonContext.Default.AssetMeta); }
                catch (JsonException) { continue; } // already logged once on load

                if (meta?.Type != null && meta.Name != null)
                    metas.Add(meta);
            }

            var deletedTextureHandles = new HashSet<int>();

            // Material/Model first: unloading a Material releases the retains
            // it held on its Textures/Shader. Doing this before the Texture/
            // Shader pass means RefCount, checked below, only reflects usage
            // genuinely outside this bundle.
            foreach (var meta in metas)
            {
                if (meta.Type is "Material" or "Model")
                    UnloadAssetFromMeta(bundle, meta, deletedTextureHandles);
            }

            foreach (var meta in metas)
            {
                if (meta.Type is not "Material" and not "Model")
                    UnloadAssetFromMeta(bundle, meta, deletedTextureHandles);
            }

            Game.Bundles.Remove(bundle);
        }

        private static void UnloadAssetFromMeta(AssetBundle bundle, AssetMeta meta, HashSet<int> deletedTextureHandles)
        {
            string name = meta.Name!;

            switch (meta.Type)
            {
                case "Texture":
                    {
                        var texture = FindLoadedAssets.FindTexture(name);
                        if (texture == null || texture == Game.MissingTexture) break;

                        if (texture.RefCount > 0)
                        {
                            Logger.Instance.LogWarning($"UnloadAssetBundle '{bundle.Name}': texture '{name}' still in use (RefCount={texture.RefCount}), left loaded.");
                            break;
                        }

                        Game.Textures.Remove(texture);
                        Game.TextureByUUID.Remove(texture.UUID);
                        if (deletedTextureHandles.Add(texture.Handle))
                            texture.Delete();
                        break;
                    }

                case "Shader":
                    {
                        var shader = FindLoadedAssets.FindShader(name);
                        if (shader == null || shader == Game.MissingShader) break;

                        if (shader.RefCount > 0)
                        {
                            Logger.Instance.LogWarning($"UnloadAssetBundle '{bundle.Name}': shader '{name}' still in use (RefCount={shader.RefCount}), left loaded.");
                            break;
                        }

                        Game.Shaders.Remove(shader);
                        Game.ShaderByUUID.Remove(shader.UUID);
                        shader.DeleteShader();
                        break;
                    }

                case "Material":
                    {
                        var material = FindLoadedAssets.FindMaterial(name);
                        if (material == null || material == Game.MissingMaterial) break;

                        if (material.RefCount > 0)
                        {
                            Logger.Instance.LogWarning($"UnloadAssetBundle '{bundle.Name}': material '{name}' still in use (RefCount={material.RefCount}), left loaded.");
                            break;
                        }

                        material.Textures = Array.Empty<Material._TextureData>();
                        material.ShaderUUID = 0;
                        Game.Materials.Remove(material);
                        Game.MaterialByUUID.Remove(material.UUID);
                        break;
                    }

                case "Model":
                    {
                        var mesh = FindLoadedAssets.FindMesh(name);
                        if (mesh == null || mesh == Game.MissingMesh) break;

                        if (mesh.RefCount > 0)
                        {
                            Logger.Instance.LogWarning($"UnloadAssetBundle '{bundle.Name}': model '{name}' still in use (RefCount={mesh.RefCount}), left loaded.");
                            break;
                        }

                        Game.Instance?.ReleaseMeshFromCache(mesh);
                        Game.Meshes.Remove(mesh);
                        mesh.Dispose();
                        break;
                    }

                case "Scene":
                    // Keep the registration: SceneManager stores the owning bundle with the
                    // scene entry and reloads it on demand if the scene is loaded again later.
                    if (SceneManager.IsLoaded(name))
                        Logger.Instance.LogWarning($"UnloadAssetBundle '{bundle.Name}': scene '{name}' is still loaded; unloaded its bundle anyway.");
                    break;

                case "Prefab":
                    SceneSerializer.UnregisterPrefab(name);
                    break;

                case "Component":
                case "RawShader":
                    // Nothing was loaded as an object for these, nothing to free.
                    break;
            }
        }
    }
}