using System.Runtime.InteropServices;

// Elevated CLI binary: restrict native loads to System32, matching App and Core.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
