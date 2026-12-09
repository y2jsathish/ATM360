using System.Reflection;
using System.Runtime.InteropServices;

namespace Atm360.Xfs.Native;

/// <summary>
/// Resolves "msxfs.dll". By default the operating system search order is used. A deployment can point at a specific
/// XFS manager (for example a vendor-supplied or simulator DLL) through <see cref="XfsNativeOptions"/>.
/// </summary>
public static class XfsLibraryResolver
{
    private static readonly Lock Gate = new();
    private static bool _registered;
    private static string? _overridePath;

    public static void Configure(string? libraryPath)
    {
        lock (Gate)
        {
            _overridePath = string.IsNullOrWhiteSpace(libraryPath) ? null : libraryPath;
            if (_registered)
            {
                return;
            }

            NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, Resolve);
            _registered = true;
        }
    }

    /// <summary>True when the XFS manager library can be loaded on this machine.</summary>
    public static bool IsAvailable()
    {
        string? path;
        lock (Gate)
        {
            path = _overridePath;
        }

        if (!NativeLibrary.TryLoad(path ?? NativeMethods.Library, out var handle))
        {
            return false;
        }

        NativeLibrary.Free(handle);
        return true;
    }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, NativeMethods.Library, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        string? path;
        lock (Gate)
        {
            path = _overridePath;
        }

        return path is not null && NativeLibrary.TryLoad(path, out var handle) ? handle : 0;
    }
}

/// <summary>Native layer options.</summary>
public sealed class XfsNativeOptions
{
    /// <summary>Full path of the XFS manager DLL. Null = "msxfs.dll" from the normal search path.</summary>
    public string? LibraryPath { get; set; }
}
