using System.Diagnostics;

namespace Anything.Core;

/// <summary>Deletes a program's own file once the program has ended, which it can't do itself.</summary>
public static class DeleteHelper
{
    /// <summary>
    /// A command prompt that tries every second for half a minute to delete the program, and then its folder if that is
    /// empty. An update's renamed old program ("RockPreview.exe.old") goes too, or the folder couldn't be removed.
    /// </summary>
    /// <remarks>
    /// ping is named in full and nothing runs from the temp folder: a command prompt looks for a program where it stands
    /// first, and this one can have administrator rights. The paths are variables of its own, put in last of all (!NAME!):
    /// a folder may be called "100% & more".
    /// </remarks>
    public static ProcessStartInfo For(string exe, string folder)
    {
        string system = Environment.SystemDirectory;
        return new ProcessStartInfo(Path.Combine(system, "cmd.exe"),
            $"/d /v:on /c for /l %i in (1,1,30) do @(\"{Path.Combine(system, "ping.exe")}\" -n 2 127.0.0.1 >nul & " +
            "del /f /q \"!ROCKPREVIEW_FILE!\" \"!ROCKPREVIEW_FILE!.old*\" >nul 2>&1 & " +
            "if not exist \"!ROCKPREVIEW_FILE!\" (rmdir \"!ROCKPREVIEW_FOLDER!\" >nul 2>&1 & exit /b))")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = system,
            Environment = { ["ROCKPREVIEW_FILE"] = exe, ["ROCKPREVIEW_FOLDER"] = folder },
        };
    }
}
