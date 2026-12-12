[CmdletBinding()]
param([Parameter(Mandatory)][string]$VlcDirectory)

$ErrorActionPreference = 'Stop'
$vlc = Get-Item -LiteralPath (Join-Path $VlcDirectory 'libvlc.dll')
$cache = Join-Path $vlc.DirectoryName 'plugins\plugins.dat'

if (-not ('Citla.Packaging.VlcPluginCache' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Citla.Packaging
{
    public static class VlcPluginCache
    {
        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll")]
        private static extern bool FreeLibrary(IntPtr module);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr Open(int count, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] arguments);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Close(IntPtr instance);

        private static T Export<T>(IntPtr module, string name) where T : class
        {
            IntPtr address = GetProcAddress(module, name);
            if (address == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
        }

        public static void Generate(string file)
        {
            const uint SearchDllDirectory = 0x0100, SearchSystem32 = 0x0800;
            IntPtr module = LoadLibraryEx(file, IntPtr.Zero, SearchDllDirectory | SearchSystem32);
            if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var open = Export<Open>(module, "libvlc_new");
                var close = Export<Close>(module, "libvlc_release");
                var arguments = new[] { "--ignore-config", "--quiet", "--reset-plugins-cache", null };
                IntPtr instance = open(arguments.Length - 1, arguments);
                if (instance == IntPtr.Zero) throw new InvalidOperationException("LibVLC did not initialize.");
                close(instance);
            }
            finally
            {
                FreeLibrary(module);
            }
        }
    }
}
'@
}

# Build the index from the bundled plugins, independent of VLC installed elsewhere on the build machine.
$previousPluginPath = [Environment]::GetEnvironmentVariable('VLC_PLUGIN_PATH', 'Process')
try {
    [Environment]::SetEnvironmentVariable('VLC_PLUGIN_PATH', $null, 'Process')
    [Citla.Packaging.VlcPluginCache]::Generate($vlc.FullName)
} finally {
    [Environment]::SetEnvironmentVariable('VLC_PLUGIN_PATH', $previousPluginPath, 'Process')
}

if (-not (Test-Path -LiteralPath $cache -PathType Leaf) -or (Get-Item -LiteralPath $cache).Length -eq 0) {
    throw 'LibVLC did not produce plugins.dat in the package staging directory.'
}
