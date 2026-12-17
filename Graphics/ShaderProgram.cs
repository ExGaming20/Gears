using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Gears.Utilities;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace Gears.Graphics
{
    public class ShaderProgram
    {
        private int _programID;                                      // Made mutable for reloading
        private readonly Dictionary<string, int> _uniformLocationCache = new();
        private readonly HashSet<string> _warnedUniforms = new();
        private ShaderUniformLayout? _uniformLayout;

        // Only ShaderProgram calls GL.UseProgram, so this cache is safe and removes the redundant
        // program bind that used to happen for every single uniform upload.
        private static int _currentProgram;

        // Stored original constructor arguments for reloading
        private readonly string? _originalVertexPath;
        private readonly string? _originalFragmentPath;
        private readonly string? _originalGeometryPath;
        private readonly string? _originalComputePath;
        private readonly bool? _missingFallback;

        // Public property to keep backward compatibility (if any external code accesses ProgramID)
        public int ProgramID => _programID;

        public ShaderProgram(string? vertexPath = null, string? fragmentPath = null,
                             string? geometryPath = null, string? computePath = null,
                             bool? missing = false, ShaderUniformLayout? uniformLayout = null)
        {
            // Store original paths for later reloading
            _originalVertexPath = vertexPath;
            _originalFragmentPath = fragmentPath;
            _originalGeometryPath = geometryPath;
            _originalComputePath = computePath;
            _missingFallback = missing;

            // Prefer the Shader asset's precomputed list; otherwise merge the raw stage metadata
            // (engine-internal shaders and loose .nlsf files use this path).
            _uniformLayout = uniformLayout ??
                Gears.AssetBundleLoader.MergeRawShaderLayouts(vertexPath, geometryPath, fragmentPath, computePath);

            // Load and compile the shader program
            var (vertexSource, fragmentSource, geometrySource, computeSource) =
                LoadShaderSources(vertexPath, fragmentPath, geometryPath, computePath, missing);

            _programID = CreateAndLinkProgram(vertexSource, fragmentSource, geometrySource, computeSource);
            ResolveUniformLocations();
        }

        // Public Reload method
        public void Reload()
        {
            // Reload sources using the stored original paths
            var (vertexSource, fragmentSource, geometrySource, computeSource) =
                LoadShaderSources(_originalVertexPath, _originalFragmentPath,
                                  _originalGeometryPath, _originalComputePath,
                                  _missingFallback);

            int newProgramID = CreateAndLinkProgram(vertexSource, fragmentSource, geometrySource, computeSource);

            if (newProgramID != 0)
            {
                // Success: replace old program with new one
                if (_currentProgram == _programID)
                    _currentProgram = 0;

                GL.DeleteProgram(_programID);
                _programID = newProgramID;

                // Clear caches because uniform locations have changed, then re-resolve them
                // against the freshly linked program.
                _warnedUniforms.Clear();
                ResolveUniformLocations();
            }
            else
            {
                Logger.Instance.LogError("Reload failed – old shader program kept.");
            }
        }

        // Core program creation (shared by constructor and Reload)
        private int CreateAndLinkProgram(string? vertexSource, string? fragmentSource,
                                         string? geometrySource, string? computeSource)
        {
            int vertexShaderID = 0, fragmentShaderID = 0, geometryShaderID = 0, computeShaderID = 0;

            if (vertexSource != null)
                vertexShaderID = CompileShader(ShaderType.VertexShader, vertexSource);
            if (fragmentSource != null)
                fragmentShaderID = CompileShader(ShaderType.FragmentShader, fragmentSource);
            if (geometrySource != null)
                geometryShaderID = CompileShader(ShaderType.GeometryShader, geometrySource);
            if (computeSource != null)
                computeShaderID = CompileShader(ShaderType.ComputeShader, computeSource);

            // A requested stage that failed to compile returns 0. Build the program only if every
            // requested stage compiled; otherwise delete the survivors and bail so we never link or
            // hand back an invalid program.
            if ((vertexSource != null && vertexShaderID == 0) ||
                (fragmentSource != null && fragmentShaderID == 0) ||
                (geometrySource != null && geometryShaderID == 0) ||
                (computeSource != null && computeShaderID == 0))
            {
                Logger.Instance.LogError($"Shader compilation failed - cannot create program. Vertex: {(vertexShaderID == 0 && vertexSource != null ? "FAILED" : "OK")}, Fragment: {(fragmentShaderID == 0 && fragmentSource != null ? "FAILED" : "OK")}, Geometry: {(geometryShaderID == 0 && geometrySource != null ? "FAILED" : "OK")}, Compute: {(computeShaderID == 0 && computeSource != null ? "FAILED" : "OK")}");
                if (vertexShaderID != 0) GL.DeleteShader(vertexShaderID);
                if (fragmentShaderID != 0) GL.DeleteShader(fragmentShaderID);
                if (geometryShaderID != 0) GL.DeleteShader(geometryShaderID);
                if (computeShaderID != 0) GL.DeleteShader(computeShaderID);
                return 0;
            }

            int program = GL.CreateProgram();

            if (vertexShaderID != 0) GL.AttachShader(program, vertexShaderID);
            if (fragmentShaderID != 0) GL.AttachShader(program, fragmentShaderID);
            if (geometryShaderID != 0) GL.AttachShader(program, geometryShaderID);
            if (computeShaderID != 0) GL.AttachShader(program, computeShaderID);

            GL.LinkProgram(program);
            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linkStatus);

            if (linkStatus == 0)
            {
                string log = GL.GetProgramInfoLog(program);
                Logger.Instance.LogError($"Program linking failed: {(string.IsNullOrEmpty(log) ? "Unknown reason - check shader compilation errors above" : log)}");
                GL.DeleteProgram(program);
                program = 0;
            }

            // Cleanup shader objects
            if (vertexShaderID != 0) { GL.DetachShader(program, vertexShaderID); GL.DeleteShader(vertexShaderID); }
            if (fragmentShaderID != 0) { GL.DetachShader(program, fragmentShaderID); GL.DeleteShader(fragmentShaderID); }
            if (geometryShaderID != 0) { GL.DetachShader(program, geometryShaderID); GL.DeleteShader(geometryShaderID); }
            if (computeShaderID != 0) { GL.DetachShader(program, computeShaderID); GL.DeleteShader(computeShaderID); }

            return program;
        }

        private (string? vertex, string? fragment, string? geometry, string? compute)
            LoadShaderSources(string? vertexPath, string? fragmentPath,
                              string? geometryPath, string? computePath,
                              bool? missingFallback)
        {
            // Resolve physical file paths
            string? resolvedVert = ResolveShaderPath(vertexPath, missingFallback);
            string? resolvedFrag = ResolveShaderPath(fragmentPath, missingFallback);
            string? resolvedGeom = ResolveShaderPath(geometryPath, missingFallback);
            string? resolvedComp = ResolveShaderPath(computePath, missingFallback);

            string? vertexSource = null, fragmentSource = null, geometrySource = null, computeSource = null;

            if (resolvedVert != null && File.Exists(resolvedVert))
            {
                string full = File.ReadAllText(resolvedVert);
                vertexSource = FilterToAscii(ExtractShaderSection(full, ShaderType.VertexShader), Path.GetFileName(resolvedVert));
            }
            if (resolvedFrag != null && File.Exists(resolvedFrag))
            {
                string full = File.ReadAllText(resolvedFrag);
                fragmentSource = FilterToAscii(ExtractShaderSection(full, ShaderType.FragmentShader), Path.GetFileName(resolvedFrag));
            }
            if (resolvedGeom != null && File.Exists(resolvedGeom))
            {
                string full = File.ReadAllText(resolvedGeom);
                geometrySource = FilterToAscii(ExtractShaderSection(full, ShaderType.GeometryShader), Path.GetFileName(resolvedGeom));
            }
            if (resolvedComp != null && File.Exists(resolvedComp))
            {
                string full = File.ReadAllText(resolvedComp);
                computeSource = FilterToAscii(ExtractShaderSection(full, ShaderType.ComputeShader), Path.GetFileName(resolvedComp));
            }

            return (vertexSource, fragmentSource, geometrySource, computeSource);
        }

        private string? ResolveShaderPath(string? originalPath, bool? missingFallback)
        {
            if (string.IsNullOrEmpty(originalPath))
                return null;

            // First, check global loaded raw shaders from bundles
            if (Gears.AssetBundleLoader.LoadedRawShaders.TryGetValue(originalPath, out string? bundlePath))
            {
                if (File.Exists(bundlePath))
                    return bundlePath;
            }

            string path = originalPath;

            // If the path doesn't exist as given, try the standard asset folder
            if (!File.Exists(path))
                path = AssetPaths.InAssets("Raw Shaders", originalPath + ".shader");

            // If still not found, try fallback (Default Fallback Assets)
            if (!File.Exists(path) && missingFallback == true)
            {
                // Try the original shader name in fallback folder first
                path = AssetPaths.InFallbackAssets("Default Fallback Assets", "Assets", "Raw Shaders", originalPath + ".shader");
                if (!File.Exists(path))
                    // Then try generic Missing.shader
                    path = AssetPaths.InFallbackAssets("Default Fallback Assets", "Assets", "Raw Shaders", "Missing.shader");
            }

            if (!File.Exists(path))
            {
                Logger.Instance.LogWarning($"Shader not found: {originalPath} (tried: {path})");
                return null;
            }

            return path;
        }

        private int CompileShader(ShaderType type, string source)
        {
            int shader = GL.CreateShader(type);
            GL.ShaderSource(shader, source);
            GL.CompileShader(shader);
            GL.GetShader(shader, ShaderParameter.CompileStatus, out int status);

            if (status == 0)
            {
                string log = GL.GetShaderInfoLog(shader);
                string[] lines = source.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                    lines[i] = $"{i + 1,3}: {lines[i]}";
                string numberedSource = string.Join("\n", lines);
                Logger.Instance.LogError($"{type} compilation failed:\n{log}\n\nShader Source:\n{numberedSource}");
                GL.DeleteShader(shader);
                return 0;
            }
            return shader;
        }

        private static string ExtractShaderSection(string fullSource, ShaderType shaderType)
        {
            string[] lines = fullSource.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            List<string> result = new();
            bool inTargetSection = false;
            bool foundTargetShader = false;
            string? versionLine = null;

            string shaderMarker = shaderType switch
            {
                ShaderType.VertexShader => "vertex",
                ShaderType.FragmentShader => "fragment",
                ShaderType.GeometryShader => "geometry",
                ShaderType.ComputeShader => "compute",
                _ => ""
            };

            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();

                // Found the target shader section
                if (trimmed.StartsWith("#shader") && trimmed.Contains(shaderMarker))
                {
                    inTargetSection = true;
                    foundTargetShader = true;
                    continue;
                }

                // End of target section
                if (inTargetSection && (trimmed.StartsWith("#shader") || trimmed.StartsWith("#end")))
                    break;

                // Extract version line from within a marker section, OR from the whole file if
                // there are no #shader markers (version must be first line, same either way).
                if ((inTargetSection || !foundTargetShader) && trimmed.StartsWith("#version"))
                {
                    versionLine = lines[i];
                    continue;
                }

                // Add content lines
                if ((inTargetSection || (!foundTargetShader && !trimmed.StartsWith("#shader"))) && !trimmed.StartsWith("#version"))
                    result.Add(lines[i]);
            }

            List<string> finalLines = new();
            if (versionLine != null)
                finalLines.Add(versionLine);
            finalLines.AddRange(result);
            return string.Join("\n", finalLines).Trim();
        }

        public ShaderUniformLayout? UniformLayout => _uniformLayout;

        public void UseProgram()
        {
            if (_currentProgram == _programID)
                return;

            GL.UseProgram(_programID);
            _currentProgram = _programID;
        }

        public void DeleteProgram()
        {
            if (_programID == 0)
                return;

            if (_currentProgram == _programID)
                _currentProgram = 0;

            GL.DeleteProgram(_programID);
            _programID = 0;
        }

        public bool IsUniformActive(string uniformName)
        {
            return _uniformLocationCache.TryGetValue(uniformName, out int location) && location >= 0;
        }

        private void ResolveUniformLocations()
        {
            _uniformLocationCache.Clear();

            if (_programID == 0 || _uniformLayout == null)
                return;

            int inactiveCount = 0;

            foreach (ShaderUniformInfo uniform in _uniformLayout.Uniforms)
            {
                // Explicit layout(location) values are already final. Everything else is queried
                // exactly once, here, instead of lazily during the first draw call.
                int location = uniform.DeclaredLocation;
                if (location < 0)
                    location = GL.GetUniformLocation(_programID, uniform.Name);

                // Unknown-size arrays are kept as one entry by the bundle maker.
                if (location < 0 && uniform.IsArray)
                    location = GL.GetUniformLocation(_programID, uniform.Name + "[0]");

                _uniformLocationCache[uniform.Name] = location;

                if (location < 0)
                    inactiveCount++;
            }

            if (inactiveCount > 0 && inactiveCount == _uniformLayout.Count)
            {
                Logger.Instance.LogWarning(
                    $"Shader program {_programID}: none of the {inactiveCount} uniforms in its metadata are active; the metadata may be stale.");
            }
        }

        public void SetUniform(string uniformName, object value)
        {
            if (_programID == 0)
                return;

            if (_uniformLayout != null)
            {
                if (!_uniformLayout.TryGet(uniformName, out ShaderUniformInfo uniform))
                {
                    if (_warnedUniforms.Add(uniformName))
                        Logger.Instance.LogWarning($"Uniform '{uniformName}' is not declared in the shader's uniform metadata.");
                    return;
                }

                if (!_uniformLocationCache.TryGetValue(uniformName, out int metadataLocation) || metadataLocation < 0)
                    return;

                UseProgram();
                SetUniformTyped(uniform, metadataLocation, value);
                return;
            }

            // No precomputed metadata: fall back to the original GL query + runtime type dispatch.
            if (!_uniformLocationCache.TryGetValue(uniformName, out int location))
            {
                location = GL.GetUniformLocation(_programID, uniformName);
                _uniformLocationCache[uniformName] = location;
            }

            if (location == -1)
            {
                if (_warnedUniforms.Add(uniformName))
                    Logger.Instance.LogWarning($"Uniform '{uniformName}' not found in shader program.");
                return;
            }

            if (value == null)
            {
                Logger.Instance.LogError($"Uniform '{uniformName}' was given a null value.");
                return;
            }

            UseProgram();
            SetUniformByRuntimeType(location, value);
        }

        private void SetUniformTyped(ShaderUniformInfo uniform, int location, object value)
        {
            if (value == null)
            {
                TypeMismatch(uniform, null);
                return;
            }

            switch (uniform.Type)
            {
                case ShaderUniformType.Float:
                    if (value is float f) GL.Uniform1(location, f);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Double:
                    if (value is double d) GL.Uniform1(location, d);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Int:
                case ShaderUniformType.Sampler:
                case ShaderUniformType.Image:
                case ShaderUniformType.AtomicUInt:
                    if (value is int i) GL.Uniform1(location, i);
                    else if (value is bool b) GL.Uniform1(location, b ? 1 : 0);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.UInt:
                    if (value is uint ui) GL.Uniform1(location, ui);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Bool:
                    if (value is bool boolValue) GL.Uniform1(location, boolValue ? 1 : 0);
                    else if (value is int intValue) GL.Uniform1(location, intValue != 0 ? 1 : 0);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Vec2:
                    if (value is Vector2 v2) GL.Uniform2(location, v2);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Vec3:
                    if (value is Vector3 v3) GL.Uniform3(location, v3);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Vec4:
                    if (value is Vector4 v4) GL.Uniform4(location, v4);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.IntVec2:
                    if (value is Vector2i iv2) GL.Uniform2(location, iv2.X, iv2.Y);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.IntVec3:
                    if (value is Vector3i iv3) GL.Uniform3(location, iv3.X, iv3.Y, iv3.Z);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.IntVec4:
                    if (value is Vector4i iv4) GL.Uniform4(location, iv4.X, iv4.Y, iv4.Z, iv4.W);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Mat2:
                    if (value is Matrix2 m2) GL.UniformMatrix2(location, false, ref m2);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Mat3:
                    if (value is Matrix3 m3) GL.UniformMatrix3(location, false, ref m3);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.Mat4:
                    if (value is Matrix4 m4) GL.UniformMatrix4(location, false, ref m4);
                    else TypeMismatch(uniform, value);
                    break;

                // uvec and bvec arrive as Vector2i/3i/4i (material properties)
                case ShaderUniformType.UIntVec2:
                    if (value is Vector2i uv2) GL.Uniform2(location, (uint)uv2.X, (uint)uv2.Y);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.UIntVec3:
                    if (value is Vector3i uv3) GL.Uniform3(location, (uint)uv3.X, (uint)uv3.Y, (uint)uv3.Z);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.UIntVec4:
                    if (value is Vector4i uv4) GL.Uniform4(location, (uint)uv4.X, (uint)uv4.Y, (uint)uv4.Z, (uint)uv4.W);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.BoolVec2:
                    if (value is Vector2i bv2) GL.Uniform2(location, bv2.X, bv2.Y);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.BoolVec3:
                    if (value is Vector3i bv3) GL.Uniform3(location, bv3.X, bv3.Y, bv3.Z);
                    else TypeMismatch(uniform, value);
                    break;

                case ShaderUniformType.BoolVec4:
                    if (value is Vector4i bv4) GL.Uniform4(location, bv4.X, bv4.Y, bv4.Z, bv4.W);
                    else TypeMismatch(uniform, value);
                    break;

                default:
                    SetUniformByRuntimeType(location, value);
                    break;
            }
        }

        private void SetUniformByRuntimeType(int location, object value)
        {
            switch (value)
            {
                case bool b: GL.Uniform1(location, b ? 1 : 0); break;
                case int i: GL.Uniform1(location, i); break;
                case float f: GL.Uniform1(location, f); break;
                case Vector2 v2: GL.Uniform2(location, v2); break;
                case Vector3 v3: GL.Uniform3(location, v3); break;
                case Vector4 v4: GL.Uniform4(location, v4); break;
                case Matrix4 m4: GL.UniformMatrix4(location, false, ref m4); break;
                default:
                    Logger.Instance.LogError($"Unsupported uniform type: {value.GetType()}"); break;
            }
        }

        private void TypeMismatch(ShaderUniformInfo uniform, object? value)
        {
            string key = uniform.Name + ":type";
            if (!_warnedUniforms.Add(key))
                return;

            string actual = value?.GetType().Name ?? "null";
            Logger.Instance.LogError($"Uniform '{uniform.Name}' expects {uniform.GlslType} but was given {actual}.");
        }

        private static string FilterToAscii(string input, string shaderName)
        {
            if (string.IsNullOrEmpty(input)) return input;

            var sb = new StringBuilder(input.Length);
            int stripped = 0;

            List<int> Line = new();
            List<int> Letter = new();

            int lineCount = 0;
            int letterCount = 0;

            foreach (char c in input)
            {
                if (c == '\n')
                {
                    lineCount++;
                    letterCount = 0;
                }
                else
                {
                    letterCount++;
                }

                if (c <= 127)
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append(' ');
                    stripped++;

                    Line.Add(lineCount + 1);
                    Letter.Add(letterCount);
                }
            }

            if (stripped > 0)
            {
                var positions = string.Join(", ", Line.Zip(Letter, (l, c) => $"({l},{c})"));
                Logger.Instance.LogWarning($"Shader '{shaderName}' source contained {stripped} non-ASCII character(s) at positions: {positions}; replaced with spaces.");
            }

            return sb.ToString();
        }
    }
}