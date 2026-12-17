using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTK.Mathematics;
using Gears.Graphics;
using Gears.World.Components;
using Gears.World.Components.AddonComponents;
using Gears.Utilities;

namespace Gears.World
{
    public static class SceneSerializer
    {
        public const int FormatVersion = 1;
        public const string TypeScene = "Scene";
        public const string TypePrefab = "Prefab";

        // Component scene data is read and written through reflection. NativeAOT trims
        // constructors, properties and fields that are only reached that way, so a
        // component type has to be registered with these members preserved.
        private const DynamicallyAccessedMemberTypes ComponentMemberTypes =
            DynamicallyAccessedMemberTypes.PublicParameterlessConstructor |
            DynamicallyAccessedMemberTypes.PublicProperties |
            DynamicallyAccessedMemberTypes.PublicFields;

        private sealed class ComponentRegistration
        {
            [DynamicallyAccessedMembers(ComponentMemberTypes)]
            public readonly Type Type;
            public readonly Func<BaseComponent> Create;

            public ComponentRegistration(
                [DynamicallyAccessedMembers(ComponentMemberTypes)] Type type,
                Func<BaseComponent> create)
            {
                Type = type;
                Create = create;
            }
        }

        private static readonly Dictionary<string, ComponentRegistration> _registrations = new();
        private static readonly Dictionary<string, Type> _componentTypes = new();

        static SceneSerializer()
        {
            RegisterComponent<Camera>();
            RegisterComponent<EProbe>();
            RegisterComponent<Light>();
            RegisterComponent<MeshFilter>();
            RegisterComponent<MeshRenderer>();
            RegisterComponent<BasicCameraFlyScript>();
            RegisterComponent<LookAtCamera>();
            RegisterComponent<Spin>();
        }

        /// <summary>
        /// Registers a component type for scene/prefab serialization. Built-in components
        /// are registered automatically; addon components call this before loading scenes.
        /// </summary>
        public static void RegisterComponent<[DynamicallyAccessedMembers(ComponentMemberTypes)] T>()
            where T : BaseComponent, new()
        {
            var type = typeof(T);
            _registrations[type.Name] = new ComponentRegistration(type, static () => new T());
            _componentTypes[type.Name] = type;
        }

        public static Dictionary<string, Type> ComponentTypes => _componentTypes;

        // -----------------------------------------------------------------
        // UUIDs
        // GameObject and Scene have no UUID member, so the serializer keeps
        // them in a weak table (the entry dies with the object). Move this
        // to a real property on GameObject when you want other systems to
        // use it.
        // -----------------------------------------------------------------

        private static readonly ConditionalWeakTable<object, string> _uuids = new();

        public static string GetUUID(object owner)
        {
            if (_uuids.TryGetValue(owner, out var id)) return id;
            id = Guid.NewGuid().ToString();
            _uuids.Add(owner, id);
            return id;
        }

        public static void SetUUID(object owner, string uuid) => _uuids.AddOrUpdate(owner, uuid);

        // Gives a loaded object tree new UUIDs. Use it after you copy a prefab
        // so two copies never share a UUID.
        public static void RegenerateUUIDs(GameObject go)
        {
            // Algorithm: depth-first traversal (pre-order)
            SetUUID(go, Guid.NewGuid().ToString());

            foreach (var child in go.Children)
                RegenerateUUIDs(child);
        }

        // -----------------------------------------------------------------
        // Load (parser)
        // -----------------------------------------------------------------

        // Loads a "Scene" or "Prefab" file as a Scene. freshUUIDs = true ignores
        // the UUIDs in the file and makes new ones.
        public static Scene Load(string json, string sceneName = "Scene", bool freshUUIDs = false)
        {
            var root = JsonNode.Parse(json)!.AsObject();
            CheckHeader(root, sceneName);

            string name = ReadString(root["Name"]) ?? sceneName;
            var scene = new Scene(name);
            SetUUID(scene, ReadUUID(root["UUID"], freshUUIDs));

            // Load the bundles the scene says it uses before building objects, so
            // asset references resolve while the components are constructed.
            LoadUsedBundles(scene, root);

            Camera? mainCamera = null;

            if (root["Objects"] is JsonArray objects)
            {
                for (int i = 0; i < objects.Count; i++)
                {
                    if (objects[i] is JsonObject node)
                    {
                        var go = BuildGameObject(node, freshUUIDs);
                        scene.MakeGameObject(go);
                        mainCamera ??= FindMainCamera(go);
                    }
                }
            }

            if (mainCamera != null)
                scene.SetMainCamera(mainCamera);

            return scene;
        }

        private static void LoadUsedBundles(Scene scene, JsonObject root)
        {
            if (root["UsedAssets"] is not JsonArray usedAssets) return;

            for (int i = 0; i < usedAssets.Count; i++)
            {
                if (usedAssets[i] is not JsonObject entry) continue;
                SceneManager.RequireBundle(scene, ReadString(entry["Name"]), ReadString(entry["UUID"]));
            }
        }

        private static Camera? FindMainCamera(GameObject go)
        {
            foreach (var camera in go.GetComponents<Camera>())
                if (camera.IsMain) return camera;

            foreach (var child in go.Children)
            {
                var found = FindMainCamera(child);
                if (found != null) return found;
            }

            return null;
        }

        // Prefab files that the bundle loader found, by asset name. The text stays in
        // memory and each InstantiatePrefab call reads it again.
        private static readonly Dictionary<string, string> _prefabs = new();

        public static void RegisterPrefab(string name, string json) => _prefabs[name] = json;

        public static void UnregisterPrefab(string name) => _prefabs.Remove(name);

        public static bool IsPrefabRegistered(string name) => _prefabs.ContainsKey(name);

        public static List<GameObject> InstantiatePrefab(string name, GameObject? parent = null, Scene? scene = null)
        {
            if (!_prefabs.TryGetValue(name, out var json))
            {
                Logger.Instance.LogWarning($"Prefab '{name}' is not registered. Load its asset bundle first.");
                return new List<GameObject>();
            }

            return Instantiate(json, parent, scene);
        }

        // Makes new objects from a "Prefab" (or "Scene") file. Every copy gets
        // new UUIDs. With a parent, the roots go under it. With a scene and no
        // parent, the roots go into the scene. Else the caller must place them.
        public static List<GameObject> Instantiate(string json, GameObject? parent = null, Scene? scene = null)
        {
            var root = JsonNode.Parse(json)!.AsObject();
            CheckHeader(root, "Prefab");

            var result = new List<GameObject>();

            if (root["Objects"] is JsonArray objects)
            {
                for (int i = 0; i < objects.Count; i++)
                {
                    if (objects[i] is not JsonObject node) continue;

                    var go = BuildGameObject(node, true);

                    if (parent != null) go.SetParent(parent);
                    else scene?.MakeGameObject(go);

                    result.Add(go);
                }
            }

            return result;
        }

        private static void CheckHeader(JsonObject root, string label)
        {
            int version = 1;
            if (root["FormatVersion"] is JsonValue v && v.TryGetValue<int>(out var n)) version = n;

            if (version > FormatVersion)
                Logger.Instance.LogWarning($"Scene load: '{label}' has format version {version}, this engine reads up to {FormatVersion}. Some data may be ignored.");
        }

        private static string ReadUUID(JsonNode? node, bool fresh)
        {
            if (!fresh && node is JsonValue val && val.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g))
                return g.ToString();

            return Guid.NewGuid().ToString();
        }

        private static GameObject BuildGameObject(JsonObject node, bool freshUUIDs)
        {
            // Algorithm: depth-first traversal (pre-order)
            var go = new GameObject(ReadString(node["Name"]) ?? "GameObject");
            SetUUID(go, ReadUUID(node["UUID"], freshUUIDs));

            go.Transform.LocalPosition = ReadVector3(node["Position"]);
            go.Transform.LocalEulerAngles = ReadVector3(node["Rotation"]);
            go.Transform.LocalScale = ReadVector3(node["Scale"], Vector3.One);

            if (node["Components"] is JsonArray components)
            {
                for (int i = 0; i < components.Count; i++)
                {
                    if (components[i] is JsonObject comp)
                        BuildComponent(go, comp);
                }
            }

            if (node["Children"] is JsonArray children)
            {
                for (int i = 0; i < children.Count; i++)
                {
                    if (children[i] is not JsonObject child) continue;

                    var childGo = BuildGameObject(child, freshUUIDs);
                    childGo.SetParent(go);
                }
            }

            return go;
        }

        private static void BuildComponent(GameObject go, JsonObject fields)
        {
            string? typeName = ReadString(fields["Type"]);

            if (typeName == null)
            {
                Logger.Instance.LogWarning($"Scene load: component without a Type on '{go.Name}', skipped.");
                return;
            }

            if (!_registrations.TryGetValue(typeName, out var registration))
            {
                Logger.Instance.LogWarning($"Scene load: unknown component type '{typeName}' on '{go.Name}', skipped.");
                return;
            }

            var component = registration.Create();

            // Fields are set before the component is attached, so Awake()/Start()
            // (fired inside GameObject.AddComponent) see real values, not defaults.
            // A missing field keeps the default from the component's constructor.
            foreach (var field in fields)
            {
                if (field.Key == "Type") continue;
                SetMember(component, registration.Type, field.Key, field.Value);
            }

            go.AddComponent(component);
        }

        private static void SetMember(
            BaseComponent component,
            [DynamicallyAccessedMembers(ComponentMemberTypes)] Type type,
            string memberName,
            JsonNode? valueNode)
        {
            if (valueNode == null) return;

            var prop = type.GetProperty(memberName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (prop != null && prop.CanWrite)
            {
                object? converted = ConvertValue(valueNode, prop.PropertyType);
                if (converted == null && IsNonNullableValueType(prop.PropertyType))
                    return; // conversion failed; warning already logged, keep the default
                prop.SetValue(component, converted);
                return;
            }

            var field = type.GetField(memberName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (field != null)
            {
                object? converted = ConvertValue(valueNode, field.FieldType);
                if (converted == null && IsNonNullableValueType(field.FieldType))
                    return; // conversion failed; warning already logged, keep the default
                field.SetValue(component, converted);
                return;
            }

            Logger.Instance.LogWarning($"Scene load: '{type.Name}' has no writable member '{memberName}', skipped.");
        }

        private static bool IsNonNullableValueType(Type type) =>
            type.IsValueType && Nullable.GetUnderlyingType(type) == null;

        private static object? ConvertValue(JsonNode node, Type targetType)
        {
            if (targetType == typeof(string)) return node.GetValue<string>();
            if (targetType == typeof(bool)) return node.GetValue<bool>();
            if (targetType == typeof(byte)) return (byte)ReadInt(node);
            if (targetType == typeof(sbyte)) return (sbyte)ReadInt(node);
            if (targetType == typeof(short)) return (short)ReadInt(node);
            if (targetType == typeof(ushort)) return (ushort)ReadInt(node);
            if (targetType == typeof(int)) return ReadInt(node);
            if (targetType == typeof(uint)) return (uint)ReadInt(node);
            if (targetType == typeof(long)) return (long)ReadInt(node);
            if (targetType == typeof(ulong)) return (ulong)ReadInt(node);
            if (targetType == typeof(float)) return ReadFloat(node);
            if (targetType == typeof(double)) return (double)ReadFloat(node);
            if (targetType.IsEnum) return Enum.ToObject(targetType, ReadInt(node));

            if (targetType == typeof(Vector2) && node is JsonArray v2 && v2.Count >= 2)
                return new Vector2(ReadFloat(v2[0]), ReadFloat(v2[1]));

            if (targetType == typeof(Vector3) && node is JsonArray v3 && v3.Count >= 3)
                return new Vector3(ReadFloat(v3[0]), ReadFloat(v3[1]), ReadFloat(v3[2]));

            if (targetType == typeof(Vector4) && node is JsonArray v4 && v4.Count >= 4)
                return new Vector4(ReadFloat(v4[0]), ReadFloat(v4[1]), ReadFloat(v4[2]), ReadFloat(v4[3]));

            if (targetType == typeof(Vector2i) && node is JsonArray v2i && v2i.Count >= 2)
                return new Vector2i(ReadInt(v2i[0]), ReadInt(v2i[1]));

            if (targetType == typeof(Color4) && node is JsonArray col && col.Count >= 3)
                return new Color4(ReadFloat(col[0]), ReadFloat(col[1]), ReadFloat(col[2]), col.Count >= 4 ? ReadFloat(col[3]) : 1f);

            // Asset references are a UUID string. A string that is not a GUID is
            // treated as an asset name (the save code writes a name when it cannot
            // find the UUID). The engine UUID is Guid.GetHashCode(), same as the
            // bundle loader. The "" name stops a null name from matching a null name.
            if (targetType == typeof(Mesh))
            {
                string s = node.GetValue<string>();
                Mesh? m = Guid.TryParse(s, out Guid g) ? FindLoadedAssets.FindMesh("", g.GetHashCode()) : FindLoadedAssets.FindMesh(s);
                if (m == null) Logger.Instance.LogWarning($"Scene load: mesh '{s}' is not loaded, left empty.");
                return m;
            }

            if (targetType == typeof(Texture))
            {
                string s = node.GetValue<string>();
                Texture? t = Guid.TryParse(s, out Guid g) ? FindLoadedAssets.FindTexture("", g.GetHashCode()) : FindLoadedAssets.FindTexture(s);
                if (t == null) Logger.Instance.LogWarning($"Scene load: texture '{s}' is not loaded, left empty.");
                return t;
            }

            if (targetType == typeof(Material))
            {
                string s = node.GetValue<string>();
                Material? mat = Guid.TryParse(s, out Guid g) ? FindLoadedAssets.FindMaterial("", g.GetHashCode()) : FindLoadedAssets.FindMaterial(s);
                if (mat == null) Logger.Instance.LogWarning($"Scene load: material '{s}' is not loaded, left empty.");
                return mat;
            }

            Logger.Instance.LogWarning($"Scene load: no converter for type '{targetType.Name}', skipped.");
            return null;
        }

        private static string? ReadString(JsonNode? node)
        {
            return node is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;
        }

        private static Vector3 ReadVector3(JsonNode? node, Vector3 fallback = default)
        {
            if (node is not JsonArray arr || arr.Count < 3) return fallback;
            return new Vector3(ReadFloat(arr[0]), ReadFloat(arr[1]), ReadFloat(arr[2]));
        }

        private static float ReadFloat(JsonNode? node)
        {
            if (node is not JsonValue val) return 0f;
            if (val.TryGetValue<float>(out var f)) return f;
            if (val.TryGetValue<string>(out var s) && float.TryParse(s, out var parsed)) return parsed;
            return 0f;
        }

        private static int ReadInt(JsonNode? node)
        {
            if (node is not JsonValue val) return 0;
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
            return 0;
        }

        // -----------------------------------------------------------------
        // Save (constructor)
        // -----------------------------------------------------------------

        private sealed class SaveContext
        {
            // One default instance per component type, to skip values that equal the default.
            public readonly Dictionary<Type, object?> Defaults = new();

            // Bundles that the saved asset references came from.
            public readonly List<AssetBundle> Bundles = new();
        }

        private static readonly JsonSerializerOptions LeafOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static string Save(Scene scene)
        {
            var ctx = new SaveContext();
            foreach (var bundle in scene.UsedBundles)
                if (!ctx.Bundles.Contains(bundle)) ctx.Bundles.Add(bundle);

            var objects = new JsonArray();

            foreach (var go in scene.RootObjects)
                objects.Add(WriteGameObject(go, ctx));

            return Finish(TypeScene, scene.Name, GetUUID(scene), objects, ctx);
        }

        // Saves one object tree as a prefab file. Pass the old prefabUUID to keep
        // the same prefab identity when you save again.
        public static string SavePrefab(GameObject root, string? prefabUUID = null)
        {
            var ctx = new SaveContext();
            var objects = new JsonArray();
            objects.Add(WriteGameObject(root, ctx));

            return Finish(TypePrefab, root.Name, prefabUUID ?? Guid.NewGuid().ToString(), objects, ctx);
        }

        private static string Finish(string type, string name, string uuid, JsonArray objects, SaveContext ctx)
        {
            var file = new JsonObject
            {
                ["FormatVersion"] = FormatVersion,
                ["Type"] = type,
                ["Name"] = name,
                ["UUID"] = uuid
            };

            if (ctx.Bundles.Count > 0)
            {
                var used = new JsonArray();
                foreach (var b in ctx.Bundles)
                    used.Add(new JsonObject { ["UUID"] = b.UUID, ["Name"] = b.Name });
                file["UsedAssets"] = used;
            }

            file["Objects"] = objects;

            var sb = new StringBuilder(4096);
            Format(file, sb, 0);
            sb.Append('\n');
            return sb.ToString();
        }

        private static JsonObject WriteGameObject(GameObject go, SaveContext ctx)
        {
            // Algorithm: depth-first traversal (pre-order)
            var o = new JsonObject
            {
                ["UUID"] = GetUUID(go),
                ["Name"] = go.Name
            };

            Vector3 pos = go.Transform.LocalPosition;
            if (pos != Vector3.Zero) o["Position"] = WriteVector3(pos);

            Vector3 rot = QuaternionToEulerDegrees(go.Transform.LocalRotation);
            if (MathF.Abs(rot.X) > 1e-4f || MathF.Abs(rot.Y) > 1e-4f || MathF.Abs(rot.Z) > 1e-4f)
                o["Rotation"] = WriteVector3(rot);

            Vector3 scl = go.Transform.LocalScale;
            if (scl != Vector3.One) o["Scale"] = WriteVector3(scl);

            var components = new JsonArray();
            foreach (var component in go.GetComponents<BaseComponent>())
            {
                if (component is Transform) continue;
                components.Add(WriteComponent(component, ctx));
            }
            if (components.Count > 0) o["Components"] = components;

            var children = new JsonArray();
            foreach (var child in go.Children)
                children.Add(WriteGameObject(child, ctx));
            if (children.Count > 0) o["Children"] = children;

            return o;
        }

        private static JsonArray WriteVector3(Vector3 v) => new JsonArray(v.X, v.Y, v.Z);

        private static Vector3 QuaternionToEulerDegrees(Quaternion q)
        {
            Vector3 rad = q.ToEulerAngles();
            return new Vector3(
                MathHelper.RadiansToDegrees(rad.X),
                MathHelper.RadiansToDegrees(rad.Y),
                MathHelper.RadiansToDegrees(rad.Z));
        }

        private static object? GetDefault(ComponentRegistration registration, SaveContext ctx)
        {
            if (ctx.Defaults.TryGetValue(registration.Type, out var d)) return d;

            d = registration.Create();
            ctx.Defaults[registration.Type] = d;
            return d;
        }

        private static JsonObject WriteComponent(BaseComponent component, SaveContext ctx)
        {
            var runtimeType = component.GetType();
            var obj = new JsonObject { ["Type"] = runtimeType.Name };

            if (!_registrations.TryGetValue(runtimeType.Name, out var registration))
            {
                Logger.Instance.LogWarning($"Scene save: component type '{runtimeType.Name}' is not registered, members skipped.");
                return obj;
            }

            var type = registration.Type;
            object? def = GetDefault(registration, ctx);

            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length != 0) continue;

                object? value = prop.GetValue(component);
                if (def != null && Equals(value, prop.GetValue(def))) continue;

                WriteMember(obj, prop.Name, value, prop.PropertyType, ctx);
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                object? value = field.GetValue(component);
                if (def != null && Equals(value, field.GetValue(def))) continue;

                WriteMember(obj, field.Name, value, field.FieldType, ctx);
            }

            return obj;
        }

        private static void WriteMember(JsonObject obj, string name, object? value, Type type, SaveContext ctx)
        {
            if (value == null)
            {
                obj[name] = null;
                return;
            }

            JsonNode? node = WriteValue(value, type, ctx);
            if (node != null) obj[name] = node;
        }

        private static JsonNode? WriteValue(object value, Type type, SaveContext ctx)
        {
            if (type == typeof(string)) return JsonValue.Create((string)value);
            if (type == typeof(bool)) return JsonValue.Create((bool)value);
            if (type == typeof(byte)) return JsonValue.Create((byte)value);
            if (type == typeof(sbyte)) return JsonValue.Create((sbyte)value);
            if (type == typeof(short)) return JsonValue.Create((short)value);
            if (type == typeof(ushort)) return JsonValue.Create((ushort)value);
            if (type == typeof(int)) return JsonValue.Create((int)value);
            if (type == typeof(uint)) return JsonValue.Create((uint)value);
            if (type == typeof(long)) return JsonValue.Create((long)value);
            if (type == typeof(ulong)) return JsonValue.Create((ulong)value);
            if (type == typeof(float)) return JsonValue.Create((float)value);
            if (type == typeof(double)) return JsonValue.Create((double)value);
            if (type.IsEnum) return JsonValue.Create((int)value);

            if (type == typeof(Vector2)) { var v = (Vector2)value; return new JsonArray(v.X, v.Y); }
            if (type == typeof(Vector3)) { var v = (Vector3)value; return new JsonArray(v.X, v.Y, v.Z); }
            if (type == typeof(Vector4)) { var v = (Vector4)value; return new JsonArray(v.X, v.Y, v.Z, v.W); }
            if (type == typeof(Vector2i)) { var v = (Vector2i)value; return new JsonArray(v.X, v.Y); }
            if (type == typeof(Color4)) { var c = (Color4)value; return new JsonArray(c.R, c.G, c.B, c.A); }

            if (type == typeof(Mesh)) { var a = (Mesh)value; return WriteAssetRef(a.UUID, a.Name, ctx); }
            if (type == typeof(Texture)) { var a = (Texture)value; return WriteAssetRef(a.UUID, a.Name, ctx); }
            if (type == typeof(Material)) { var a = (Material)value; return WriteAssetRef(a.UUID, a.Name, ctx); }

            Logger.Instance.LogWarning($"Scene save: no writer for type '{type.Name}', field dropped.");
            return null;
        }

        // The engine keeps only the int UUID (Guid.GetHashCode()). Search the loaded
        // bundles for the GUID that gives this int. If none gives it (for example
        // an asset made by code), write the name. The loader accepts both.
        private static JsonNode WriteAssetRef(int uuid, string name, SaveContext ctx)
        {
            foreach (var bundle in Game.Bundles)
            {
                for (int i = 0; i < bundle.AssetUUIDs.Count; i++)
                {
                    if (!Guid.TryParse(bundle.AssetUUIDs[i], out Guid g) || g.GetHashCode() != uuid) continue;

                    if (!ctx.Bundles.Contains(bundle)) ctx.Bundles.Add(bundle);
                    return JsonValue.Create(g.ToString())!;
                }
            }

            Logger.Instance.LogWarning($"Scene save: asset '{name}' is in no loaded bundle, saved by name.");
            return JsonValue.Create(name)!;
        }

        // Writes indented JSON. An array that holds only plain values stays on one line.
        private static void Format(JsonNode? node, StringBuilder sb, int depth)
        {
            if (node is JsonObject obj)
            {
                if (obj.Count == 0) { sb.Append("{}"); return; }

                sb.Append("{\n");
                int i = 0;

                foreach (var kv in obj)
                {
                    sb.Append(' ', (depth + 1) * 2).Append('"').Append(kv.Key).Append("\": ");
                    Format(kv.Value, sb, depth + 1);
                    if (++i < obj.Count) sb.Append(',');
                    sb.Append('\n');
                }

                sb.Append(' ', depth * 2).Append('}');
            }
            else if (node is JsonArray arr)
            {
                if (arr.Count == 0) { sb.Append("[]"); return; }

                bool flat = true;
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonObject || arr[i] is JsonArray) { flat = false; break; }
                }

                if (flat)
                {
                    sb.Append('[');
                    for (int i = 0; i < arr.Count; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append(arr[i] == null ? "null" : arr[i]!.ToJsonString(LeafOptions));
                    }
                    sb.Append(']');
                }
                else
                {
                    sb.Append("[\n");
                    for (int i = 0; i < arr.Count; i++)
                    {
                        sb.Append(' ', (depth + 1) * 2);
                        Format(arr[i], sb, depth + 1);
                        if (i < arr.Count - 1) sb.Append(',');
                        sb.Append('\n');
                    }
                    sb.Append(' ', depth * 2).Append(']');
                }
            }
            else
            {
                sb.Append(node == null ? "null" : node.ToJsonString(LeafOptions));
            }
        }
    }
}