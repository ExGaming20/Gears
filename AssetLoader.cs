using System.Globalization;
using System.Text.Json;
using System.Collections.Generic;
using Gears.Graphics;
using Gears.Utilities;
using OpenTK.Mathematics;
using System.IO;

namespace Gears
{
    public class AssetLoader
    {
        // rawShaders: when set (bundle loads), maps a raw shader asset name to the file it was loaded
        // from. A sub-shader name like "BaseVertex" is looked up there first, so a bundle can ship its
        // own raw shaders in any folder. A name that is not in the map is left alone and the engine's
        // normal lookup (its own Raw Shaders folder) applies.
        public static void LoadShader(string name, string path, int? explicitUUID = null,
            IReadOnlyDictionary<string, string>? rawShaders = null,
            ShaderUniformLayout? uniformLayout = null)
        {
            string? InBundle(string? subName)
            {
                if (string.IsNullOrEmpty(subName) || rawShaders == null) return subName;
                return rawShaders.TryGetValue(subName, out string? full) ? full : subName;
            }

            if (!Path.IsPathFullyQualified(path))
                path = AssetPaths.InAssets("Shaders", path + ".nlsf");

            if (!File.Exists(path))
            {
                Logger.Instance.LogError($"Shader file not found: {path}");
                ReturnShaderMissing(name, "Missing"); // self-adds

                return;
            }

            string json = File.ReadAllText(path);

            bool drawableShader = bool.Parse(JsonParser.FindData(json, "DrawableShader") ?? "true");

            using JsonDocument doc = JsonDocument.Parse(json);

            if (drawableShader)
            {
                string? vertexName = null;
                string? fragmentName = null;
                string? geometryName = null;
                string? vertexPath = null;
                string? fragmentPath = null;
                string? geometryPath = null;

                if (doc.RootElement.TryGetProperty("SubShaders", out JsonElement subShaders))
                {
                    foreach (JsonElement sub in subShaders.EnumerateArray())
                    {
                        if (sub.TryGetProperty("Vertex", out JsonElement v))
                        {
                            vertexName = v.GetString();
                            vertexPath = InBundle(vertexName);
                        }
                        if (sub.TryGetProperty("Fragment", out JsonElement f))
                        {
                            fragmentName = f.GetString();
                            fragmentPath = InBundle(fragmentName);
                        }
                        if (sub.TryGetProperty("Geometry", out JsonElement g))
                        {
                            geometryName = g.GetString();
                            geometryPath = InBundle(geometryName);
                        }
                    }
                }

                // A Shader asset normally carries the uniform list already merged by the bundle
                // maker. Loose .nlsf files and older bundles without that list can still use the
                // individual raw shader metadata that was loaded alongside them.
                uniformLayout ??= AssetBundleLoader.MergeRawShaderLayouts(vertexName, geometryName, fragmentName);

                Shader shader = new Shader(new ShaderProgram(vertexPath, fragmentPath, geometryPath, null, true, uniformLayout), name, explicitUUID);
                Game.Shaders.Add(shader);
                Game.ShaderByUUID[shader.UUID] = shader;
            }
            else
            {
                string? computeName = null;
                string? computePath = null;

                if (doc.RootElement.TryGetProperty("SubShaders", out JsonElement subShaders))
                {
                    foreach (JsonElement sub in subShaders.EnumerateArray())
                    {
                        if (sub.TryGetProperty("Compute", out JsonElement c))
                        {
                            computeName = c.GetString();
                            computePath = InBundle(computeName);
                        }
                    }
                }

                uniformLayout ??= AssetBundleLoader.MergeRawShaderLayouts(computeName);

                Shader shader = new Shader(new ShaderProgram(null, null, null, computePath, false, uniformLayout), name, explicitUUID);
                shader.ReloadShader();
                Game.Shaders.Add(shader);
                Game.ShaderByUUID[shader.UUID] = shader;
            }
        }

        public static void LoadTexture(string name, string path, int? explicitUUID = null)
        {
            if (!Path.IsPathFullyQualified(path))
                path = AssetPaths.InAssets("Textures", Path.GetFileName(path));

            Texture texture = new Texture(name, path, new TextureData[]
            {
                new TextureData { Type = TextureDataType.TextureWrap,     Value = TextureDataValue.Repeat             },
                new TextureData { Type = TextureDataType.Mipmap,          Value = TextureDataValue.Nearest            },
                new TextureData { Type = TextureDataType.TextureFilter,   Value = TextureDataValue.Nearest            },
                new TextureData { Type = TextureDataType.PixelFormat,     Value = TextureDataValue.Rgba               },
                new TextureData { Type = TextureDataType.TextureTarget,   Value = TextureDataValue.Texture2D          },
                new TextureData { Type = TextureDataType.ColorComponents, Value = TextureDataValue.Rgba               }
            }, explicitUUID: explicitUUID);

            Game.Textures.Add(texture);
            Game.TextureByUUID[texture.UUID] = texture;
        }

        public static void LoadMaterial(string name, string path, int? explicitUUID = null)
        {
            if (!Path.IsPathFullyQualified(path))
                path = AssetPaths.InAssets("Materials", path + ".nlmf");

            if (!File.Exists(path))
            {
                Logger.Instance.LogError($"Material file not found: {path}");
                ReturnMaterialMissing(name, "Missing"); // self-adds

                return;
            }

            string json = File.ReadAllText(path);

            string shaderName = JsonParser.FindData(json, "ShaderName") ?? "Standard";
            string seeThroughType = JsonParser.FindData(json, "SeeThroughType") ?? "Opaque";
            string cullMode = JsonParser.FindData(json, "CullMode") ?? "CCW";

            Vector4 baseColor;
            baseColor.X = float.Parse(JsonParser.FindData(json, "BaseColor.X") ?? "1", CultureInfo.InvariantCulture);
            baseColor.Y = float.Parse(JsonParser.FindData(json, "BaseColor.Y") ?? "1", CultureInfo.InvariantCulture);
            baseColor.Z = float.Parse(JsonParser.FindData(json, "BaseColor.Z") ?? "1", CultureInfo.InvariantCulture);
            baseColor.W = float.Parse(JsonParser.FindData(json, "BaseColor.W") ?? "1", CultureInfo.InvariantCulture);

            Vector4 emissionColor;
            emissionColor.X = float.Parse(JsonParser.FindData(json, "EmissionColor.X") ?? "0", CultureInfo.InvariantCulture);
            emissionColor.Y = float.Parse(JsonParser.FindData(json, "EmissionColor.Y") ?? "0", CultureInfo.InvariantCulture);
            emissionColor.Z = float.Parse(JsonParser.FindData(json, "EmissionColor.Z") ?? "0", CultureInfo.InvariantCulture);
            emissionColor.W = float.Parse(JsonParser.FindData(json, "EmissionColor.W") ?? "0", CultureInfo.InvariantCulture);

            float metallic = float.Parse(JsonParser.FindData(json, "Metallic") ?? "0", CultureInfo.InvariantCulture);
            float roughness = float.Parse(JsonParser.FindData(json, "Roughness") ?? "0", CultureInfo.InvariantCulture);

            bool receiveShadows = bool.Parse(JsonParser.FindData(json, "ReceiveShadows") ?? "true");
            bool castShadows = bool.Parse(JsonParser.FindData(json, "CastShadows") ?? "true");
            bool zWrite = bool.Parse(JsonParser.FindData(json, "ZWrite") ?? "true");

            List<Material._TextureData> textures = new();
            using JsonDocument doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("Textures", out JsonElement texArray))
            {
                foreach (JsonElement tex in texArray.EnumerateArray())
                {
                    string textureName = tex.GetProperty("TextureName").GetString() ?? "";
                    string semanticName = tex.TryGetProperty("SemanticName", out JsonElement sem) ? sem.GetString() ?? "" : "";
                    float scaleX = tex.GetProperty("TextureScale").GetProperty("X").GetSingle();
                    float scaleY = tex.GetProperty("TextureScale").GetProperty("Y").GetSingle();
                    float offsetX = tex.GetProperty("TextureOffset").GetProperty("X").GetSingle();
                    float offsetY = tex.GetProperty("TextureOffset").GetProperty("Y").GetSingle();

                    Texture? texture = Game.Textures.Find(t => t.Name == textureName);

                    if (texture != null)
                    {
                        TextureData[] extractedData = ExtractTextureData(tex);
                        // Per-material variant with its own wrap/filter settings, added as its own
                        // entry. Swapping it into the shared slot orphaned the original (GL handle
                        // never deleted) and repeated that leak on every later material load.
                        texture = new Texture($"{texture.Name}__{name}", texture.FilePath, extractedData);

                        Game.Textures.Add(texture);
                        Game.TextureByUUID[texture.UUID] = texture;
                    }

                    textures.Add(new Material._TextureData
                    {
                        TextureUUID = texture?.UUID ?? 0,
                        TextureName = textureName,
                        SemanticName = semanticName,
                        TextureScale = new Vector2(scaleX, scaleY),
                        TextureOffset = new Vector2(offsetX, offsetY)
                    });
                }
            }

            Material material = new Material(explicitUUID)
            {
                Name = name,
                ShaderName = shaderName,
                SeeThroughType = Enum.Parse<Material._RenderType>(seeThroughType),
                cullMode = Enum.Parse<Material._CullMode>(cullMode),
                BaseColor = baseColor,
                EmissionColor = emissionColor,
                Metallic = metallic,
                Roughness = roughness,
                ReceiveShadows = receiveShadows,
                CastShadows = castShadows,
                ZWrite = zWrite,
                Textures = textures.ToArray(),
                Properties = ParseProperties(doc.RootElement, name)
            };

            Shader? matchedShader = Game.Shaders.Find(s => s.Name == shaderName);

            if (matchedShader != null)
            {
                material.ShaderUUID = matchedShader.UUID;
            }
            else
            {
                Logger.Instance.LogError($"LoadMaterial: no shader named '{shaderName}' found for material '{name}'");
            }

            Game.Materials.Add(material);
            Game.MaterialByUUID[material.UUID] = material;
        }

        // ---- custom material properties (the "Properties" key of an .nlmf) ----
        // Each entry becomes one uniform value that DrawMesh uploads when the shader declares that name.
        // Value shapes written by the bundle maker: scalars as JSON numbers or bools, vectors as {X,Y,Z,W},
        // matrices as a flat array in OpenTK constructor order (row by row, m11 m12 ... ).
        private static Material._PropertyData[] ParseProperties(JsonElement root, string materialName)
        {
            if (!root.TryGetProperty("Properties", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<Material._PropertyData>();

            List<Material._PropertyData> list = new(arr.GetArrayLength());

            foreach (JsonElement p in arr.EnumerateArray())
            {
                string name = p.TryGetProperty("Name", out JsonElement n) ? n.GetString() ?? "" : "";
                string type = p.TryGetProperty("Type", out JsonElement t) ? t.GetString() ?? "" : "";
                object? value = p.TryGetProperty("Value", out JsonElement v) ? ParsePropertyValue(type, v) : null;

                if (name.Length == 0 || value == null)
                {
                    Logger.Instance.LogWarning($"Material '{materialName}': property '{name}' ({type}) skipped, unsupported type or bad value.");
                    continue;
                }

                list.Add(new Material._PropertyData { Name = name, GlslType = type, Value = value });
            }

            return list.ToArray();
        }

        private static float PropF(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement c) && c.ValueKind == JsonValueKind.Number ? c.GetSingle() : 0f;

        private static int PropI(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement c) && c.ValueKind == JsonValueKind.Number ? (int)Math.Round(c.GetDouble()) : 0;

        private static int PropU(JsonElement e, string key) => Math.Max(0, PropI(e, key));

        private static int PropB(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement c) && c.ValueKind == JsonValueKind.True ? 1 : 0;

        private static float[] PropMat(JsonElement v, int dim)
        {
            float[] m = new float[dim * dim];

            if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == m.Length)
            {
                int i = 0;
                foreach (JsonElement x in v.EnumerateArray())
                    m[i++] = x.ValueKind == JsonValueKind.Number ? x.GetSingle() : 0f;
            }
            else
            {
                for (int i = 0; i < dim; i++)
                    m[i * dim + i] = 1f;
            }

            return m;
        }

        private static object? ParsePropertyValue(string type, JsonElement v)
        {
            switch (type)
            {
                case "float":
                    return v.ValueKind == JsonValueKind.Number ? v.GetSingle() : 0f;
                case "double":
                    return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0.0;
                case "int":
                    return v.ValueKind == JsonValueKind.Number ? (int)Math.Round(v.GetDouble()) : v.ValueKind == JsonValueKind.True ? 1 : 0;
                case "uint":
                    return v.ValueKind == JsonValueKind.Number ? (uint)Math.Max(0.0, Math.Round(v.GetDouble())) : 0u;
                case "bool":
                    return v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetDouble() != 0.0);

                case "vec2": return new Vector2(PropF(v, "X"), PropF(v, "Y"));
                case "vec3": return new Vector3(PropF(v, "X"), PropF(v, "Y"), PropF(v, "Z"));
                case "vec4": return new Vector4(PropF(v, "X"), PropF(v, "Y"), PropF(v, "Z"), PropF(v, "W"));

                case "ivec2": return new Vector2i(PropI(v, "X"), PropI(v, "Y"));
                case "ivec3": return new Vector3i(PropI(v, "X"), PropI(v, "Y"), PropI(v, "Z"));
                case "ivec4": return new Vector4i(PropI(v, "X"), PropI(v, "Y"), PropI(v, "Z"), PropI(v, "W"));

                // uvec and bvec are kept as Vector2i/3i/4i and converted when uploaded (see ShaderProgram)
                case "uvec2": return new Vector2i(PropU(v, "X"), PropU(v, "Y"));
                case "uvec3": return new Vector3i(PropU(v, "X"), PropU(v, "Y"), PropU(v, "Z"));
                case "uvec4": return new Vector4i(PropU(v, "X"), PropU(v, "Y"), PropU(v, "Z"), PropU(v, "W"));

                case "bvec2": return new Vector2i(PropB(v, "X"), PropB(v, "Y"));
                case "bvec3": return new Vector3i(PropB(v, "X"), PropB(v, "Y"), PropB(v, "Z"));
                case "bvec4": return new Vector4i(PropB(v, "X"), PropB(v, "Y"), PropB(v, "Z"), PropB(v, "W"));

                case "mat2":
                    {
                        float[] m = PropMat(v, 2);
                        return new Matrix2(m[0], m[1], m[2], m[3]);
                    }
                case "mat3":
                    {
                        float[] m = PropMat(v, 3);
                        return new Matrix3(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]);
                    }
                case "mat4":
                    {
                        float[] m = PropMat(v, 4);
                        return new Matrix4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
                    }

                default:
                    return null;
            }
        }

        public static void LoadMesh(string name, string path, int? explicitUUID = null)
        {
            if (!Path.IsPathFullyQualified(path))
                path = AssetPaths.InAssets("Models", path + ".obj");

            if (!File.Exists(path))
            {
                Logger.Instance.LogError($"Mesh file not found: {path}");
                Game.Meshes.Add(ReturnMeshMissing(name, "Missing")); // fresh mesh with its own SubMesh data

                return;
            }

            Mesh mesh = OBJParser.Parse(name, path, explicitUUID);
            Game.Meshes.Add(mesh);
        }

        public static void LoadAllAssets()
        {
            LoadAll(AssetPaths.Assets);
        }

        private static void LoadAll(string basePath)
        {
            string shadersPath = Path.Combine(basePath, "Shaders");
            if (Directory.Exists(shadersPath))
            {
                foreach (string path in Directory.GetFiles(shadersPath, "*.nlsf"))
                {
                    string fullPath = Path.GetFullPath(path);
                    string name = Path.GetFileNameWithoutExtension(fullPath);
                    LoadShader(name, fullPath);
                }
            }

            string texturesPath = Path.Combine(basePath, "Textures");
            if (Directory.Exists(texturesPath))
            {
                foreach (string path in Directory.GetFiles(texturesPath, "*.png"))
                {
                    string fullPath = Path.GetFullPath(path);
                    string name = Path.GetFileNameWithoutExtension(fullPath);
                    LoadTexture(name, fullPath);
                }
            }

            string materialsPath = Path.Combine(basePath, "Materials");
            if (Directory.Exists(materialsPath))
            {
                foreach (string path in Directory.GetFiles(materialsPath, "*.nlmf"))
                {
                    string fullPath = Path.GetFullPath(path);
                    string name = Path.GetFileNameWithoutExtension(fullPath);
                    LoadMaterial(name, fullPath);
                }
            }

            string modelsPath = Path.Combine(basePath, "Models");
            if (Directory.Exists(modelsPath))
            {
                foreach (string path in Directory.GetFiles(modelsPath, "*.obj"))
                {
                    string fullPath = Path.GetFullPath(path);
                    string name = Path.GetFileNameWithoutExtension(fullPath);
                    LoadMesh(name, fullPath);
                }
            }
        }

        public static void UnloadAllAssets()
        {
            var deletedHandles = new HashSet<int>();
            foreach (var texture in Game.Textures)
            {
                if (deletedHandles.Add(texture.Handle))
                    texture.Delete();
            }
            Game.Textures.Clear();

            foreach (var shader in Game.Shaders)
                shader.DeleteShader();
            Game.Shaders.Clear();

            Game.Materials.Clear();
            Game.Meshes.Clear();
        }

        public static Shader ReturnShaderMissing(string name, string path)
        {
            if (!Path.IsPathFullyQualified(path))
                path = AssetPaths.InFallbackAssets("Default Fallback Assets", "Assets", "Shaders", path + ".nlsf");

            string json = File.ReadAllText(path);

            bool drawableShader = bool.Parse(JsonParser.FindData(json, "DrawableShader") ?? "true");

            using JsonDocument doc = JsonDocument.Parse(json);

            if (drawableShader)
            {
                string? vertexPath = null;
                string? fragmentPath = null;
                string? geometryPath = null;

                if (doc.RootElement.TryGetProperty("SubShaders", out JsonElement subShaders))
                {
                    foreach (JsonElement sub in subShaders.EnumerateArray())
                    {
                        if (sub.TryGetProperty("Vertex", out JsonElement v)) vertexPath = v.GetString();
                        if (sub.TryGetProperty("Fragment", out JsonElement f)) fragmentPath = f.GetString();
                        if (sub.TryGetProperty("Geometry", out JsonElement g)) geometryPath = g.GetString();
                    }
                }

                Shader shader = new Shader(new ShaderProgram(vertexPath, fragmentPath, geometryPath, null, true), name);

                Game.Shaders.Add(shader);
                Game.ShaderByUUID[shader.UUID] = shader;

                return shader;
            }

            return new Shader(new ShaderProgram(null, null, null, null), name);
        }

        public static Material ReturnMaterialMissing(string name, string path)
        {
            if (!Path.IsPathFullyQualified(path))
                path = Path.Combine(AssetPaths.Root, path + ".nlmf");

            string json = File.ReadAllText(path);

            string shaderName = JsonParser.FindData(json, "ShaderName") ?? "Standard";
            string seeThroughType = JsonParser.FindData(json, "SeeThroughType") ?? "Opaque";
            string cullMode = JsonParser.FindData(json, "CullMode") ?? "CCW";

            Vector4 baseColor;
            baseColor.X = float.Parse(JsonParser.FindData(json, "BaseColor.X") ?? "1", CultureInfo.InvariantCulture);
            baseColor.Y = float.Parse(JsonParser.FindData(json, "BaseColor.Y") ?? "1", CultureInfo.InvariantCulture);
            baseColor.Z = float.Parse(JsonParser.FindData(json, "BaseColor.Z") ?? "1", CultureInfo.InvariantCulture);
            baseColor.W = float.Parse(JsonParser.FindData(json, "BaseColor.W") ?? "1", CultureInfo.InvariantCulture);

            Vector4 emissionColor;
            emissionColor.X = float.Parse(JsonParser.FindData(json, "EmissionColor.X") ?? "0", CultureInfo.InvariantCulture);
            emissionColor.Y = float.Parse(JsonParser.FindData(json, "EmissionColor.Y") ?? "0", CultureInfo.InvariantCulture);
            emissionColor.Z = float.Parse(JsonParser.FindData(json, "EmissionColor.Z") ?? "0", CultureInfo.InvariantCulture);
            emissionColor.W = float.Parse(JsonParser.FindData(json, "EmissionColor.W") ?? "0", CultureInfo.InvariantCulture);

            float metallic = float.Parse(JsonParser.FindData(json, "Metallic") ?? "0", CultureInfo.InvariantCulture);
            float roughness = float.Parse(JsonParser.FindData(json, "Roughness") ?? "0", CultureInfo.InvariantCulture);

            bool receiveShadows = bool.Parse(JsonParser.FindData(json, "ReceiveShadows") ?? "true");
            bool castShadows = bool.Parse(JsonParser.FindData(json, "CastShadows") ?? "true");
            bool zWrite = bool.Parse(JsonParser.FindData(json, "ZWrite") ?? "true");

            List<Material._TextureData> textures = new();
            using JsonDocument doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("Textures", out JsonElement texArray))
            {
                foreach (JsonElement tex in texArray.EnumerateArray())
                {
                    string textureName = tex.GetProperty("TextureName").GetString() ?? "";
                    float scaleX = tex.GetProperty("TextureScale").GetProperty("X").GetSingle();
                    float scaleY = tex.GetProperty("TextureScale").GetProperty("Y").GetSingle();
                    float offsetX = tex.GetProperty("TextureOffset").GetProperty("X").GetSingle();
                    float offsetY = tex.GetProperty("TextureOffset").GetProperty("Y").GetSingle();

                    Texture? texture = Game.Textures.Find(t => t.Name == textureName);

                    textures.Add(new Material._TextureData
                    {
                        TextureUUID = texture?.UUID ?? 0,
                        TextureName = textureName,
                        TextureScale = new Vector2(scaleX, scaleY),
                        TextureOffset = new Vector2(offsetX, offsetY)
                    });
                }
            }

            Material material = new Material
            {
                Name = name,
                ShaderName = shaderName,
                SeeThroughType = Enum.Parse<Material._RenderType>(seeThroughType),
                cullMode = Enum.Parse<Material._CullMode>(cullMode),
                BaseColor = baseColor,
                EmissionColor = emissionColor,
                Metallic = metallic,
                Roughness = roughness,
                ReceiveShadows = receiveShadows,
                CastShadows = castShadows,
                ZWrite = zWrite,
                Textures = textures.ToArray()
            };

            Shader? matchedShader = Game.Shaders.Find(s => s.Name == shaderName);

            if (matchedShader == null)
            {
                matchedShader = Game.MissingShader;
                Logger.Instance.LogWarning($"ReturnMaterialMissing: shader '{shaderName}' not found, falling back to MissingShader.");
            }

            if (matchedShader != null)
            {
                material.ShaderUUID = matchedShader.UUID;
            }
            else
            {
                Logger.Instance.LogError($"ReturnMaterialMissing: no shader named '{shaderName}' and no MissingShader fallback for material '{name}'");
            }

            Game.Materials.Add(material);
            Game.MaterialByUUID[material.UUID] = material;

            return material;
        }

        public static Texture ReturnTextureMissing(string name, string path)
        {
            Texture texture = new Texture(name, path, new TextureData[]
            {
                new TextureData { Type = TextureDataType.TextureWrap,     Value = TextureDataValue.Repeat             },
                new TextureData { Type = TextureDataType.Mipmap,          Value = TextureDataValue.LinearMipmapLinear },
                new TextureData { Type = TextureDataType.TextureFilter,   Value = TextureDataValue.Linear             },
                new TextureData { Type = TextureDataType.PixelFormat,     Value = TextureDataValue.Rgba               },
                new TextureData { Type = TextureDataType.TextureTarget,   Value = TextureDataValue.Texture2D          },
                new TextureData { Type = TextureDataType.ColorComponents, Value = TextureDataValue.Rgba               }
            });

            Game.Textures.Add(texture);
            Game.TextureByUUID[texture.UUID] = texture;

            return texture;
        }

        public static Mesh ReturnMeshMissing(string name, string path)
        {
            if (!Path.IsPathFullyQualified(path))
                path = AssetPaths.InFallbackAssets("Default Fallback Assets", "Assets", "Models", path + ".obj");

            Mesh mesh = OBJParser.Parse(name, path);

            return mesh;
        }

        private static TextureData[] ExtractTextureData(JsonElement textureElement)
        {
            var textureDataList = new List<TextureData>();

            if (textureElement.TryGetProperty("TextureWrap", out JsonElement wrapElement))
                textureDataList.Add(new TextureData { Type = TextureDataType.TextureWrap, Value = Enum.Parse<TextureDataValue>(wrapElement.GetString() ?? "Repeat") });

            if (textureElement.TryGetProperty("TextureFilter", out JsonElement filterElement))
                textureDataList.Add(new TextureData { Type = TextureDataType.TextureFilter, Value = Enum.Parse<TextureDataValue>(filterElement.GetString() ?? "Linear") });

            if (textureElement.TryGetProperty("Mipmap", out JsonElement mipmapElement))
                textureDataList.Add(new TextureData { Type = TextureDataType.Mipmap, Value = Enum.Parse<TextureDataValue>(mipmapElement.GetString() ?? "LinearMipmapLinear") });

            if (textureElement.TryGetProperty("PixelFormat", out JsonElement pixelFormatElement))
                textureDataList.Add(new TextureData { Type = TextureDataType.PixelFormat, Value = Enum.Parse<TextureDataValue>(pixelFormatElement.GetString() ?? "Rgba") });

            if (textureElement.TryGetProperty("TextureTarget", out JsonElement targetElement))
                textureDataList.Add(new TextureData { Type = TextureDataType.TextureTarget, Value = Enum.Parse<TextureDataValue>(targetElement.GetString() ?? "Texture2D") });

            if (textureElement.TryGetProperty("ColorComponents", out JsonElement colorCompElement))
                textureDataList.Add(new TextureData { Type = TextureDataType.ColorComponents, Value = Enum.Parse<TextureDataValue>(colorCompElement.GetString() ?? "RedGreenBlueAlpha") });

            return textureDataList.ToArray();

        }
    }
}