using System;
using System.Collections.Generic;

namespace Gears.Graphics
{
    /// <summary>GLSL uniform type, reduced to the categories the engine can upload.</summary>
    public enum ShaderUniformType
    {
        Unknown,
        Float,
        Double,
        Int,
        UInt,
        Bool,
        Vec2,
        Vec3,
        Vec4,
        IntVec2,
        IntVec3,
        IntVec4,
        UIntVec2,
        UIntVec3,
        UIntVec4,
        BoolVec2,
        BoolVec3,
        BoolVec4,
        Mat2,
        Mat3,
        Mat4,
        Sampler,
        Image,
        AtomicUInt
    }

    /// <summary>
    /// One uniform declared by a shader stage, as precomputed by the bundle maker.
    /// DeclaredLocation/DeclaredBinding are explicit layout() values only (-1 means "ask GL once").
    /// </summary>
    public sealed class ShaderUniformInfo
    {
        public string Name { get; }
        public string GlslType { get; }
        public ShaderUniformType Type { get; }
        public int DeclaredLocation { get; }
        public int DeclaredBinding { get; }
        public bool IsArray { get; }

        public ShaderUniformInfo(string name, string glslType, int declaredLocation = -1, int declaredBinding = -1)
        {
            Name = name;
            GlslType = glslType ?? string.Empty;
            Type = MapType(GlslType, out bool isArray);
            IsArray = isArray;
            DeclaredLocation = declaredLocation;
            DeclaredBinding = declaredBinding;
        }

        private static ShaderUniformType MapType(string glslType, out bool isArray)
        {
            isArray = false;

            if (string.IsNullOrEmpty(glslType))
                return ShaderUniformType.Unknown;

            string type = glslType.Trim();

            // Numeric arrays are expanded into one entry per leaf by the bundle maker. Arrays whose
            // size is not a literal remain as one entry with a "[]" suffix.
            int bracket = type.IndexOf('[');
            if (bracket >= 0)
            {
                isArray = true;
                type = type.Substring(0, bracket);
            }

            type = type.Replace(" ", string.Empty);

            // Every sampler/image type uploads as a texture unit (int).
            if (type.StartsWith("sampler", StringComparison.Ordinal))
                return ShaderUniformType.Sampler;
            if (type.StartsWith("texture", StringComparison.Ordinal) ||
                type.StartsWith("image", StringComparison.Ordinal))
                return ShaderUniformType.Image;

            return type switch
            {
                "float" => ShaderUniformType.Float,
                "double" => ShaderUniformType.Double,
                "int" => ShaderUniformType.Int,
                "uint" => ShaderUniformType.UInt,
                "bool" => ShaderUniformType.Bool,
                "vec2" => ShaderUniformType.Vec2,
                "vec3" => ShaderUniformType.Vec3,
                "vec4" => ShaderUniformType.Vec4,
                "ivec2" => ShaderUniformType.IntVec2,
                "ivec3" => ShaderUniformType.IntVec3,
                "ivec4" => ShaderUniformType.IntVec4,
                "uvec2" => ShaderUniformType.UIntVec2,
                "uvec3" => ShaderUniformType.UIntVec3,
                "uvec4" => ShaderUniformType.UIntVec4,
                "bvec2" => ShaderUniformType.BoolVec2,
                "bvec3" => ShaderUniformType.BoolVec3,
                "bvec4" => ShaderUniformType.BoolVec4,
                "mat2" => ShaderUniformType.Mat2,
                "mat3" => ShaderUniformType.Mat3,
                "mat4" => ShaderUniformType.Mat4,
                "atomic_uint" => ShaderUniformType.AtomicUInt,
                _ => ShaderUniformType.Unknown
            };
        }
    }

    /// <summary>
    /// Immutable name -> uniform descriptor map for one shader program. Shared by the shader asset
    /// loader (already merged by the bundle maker), or built by merging raw shader stage metadata.
    /// </summary>
    public sealed class ShaderUniformLayout
    {
        private readonly Dictionary<string, ShaderUniformInfo> _byName;

        public IReadOnlyList<ShaderUniformInfo> Uniforms { get; }
        public int Count => Uniforms.Count;

        public ShaderUniformLayout(IEnumerable<ShaderUniformInfo> uniforms)
        {
            var list = new List<ShaderUniformInfo>();
            var byName = new Dictionary<string, ShaderUniformInfo>(StringComparer.Ordinal);

            foreach (ShaderUniformInfo uniform in uniforms)
            {
                if (uniform == null || string.IsNullOrEmpty(uniform.Name))
                    continue;

                if (byName.TryGetValue(uniform.Name, out ShaderUniformInfo? existing))
                {
                    // First declared type wins (matching the bundle maker). Fill in explicit
                    // location/binding values contributed by a later stage if the first had none.
                    int location = existing.DeclaredLocation >= 0 ? existing.DeclaredLocation : uniform.DeclaredLocation;
                    int binding = existing.DeclaredBinding >= 0 ? existing.DeclaredBinding : uniform.DeclaredBinding;

                    if (location != existing.DeclaredLocation || binding != existing.DeclaredBinding)
                    {
                        var merged = new ShaderUniformInfo(existing.Name, existing.GlslType, location, binding);
                        int index = list.IndexOf(existing);
                        if (index >= 0)
                            list[index] = merged;
                        byName[existing.Name] = merged;
                    }

                    continue;
                }

                list.Add(uniform);
                byName[uniform.Name] = uniform;
            }

            Uniforms = list;
            _byName = byName;
        }

        public bool Contains(string uniformName)
        {
            return !string.IsNullOrEmpty(uniformName) && _byName.ContainsKey(uniformName);
        }

        public bool TryGet(string uniformName, out ShaderUniformInfo uniform)
        {
            return _byName.TryGetValue(uniformName, out uniform!);
        }

        /// <summary>Merges stage layouts in the given order (vertex, geometry, fragment, compute).</summary>
        public static ShaderUniformLayout? Merge(params ShaderUniformLayout?[] layouts)
        {
            List<ShaderUniformInfo>? combined = null;

            foreach (ShaderUniformLayout? layout in layouts)
            {
                if (layout == null || layout.Count == 0)
                    continue;

                combined ??= new List<ShaderUniformInfo>();
                combined.AddRange(layout.Uniforms);
            }

            return combined == null ? null : new ShaderUniformLayout(combined);
        }
    }
}
