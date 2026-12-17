using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Gears.Utilities
{
    internal static class NativeLibraryPath
    {
        private const string BinFolderName = "bin";
        private const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;

        private static readonly HashSet<string> WhitelistedLibraryNames = CreateLibraryNameSet(
            "glfw3.dll"
        );

        private static readonly HashSet<string> BlacklistedLibraryNames = CreateLibraryNameSet(
            // Add unwanted DLL names here, for example: "version.dll"
        );

        private static bool _configured;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetDefaultDllDirectories(uint directoryFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        public static void Configure()
        {
            if (_configured)
                return;
            _configured = true;

            SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);

            string binFolder = Path.Combine(AppContext.BaseDirectory, BinFolderName);
            if (Directory.Exists(binFolder))
            {

                foreach (string name in WhitelistedLibraryNames)
                {
                    if (BlacklistedLibraryNames.Contains(name))
                        continue;

                    string library = Path.Combine(binFolder, name);
                    if (!File.Exists(library))
                        continue;

                    try
                    {
                        NativeLibrary.Load(library);
                    }
                    catch (DllNotFoundException)
                    {
                        // Let OpenTK's normal resolution report the real error later.
                    }
                    catch (BadImageFormatException)
                    {
                        // Ignore files that are not valid native libraries.
                    }
                }
            }

            UnloadBlacklistedLibraries();
        }

        public static void UnloadBlacklistedLibraries()
        {
            if (BlacklistedLibraryNames.Count == 0)
                return;

            const int MaxUnloadAttempts = 64;
            for (int attempt = 0; attempt < MaxUnloadAttempts; attempt++)
            {
                List<IntPtr> modulesToUnload = FindBlacklistedModules();
                if (modulesToUnload.Count == 0)
                    break;

                foreach (IntPtr module in modulesToUnload)
                    FreeLibrary(module);
            }
        }

        private static List<IntPtr> FindBlacklistedModules()
        {
            List<IntPtr> modules = new();

            try
            {
                using Process currentProcess = Process.GetCurrentProcess();
                foreach (ProcessModule module in currentProcess.Modules)
                {
                    if (string.IsNullOrEmpty(module.ModuleName))
                        continue;

                    if (BlacklistedLibraryNames.Contains(NormalizeLibraryName(module.ModuleName)))
                        modules.Add(module.BaseAddress);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Ignore failures; nothing else can be done here.
            }

            return modules;
        }

        private static HashSet<string> CreateLibraryNameSet(params string[] names)
        {
            HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
                set.Add(NormalizeLibraryName(name));
            return set;
        }

        private static string NormalizeLibraryName(string name)
        {
            string fileName = Path.GetFileName(name);
            if (string.IsNullOrEmpty(fileName))
                return string.Empty;

            return fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? fileName
                : fileName + ".dll";
        }
    }
}
