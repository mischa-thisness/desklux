using System.Runtime.InteropServices;

// Every P/Invoke in this assembly targets a Windows system DLL (user32, kernel32, shell32, dxva2,
// shcore). Load them from System32 only, never from the application directory or PATH, so a DLL
// planted next to DeskLuxWin.exe (dxva2.dll and shcore.dll are not KnownDLLs) is never loaded.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
