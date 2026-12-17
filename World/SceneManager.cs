using System;
using System.Collections.Generic;
using Gears.Graphics;

namespace Gears.World
{
    public static class SceneManager
    {
        private sealed class SceneEntry
        {
            public Func<Scene> Factory { get; }
            public List<BundleRef> Bundles { get; } = new();

            public SceneEntry(Func<Scene> factory)
            {
                Factory = factory ?? throw new ArgumentNullException(nameof(factory));
            }
        }

        private readonly struct BundleRef
        {
            public string? Name { get; }
            public string? UUID { get; }

            public BundleRef(string? name, string? uuid)
            {
                Name = name;
                UUID = uuid;
            }
        }

        private static readonly Dictionary<string, SceneEntry> _registry = new();

        // Engine-wide, shared across every loaded scene - not owned by any
        // single Scene. Retained/released like any other Texture reference;
        // actually deleted at application shutdown (see Game.OnUnload), not
        // when an individual scene unloads.
        private static Texture? _skyBox;
        public static Texture? SkyBox
        {
            get => _skyBox;
            set
            {
                if (_skyBox == value) return;
                _skyBox?.Release();
                _skyBox = value;
                _skyBox?.Retain();
            }
        }
        private static readonly List<Scene> _loaded = new();

        public static Scene? ActiveScene { get; private set; }
        public static IReadOnlyList<Scene> LoadedScenes => _loaded.AsReadOnly();

        public static event Action<Scene>? SceneLoaded;
        public static event Action<Scene>? SceneUnloaded;
        public static event Action<Scene?, Scene?>? ActiveSceneChanged;

        public static void Register(string name, Func<Scene> factory) => Register(name, factory, null);

        /// <summary>
        /// Registers a scene together with the bundle that contains it. The bundle is
        /// reloaded on demand when the scene is loaded after having been unloaded.
        /// </summary>
        public static void Register(string name, Func<Scene> factory, AssetBundle? bundle)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("Scene name cannot be empty.", nameof(name));
            if (factory == null) throw new ArgumentNullException(nameof(factory));

            var entry = new SceneEntry(factory);
            if (bundle != null) entry.Bundles.Add(new BundleRef(bundle.Name, bundle.UUID));
            _registry[name] = entry;
        }

        public static void Unregister(string name) => _registry.Remove(name);

        public static bool IsRegistered(string name) => _registry.ContainsKey(name);

        /// <summary>
        /// Finds an already loaded asset bundle by UUID (preferred) or name.
        /// </summary>
        public static AssetBundle? FindLoadedBundle(string? name = null, string? uuid = null)
        {
            if (!string.IsNullOrEmpty(uuid))
            {
                foreach (var bundle in Game.Bundles)
                    if (string.Equals(bundle.UUID, uuid, StringComparison.OrdinalIgnoreCase))
                        return bundle;
            }

            if (!string.IsNullOrEmpty(name))
            {
                foreach (var bundle in Game.Bundles)
                    if (string.Equals(bundle.Name, name, StringComparison.OrdinalIgnoreCase))
                        return bundle;
            }

            return null;
        }

        /// <summary>
        /// Makes sure the bundle is loaded and records it as used by <paramref name="scene"/>.
        /// The bundle is unloaded again once no loaded scene uses it.
        /// </summary>
        public static AssetBundle? RequireBundle(Scene scene, string? name, string? uuid = null)
        {
            ArgumentNullException.ThrowIfNull(scene);

            AssetBundle? bundle = FindLoadedBundle(name, uuid);
            if (bundle == null)
            {
                if (string.IsNullOrEmpty(name))
                {
                    Logger.Instance.LogWarning($"Scene '{scene.Name}': cannot load asset bundle (no name given, UUID '{uuid}').");
                    return null;
                }

                bundle = AssetBundleLoader.LoadAssetBundle(name);

                if (!string.IsNullOrEmpty(uuid) &&
                    !string.Equals(bundle.UUID, uuid, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Instance.LogWarning($"Scene '{scene.Name}': asset bundle '{name}' has UUID '{bundle.UUID}', scene expects '{uuid}'.");
                }
            }

            scene.AddUsedBundle(bundle);
            return bundle;
        }

        private static void EnsureEntryBundles(SceneEntry entry)
        {
            foreach (var bundleRef in entry.Bundles)
            {
                if (FindLoadedBundle(bundleRef.Name, bundleRef.UUID) != null) continue;
                if (string.IsNullOrEmpty(bundleRef.Name)) continue;
                AssetBundleLoader.LoadAssetBundle(bundleRef.Name);
            }
        }

        /// <summary>
        /// Loads the scene registered under <paramref name="name"/> and makes it active.
        /// If <paramref name="additive"/> is false (default), every currently loaded scene is
        /// unloaded first — Unity's "Single" load mode. Pass true to keep existing scenes loaded
        /// alongside the new one.
        /// </summary>
        public static Scene LoadScene(string name, bool additive = false)
        {
            if (!_registry.TryGetValue(name, out var entry))
                throw new InvalidOperationException($"No scene registered under name '{name}'. Call SceneManager.Register first.");

            // The scene's owning bundle may have been unloaded with a previous scene.
            EnsureEntryBundles(entry);

            var outgoingBundles = new List<AssetBundle>();

            if (!additive)
            {
                foreach (var loaded in _loaded)
                    outgoingBundles.AddRange(loaded.UsedBundles);

                UnloadAll(releaseBundles: false);
            }

            try
            {
                Scene scene = entry.Factory();

                foreach (var bundleRef in entry.Bundles)
                {
                    var bundle = FindLoadedBundle(bundleRef.Name, bundleRef.UUID);
                    if (bundle != null) scene.AddUsedBundle(bundle);
                }

                scene.OnLoad();
                _loaded.Add(scene);
                SceneLoaded?.Invoke(scene);

                SetActiveScene(scene);

                return scene;
            }
            finally
            {
                // The old scenes are gone, but their bundles stay loaded until the next
                // scene has been built and registered its UsedBundles; bundles the next
                // scene also uses survive this sweep.
                ReleaseBundles(outgoingBundles);
            }
        }

        public static void UnloadScene(Scene scene) => UnloadScene(scene, releaseBundles: true);

        private static void UnloadScene(Scene scene, bool releaseBundles)
        {
            if (scene == null || !_loaded.Remove(scene)) return;

            scene.OnUnload();
            SceneUnloaded?.Invoke(scene);

            if (ActiveScene == scene)
                SetActiveScene(_loaded.Count > 0 ? _loaded[^1] : null);

            if (releaseBundles)
                ReleaseBundles(scene.UsedBundles);
        }

        public static void UnloadScene(string name)
        {
            Scene? scene = FindLoadedScene(name);
            if (scene != null) UnloadScene(scene);
        }

        public static void UnloadAll() => UnloadAll(releaseBundles: true);

        private static void UnloadAll(bool releaseBundles)
        {
            for (int i = _loaded.Count - 1; i >= 0; i--)
                UnloadScene(_loaded[i], releaseBundles);
        }

        private static bool IsBundleUsedByLoadedScene(AssetBundle bundle)
        {
            foreach (var scene in _loaded)
                if (scene.UsesBundle(bundle)) return true;
            return false;
        }

        private static void ReleaseBundles(IEnumerable<AssetBundle> bundles)
        {
            var seen = new HashSet<AssetBundle>();
            foreach (var bundle in bundles)
            {
                if (bundle == null || !seen.Add(bundle)) continue;
                if (IsBundleUsedByLoadedScene(bundle)) continue;
                AssetBundleLoader.UnloadAssetBundle(bundle);
            }
        }

        public static void SetActiveScene(Scene? scene)
        {
            if (scene != null && !_loaded.Contains(scene))
                throw new InvalidOperationException("Cannot activate a scene that isn't currently loaded.");

            if (ActiveScene == scene) return;

            Scene? previous = ActiveScene;
            ActiveScene = scene;
            ActiveSceneChanged?.Invoke(previous, scene);
        }

        public static Scene? FindLoadedScene(string name)
        {
            foreach (var s in _loaded)
                if (s.Name == name) return s;
            return null;
        }

        public static bool IsLoaded(string name) => FindLoadedScene(name) != null;

        public static void AttachSceneToGameobject(string scene, GameObject gameObject)
        {
            if (string.IsNullOrEmpty(scene))
                throw new ArgumentException("Scene name cannot be empty.", nameof(scene));
            ArgumentNullException.ThrowIfNull(gameObject);

            if (!_registry.TryGetValue(scene, out var entry))
                throw new InvalidOperationException($"No scene registered under name '{scene}'. Call SceneManager.Register first.");

            if (gameObject.IsDestroyed)
                throw new InvalidOperationException("Cannot attach a scene to a destroyed GameObject.");

            EnsureEntryBundles(entry);

            Scene source = entry.Factory();
            source.OnLoad();

            foreach (var root in source.TakeRootObjects())
            {
                SceneSerializer.RegenerateUUIDs(root);
                root.SetParent(gameObject);
            }

            source.OnUnload();
        }
    }
}
