using Serilog;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

internal static class NativeLibraryLoader
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    private static bool _loaded;

    public static void EnsureNvdaClientLoaded()
    {
        if (_loaded) return;

        string extensionFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        string dllPath = Path.Combine(extensionFolder, "nvdaControllerClient.dll" );
            Log.Debug($"Loading NVDA from {dllPath}");

        IntPtr handle = LoadLibrary(dllPath);
        if (handle == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            Log.Warning("Failed to LoadLibrary nvdaControllerClient.dll from {Path}. Win32 error: {Error}", dllPath, error);
        }
        else
        {
            _loaded = true;
            Log.Information("Loaded nvdaControllerClient64.dll from {Path}.", dllPath);
        }
    }
}