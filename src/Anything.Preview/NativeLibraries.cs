using System.Runtime.InteropServices;

// Every Windows library called here is Windows' own, so it is looked for in System32 only, never beside the program: this
// code also runs as administrator (Rock Preview started so, its setup).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
