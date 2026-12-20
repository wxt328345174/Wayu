param(
    [Parameter(Mandatory)][string] $Path,
    [string] $ExpectedVersion
)
$ErrorActionPreference = 'Stop'

# Inspect the actual apphost as data, without starting Wayu or showing a UAC prompt.
if (-not ('WayuManifest' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class WayuManifest
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32", SetLastError = true)]
    static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32")] static extern IntPtr LockResource(IntPtr data);
    [DllImport("kernel32")] static extern bool FreeLibrary(IntPtr module);

    public static byte[] Read(string path)
    {
        var module = LoadLibraryEx(path, IntPtr.Zero, 0x02 | 0x20); // DATAFILE | IMAGE_RESOURCE
        if (module == IntPtr.Zero) throw new Win32Exception();
        try {
            var resource = FindResource(module, (IntPtr)1, (IntPtr)24); // process manifest
            if (resource == IntPtr.Zero) throw new Win32Exception();
            var bytes = new byte[SizeofResource(module, resource)];
            var handle = LoadResource(module, resource);
            if (handle == IntPtr.Zero) throw new Win32Exception();
            var address = LockResource(handle);
            if (address == IntPtr.Zero) throw new InvalidOperationException("Cannot read manifest.");
            Marshal.Copy(address, bytes, 0, bytes.Length);
            return bytes;
        } finally { FreeLibrary(module); }
    }
}
'@
}
$xml = [xml]::new()
$stream = [IO.MemoryStream]::new([WayuManifest]::Read((Resolve-Path -LiteralPath $Path).Path))
try { $xml.Load($stream) } finally { $stream.Dispose() }
$level = $xml.assembly.trustInfo.security.requestedPrivileges.requestedExecutionLevel
if ($level.level -cne 'requireAdministrator' -or $level.uiAccess -cne 'false') {
    throw "Expected requireAdministrator and uiAccess=false in $Path."
}
if ($ExpectedVersion -and $xml.assembly.assemblyIdentity.version -cne "$ExpectedVersion.0") {
    throw "Unexpected application identity in $Path. Expected $ExpectedVersion.0."
}
$supportedOs = @($xml.assembly.compatibility.application.supportedOS | Where-Object { $_.Id -eq '{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}' })
if ($supportedOs.Count -eq 0) {
    throw "Expected Windows 10/11 supportedOS compatibility GUID in $Path."
}
