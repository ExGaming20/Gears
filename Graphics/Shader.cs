using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;

namespace Gears.Graphics
{
    public class Shader
    {
        public ShaderProgram shader { get; set; }
        public string Name { get; set; }
        public int UUID { get; }

        // Incremented/decremented by Material.ShaderUUID's setter.
        public int RefCount { get; private set; }
        public void Retain() => RefCount++;
        public void Release() => RefCount = Math.Max(0, RefCount - 1);

        // O(1) uniform existence checks — replaces the old List<Uniform> AvailableUniforms
        public HashSet<string> UniformNameSet { get; private set; } = new();

        private static int _nextUUID = 0;

        public Shader(ShaderProgram Shader, string name, int? explicitUUID = null)
        {
            this.shader = Shader;
            this.Name = name;
            _nextUUID = explicitUUID ?? Guid.NewGuid().GetHashCode();
            UUID = _nextUUID;
            RefreshUniforms();
        }

        public void UseShader()
        {
            shader.UseProgram();
        }

        public void DeleteShader()
        {
            shader.DeleteProgram();
        }

        public void SetUniform(string uniformName, object value)
        {
            shader.SetUniform(uniformName, value);
        }

        public ShaderUniformLayout? UniformLayout => shader.UniformLayout;

        public bool HasUniform(string uniformName) => UniformNameSet.Contains(uniformName);

        /// <summary>Sets the uniform only when the shader actually exposes it.</summary>
        public bool SetUniformIfPresent(string uniformName, object value)
        {
            if (!UniformNameSet.Contains(uniformName))
                return false;

            shader.SetUniform(uniformName, value);
            return true;
        }

        public void ReloadShader()
        {
            shader.Reload();
            RefreshUniforms();
        }

        public void RefreshUniforms()
        {
            UniformNameSet.Clear();

            if (shader.ProgramID == 0)
            {
                Logger.Instance.LogError("Shader program is not valid. Cannot refresh uniforms.", nameof(RefreshUniforms));
                return;
            }

            // Precomputed metadata gives us the uniform interface without asking the driver to
            // enumerate it. Only names whose location actually resolved are treated as active.
            if (shader.UniformLayout is { Count: > 0 } layout)
            {
                bool anyActive = false;

                foreach (ShaderUniformInfo uniform in layout.Uniforms)
                {
                    if (!shader.IsUniformActive(uniform.Name))
                        continue;

                    UniformNameSet.Add(uniform.Name);
                    anyActive = true;
                }

                if (anyActive)
                    return;

                Logger.Instance.LogWarning(
                    $"Shader '{Name}': none of its {layout.Count} metadata uniforms are active; falling back to GL reflection.");
            }

            GL.GetProgram(shader.ProgramID, GetProgramParameterName.ActiveUniforms, out int uniformCount);

            for (int i = 0; i < uniformCount; i++)
            {
                GL.GetActiveUniform(shader.ProgramID, i, 256, out _, out _, out _, out string name);
                UniformNameSet.Add(name);
            }
        }
    }
}