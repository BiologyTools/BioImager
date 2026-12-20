using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using mmcorej;

namespace BioImager
{
    internal static class MicroManagerRuntime
    {
        private const string InstallationVariable = "BIOIMAGER_MICRO_MANAGER_HOME";
        private static readonly object InitializationLock = new();
        private static string? nativeDirectory;

        internal static string FindInstallation(string? path = null)
        {
            path ??= Environment.GetEnvironmentVariable(InstallationVariable);
            if (!string.IsNullOrWhiteSpace(path))
            {
                string fullPath = Path.GetFullPath(path);
                if (HasNativeLibrary(fullPath))
                    return fullPath;

                throw new DirectoryNotFoundException(
                    $"Micro-Manager's native library was not found in '{fullPath}'.");
            }

            if (OperatingSystem.IsWindows())
            {
                string defaultPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Micro-Manager-2.0");
                if (HasNativeLibrary(defaultPath))
                    return defaultPath;
            }
            else if (OperatingSystem.IsMacOS())
            {
                string userApplications = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications");
                foreach (string applications in new[] { "/Applications", userApplications })
                {
                    if (!Directory.Exists(applications))
                        continue;

                    string? installation = Directory.EnumerateDirectories(applications, "Micro-Manager-2.0*")
                        .OrderByDescending(directory => directory, StringComparer.Ordinal)
                        .FirstOrDefault(HasNativeLibrary);
                    if (installation != null)
                        return installation;
                }
            }

            throw new DirectoryNotFoundException(
                $"Micro-Manager was not found. Set {InstallationVariable} to the directory containing its native library and device adapters.");
        }

        internal static void ConfigureNativeLibrary(string installation)
        {
            installation = Path.TrimEndingDirectorySeparator(installation);
            lock (InitializationLock)
            {
                StringComparison pathComparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (nativeDirectory != null && !string.Equals(nativeDirectory, installation, pathComparison))
                    throw new InvalidOperationException("Restart BioImager to use a different Micro-Manager installation.");

                if (nativeDirectory == null && OperatingSystem.IsMacOS())
                {
                    string jniLibrary = Path.Combine(installation, "libMMCoreJ_wrap.jnilib");
                    string library = File.Exists(jniLibrary) ? jniLibrary : Path.Combine(installation, "libMMCoreJ_wrap.dylib");
                    ValidateMacLibraryArchitecture(library, RuntimeInformation.ProcessArchitecture);
                }

                java.lang.System.setProperty("mmcorej.library.path", installation);
                nativeDirectory = installation;
            }
        }

        internal static void ValidateMacLibraryArchitecture(string library, Architecture processArchitecture)
        {
            Span<byte> header = stackalloc byte[8];
            using var stream = File.OpenRead(library);
            if (stream.Length < header.Length)
                return;
            stream.ReadExactly(header);

            // Thin 64-bit Mach-O headers carry the CPU type immediately after the magic.
            uint cpu = BinaryPrimitives.ReadUInt32BigEndian(header) switch
            {
                0xcffaedfe => BinaryPrimitives.ReadUInt32LittleEndian(header[4..]),
                0xfeedfacf => BinaryPrimitives.ReadUInt32BigEndian(header[4..]),
                _ => 0u
            };
            Architecture? libraryArchitecture = cpu switch
            {
                0x01000007 => Architecture.X64,
                0x0100000c => Architecture.Arm64,
                _ => null
            };
            if (libraryArchitecture is { } architecture && architecture != processArchitecture)
            {
                throw new BadImageFormatException(
                    $"Micro-Manager uses {architecture} native libraries and BioImager is running as {processArchitecture}. " +
                    $"Start BioImager with {architecture} .NET. The Intel distribution uses Rosetta on Apple Silicon.",
                    library);
            }
        }

        internal static CMMCore OpenCore(string configurationFile, string? installationPath = null)
        {
            string configuration = Path.GetFullPath(configurationFile);
            if (!File.Exists(configuration))
                throw new FileNotFoundException("Micro-Manager configuration was not found.", configuration);

            string installation = FindInstallation(installationPath);
            ConfigureNativeLibrary(installation);
            var core = new CMMCore();
            try
            {
                var adapterPaths = new StrVector();
                try
                {
                    adapterPaths.add(installation);
                    core.setDeviceAdapterSearchPaths(adapterPaths);
                }
                finally
                {
                    adapterPaths.delete();
                }

                core.loadSystemConfiguration(configuration);
                return core;
            }
            catch
            {
                core.delete();
                throw;
            }
        }

        private static bool HasNativeLibrary(string directory)
        {
            return OperatingSystem.IsWindows() && File.Exists(Path.Combine(directory, "MMCoreJ_wrap.dll"))
                || OperatingSystem.IsMacOS() &&
                    (File.Exists(Path.Combine(directory, "libMMCoreJ_wrap.jnilib"))
                    || File.Exists(Path.Combine(directory, "libMMCoreJ_wrap.dylib")))
                || OperatingSystem.IsLinux() && File.Exists(Path.Combine(directory, "libMMCoreJ_wrap.so"));
        }
    }
}
